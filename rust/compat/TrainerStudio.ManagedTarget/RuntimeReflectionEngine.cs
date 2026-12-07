using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using Newtonsoft.Json.Linq;
using TrainerStudio.Core;

namespace TrainerStudio.HelperRuntime;

/// <summary>CLR primitive adapter for the native Rust managed target engine.</summary>
public sealed class RuntimeReflectionEngine : IDisposable
{
    private readonly ClrPrimitives primitives;
    private readonly long context;
    private int disposed;
    public RuntimeReflectionEngine(IEnumerable<RuntimeBindingCatalog> catalogs, Func<IEnumerable<Assembly>>? assemblies = null, Action<RuntimeMemberRequest>? validateGameContext = null, IRuntimeMethodHooks? methodHooks = null)
    {
        primitives = new ClrPrimitives(assemblies ?? (() => AppDomain.CurrentDomain.GetAssemblies()), validateGameContext, methodHooks, Fired);
        context = (long)NativeTarget.Call(new JObject { ["op"] = "create", ["catalogs"] = NativeTarget.Token(catalogs.ToArray()), ["hooks"] = methodHooks is not null }, primitives.Invoke)["context"]!;
    }
    internal JToken Call(string operation, JObject? arguments = null)
    {
        JObject request = arguments ?? new JObject(); request["op"] = operation; request["context"] = context; request["threadId"] = Thread.CurrentThread.ManagedThreadId;
        return NativeTarget.Call(request, primitives.Invoke);
    }
    public void BindCurrentThread() => Call("bind");
    public RuntimeMemberResult Execute(Guid lease, RuntimeMemberRequest request, Action check)
    {
        Action previous = primitives.Check; primitives.Check = check;
        try { return Call("execute", new JObject { ["lease"] = lease.ToString(), ["request"] = NativeTarget.Token(request) }).ToObject<RuntimeMemberResult>(NativeTarget.Serializer)!; }
        finally { primitives.Check = previous; }
    }
    public void ReleaseLease(Guid lease) => Call("release", new JObject { ["lease"] = lease.ToString() });
    public void AbandonLease(Guid lease) => Call("abandon", new JObject { ["lease"] = lease.ToString() });
    public void CleanupExpiredHandles() => Call("cleanup");
    public void ClearPersistentRules() => Call("clearHooks");
    private void Fired(string key, object? instance)
    { try { Call("hook", new JObject { ["key"] = key, ["instance"] = primitives.ObjectToken(instance) }); } catch (Exception) { /* Hooks may never unwind into game code. */ } }
    public void Dispose() { if (Interlocked.Exchange(ref disposed, 1) == 0) Call("dispose"); }
    public static string TypeName(Type type)
    {
        if (type.IsArray) return TypeName(type.GetElementType()!) + "[]";
        if (type.IsByRef) return TypeName(type.GetElementType()!) + "&";
        if (type.IsPointer) return TypeName(type.GetElementType()!) + "*";
        if (type.IsGenericType)
        {
            string definition = type.GetGenericTypeDefinition().FullName ?? type.Name;
            if (definition.StartsWith("Il2CppInterop.Runtime.InteropTypes.Arrays.Il2Cpp", StringComparison.Ordinal)) return TypeName(type.GetGenericArguments()[0]) + "[]";
            return Normalize(definition) + "<" + string.Join(",", type.GetGenericArguments().Select(TypeName)) + ">";
        }
        return Normalize(type.FullName ?? type.Name);
    }
    private static string Normalize(string name) => name.StartsWith("Il2CppSystem.", StringComparison.Ordinal) ? "System." + name.Substring("Il2CppSystem.".Length) : name;
}
