using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using TrainerStudio.Core;

namespace TrainerStudio.HelperRuntime;

/// <summary>Provider lifecycle adapter; Rust owns the pipe, queue and operation lifetime.</summary>
public sealed class HelperRuntimeServer : IDisposable
{
    private readonly RuntimeReflectionEngine engine;
    private readonly Task completion;
    private int disposed;
    public Task Completion => completion;
    public IReadOnlyList<RuntimeModuleIdentity> Modules { get; }
    public string PipeName { get; }
    public bool HasPending => (bool)engine.Call("server.status")["pending"]!;
    public HelperRuntimeServer(IEnumerable<RuntimeBindingCatalog> catalogs, Action<RuntimeMemberRequest>? validateGameContext = null, Func<IEnumerable<Assembly>>? assemblies = null, IRuntimeMethodHooks? methodHooks = null)
    {
        var snapshot = catalogs.ToArray();
        // DTO projection only: the native constructor validates all identities.
        Modules = Array.AsReadOnly(snapshot.SelectMany(catalog => catalog.Modules).GroupBy(module => module.RelativePath, StringComparer.OrdinalIgnoreCase).Select(group => group.First()).ToArray());
        engine = new RuntimeReflectionEngine(snapshot, assemblies, validateGameContext, methodHooks);
        PipeName = (string)engine.Call("server.start")["pipeName"]!;
        completion = Task.Run(async () =>
        {
            while (true)
            {
                JToken status = engine.Call("server.status");
                if ((bool)status["finished"]!) { if (status["error"]?.Type == JTokenType.String) throw new InvalidOperationException((string)status["error"]!); return; }
                await Task.Delay(25).ConfigureAwait(false);
            }
        });
    }
    public static HelperRuntimeServer FromDirectory(string bindingDirectory, string gameDirectory, HelperRuntimeKind runtime, Action<RuntimeMemberRequest>? validateGameContext = null, Func<IEnumerable<Assembly>>? assemblies = null, IRuntimeMethodHooks? methodHooks = null)
    {
        var catalogs = NativeTarget.Call(new JObject { ["op"] = "catalogs.load", ["bindingDirectory"] = bindingDirectory, ["gameDirectory"] = gameDirectory, ["runtime"] = runtime.ToString() }).ToObject<RuntimeBindingCatalog[]>(NativeTarget.Serializer)!;
        return new HelperRuntimeServer(catalogs, validateGameContext, assemblies, methodHooks);
    }
    public static void VerifyModules(string directory, RuntimeBindingCatalog catalog) => NativeTarget.Call(new JObject { ["op"] = "catalogs.verify", ["gameDirectory"] = directory, ["catalog"] = NativeTarget.Token(catalog) });
    public void Pump() { if (Volatile.Read(ref disposed) == 0) engine.Call("server.pump"); }
    public void PumpBatch() { if (Volatile.Read(ref disposed) == 0) engine.Call("server.pumpBatch"); }
    public void ConfigureProvider(string verifiedConfiguration) => engine.Call("configureProvider", new JObject { ["provider"] = JObject.Parse(verifiedConfiguration) });
    public void ReloadFromDirectory(string bindings, string game, HelperRuntimeKind runtime) => engine.Call("server.reload", new JObject { ["bindingDirectory"] = bindings, ["gameDirectory"] = game, ["runtime"] = runtime.ToString() });
    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        engine.Call("server.stop");
        _ = completion.ContinueWith(_ => engine.Dispose(), TaskScheduler.Default);
    }
}
