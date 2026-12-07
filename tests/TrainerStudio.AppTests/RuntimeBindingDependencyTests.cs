using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using TrainerStudio.App.Services;
using TrainerStudio.Core;
using Xunit;

namespace TrainerStudio.AppTests;

public sealed class RuntimeBindingDependencyTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("TrainerStudio.RebindingDependencies.").FullName;
    public void Dispose() => Directory.Delete(root, recursive: true);

    [Theory]
    [InlineData(HelperRuntimeKind.UnityMono)]
    [InlineData(HelperRuntimeKind.UnityIl2Cpp)]
    public async Task BothSidesIncludePlayerRootsAndExactOverloadButExcludeUnusedHelperMembers(HelperRuntimeKind runtime)
    {
        var (profile, catalog, reference) = await FixtureAsync(runtime);
        var control = new TrainerControl { Kind = ControlKind.ScriptToggle, Name = "Health", Script = reference + "var game = new FixtureGame(Api); game.Player.health = game.Player.Heal(9);",
            DisableScript = reference + "var game = new FixtureGame(Api); game.Player.shield = 0;" };
        profile.Controls = [control];
        var issues = new List<string>();
        await RuntimeBindingDependencyAnalyzer.PrepareAsync(profile, unsupported: issues.Add);
        Assert.True(RuntimeRebindingCompatibility.CanRebind(control), string.Join("\n", issues));
        var dependency = Assert.Single(control.RuntimeRebinding!.Bindings);
        Assert.Equal(catalog.BindingId, dependency.BindingId);
        var members = dependency.MemberIds.Select(id => catalog.Members.Single(member => member.Id == id)).ToArray();
        Assert.Equal(new[] { "Heal", "controlled", "health", "shield" }, members.Select(member => member.Name).Order(StringComparer.Ordinal));
        Assert.Equal("System.Int32", Assert.Single(Assert.Single(members, member => member.Name == "Heal").ParameterTypes));
        var assets = ProjectFileStore.CreateContext(profile, selectedOnly: true, strict: true);
        Assert.True(RuntimeRebindingCompatibility.CanRun(control.RuntimeRebinding, control.Script, control.Parameters, assets));
        Assert.True(RuntimeRebindingCompatibility.CanRun(control.RuntimeRebinding, control.DisableScript, control.Parameters, assets));
        Assert.False(RuntimeRebindingCompatibility.CanRun(control.RuntimeRebinding, control.Script + "Log(1);", control.Parameters, assets));
        control.RuntimeRebinding.Bindings[0].MemberIds.RemoveAt(0);
        Assert.False(RuntimeRebindingCompatibility.CanRebind(control));
        Assert.False(RuntimeRebindingCompatibility.CanPrepare(control.RuntimeRebinding, assets));
    }

    private const string HookSource = """

        public class Hero { public int power; public float speed; public void ResetEffects() { } public void Update() { } }
        public static class Party { public static Hero leader; }
        public class Gem { public int size; public Gem(int size) { this.size = size; } }
        """;

    [Fact]
    public async Task ConstantPersistentRuleNamesResolveToTheirExactMethodAndField()
    {
        var (profile, catalog, reference) = await FixtureAsync(HelperRuntimeKind.ClrFramework, HookSource);
        string game = reference + "var game = new FixtureGame(Api); var leader = game.Types.Party.leader; ";
        var control = new TrainerControl { Kind = ControlKind.ScriptToggle, Name = "Power",
            Script = game + "leader.After(\"ResetEffects\").power = 3;", DisableScript = game + "leader.ClearAfter(methodName: \"ResetEffects\", fieldName: \"power\");" };
        profile.Controls = [control];
        var issues = new List<string>();
        await RuntimeBindingDependencyAnalyzer.PrepareAsync(profile, unsupported: issues.Add);
        Assert.True(RuntimeRebindingCompatibility.CanRebind(control), string.Join("\n", issues));
        var members = Assert.Single(control.RuntimeRebinding!.Bindings).MemberIds.Select(id => catalog.Members.Single(member => member.Id == id)).ToArray();
        Assert.Equal(new[] { "ResetEffects", "leader", "power" }, members.Select(member => member.Name).Order(StringComparer.Ordinal));
        Assert.Equal("Game.Hero", Assert.Single(members, member => member.Name == "ResetEffects").DeclaringType);
    }

    [Theory]
    [InlineData("leader.After(Inputs.Text(\"method\", \"ResetEffects\")).power = 3;")]
    [InlineData("string name = \"ResetEffects\"; leader.After(name).power = 3;")]
    [InlineData("System.Func<string, FixtureHero> rule = leader.After; rule(\"ResetEffects\").power = 3;")]
    [InlineData("leader.ClearAfter(\"ResetEffects\", Inputs.Text(\"field\", \"power\"));")]
    public async Task PersistentRuleNamesThatAreNotConstantKeepTheExactBuildRequirement(string body)
    {
        var (profile, _, reference) = await FixtureAsync(HelperRuntimeKind.ClrFramework, HookSource);
        var control = new TrainerControl { Kind = ControlKind.Script, Name = "Dynamic rule",
            Script = reference + "var game = new FixtureGame(Api); var leader = game.Types.Party.leader; " + body };
        profile.Controls = [control];
        await RuntimeBindingDependencyAnalyzer.PrepareAsync(profile);
        Assert.Null(control.RuntimeRebinding);
    }

    [Theory]
    [InlineData(HelperRuntimeKind.ClrFramework, true)]
    [InlineData(HelperRuntimeKind.UnityMono, false)]
    public async Task OnlyTerrariaHelpersRefreshConstructors(HelperRuntimeKind runtime, bool refreshable)
    {
        var (profile, catalog, reference) = await FixtureAsync(runtime, HookSource);
        var control = new TrainerControl { Kind = ControlKind.Script, Name = "Gem", Script = reference + "var game = new FixtureGame(Api); Log(game.Types.Gem.New(3).size);" };
        profile.Controls = [control];
        await RuntimeBindingDependencyAnalyzer.PrepareAsync(profile);
        Assert.Equal(refreshable, RuntimeRebindingCompatibility.CanRebind(control));
        if (refreshable)
            Assert.Contains(control.RuntimeRebinding!.Bindings[0].MemberIds, id => catalog.Members.Single(member => member.Id == id) is { Name: ".ctor", DeclaringType: "Game.Gem" });
    }

    [Fact]
    public async Task ScriptFlowCallbacksKeepTheirHelperDependenciesAndRejectMixedRawWrites()
    {
        var (profile, catalog, reference) = await FixtureAsync();
        string source = reference + "var game = new FixtureGame(Api); await Repeat(2, 100, async () => { await Delay(1); game.Player.health = 15; }); await WaitUntil(() => game.Player.shield > 0);";
        profile.Controls = [new() { Kind = ControlKind.Script, Name = "Flow", Script = source },
            new() { Kind = ControlKind.Script, Name = "Mixed", Script = source + " await Repeat(2, 100, () => Write<int>(123UL, 1));" }];
        var issues = new List<string>();
        await RuntimeBindingDependencyAnalyzer.PrepareAsync(profile, unsupported: issues.Add);
        Assert.True(RuntimeRebindingCompatibility.CanRebind(profile.Controls[0]), string.Join("\n", issues));
        var members = Assert.Single(profile.Controls[0].RuntimeRebinding!.Bindings).MemberIds
            .Select(id => catalog.Members.Single(member => member.Id == id).Name).Order(StringComparer.Ordinal);
        Assert.Equal(new[] { "controlled", "health", "shield" }, members);
        Assert.Null(profile.Controls[1].RuntimeRebinding);
    }

    [Fact]
    public async Task DynamicCallsReflectionAndMixedRawMemoryRetainExactBuildRequirement()
    {
        var (profile, _, reference) = await FixtureAsync();
        profile.Controls = new[]
        {
            "var game = new FixtureGame(Api); game.Dynamic.Type(\"Game.Player\").Call(\"Heal\", 1);",
            "var game = new FixtureGame(Api); dynamic player = game.Player; player.health = 1;",
            "var game = new FixtureGame(Api); game.Player.health = 1; var info = typeof(FixturePlayer).GetProperty(\"shield\");",
            "var game = new FixtureGame(Api); game.Player.health = 1; Api.Write<int>(123UL, 2);",
            "var game = new FixtureGame(Api); game.Types.World.players.ByKey(\"shield\", 1).health = 2;"
        }.Select((source, index) => new TrainerControl { Kind = ControlKind.Script, Name = "Unsupported " + index, Script = reference + source }).ToList();
        await RuntimeBindingDependencyAnalyzer.PrepareAsync(profile);
        Assert.All(profile.Controls, control => Assert.Null(control.RuntimeRebinding));
    }

    [Fact]
    public async Task LoadedScriptDependenciesAreIncludedAndBoundToTheirStoredBytes()
    {
        var (profile, catalog, reference) = await FixtureAsync();
        string source = Path.Combine(root, "action.csx");
        await File.WriteAllTextAsync(source, "var game = new FixtureGame(Api); game.Player.health = 17;");
        var loaded = await ProjectFileStore.ImportAsync(source, root, profile.Id);
        profile.Files.Add(loaded);
        var control = new TrainerControl { Kind = ControlKind.Script, Name = "Loaded", Script = reference + "#load \"action.csx\"\nLog(\"done\");" };
        profile.Controls = [control];
        await RuntimeBindingDependencyAnalyzer.PrepareAsync(profile);
        Assert.True(RuntimeRebindingCompatibility.CanRebind(control));
        var names = Assert.Single(control.RuntimeRebinding!.Bindings).MemberIds.Select(id => catalog.Members.Single(member => member.Id == id).Name);
        Assert.Equal(new[] { "controlled", "health" }, names.Order(StringComparer.Ordinal));
        var changed = profile.Files.Select(file => file.Id == loaded.Id ? file with { Sha256 = new string('A', 64) } : file).ToArray();
        Assert.False(RuntimeRebindingCompatibility.CanPrepare(control.RuntimeRebinding, new ScriptAssetContext(changed, true)));
        control.Script += "\nLog(2);";
        Assert.False(RuntimeRebindingCompatibility.CanRebind(control));
    }

    [Fact]
    public async Task PortableBuildCarriesDependenciesWithoutBuilderFilesAndRemainsValidAfterRelocation()
    {
        var (profile, catalog, reference) = await FixtureAsync();
        string executable = Path.Combine(root, "Game.exe");
        File.Copy(profile.ExecutablePath, executable);
        profile.ExecutablePath = executable;
        profile.ExpectedSha256 = await BuildFingerprint.ComputeAsync(executable);
        profile.Controls = [ScriptInputDeclarations.Apply(new TrainerControl { Kind = ControlKind.Script, Name = "Health", Script = reference + "var mode = Inputs.Choice(\"mode\", \"01\", new[] { \"01\", \"1\" }); var amount = Inputs.Choice(\"amount\", 15, new[] { 15, 30 }, new[] { \"Normal\", \"Double\" }); var game = new FixtureGame(Api); game.Player.health = amount; Log(mode);" })];
        var request = new PortableBuildRequest(Guid.NewGuid(), [profile.Id], Path.Combine(root, "Trainer.exe"));
        var build = await new PortableBuildService(await ResourcesAsync(), root).BuildAsync(request, [profile]);
        Assert.Null(profile.Controls[0].RuntimeRebinding); // Export prepares its private snapshot.
        foreach (var file in profile.Files) File.Delete(file.StoredPath);
        var extracted = await PortableBundle.ExtractAsync(build.ExePath, Path.Combine(root, "relocated"));
        var published = await new PublishedTrainerStore(extracted.DataDirectory).LoadAsync(profile.Id);
        var control = Assert.Single(published.Profile.Controls);
        Assert.Equal(2, control.Parameters.Count);
        Assert.True(control.Parameters[0].TextChoices);
        Assert.Equal("01", ScriptInputValidation.Resolve(control.Parameters)["mode"]);
        Assert.Equal("30", ScriptInputValidation.Resolve(control.Parameters, new Dictionary<string, string> { ["amount"] = "30" })["amount"]);
        Assert.Equal("Double", control.Parameters[1].Choices[1].Label);
        Assert.True(RuntimeRebindingCompatibility.CanRebind(control));
        Assert.True(RuntimeRebindingCompatibility.CanRun(control.RuntimeRebinding, control.Script, control.Parameters,
            ProjectFileStore.CreateContext(published.Profile, selectedOnly: true, strict: true)));
        Assert.Equal(catalog.BindingId, Assert.Single(control.RuntimeRebinding!.Bindings).BindingId);
        Assert.DoesNotContain(published.Profile.Files, file => file.BuilderOnly || file.RelativePath.EndsWith(".cs", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task PublicationRejectsMalformedManifestButRetainsWellFormedEditedScriptAsIneligible()
    {
        var (profile, _, reference) = await FixtureAsync();
        profile.Controls = [new TrainerControl { Kind = ControlKind.Script, Name = "Health", Script = reference + "var game = new FixtureGame(Api); game.Player.health = 15;" }];
        await RuntimeBindingDependencyAnalyzer.PrepareAsync(profile);
        var control = profile.Controls[0];
        Assert.NotNull(control.RuntimeRebinding);
        control.Script += "\nLog(2);";
        var snapshot = await new PublishedTrainerStore(root).PublishAsync(profile);
        Assert.False(RuntimeRebindingCompatibility.CanRebind(snapshot.Profile.Controls[0]));
        control.RuntimeRebinding!.Bindings[0].MemberIds[0] = "invalid";
        Assert.Contains("runtime rebinding", PublishedTrainerStore.PublicationError(profile));
    }

    [Fact]
    public async Task HistoricalHelpersWithTheSameAssemblyNameUseTheExplicitArtifactReference()
    {
        var (profile, firstCatalog, firstReference) = await FixtureAsync();
        var (later, secondCatalog, secondReference) = await FixtureAsync(extraSource: "public static class Later { public static int Added; }");
        Assert.NotEqual(firstCatalog.BindingId, secondCatalog.BindingId);
        profile.Files.AddRange(later.Files);
        profile.Controls = [new() { Kind = ControlKind.Script, Name = "Earlier", Script = firstReference + "new FixtureGame(Api).Player.health = 4;" },
            new() { Kind = ControlKind.Script, Name = "Later", Script = secondReference + "new FixtureGame(Api).Player.shield = 5;" }];
        await RuntimeBindingDependencyAnalyzer.PrepareAsync(profile);
        Assert.All(profile.Controls, control => Assert.True(RuntimeRebindingCompatibility.CanRebind(control)));
        Assert.Equal(firstCatalog.BindingId, Assert.Single(profile.Controls[0].RuntimeRebinding!.Bindings).BindingId);
        Assert.Equal(secondCatalog.BindingId, Assert.Single(profile.Controls[1].RuntimeRebinding!.Bindings).BindingId);
    }

    [Fact]
    public async Task ReachableHelperStaticInitializerDependenciesAreRecordedWithoutExecution()
    {
        var (profile, catalog, reference) = await FixtureAsync(transform: plan =>
        {
            int shield = plan.RuntimeCatalog!.Members.FindIndex(member => member.Name == "shield");
            string initializer = $" private static readonly RuntimeMemberResult Hidden = GameRuntime.Call(null!, RuntimeMemberOperation.ReadField, GameRuntime.Member({shield}), null); ";
            return plan with { SourceOverride = Regex.Replace(plan.SourceOverride!, @"public sealed class FixtureGame\s*\{", match => match.Value + initializer) };
        });
        profile.Controls = [new() { Kind = ControlKind.Script, Name = "Initializer", Script = reference + "new FixtureGame(Api).Player.health = 4;" }];
        var issues = new List<string>();
        await RuntimeBindingDependencyAnalyzer.PrepareAsync(profile, unsupported: issues.Add);
        var control = profile.Controls[0];
        Assert.True(RuntimeRebindingCompatibility.CanRebind(control), string.Join("\n", issues));
        Assert.Contains(Assert.Single(catalog.Members, member => member.Name == "shield").Id, Assert.Single(control.RuntimeRebinding!.Bindings).MemberIds);
    }

    [Theory]
    [InlineData("api.Write<int>(123UL, 7);")]
    [InlineData("typeof(FixturePlayer).GetProperty(\"shield\")!.GetValue(null);")]
    public async Task ModifiedHelperExternalOperationsCannotClaimCompleteDependencies(string hidden)
    {
        var (profile, _, reference) = await FixtureAsync(transform: plan => plan with
        {
            SourceOverride = plan.SourceOverride!.Replace("public FixtureGame(ITrainerScriptApi api) {", "public FixtureGame(ITrainerScriptApi api) { " + hidden, StringComparison.Ordinal)
        });
        profile.Controls = [new() { Kind = ControlKind.Script, Name = "Modified", Script = reference + "new FixtureGame(Api).Player.health = 4;" }];
        await RuntimeBindingDependencyAnalyzer.PrepareAsync(profile);
        Assert.Null(profile.Controls[0].RuntimeRebinding);
    }

    [Theory]
    [InlineData("conversion")]
    [InlineData("dispose")]
    [InlineData("event")]
    [InlineData("async")]
    [InlineData("iterator")]
    [InlineData("truthiness")]
    [InlineData("deconstruction")]
    public async Task ImplicitHelperCallsCannotAdvertiseAnIncompleteDependencySet(string scenario)
    {
        string extra = scenario switch
        {
            "conversion" => "public static implicit operator int(FixtureGame game) => game.Player.shield;",
            "dispose" => "public void Dispose() { Player.shield = 5; }",
            "event" => "public event System.Action Changed { add { Player.shield = 5; } remove { Player.shield = 0; } }",
            "async" => "public async System.Threading.Tasks.Task<int> HiddenAsync() { await System.Threading.Tasks.Task.Yield(); return Player.shield; }",
            "iterator" => "public System.Collections.Generic.IEnumerable<int> Hidden() { yield return Player.shield; }",
            "truthiness" => "public static bool operator true(FixtureGame game) => game.Player.shield > 0; public static bool operator false(FixtureGame game) => game.Player.shield <= 0;",
            "deconstruction" => "public void Deconstruct(out int first, out int second) { first = Player.shield; second = 0; }",
            _ => throw new ArgumentException(nameof(scenario))
        };
        string body = scenario switch
        {
            "conversion" => "var game = new FixtureGame(Api); game.Player.health = 4; int value = game;",
            "dispose" => "using (var game = new FixtureGame(Api)) { game.Player.health = 4; }",
            "event" => "var game = new FixtureGame(Api); game.Player.health = 4; game.Changed += () => {};",
            "async" => "var game = new FixtureGame(Api); game.Player.health = 4; await game.HiddenAsync();",
            "iterator" => "var game = new FixtureGame(Api); game.Player.health = 4; foreach (var value in game.Hidden()) Log(value);",
            "truthiness" => "var game = new FixtureGame(Api); game.Player.health = 4; if (game) Log(1);",
            "deconstruction" => "var game = new FixtureGame(Api); game.Player.health = 4; int first = 0, second = 0; (first, second) = game;",
            _ => throw new ArgumentException(nameof(scenario))
        };
        var (profile, catalog, reference) = await FixtureAsync(transform: plan => plan with
        {
            SourceOverride = Regex.Replace(plan.SourceOverride!, @"public sealed class FixtureGame\s*\{",
                _ => "public sealed class FixtureGame" + (scenario == "dispose" ? " : System.IDisposable" : "") + " { " + extra)
        });
        var control = new TrainerControl { Kind = ControlKind.Script, Name = scenario, Script = reference + body };
        profile.Controls = [control];
        var issues = new List<string>();
        await RuntimeBindingDependencyAnalyzer.PrepareAsync(profile, unsupported: issues.Add);
        if (scenario is "conversion" or "async" or "iterator" or "truthiness")
            Assert.True(RuntimeRebindingCompatibility.CanRebind(control), string.Join("\n", issues));
        // Conservatively keeping an unsupported shape tied to its accepted build is safe.
        // Advertising rebinding without the implicitly executed shield access is not.
        if (control.RuntimeRebinding is { } manifest)
            Assert.Contains(Assert.Single(catalog.Members, member => member.Name == "shield").Id, Assert.Single(manifest.Bindings).MemberIds);
    }

    [Fact]
    public async Task GeneratedCollectionEnumerationStillRecordsItsRootAndElementAccesses()
    {
        var (profile, catalog, reference) = await FixtureAsync();
        var control = new TrainerControl { Kind = ControlKind.Script, Name = "Collection", Script = reference +
            "var game = new FixtureGame(Api); foreach (var player in game.Types.World.players) player.health = 4;" };
        profile.Controls = [control];
        var issues = new List<string>();
        await RuntimeBindingDependencyAnalyzer.PrepareAsync(profile, unsupported: issues.Add);
        Assert.True(RuntimeRebindingCompatibility.CanRebind(control), string.Join("\n", issues));
        var names = Assert.Single(control.RuntimeRebinding!.Bindings).MemberIds.Select(id => catalog.Members.Single(member => member.Id == id).Name);
        Assert.Equal(new[] { "health", "players" }, names.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task ExtendedOnlySignaturesStayExactBuildWhilePrimitiveAndWideFieldsRemainEligible()
    {
        var (profile, _, reference) = await FixtureAsync();
        profile.Controls = new[] { "game.Types.Player.New();", "int amount = 1; game.Player.Ref(ref amount);", "var value = game.Player.small;",
            "game.Player.health = 4; game.Player.letter = 'a';" }
            .Select((body, index) => new TrainerControl { Kind = ControlKind.Script, Name = "Contract " + index, Script = reference + "var game = new FixtureGame(Api); " + body }).ToList();
        await RuntimeBindingDependencyAnalyzer.PrepareAsync(profile);
        Assert.All(profile.Controls.Take(3), control => Assert.Null(control.RuntimeRebinding));
        Assert.True(RuntimeRebindingCompatibility.CanRebind(profile.Controls[3]));
    }

    private async Task<(GameProfile Profile, RuntimeBindingCatalog Catalog, string Reference)> FixtureAsync(HelperRuntimeKind runtime = HelperRuntimeKind.UnityMono,
        string extraSource = "", Func<GameHelperPlan, GameHelperPlan>? transform = null)
    {
        string path = Path.Combine(root, "Game.dll");
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator).Select(file => MetadataReference.CreateFromFile(file));
        var result = CSharpCompilation.Create("Game", [CSharpSyntaxTree.ParseText("""
            namespace Game;
            public class Player {
                public int health; public int shield; public int unrelated;
                public char letter; public Small small;
                public int Heal(int amount) => amount; public float Heal(float amount) => amount;
                public int Ref(ref int value) => value;
                public void Unused() { throw new System.Exception("must not execute during analysis"); }
            }
            public struct Small { public int value; }
            public static class World { public static Player controlled; public static Player[] players; }
            """ + extraSource)], references, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)).Emit(path);
        Assert.True(result.Success, string.Join("\n", result.Diagnostics));
        var metadata = await ManagedGameDiscovery.DiscoverAsync(path);
        string hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
        // A .NET Framework (Terraria) catalog must name Terraria.exe among its modules.
        var plan = RuntimeHelperGenerator.Plan(metadata, "Fixture", path, runtime, runtime == HelperRuntimeKind.ClrFramework
            ? [new() { RelativePath = "Game.dll", Sha256 = hash }, new() { RelativePath = "Terraria.exe", Sha256 = hash }]
            : [new() { RelativePath = "Game.dll", Sha256 = hash }]);
        if (transform is not null) plan = transform(plan);
        var build = await GameHelperGenerator.BuildAsync(plan, Path.Combine(root, "helper"));
        var profile = new GameProfile { DisplayName = "Fixture", ExecutablePath = path, ExpectedSha256 = await BuildFingerprint.ComputeAsync(path) };
        var registered = await HelperArtifactStore.RegisterAsync(profile, build.Directory, build.DllPath, root);
        return (profile, plan.RuntimeCatalog!, "#r \"" + registered.Reference + "\"\n");
    }

    private async Task<string> ResourcesAsync()
    {
        string resources = Path.Combine(root, "resources"); Directory.CreateDirectory(Path.Combine(resources, "symbols"));
        string stub = Path.Combine(resources, "PortableLauncher.exe"), runtime = Path.Combine(resources, "player-runtime.zip");
        await File.WriteAllTextAsync(stub, "MZ owned bootstrap fixture");
        await File.WriteAllTextAsync(Path.Combine(resources, "symbols", "TrainerStudio.PortableBootstrap.pdb"), "BSJB owned fixture symbols");
        using (var zip = ZipFile.Open(runtime, ZipArchiveMode.Create))
        {
            foreach (string entryName in new[] { "Trainer Launcher.exe", "resources/host/TrainerStudio.LauncherHost.exe" })
            {
                await using var entry = zip.CreateEntry(entryName).Open();
                await entry.WriteAsync(Encoding.UTF8.GetBytes("MZ owned player fixture"));
            }
        }
        await File.WriteAllTextAsync(Path.Combine(resources, "template.json"), JsonSerializer.Serialize(new { schemaVersion = 1,
            runtimeSha256 = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(runtime))),
            stubSha256 = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(stub))) }));
        return resources;
    }
}
