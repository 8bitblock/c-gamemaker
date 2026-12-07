using System.Reflection;
using Newtonsoft.Json;
using TrainerStudio.Core;
using TrainerStudio.HelperRuntime;

var checks = new List<string>();
try
{
    if (IntPtr.Size != 4) throw new Exception("The owned fixture must load the x86 Rust DLL.");
    if (typeof(HelperRuntimeServer).GetProperty("HasPending") is null) throw new Exception("The original managed server was accidentally selected.");
    var catalog = new RuntimeBindingCatalog { Runtime = HelperRuntimeKind.ClrFramework, Modules = new() { new() { RelativePath = "Terraria.exe", Sha256 = HelperRuntimeValidation.TerrariaAssemblySha256 } } };
    foreach (var type in new[] { typeof(Fixture), typeof(Player) })
    {
        foreach (var field in type.GetFields(BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            catalog.Members.Add(new() { Module = type.Assembly.GetName().Name + ".dll", DeclaringType = type.FullName!, Name = field.Name, Kind = RuntimeMemberKind.Field, IsStatic = field.IsStatic, IsReadOnly = field.IsInitOnly, ValueType = RuntimeReflectionEngine.TypeName(field.FieldType), MetadataToken = field.MetadataToken });
        foreach (var method in type.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            catalog.Members.Add(new() { Module = type.Assembly.GetName().Name + ".dll", DeclaringType = type.FullName!, Name = method.Name, Kind = RuntimeMemberKind.Method, IsStatic = method.IsStatic, ValueType = RuntimeReflectionEngine.TypeName(method.ReturnType), MetadataToken = method.MetadataToken, ParameterTypes = method.GetParameters().Select(p => RuntimeReflectionEngine.TypeName(p.ParameterType)).ToList() });
    }
    foreach (var member in catalog.Members) member.Id = HelperRuntimeValidation.MemberId(member);
    catalog.BindingId = HelperRuntimeValidation.BindingId(catalog);
    string Member(string name) => catalog.Members.Single(m => m.Name == name).Id;
    var hooks = new Hooks(); using var engine = new RuntimeReflectionEngine(new[] { catalog }, methodHooks: hooks); engine.BindCurrentThread();
    var target = new RuntimeTarget { Path = new() { new() { MemberId = Member("Current") } } };
    Guid lease = Guid.NewGuid();
    RuntimeMemberRequest Request(string name, RuntimeMemberOperation operation) => new() { BindingId = catalog.BindingId, Operation = operation, MemberId = Member(name), Target = target };
    var write = Request("Value", RuntimeMemberOperation.WriteField); write.Arguments.Add(RuntimeValue.From(37));
    if (engine.Execute(lease, write, () => { }).Value!.Get<int>() != 37 || Fixture.Current.Value != 37) throw new Exception("Native typed field write/readback failed."); checks.Add("x86 CLR ABI typed field write/readback");
    foreach (var pair in new[] { ("Value", 41), ("Other", 9) })
    {
        var rule = Request(pair.Item1, RuntimeMemberOperation.SetAfterMethod); rule.HookMemberId = Member("Reset"); rule.Arguments.Add(RuntimeValue.From(pair.Item2)); engine.Execute(lease, rule, () => { });
    }
    Fixture.After = instance => hooks.Fire(instance);
    engine.Execute(lease, Request("Reset", RuntimeMemberOperation.InvokeMethod), () => { });
    if (Fixture.Current.Value != 41 || Fixture.Current.Other != 9) throw new Exception("Reentrant method postfix did not retain both selected object roots."); checks.Add("reentrant hook invocation with two retained callbacks");
    engine.AbandonLease(lease); Fixture.Current.Reset();
    if (Fixture.Current.Value != 0 || Fixture.Current.Other != 0 || hooks.Entries.Count != 0) throw new Exception("Lease abandonment retained a mutation callback."); checks.Add("lease abandonment removes only owned callbacks");
    using var server = new HelperRuntimeServer(new[] { catalog });
    server.Dispose(); if (!server.Completion.Wait(3000)) throw new Exception("Native pipe did not release on disposal.");
    using var replacement = new HelperRuntimeServer(new[] { catalog }); checks.Add("native pipe stops and restarts with same owned process identity");
    Console.WriteLine(JsonConvert.SerializeObject(new { success = true, pointerBits = IntPtr.Size * 8, checks })); return 0;
}
catch (Exception error) { Console.WriteLine(JsonConvert.SerializeObject(new { success = false, checks, error = error.ToString() })); return 1; }

public static class Fixture { public static Player Current = new(); public static Action<object>? After; }
public sealed class Player { public int Value, Other; public void Reset() { Value = Other = 0; Fixture.After?.Invoke(this); } }
public sealed class Hooks : IRuntimeMethodHooks
{
    public readonly Dictionary<string, Action<object?>> Entries = new();
    public void Register(string key, MethodInfo method, Action<object?> callback) => Entries[key] = callback;
    public void Remove(string key) => Entries.Remove(key);
    public void Fire(object instance) { foreach (var callback in Entries.Values.ToArray()) callback(instance); }
}
