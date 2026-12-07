using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using TrainerStudio.App.Services;
using TrainerStudio.Core;
using Xunit;

namespace TrainerStudio.AppTests;

/// <summary>Runs scripts against an owned CoreCLR process. Commercial game bytes are copied only to satisfy the catalog identity contract.</summary>
public sealed class AttachedHelperFieldIntegrationTests
{
    [AttachedClrFact]
    public async Task GeneratedPlayerFacadeUsesNumericInputsAndResolvesCurrentPlayerWithoutLoadingAGameDll()
    {
        await using var fixture = await Fixture.StartAsync();
        await fixture.RequireNoRuntimeAsync();
        string code = fixture.Preamble + """
            var game = new AttachedFixtureGame(Api);
            var me = game.Player;
            int amount = Inputs.Number<int>("amount", 20);
            me.statMana += amount;
            game.Types.Main.myPlayer = 1;
            me.statMana += amount;
            me.GodMode = true;
            Log(me.statMana);
            """;
        var definitions = ScriptInputDeclarations.Preview(code).Parameters;
        Assert.Equal("20", Assert.Single(definitions).DefaultValue);
        var compiled = await fixture.Worker.InvokeAsync<ScriptCompileResult>("script.compile", new ScriptCompileRequest(code, fixture.Assets));
        Assert.True(compiled.Success, string.Join("\n", compiled.Diagnostics.Select(item => item.Message)));
        var status = await fixture.RunAsync(code, definitions, new Dictionary<string, string> { ["amount"] = "7" });
        Assert.True(status.State == "completed", status.Error ?? status.State);
        Assert.Equal("17,57", await fixture.CommandAsync("values"));
        Assert.Equal("True", await fixture.CommandAsync("god"));

        // Replacement and collection invalidate old heap addresses; the next access must resolve again.
        Assert.Equal("ok", await fixture.CommandAsync("replace"));
        var refreshed = await fixture.RunAsync(fixture.Preamble + "var game = new AttachedFixtureGame(Api); game.Player.statMana += 3;");
        Assert.True(refreshed.State == "completed", refreshed.Error ?? refreshed.State);
        Assert.Equal("17,93", await fixture.CommandAsync("values"));
        await fixture.RequireNoRuntimeAsync();
    }

    [AttachedClrFact]
    public async Task AttachedHelperPreservesReadonlyMetadataAndPausedWriteBarrier()
    {
        await using var fixture = await Fixture.StartAsync();
        var catalog = fixture.Catalog;
        string Member(string owner, string name) => catalog.Members.Single(member => member.DeclaringType == owner && member.Name == name && member.Kind == RuntimeMemberKind.Field).Id;
        var refused = await fixture.RunAsync($$"""
            Api.RuntimeMember(new RuntimeMemberRequest
            {
                BindingId = "{{catalog.BindingId}}", Operation = RuntimeMemberOperation.WriteField,
                MemberId = "{{Member("Game.Player", "ReadonlyCount")}}",
                Target = new RuntimeTarget { Path = new() { new() { MemberId = "{{Member("Game.Main", "player")}}" }, new() { IndexMemberId = "{{Member("Game.Main", "myPlayer")}}" } } },
                Arguments = new() { RuntimeValue.From(99) }
            });
            """);
        Assert.Equal("failed", refused.State);
        Assert.Contains("read-only", refused.Error, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("7", await fixture.CommandAsync("readonly"));

        await fixture.Worker.InvokeAsync<OperationResult>("session.pauseWrites", new PauseWritesRequest(true));
        var paused = await fixture.RunAsync(fixture.Preamble + "var game = new AttachedFixtureGame(Api); game.Player.statMana = 999;");
        Assert.Equal("failed", paused.State);
        Assert.Contains("paused", paused.Error, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("10,50", await fixture.CommandAsync("values"));
        await fixture.RequireNoRuntimeAsync();
    }

    [AttachedClrFact("TRAINER_STUDIO_TEST_BAROTRAUMA_ASSEMBLY")]
    public async Task GeneratedCollectionAndMethodResultsExposeFieldsThroughTheGameThread()
    {
        await using var fixture = await Fixture.StartAsync(withBridge: true);
        string script = fixture.Preamble + """
            var game = new AttachedFixtureGame(Api);
            var first = game.Types.Main.GetPlayer();
            first.Label = "bridge";
            first.statMana += 7;
            var second = game.Types.Main.player.At(1);
            second.Point = first.Point with { X = 11 };
            second.Values.SetAt(1, second.Point.X);
            """;
        var result = await fixture.RunAsync(script);
        Assert.True(result.State == "completed", result.Error ?? result.State);
        Assert.Equal("bridge,17,11,11", await fixture.CommandAsync("bridge-values"));
        await fixture.Worker.InvokeAsync<OperationResult>("session.pauseWrites", new PauseWritesRequest(true));
        var paused = await fixture.RunAsync(fixture.Preamble + "new AttachedFixtureGame(Api).Player.Label = \"paused\";");
        Assert.Equal("failed", paused.State);
        Assert.Contains("paused", paused.Error, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("bridge,17,11,11", await fixture.CommandAsync("bridge-values"));
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly string root;
        private readonly Process process;
        public RpcClient Worker { get; }
        public RuntimeBindingCatalog Catalog { get; }
        public ScriptAssetContext Assets { get; }
        public string Preamble { get; }
        private string Fingerprint { get; }
        private Fixture(string root, Process process, RpcClient worker, RuntimeBindingCatalog catalog, ScriptAssetContext assets, string helperPath, string fingerprint)
        {
            this.root = root; this.process = process; Worker = worker; Catalog = catalog; Assets = assets; Fingerprint = fingerprint;
            Preamble = "#r " + Microsoft.CodeAnalysis.CSharp.SymbolDisplay.FormatLiteral(helperPath.Replace('\\', '/'), quote: true) + "\n";
        }

        public static async Task<Fixture> StartAsync(bool withBridge = false)
        {
            string root = Path.Combine(Path.GetTempPath(), "TrainerStudio.AttachedHelperTests", Guid.NewGuid().ToString("N"));
            string game = Path.Combine(root, "game"); Directory.CreateDirectory(game);
            string built = TestTarget.FindBuilt("tests", "TrainerStudio.MemoryFixture", ".exe");
            string executable = Path.Combine(game, Path.GetFileName(built));
            foreach (string suffix in new[] { ".exe", ".runtimeconfig.json", ".deps.json" })
                File.Copy(Path.Combine(Path.GetDirectoryName(built)!, "TrainerStudio.MemoryFixture" + suffix), Path.Combine(game, "TrainerStudio.MemoryFixture" + suffix));
            string target = Path.Combine(game, "TrainerStudio.MemoryFixture.dll");
            var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
                .Where(path => Path.GetFileName(path) != "TrainerStudio.Core.dll")
                .Select(path => MetadataReference.CreateFromFile(path)).ToList();
            string? runtimeDll = withBridge ? TestTarget.FindBuilt("src", "TrainerStudio.HelperRuntime", ".dll", "net8.0") : null;
            if (runtimeDll is not null) references.Add(MetadataReference.CreateFromFile(runtimeDll));
            var syntax = CSharpSyntaxTree.ParseText(Source, new CSharpParseOptions(preprocessorSymbols: withBridge ? ["FIXTURE_BRIDGE"] : []));
            var emitted = CSharpCompilation.Create("TrainerStudio.MemoryFixture", [syntax], references,
                new CSharpCompilationOptions(OutputKind.ConsoleApplication)).Emit(target);
            Assert.True(emitted.Success, string.Join("\n", emitted.Diagnostics));
            // Discover only our fixture. Adding the identity-only real game first would
            // correctly produce two player roots and suppress the generated alias.
            var metadata = await ManagedGameDiscovery.DiscoverAsync(target);
            string identity = Path.Combine(game, withBridge ? "Barotrauma.dll" : "Terraria.exe");
            File.Copy(Environment.GetEnvironmentVariable(withBridge ? "TRAINER_STUDIO_TEST_BAROTRAUMA_ASSEMBLY" : "TRAINER_STUDIO_TEST_TERRARIA_ASSEMBLY")!, identity);
            string identityHash = await BuildFingerprint.ComputeAsync(identity);
            var runtime = withBridge ? HelperRuntimeKind.Barotrauma : HelperRuntimeKind.ClrFramework;
            var plan = RuntimeHelperGenerator.Plan(metadata, "AttachedFixture", executable, runtime,
                [new() { RelativePath = Path.GetFileName(target), Sha256 = await BuildFingerprint.ComputeAsync(target) },
                    new() { RelativePath = Path.GetFileName(identity), Sha256 = identityHash }]);
            Assert.True(plan.Player is not null, string.Join("\n", plan.Notes));
            var helper = await GameHelperGenerator.BuildAsync(plan, Path.Combine(root, "helper"));
            var profile = new GameProfile { ExecutablePath = executable, ExpectedSha256 = await BuildFingerprint.ComputeAsync(executable) };
            profile.Files.Add(await ProjectFileStore.ImportAsync(helper.DllPath, root, profile.Id));
            string catalogPath = Path.Combine(helper.Directory, "Attachment.runtime.json");
            await File.WriteAllTextAsync(catalogPath, JsonSerializer.Serialize(plan.RuntimeCatalog, JsonDefaults.Options));
            profile.Files.Add(await ProjectFileStore.ImportAsync(catalogPath, root, profile.Id));
            var start = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
            if (runtimeDll is not null)
            {
                File.Copy(runtimeDll, Path.Combine(game, "TrainerStudio.HelperRuntime.dll"));
                File.Copy(Path.Combine(AppContext.BaseDirectory, "Newtonsoft.Json.dll"), Path.Combine(game, "Newtonsoft.Json.dll"));
                string bindingDirectory = Directory.CreateDirectory(Path.Combine(root, "fixture-bindings")).FullName;
                File.Copy(catalogPath, Path.Combine(bindingDirectory, "fixture.runtime.json"));
                start.Environment["FIXTURE_BINDINGS"] = bindingDirectory;
            }
            foreach (string variable in new[] { "APPDOMAIN_MANAGER_ASM", "APPDOMAIN_MANAGER_TYPE", "TRAINER_STUDIO_CLR_RUNTIME_ROOT", "DOTNET_STARTUP_HOOKS" }) start.Environment.Remove(variable);
            var process = Process.Start(start)!;
            var worker = new RpcClient(TestTarget.FindBuilt("src", "TrainerStudio.TrainerWorker", ".exe"));
            try
            {
                Assert.Equal("ready", await process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10)));
                await worker.InvokeAsync<MemoryStatus>("memory.attach", new AttachRequest(process.Id, process.StartTime.ToUniversalTime().Ticks));
                return new(root, process, worker, plan.RuntimeCatalog!, ProjectFileStore.CreateContext(profile), helper.DllPath, profile.ExpectedSha256!);
            }
            catch { await worker.DisposeAsync(); if (!process.HasExited) process.Kill(); process.Dispose(); throw; }
        }

        public async Task<ScriptStatus> RunAsync(string code, IReadOnlyList<TrainerParameter>? parameters = null, IReadOnlyDictionary<string, string>? inputs = null)
        {
            Guid id = Guid.NewGuid();
            await Worker.InvokeAsync<OperationResult>("script.run", new ScriptRunRequest(code, RunId: id, Parameters: parameters, Inputs: inputs, TargetSha256: Fingerprint, Assets: Assets));
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            while (true)
            {
                var status = await Worker.InvokeAsync<ScriptStatus>("script.status");
                if (status.RunId == id && !status.Running) return status;
                await Task.Delay(30, timeout.Token);
            }
        }

        public async Task<string> CommandAsync(string command)
        {
            await process.StandardInput.WriteLineAsync(command); await process.StandardInput.FlushAsync();
            return await process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5)) ?? throw new IOException("Fixture exited.");
        }

        public async Task RequireNoRuntimeAsync()
        {
            using var pipe = new NamedPipeClientStream(".", HelperRuntimeClient.PipeName(process.Id, process.StartTime.ToUniversalTime().Ticks), PipeDirection.InOut, PipeOptions.Asynchronous);
            await Assert.ThrowsAsync<TimeoutException>(() => pipe.ConnectAsync(100));
            Assert.DoesNotContain(process.Modules.Cast<ProcessModule>(), module => module.ModuleName.StartsWith("TrainerStudio.HelperRuntime", StringComparison.OrdinalIgnoreCase));
        }

        public async ValueTask DisposeAsync()
        {
            await Worker.DisposeAsync();
            try
            {
                if (!process.HasExited) { await process.StandardInput.WriteLineAsync("exit"); await process.StandardInput.FlushAsync(); await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)); }
            }
            finally
            {
                if (!process.HasExited) process.Kill(); process.Dispose();
                if (Path.GetDirectoryName(Path.GetFullPath(root)) == Path.Combine(Path.GetTempPath(), "TrainerStudio.AttachedHelperTests")) Directory.Delete(root, recursive: true);
            }
        }
    }

    private sealed class AttachedClrFactAttribute : FactAttribute
    {
        public AttachedClrFactAttribute(string variable = "TRAINER_STUDIO_TEST_TERRARIA_ASSEMBLY")
        {
            if (!File.Exists(Environment.GetEnvironmentVariable(variable)))
                Skip = "Set " + variable + " to use its verified bytes as metadata in an owned CoreCLR fixture.";
        }
    }

    private const string Source = """
        using System;
        namespace Game
        {
            public struct Point { public int X; public int Y; }
            public sealed class Player
            {
                public int statMana;
                public int health = 100;
                public int position;
                public bool GodMode;
                public string Label = "player";
                public Point Point;
                public int[] Values = new[] { 2, 3 };
                public readonly int ReadonlyCount = 7;
                public void Heal() { }
            }
            public static class Main
            {
                public static Player[] player = new[] { new Player { statMana = 10 }, new Player { statMana = 50 } };
                public static int myPlayer = 0;
                public static Player GetPlayer() => player[myPlayer];
            }
            public static class Probe
            {
            #if FIXTURE_BRIDGE
                private static void RunBridge()
                {
                    using var server = TrainerStudio.HelperRuntime.HelperRuntimeServer.FromDirectory(
                        Environment.GetEnvironmentVariable("FIXTURE_BINDINGS"), AppContext.BaseDirectory, TrainerStudio.Core.HelperRuntimeKind.Barotrauma);
                    while (true) { server.Pump(); System.Threading.Thread.Sleep(1); }
                }
            #endif
                public static void Main()
                {
                #if FIXTURE_BRIDGE
                    foreach (var dll in new[] { "Newtonsoft.Json.dll", "TrainerStudio.HelperRuntime.dll" })
                        System.Reflection.Assembly.LoadFrom(System.IO.Path.Combine(AppContext.BaseDirectory, dll));
                    new System.Threading.Thread(RunBridge) { IsBackground = true }.Start();
                #endif
                    _ = Game.Main.player;
                    Console.WriteLine("ready"); Console.Out.Flush();
                    while (Console.ReadLine() is string command)
                    {
                        if (command == "exit") break;
                        if (command == "values") Console.WriteLine(Game.Main.player[0].statMana + "," + Game.Main.player[1].statMana);
                        else if (command == "bridge-values") Console.WriteLine(string.Join(",", Game.Main.player[0].Label, Game.Main.player[0].statMana, Game.Main.player[1].Point.X, Game.Main.player[1].Values[1]));
                        else if (command == "readonly") Console.WriteLine(Game.Main.player[Game.Main.myPlayer].ReadonlyCount);
                        else if (command == "god") Console.WriteLine(Game.Main.player[Game.Main.myPlayer].GodMode);
                        else if (command == "replace") { Game.Main.player[Game.Main.myPlayer] = new Player { statMana = 90 }; GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, true, true); Console.WriteLine("ok"); }
                        else throw new ArgumentException("Unknown fixture command.");
                        Console.Out.Flush();
                    }
                }
            }
        }
        """;
}
