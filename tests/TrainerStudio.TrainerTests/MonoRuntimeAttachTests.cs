using System.Diagnostics;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text.Json;
using TrainerStudio.Core;
using TrainerStudio.TrainerWorker;
using Xunit;
using Xunit.Abstractions;

namespace TrainerStudio.TrainerTests;

public sealed partial class MonoRuntimeAttachTests(ITestOutputHelper output) : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "TrainerStudio.MonoAttachTests", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task Staging_uses_the_private_cache_and_never_the_game_folder()
    {
        string game = Path.Combine(root, "game"), components = Path.Combine(root, "components"), cache = Path.Combine(root, "cache");
        Directory.CreateDirectory(game);
        string executable = Path.Combine(game, "Game.exe"); await File.WriteAllBytesAsync(executable, [1, 2, 3]);
        await WriteComponentsAsync(components);
        var catalog = Catalog(new() { RelativePath = "Game.exe", Sha256 = Hash([1, 2, 3]) });

        var staged = await MonoRuntimeAttach.PrepareAsync(catalog, executable, 4242, 638000000000000000, components, cache);

        Assert.StartsWith(Path.Combine(cache, "4242-638000000000000000") + Path.DirectorySeparatorChar, staged.Folder, StringComparison.OrdinalIgnoreCase);
        foreach (string name in MonoRuntimeAttach.ComponentNames)
            Assert.Equal(await File.ReadAllBytesAsync(Path.Combine(components, name)), await File.ReadAllBytesAsync(Path.Combine(staged.Folder, name)));
        Assert.Equal(Path.Combine(staged.Folder, MonoRuntimeAttach.LoaderName), staged.LoaderPath);
        var config = (await File.ReadAllLinesAsync(staged.ConfigPath)).Where(line => line.Length != 0).Select(line => line.Split('=', 2)).ToDictionary(pair => pair[0], pair => pair[1]);
        Assert.Equal("4242", config["pid"]); Assert.Equal("638000000000000000", config["started"]);
        Assert.Equal(catalog.BindingId.ToUpperInvariant(), config["binding"]);
        Assert.Equal(game, config["game"]);
        Assert.Equal(Path.Combine(staged.Folder, "runtime.log"), config["log"]);
        // The managed runtime reads every *.runtime.json in this folder; the file name is the binding identity.
        string binding = Assert.Single(Directory.GetFiles(config["bindings"], "*.runtime.json"));
        Assert.Equal(catalog.BindingId.ToUpperInvariant() + ".runtime.json", Path.GetFileName(binding));
        var written = JsonSerializer.Deserialize<RuntimeBindingCatalog>(await File.ReadAllTextAsync(binding), JsonDefaults.Options)!;
        HelperRuntimeValidation.Validate(written);
        Assert.Equal(catalog.BindingId, written.BindingId);
        Assert.Contains("\"runtime\":\"UnityMono\"", await File.ReadAllTextAsync(binding), StringComparison.Ordinal);
        Assert.Equal(["Game.exe"], Directory.GetFiles(game).Select(Path.GetFileName));

        // A changed or missing component is refused rather than staged.
        await File.WriteAllBytesAsync(Path.Combine(components, "TrainerStudio.HelperRuntime.dll"), [1, 1, 1, 1]);
        await Assert.ThrowsAsync<InvalidDataException>(() => MonoRuntimeAttach.PrepareAsync(catalog, executable, 4243, 638000000000000000, components, cache));
        await WriteComponentsAsync(components, omit: "Newtonsoft.Json.dll");
        await Assert.ThrowsAsync<InvalidDataException>(() => MonoRuntimeAttach.PrepareAsync(catalog, executable, 4244, 638000000000000000, components, cache));
        // Other runtime families never reach this loader.
        var il2cpp = Catalog(new() { RelativePath = "Game.exe", Sha256 = Hash([1, 2, 3]) }, HelperRuntimeKind.UnityIl2Cpp);
        await Assert.ThrowsAsync<ArgumentException>(() => MonoRuntimeAttach.PrepareAsync(il2cpp, executable, 4245, 638000000000000000, components, cache));
    }

    // Opt-in: borrows a Unity Mono game's own MonoBleedingEdge runtime read-only and runs an owned
    // stand-in player. The real game is never launched, attached or changed.
    [UnityMonoRuntimeFact]
    public async Task Attached_runtime_serves_catalogued_members_on_the_window_thread_without_a_loader()
    {
        var (process, game, executable, assembly, cache, components) = await StartHostAsync();
        string[] gameFiles = Directory.GetFiles(game, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal).ToArray();
        try
        {
            long started = process.StartTime.ToUniversalTime().Ticks;
            RuntimeModuleIdentity Module(string path) => new() { RelativePath = Path.GetRelativePath(game, path).Replace('\\', '/'), Sha256 = Hash(File.ReadAllBytes(path)) };
            var first = Catalog(Module(executable), HelperRuntimeKind.UnityMono, Module(assembly));
            bool Own(string path) => Path.GetFileName(path).Equals(MonoRuntimeAttach.LoaderName, StringComparison.OrdinalIgnoreCase) && path.StartsWith(cache + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
            async Task AttachAsync(RuntimeBindingCatalog catalog)
            {
                var prepared = await MonoRuntimeAttach.PrepareAsync(catalog, executable, process.Id, started, components, cache);
                var timer = Stopwatch.StartNew();
                await Task.Run(() => AttachedRuntimeInjection.Inject(process.Id, started, executable, prepared.LoaderPath, prepared.ConfigPath, prepared.LogPath, Own, "Mono runtime", TimeSpan.FromSeconds(120)));
                while (!await HelperRuntimeClient.IsAvailableAsync(process.Id, started, 150)) { Assert.True(timer.Elapsed < TimeSpan.FromSeconds(10), "The runtime pipe did not open."); await Task.Delay(50); }
            }
            Guid lease = Guid.NewGuid();
            async Task<RuntimeMemberResult> Call(RuntimeBindingCatalog catalog, RuntimeMemberOperation operation, string name, params RuntimeValue[] arguments)
            {
                var result = await HelperRuntimeClient.ExecuteAsync(process.Id, started, lease, new RuntimeMemberRequest { BindingId = catalog.BindingId, Operation = operation,
                    MemberId = catalog.Members.Single(member => member.Name == name).Id, Arguments = arguments.ToList() });
                Assert.True(result.Success, result.Message);
                return result;
            }

            await AttachAsync(first);
            var preflight = await HelperRuntimeClient.ExecuteAsync(process.Id, started, lease,
                new RuntimeMemberRequest { BindingId = first.BindingId, Operation = RuntimeMemberOperation.ValidateBindings });
            Assert.True(preflight.Success, preflight.Message);
            Assert.Equal("7", (await Call(first, RuntimeMemberOperation.ReadField, "Score")).Value!.Text);
            await Call(first, RuntimeMemberOperation.WriteField, "Score", new RuntimeValue { TypeName = "System.Int32", Text = "42" });
            Assert.Equal("42", (await Call(first, RuntimeMemberOperation.ReadField, "Score")).Value!.Text);
            Assert.Equal("hello", (await Call(first, RuntimeMemberOperation.ReadField, "Greeting")).Value!.Text);
            // Calls run on the thread that runs the game's Update and owns its window.
            Assert.Equal("true", (await Call(first, RuntimeMemberOperation.InvokeMethod, "OnMainThread")).Value!.Text);
            Assert.Equal("5", (await Call(first, RuntimeMemberOperation.InvokeMethod, "Add", RuntimeValue.From(2), RuntimeValue.From(3))).Value!.Text);
            int before = int.Parse((await Call(first, RuntimeMemberOperation.ReadField, "Updates")).Value!.Text);
            await Task.Delay(200);
            Assert.True(int.Parse((await Call(first, RuntimeMemberOperation.ReadField, "Updates")).Value!.Text) > before, "The game loop must keep running while attached.");
            int framesBefore = int.Parse((await Call(first, RuntimeMemberOperation.ReadField, "Updates")).Value!.Text);
            var burst = Stopwatch.StartNew();
            for (int i = 0; i < 40; i++) await Call(first, RuntimeMemberOperation.ReadField, "Score");
            burst.Stop();
            int frames = int.Parse((await Call(first, RuntimeMemberOperation.ReadField, "Updates")).Value!.Text) - framesBefore;
            // Each call waits for the next frame's message pump; it never needs more than a couple of frames.
            Assert.True(frames <= 40 * 2 + 2, $"40 sequential calls spanned {frames} frames.");

            // A second helper joins the running runtime; both bindings keep working.
            var second = Catalog(Module(executable), HelperRuntimeKind.UnityMono, Module(assembly), onlyScore: true);
            Assert.NotEqual(first.BindingId, second.BindingId);
            await AttachAsync(second);
            Assert.Equal("42", (await Call(second, RuntimeMemberOperation.ReadField, "Score")).Value!.Text);
            Assert.Equal("5", (await Call(first, RuntimeMemberOperation.InvokeMethod, "Add", RuntimeValue.From(2), RuntimeValue.From(3))).Value!.Text);
            // Attaching the same helper again is a no-op.
            await AttachAsync(second);

            // An unchanged helper's saved IDs rebind to an updated assembly's current metadata tokens.
            var oldCatalog = Catalog(Module(executable), HelperRuntimeKind.UnityMono, Module(assembly));
            oldCatalog.Modules[1].Sha256 = new string('A', 64);
            oldCatalog.BindingId = HelperRuntimeValidation.BindingId(oldCatalog);
            var oldScore = oldCatalog.Members.Single(member => member.Name == "Score");
            var refreshTimer = Stopwatch.StartNew();
            var refreshed = await RuntimeBindingRebinder.RefreshAsync(oldCatalog, executable, [oldScore.Id]);
            Assert.NotEqual(oldScore.Id, Assert.Single(refreshed.Catalog.Members).Id);
            await AttachAsync(refreshed.Catalog);
            var reboundValidation = await HelperRuntimeClient.ExecuteAsync(process.Id, started, lease,
                new RuntimeMemberRequest { BindingId = refreshed.Catalog.BindingId, Operation = RuntimeMemberOperation.ValidateBindings });
            Assert.True(reboundValidation.Success, reboundValidation.Message);
            refreshTimer.Stop();
            var reboundRead = await HelperRuntimeClient.ExecuteAsync(process.Id, started, lease, refreshed.RemapRequest(new RuntimeMemberRequest
                { BindingId = oldCatalog.BindingId, MemberId = oldScore.Id, Operation = RuntimeMemberOperation.ReadField }));
            Assert.True(reboundRead.Success, reboundRead.Message); Assert.Equal("42", reboundRead.Value!.Text);
            output.WriteLine($"Used-member refresh, runtime catalog addition and read-only preflight: {refreshTimer.ElapsedMilliseconds} ms.");

            // A current helper's catalog also lets the game resolve types and members by name, under the game's own Mono.
            var third = Catalog(Module(executable), HelperRuntimeKind.UnityMono, Module(assembly), extended: true);
            await AttachAsync(third);
            async Task<RuntimeValue> Named(string operation, string? handle, params RuntimeValue[] arguments)
            {
                var result = await HelperRuntimeClient.ExecuteAsync(process.Id, started, lease, new RuntimeMemberRequest { BindingId = third.BindingId, Operation = RuntimeMemberOperation.InvokeMethod,
                    MemberId = third.Members.Single(member => member.Module == "TrainerStudio.Runtime" && member.Name == operation).Id,
                    Target = handle is null ? null : new RuntimeTarget { Handle = handle }, Arguments = arguments.ToList() });
                Assert.True(result.Success, result.Message);
                return result.Value ?? new RuntimeValue { IsNull = true };
            }
            string fixtureType = (await Named("TypeOf", null, RuntimeValue.From(""), RuntimeValue.From("Fixture.Game"))).Handle;
            Assert.Equal("42", (await Named("GetStatic", fixtureType, RuntimeValue.From("Score"))).Text);
            Assert.Equal("9", (await Named("CallStatic", fixtureType, RuntimeValue.From("Add"), RuntimeValue.From(4), RuntimeValue.From(5))).Text);
            await Named("SetStatic", fixtureType, RuntimeValue.From("Score"), RuntimeValue.From(43));
            Assert.Equal("43", (await Call(first, RuntimeMemberOperation.ReadField, "Score")).Value!.Text);
            // A framework type the helper has no class for: constructed, called and read by name.
            string builder = (await Named("New", (await Named("TypeOf", null, RuntimeValue.From("mscorlib"), RuntimeValue.From("System.Text.StringBuilder"))).Handle)).Handle;
            await Named("Call", builder, RuntimeValue.From("Append"), RuntimeValue.From("mono"));
            Assert.Equal("mono", (await Named("Call", builder, RuntimeValue.From("ToString"))).Text);
            // Registering another control must preserve objects leased by a running script.
            var fourth = Catalog(Module(executable), HelperRuntimeKind.UnityMono, Module(assembly));
            fourth.Members = fourth.Members.Where(member => member.Name == "Greeting").ToList();
            fourth.BindingId = HelperRuntimeValidation.BindingId(fourth);
            await AttachAsync(fourth);
            Assert.Equal("mono", (await Named("Call", builder, RuntimeValue.From("ToString"))).Text);
            // A dictionary is listed in pages, and each entry is a struct copy with its own members.
            string scores = (await Named("New", (await Named("TypeOf", null, RuntimeValue.From("mscorlib"), RuntimeValue.From("System.Collections.Generic.Dictionary`2[[System.String],[System.Int32]]"))).Handle)).Handle;
            await Named("Call", scores, RuntimeValue.From("set_Item"), RuntimeValue.From("kills"), RuntimeValue.From(12));
            var page = await HelperRuntimeClient.ExecuteAsync(process.Id, started, lease, new RuntimeMemberRequest { BindingId = third.BindingId,
                Operation = RuntimeMemberOperation.BrowseCollection, Target = new RuntimeTarget { Handle = scores } });
            Assert.True(page.Success, page.Message); Assert.Equal(1, page.Total);
            Assert.Equal("12", (await Named("Get", Assert.Single(page.Items).Handle, RuntimeValue.From("Value"))).Text);

            Assert.False(process.HasExited);
            Assert.Equal(gameFiles, Directory.GetFiles(game, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal).ToArray());
            // The loader, not some other provider, served these calls.
            string folder = Path.GetDirectoryName((await MonoRuntimeAttach.PrepareAsync(second, executable, process.Id, started, components, cache)).LoaderPath)!;
            string log = await File.ReadAllTextAsync(Path.Combine(folder, "runtime.log")), managedLog = await File.ReadAllTextAsync(Path.Combine(folder, "managed.log"));
            Assert.Contains("Using the game's Mono runtime mono-2.0-bdwgc.dll.", log);
            Assert.Contains("Runtime ready on the game's main thread", log);
            Assert.Contains("Added a helper binding to the running runtime.", log);
            Assert.DoesNotContain("failed", log, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("with 2 binding(s).", managedLog);
            Assert.DoesNotContain("failed", managedLog, StringComparison.OrdinalIgnoreCase);
            string sourceGame = Path.GetFullPath(Environment.GetEnvironmentVariable("TRAINER_STUDIO_TEST_UNITY_MONO_GAME")!);
            string framework = Path.Combine(Path.GetDirectoryName(sourceGame)!, Path.GetFileNameWithoutExtension(sourceGame) + "_Data", "Managed");
            bool needsStripped = new[] { "System.Numerics.dll", "System.Data.dll", "System.Runtime.Serialization.dll", "System.Xml.Linq.dll" }
                .Any(name => !File.Exists(Path.Combine(framework, name)));
            Assert.Equal(needsStripped, managedLog.Contains("Using the stripped Unity Mono profile", StringComparison.Ordinal));
            output.WriteLine($"40 sequential calls: {burst.ElapsedMilliseconds} ms over {frames} host frames ({burst.ElapsedMilliseconds / Math.Max(1, frames)} ms per frame).");
            File.Delete(Path.Combine(root, "ready"));
            Assert.True(process.WaitForExit(15000), "The runtime fixture did not exit after Mono shutdown.");
            Assert.Equal(0, process.ExitCode);
        }
        catch
        {
            if (Directory.Exists(cache))
                foreach (string file in Directory.EnumerateFiles(cache, "*.log", SearchOption.AllDirectories))
                    output.WriteLine(Path.GetFileName(file) + ": " + string.Join("\n", File.ReadLines(file).TakeLast(24)));
            throw;
        }
        finally { StopHost(process); }
    }

    // Opt-in: the first attach to a large game reads its whole catalog and hashes every bound game file inside
    // the game's own Mono runtime. The owned host stands in for the game; the game folder is only read.
    [UnityMonoRuntimeFact]
    public async Task Large_game_catalog_starts_within_the_attach_timeout()
    {
        string? catalogPath = Environment.GetEnvironmentVariable("TRAINER_STUDIO_TEST_UNITY_MONO_CATALOG");
        if (string.IsNullOrEmpty(catalogPath)) { output.WriteLine("Set TRAINER_STUDIO_TEST_UNITY_MONO_CATALOG to a generated helper's .runtime.json for the same game."); return; }
        var catalog = JsonSerializer.Deserialize<RuntimeBindingCatalog>(await File.ReadAllTextAsync(catalogPath), JsonDefaults.Options)!;
        HelperRuntimeValidation.Validate(catalog);
        string unityGame = Path.GetFullPath(Environment.GetEnvironmentVariable("TRAINER_STUDIO_TEST_UNITY_MONO_GAME")!);
        var (process, _, executable, _, cache, components) = await StartHostAsync();
        try
        {
            long started = process.StartTime.ToUniversalTime().Ticks;
            // The configuration names the real game folder, so the runtime verifies the catalog's own modules.
            var prepared = await MonoRuntimeAttach.PrepareAsync(catalog, unityGame, process.Id, started, components, cache);
            bool Own(string path) => Path.GetFileName(path).Equals(MonoRuntimeAttach.LoaderName, StringComparison.OrdinalIgnoreCase) && path.StartsWith(cache + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
            var timer = Stopwatch.StartNew();
            await Task.Run(() => AttachedRuntimeInjection.Inject(process.Id, started, executable, prepared.LoaderPath, prepared.ConfigPath, prepared.LogPath, Own, "Mono runtime", TimeSpan.FromSeconds(120)));
            var startup = timer.Elapsed;
            var described = await HelperRuntimeClient.ExecuteAsync(process.Id, started, Guid.NewGuid(), new RuntimeMemberRequest { BindingId = catalog.BindingId, Operation = RuntimeMemberOperation.Describe });
            Assert.True(described.Success, described.Message);
            output.WriteLine($"{catalog.Members.Count:N0} members, {catalog.Modules.Count} verified game files: started in {startup.TotalSeconds:F1} s.");
            Assert.True(startup < TimeSpan.FromSeconds(60), "Startup took " + startup);
        }
        finally { StopHost(process); }
    }

    [UnityMonoRuntimeFact]
    public async Task Trainer_worker_dispatches_a_script_method_into_the_attached_Unity_player()
    {
        var (process, game, executable, assembly, _, _) = await StartHostAsync();
        try
        {
            RuntimeModuleIdentity Module(string path) => new()
            {
                RelativePath = Path.GetRelativePath(game, path).Replace('\\', '/'),
                Sha256 = Hash(File.ReadAllBytes(path))
            };
            var catalog = Catalog(Module(executable), HelperRuntimeKind.UnityMono, Module(assembly));
            string catalogPath = Path.Combine(root, "Fixture.runtime.json");
            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(catalog, JsonDefaults.Options);
            await File.WriteAllBytesAsync(catalogPath, bytes);
            var asset = new ProjectFile
            {
                RelativePath = "Fixture.runtime.json", StoredPath = catalogPath, Sha256 = Hash(bytes), Size = bytes.Length
            };
            var method = catalog.Members.Single(member => member.Name == "OnMainThread");
            string code = $$"""
                var result = RuntimeMember(new RuntimeMemberRequest
                {
                    BindingId = "{{catalog.BindingId}}", MemberId = "{{method.Id}}", Operation = RuntimeMemberOperation.InvokeMethod
                });
                if (result.Value?.Get<bool>() != true) throw new InvalidOperationException("The fixture did not run on its game thread.");
                """;
            await using var worker = new RpcClient(TrainerIntegrationTests.FindBuilt("src", "TrainerStudio.TrainerWorker", ".exe"));
            await worker.InvokeAsync<MemoryStatus>("memory.attach", new AttachRequest(process.Id));
            Guid id = Guid.NewGuid();
            var finished = new TaskCompletionSource<ScriptStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
            worker.EventReceived += (name, data) =>
            {
                if (name == "script.state" && data.Deserialize<ScriptStatus>(JsonDefaults.Options) is { Running: false } state && state.RunId == id)
                    finished.TrySetResult(state);
            };
            await worker.InvokeAsync<OperationResult>("script.run", new ScriptRunRequest(code, TimeoutSeconds: 120,
                RunId: id, TargetSha256: catalog.Modules[0].Sha256, Assets: new ScriptAssetContext([asset])));
            var status = await finished.Task.WaitAsync(TimeSpan.FromSeconds(130));
            Assert.True(status.State == "completed", status.Error ?? status.State);
        }
        finally { StopHost(process); }
    }

    private async Task<(Process Process, string Game, string Executable, string Assembly, string Cache, string Components)> StartHostAsync()
    {
        string unityGame = Path.GetFullPath(Environment.GetEnvironmentVariable("TRAINER_STUDIO_TEST_UNITY_MONO_GAME")!), unityRoot = Path.GetDirectoryName(unityGame)!;
        string monoRuntime = Path.Combine(unityRoot, "MonoBleedingEdge", "EmbedRuntime", "mono-2.0-bdwgc.dll");
        string unityManaged = Path.Combine(unityRoot, Path.GetFileNameWithoutExtension(unityGame) + "_Data", "Managed"), monoEtc = Path.Combine(unityRoot, "MonoBleedingEdge", "etc");
        Assert.True(File.Exists(monoRuntime) && Directory.Exists(unityManaged), "TRAINER_STUDIO_TEST_UNITY_MONO_GAME must name a Unity Mono (MonoBleedingEdge) game executable.");
        string repository = Repository(), fixture = Path.Combine(repository, ".cache", "mono-attach-fixture");
        string components = Environment.GetEnvironmentVariable("TRAINER_STUDIO_TEST_UNITY_MONO_COMPONENTS") ?? Path.Combine(repository, ".cache", "mono-runtime-attach");
        using (var image = File.OpenRead(monoRuntime))
        using (var pe = new PEReader(image))
            if (pe.PEHeaders.CoffHeader.Machine == Machine.I386)
            {
                fixture = Path.Combine(fixture, "x86");
                components = Path.Combine(components, "x86");
            }
        Assert.True(File.Exists(Path.Combine(fixture, "MonoAttachFixtureHost.exe")), "Run tests/TrainerStudio.UnityRuntimeFixture/MonoAttach/Build.ps1 first.");
        Assert.True(File.Exists(Path.Combine(components, "components.json")), "Run scripts/Prepare-MonoRuntimeAttach.ps1 first.");
        string game = Path.Combine(root, "game"), managed = Path.Combine(game, "FixtureGame_Data", "Managed"), ready = Path.Combine(root, "ready");
        Directory.CreateDirectory(managed);
        string executable = Path.Combine(game, "FixtureGame.exe"), assembly = Path.Combine(managed, "MonoAttachFixture.dll");
        File.Copy(Path.Combine(fixture, "MonoAttachFixtureHost.exe"), executable); File.Copy(Path.Combine(fixture, "MonoAttachFixture.dll"), assembly);
        var start = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = game };
        foreach (string argument in new[] { monoRuntime, unityManaged, monoEtc, assembly, ready }) start.ArgumentList.Add(argument);
        var process = Process.Start(start) ?? throw new IOException("The fixture host did not start.");
        var waiting = Stopwatch.StartNew();
        while (!File.Exists(ready))
        {
            if (process.HasExited || waiting.Elapsed > TimeSpan.FromSeconds(30)) { StopHost(process); Assert.Fail("The fixture host did not become ready" + (process.HasExited ? " (exit code " + process.ExitCode + ")." : ".")); }
            await Task.Delay(50);
        }
        return (process, game, executable, assembly, Path.Combine(root, "cache"), components);
    }

    private void StopHost(Process process)
    {
        File.Delete(Path.Combine(root, "ready"));
        if (!process.WaitForExit(5000)) { process.Kill(); process.WaitForExit(); }
        process.Dispose();
    }

    private static RuntimeBindingCatalog Catalog(RuntimeModuleIdentity executable, HelperRuntimeKind runtime = HelperRuntimeKind.UnityMono, RuntimeModuleIdentity? assembly = null, bool onlyScore = false, bool extended = false)
    {
        var catalog = new RuntimeBindingCatalog { Runtime = runtime, Modules = assembly is null ? [executable] : [executable, assembly] };
        RuntimeMemberDescriptor Member(string name, RuntimeMemberKind kind, string type, params string[] parameters) => new()
        { Module = "MonoAttachFixture.dll", DeclaringType = "Fixture.Game", Name = name, Kind = kind, IsStatic = true, ValueType = type, ParameterTypes = parameters.ToList() };
        catalog.Members.Add(Member("Score", RuntimeMemberKind.Field, "System.Int32"));
        if (!onlyScore)
        {
            catalog.Members.Add(Member("Updates", RuntimeMemberKind.Field, "System.Int32"));
            catalog.Members.Add(Member("Greeting", RuntimeMemberKind.Field, "System.String"));
            catalog.Members.Add(Member("OnMainThread", RuntimeMemberKind.Method, "System.Boolean"));
            catalog.Members.Add(Member("Add", RuntimeMemberKind.Method, "System.Int32", "System.Int32", "System.Int32"));
        }
        // The runtime entries a current helper generator adds to its catalog.
        if (extended)
            foreach (string name in new[] { "TypeOf", "New", "Get", "GetStatic", "Set", "SetStatic", "Call", "CallStatic" })
                catalog.Members.Add(new() { Module = "TrainerStudio.Runtime", DeclaringType = "TrainerStudio.Runtime.Intrinsics", Name = name, Kind = RuntimeMemberKind.Method, IsStatic = true, ValueType = "System.Object" });
        foreach (var member in catalog.Members) member.Id = HelperRuntimeValidation.MemberId(member);
        catalog.BindingId = HelperRuntimeValidation.BindingId(catalog);
        return catalog;
    }

    private static async Task WriteComponentsAsync(string components, string? omit = null)
    {
        Directory.CreateDirectory(components);
        var files = new List<object>();
        foreach (var (name, index) in MonoRuntimeAttach.ComponentNames.Select((name, index) => (name, index)))
        {
            byte[] bytes = [9, 8, 7, (byte)index];
            await File.WriteAllBytesAsync(Path.Combine(components, name), bytes);
            if (name != omit) files.Add(new { relativePath = name, sha256 = Hash(bytes), size = bytes.Length });
        }
        await File.WriteAllTextAsync(Path.Combine(components, "components.json"), JsonSerializer.Serialize(new { schemaVersion = 1, files }));
    }

    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
    private static string Repository()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
            if (File.Exists(Path.Combine(directory.FullName, "TrainerStudio.sln"))) return directory.FullName;
        throw new DirectoryNotFoundException("The repository root was not found.");
    }

    public void Dispose() { if (Directory.Exists(root)) Directory.Delete(root, true); }
}

public sealed class UnityMonoRuntimeFactAttribute : FactAttribute
{
    public UnityMonoRuntimeFactAttribute()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("TRAINER_STUDIO_TEST_UNITY_MONO_GAME")))
            Skip = "Set TRAINER_STUDIO_TEST_UNITY_MONO_GAME to a Unity Mono game executable whose runtime the owned fixture host may borrow read-only.";
    }
}
