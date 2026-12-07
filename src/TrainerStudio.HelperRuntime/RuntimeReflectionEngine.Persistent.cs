using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Newtonsoft.Json;
using TrainerStudio.Core;

namespace TrainerStudio.HelperRuntime;

public sealed partial class RuntimeReflectionEngine
{
    private const int MaximumPersistentRules = 64;
    private readonly IRuntimeMethodHooks? methodHooks;
    private readonly ConcurrentDictionary<string, PersistentRule> persistent = new ConcurrentDictionary<string, PersistentRule>(StringComparer.Ordinal);

    private RuntimeMemberResult SetPersistent(Guid lease, RuntimeBindingCatalog catalog, RuntimeMemberRequest request,
        RuntimeMemberDescriptor descriptor, Type type, object? target, Action check)
    {
        RequirePersistentProvider(catalog);
        if (descriptor.Kind != RuntimeMemberKind.Field || descriptor.IsReadOnly || type.IsValueType)
            throw new InvalidOperationException("After-method rules require a writable field on a reference type.");
        var field = ResolveField(type, descriptor, catalog.Runtime);
        if (field.ReadOnly || !(field.Type.IsEnum || field.Type.IsPrimitive && field.Type != typeof(IntPtr) && field.Type != typeof(UIntPtr)))
            throw new InvalidOperationException("After-method rules support writable numeric, boolean, and enum fields.");
        var hook = RequireMember(catalog, request.HookMemberId);
        if (hook.Kind != RuntimeMemberKind.Method || hook.IsStatic || hook.ValueType != "System.Void" || hook.ParameterTypes.Count != 0)
            throw new ArgumentException("Choose an instance method with no arguments and no return value.");
        Type hookType = FindType(hook);
        if (target is null || !hookType.IsInstanceOfType(target)) throw new ArgumentException("The method and field must belong to the same target object.");
        if (descriptor.IsStatic && type != hookType)
            throw new ArgumentException("A static field rule must use an instance method declared on the same type.");
        var method = ResolveMethod(hookType, hook, catalog.Runtime);
        if (method.IsAbstract || method.ContainsGenericParameters || method.GetMethodBody() is null)
            throw new NotSupportedException("The selected method has no supported managed body.");
        object? value = Decode(lease, request.Arguments.Single(), field.Type);
        // Keep an immutable path, never a leased handle or a captured player object.
        var snapshot = JsonConvert.DeserializeObject<RuntimeMemberRequest>(JsonConvert.SerializeObject(request))!;
        string key = PersistentKey(snapshot);
        persistent.TryGetValue(key, out var previous);
        if (previous is null && persistent.Count >= MaximumPersistentRules) throw new InvalidOperationException("At most 64 after-method rules can be active.");
        var rule = new PersistentRule(lease, method);
        rule.Callback = instance =>
        {
            if (Thread.CurrentThread.ManagedThreadId != mainThread || !rule.Enabled || rule.Expires <= DateTime.UtcNow ||
                !persistent.TryGetValue(key, out var current) || !ReferenceEquals(current, rule)) return;
            try
            {
                validateGameContext?.Invoke(snapshot);
                var selected = ResolveTarget(catalog, Guid.Empty, snapshot.Target, () => { });
                // A static field still follows the selected instance's lifecycle:
                // resets on another player must not apply the shared override.
                if (selected is not null && ReferenceEquals(instance, selected)) field.Write(descriptor.IsStatic ? null : selected, value);
            }
            catch (Exception)
            {
                // A missing player, unloaded world or blocked game context skips
                // this invocation. Trainer callbacks must never escape into game code.
            }
        };
        check();
        methodHooks!.Register(key, method, rule.Callback);
        persistent[key] = rule;
        try { check(); }
        catch
        {
            if (previous is null) { persistent.TryRemove(key, out _); methodHooks.Remove(key); }
            else { methodHooks.Register(key, previous.Method, previous.Callback); persistent[key] = previous; }
            throw;
        }
        // The rule starts after the next actual game invocation. Applying here
        // would give a plain setter unexpected extra timing/restore semantics.
        return Success("Field rule enabled after the selected method. ClearAfter disables this field's rule.");
    }

    private RuntimeMemberResult ClearPersistent(RuntimeBindingCatalog catalog, RuntimeMemberRequest request, Action check)
    {
        RequirePersistentProvider(catalog);
        var field = RequireMember(catalog, request.MemberId);
        var method = RequireMember(catalog, request.HookMemberId);
        if (field.Kind != RuntimeMemberKind.Field || method.Kind != RuntimeMemberKind.Method || method.IsStatic)
            throw new ArgumentException("Choose the same field and instance method used by the after-method rule.");
        if (field.IsStatic && FindType(field) != FindType(method))
            throw new ArgumentException("A static field rule must use an instance method declared on the same type.");
        check();
        string key = PersistentKey(request);
        // Clearing works after leaving a world: no current player is required.
        // Removing one rule never changes another control's field or restores a stale value.
        methodHooks!.Remove(key);
        persistent.TryRemove(key, out _);
        return Success("Field rule disabled. The game now updates this field normally.");
    }

    private RuntimeMemberResult UpdatePersistentLifetime(Guid lease, RuntimeBindingCatalog catalog, RuntimeMemberRequest request, Action check)
    {
        RequirePersistentProvider(catalog);
        check();
        if (request.Operation == RuntimeMemberOperation.ClearAfterMethods) AbandonLease(lease);
        else
        {
            bool enabled = (bool)Decode(lease, request.Arguments.Single(), typeof(bool))!;
            foreach (var rule in persistent.Values.Where(rule => rule.Lease == lease))
            { rule.Enabled = enabled; rule.Expires = DateTime.UtcNow.AddSeconds(5); }
        }
        var result = Success("Persistent-rule lifetime updated.");
        result.Total = persistent.Values.Count(rule => rule.Lease == lease);
        return result;
    }

    private void ExpirePersistentRules()
    {
        foreach (var entry in persistent.Where(entry => entry.Value.Expires <= DateTime.UtcNow).ToArray())
            if (persistent.TryRemove(entry.Key, out _)) methodHooks?.Remove(entry.Key);
    }

    private void RequirePersistentProvider(RuntimeBindingCatalog catalog)
    {
        if (catalog.Runtime != HelperRuntimeKind.ClrFramework || methodHooks is null)
            throw new NotSupportedException("This helper runtime does not provide after-method field rules.");
    }

    private static string PersistentKey(RuntimeMemberRequest request)
    {
        string identity = request.BindingId.ToUpperInvariant() + ":" + request.HookMemberId.ToUpperInvariant() + ":" +
            request.MemberId.ToUpperInvariant() + ":" + JsonConvert.SerializeObject(request.Target);
        using (var hash = SHA256.Create()) return BitConverter.ToString(hash.ComputeHash(Encoding.UTF8.GetBytes(identity))).Replace("-", "");
    }

    internal void AbandonLease(Guid lease)
    {
        ReleaseLease(lease);
        foreach (var entry in persistent.Where(entry => entry.Value.Lease == lease).ToArray())
            if (persistent.TryRemove(entry.Key, out _)) methodHooks?.Remove(entry.Key);
    }

    internal void ClearPersistentRules()
    {
        foreach (string key in persistent.Keys)
        {
            persistent.TryRemove(key, out _);
            methodHooks?.Remove(key);
        }
    }

    private sealed class PersistentRule(Guid lease, MethodInfo method)
    {
        public Guid Lease { get; } = lease;
        public MethodInfo Method { get; } = method;
        public bool Enabled { get; set; } = true;
        public DateTime Expires { get; set; } = DateTime.UtcNow.AddSeconds(5);
        public Action<object?> Callback { get; set; } = _ => { };
    }
}
