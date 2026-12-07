using System.Reflection;
using HarmonyLib;

namespace TrainerStudio.HelperRuntime.ClrFramework;

/// <summary>Owns bounded postfix registrations; removes only this provider's patch.</summary>
public sealed class HarmonyMethodHooks : IRuntimeMethodHooks, IDisposable
{
    private static readonly object Gate = new();
    private static readonly Harmony Patcher = new("trainerstudio.helper.clrframework.persistent");
    private static readonly Dictionary<MethodBase, List<Registration>> Methods = new();
    private static readonly MethodInfo Postfix = typeof(HarmonyMethodHooks).GetMethod(nameof(AfterMethod), BindingFlags.Static | BindingFlags.NonPublic)!;
    private readonly Dictionary<string, Registration> registrations = new(StringComparer.Ordinal);
    private readonly Action<Exception>? report;
    private bool disposed;

    public HarmonyMethodHooks(Action<Exception>? report = null) => this.report = report;

    public void Register(string key, MethodInfo method, Action<object?> callback)
    {
        if (string.IsNullOrWhiteSpace(key) || key.Length > 256) throw new ArgumentException("Choose a bounded persistent hook identity.", nameof(key));
        if (callback is null) throw new ArgumentNullException(nameof(callback));
        if (method is null || method.IsStatic || method.ReturnType != typeof(void) || method.GetParameters().Length != 0 ||
            method.IsAbstract || method.IsGenericMethod || method.ContainsGenericParameters || method.DeclaringType is null ||
            method.DeclaringType.IsValueType || method.GetMethodBody() is null)
            throw new ArgumentException("Persistent field overrides need a parameterless instance method returning void.", nameof(method));
        lock (Gate)
        {
            if (disposed) throw new ObjectDisposedException(nameof(HarmonyMethodHooks));
            if (registrations.TryGetValue(key, out var previous))
            {
                if (!previous.Method.Equals(method)) throw new InvalidOperationException("Remove the old hook before changing its method.");
                previous.Callback = callback; previous.Reported = false; return;
            }
            if (registrations.Count >= 64 || Methods.Values.Sum(items => items.Count) >= 64)
                throw new InvalidOperationException("The CLR provider supports up to 64 persistent field overrides.");
            var registration = new Registration(this, key, method, callback);
            bool addedMethod = !Methods.TryGetValue(method, out var entries);
            if (addedMethod) Methods.Add(method, entries = new());
            entries!.Add(registration); registrations.Add(key, registration);
            try { if (addedMethod) Patcher.Patch(method, postfix: new HarmonyMethod(Postfix)); }
            catch
            {
                entries.Remove(registration); registrations.Remove(key);
                if (addedMethod)
                {
                    Methods.Remove(method);
                    try { Patcher.Unpatch(method, Postfix); } catch { }
                }
                throw;
            }
        }
    }

    public void Remove(string key)
    {
        lock (Gate)
        {
            if (!registrations.TryGetValue(key, out var entry)) return;
            var entries = Methods[entry.Method];
            // If unpatching fails, preserve our bookkeeping so the caller can
            // retry instead of reporting that a live hook was removed.
            if (entries.Count == 1) Patcher.Unpatch(entry.Method, Postfix);
            entry.Removed = true; entries.Remove(entry); registrations.Remove(key);
            if (entries.Count == 0) Methods.Remove(entry.Method);
        }
    }

    private static void AfterMethod(object __instance, MethodBase __originalMethod)
    {
        Registration[] entries;
        lock (Gate) entries = Methods.TryGetValue(__originalMethod, out var registered) ? registered.ToArray() : Array.Empty<Registration>();
        foreach (var entry in entries)
        {
            // Registration and execution normally run on the same game thread.
            // Check removed under the lock as shutdown may run on another thread.
            lock (Gate)
            {
                if (entry.Removed || entry.Owner.disposed) continue;
                try { entry.Callback(__instance); }
                catch (Exception error)
                {
                    if (entry.Reported) continue;
                    entry.Reported = true;
                    try { entry.Owner.report?.Invoke(error); } catch { }
                }
            }
        }
    }

    public void Dispose()
    {
        lock (Gate)
        {
            if (disposed) return;
            foreach (string key in registrations.Keys.ToArray()) Remove(key);
            disposed = true;
        }
    }

    private sealed class Registration(HarmonyMethodHooks owner, string key, MethodInfo method, Action<object?> callback)
    {
        internal readonly HarmonyMethodHooks Owner = owner;
        internal readonly string Key = key;
        internal readonly MethodInfo Method = method;
        internal Action<object?> Callback = callback;
        internal bool Removed;
        internal bool Reported;
    }
}
