using System.IO;
using System.Reflection;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using TrainerStudio.App.Services;
using TrainerStudio.Core;
using Xunit;

namespace TrainerStudio.AppTests;

public sealed class ReadableRuntimeSdkTests
{
    [Fact]
    public async Task ReadableEditionCompilesAsAnSdkAndBindsTheOriginalMember()
    {
        var metadata = Fixture();
        var old = Plan(metadata, readable: false);
        if (RustHelperEmitter.Enabled)
        {
            Assert.Throws<NotSupportedException>(() => Plan(metadata, readable: true));
            return;
        }
        var plan = Plan(metadata, readable: true);
        const string ns = "TrainerStudio.Generated.Orbit";
        Assert.Equal(old.RuntimeCatalog!.BindingId, plan.RuntimeCatalog!.BindingId);
        Assert.Equal(old.RuntimeCatalog.Members.Select(member => member.Id), plan.RuntimeCatalog.Members.Select(member => member.Id));
        Assert.Equal("Game.bzUPlayer", plan.Player!.PlayerType);
        var rows = JsonSerializer.Deserialize<List<RuntimeMemberIndex>>(plan.MemberIndexJson!, JsonDefaults.Options)!;
        RuntimeMemberIndex Row(string type, string member) => Assert.Single(rows, row => row.Type == type && row.Member == member);
        Assert.Equal("int game.Player.Heal(int value)", Row("Game.bzUPlayer", "heal").HelperSignature);
        Assert.Equal("game.Player.Health", Row("Game.Actor", "m_health").AccessPath);
        Assert.Contains("game.Player", Assert.Single(Row("Game.Actor", "m_health").AlternatePaths!));
        Assert.Equal("game.Player.Health2", Row("Game.bzUPlayer", "health").AccessPath);
        Assert.Null(Row("Game.AIPlayer", "health").AccessPath);
        Assert.Equal(ns + ".AIPlayer", Row("Game.AIPlayer", "health").ReceiverType);
        Assert.Equal("game.Types.UpperState.Enabled", Row("Upper.State", "enabled").AccessPath);
        Assert.Equal("game.Types.LowerState.Enabled", Row("Lower.State", "enabled").AccessPath);
        Assert.Contains("game.Player", Row("Game.World", "localPlayer").AlternatePaths!);
        Assert.Equal(ns + ".Mode.AB2", Row("Game.Mode", "a b").AccessPath);
        Assert.Equal("void game.Player.Odd(int arg1, int arg0, int @event, int arg3)", Row("Game.bzUPlayer", "odd").HelperSignature);

        string folder = Path.Combine(Path.GetTempPath(), "ReadableRuntimeSdk-" + Guid.NewGuid().ToString("N"));
        try
        {
            var built = await GameHelperGenerator.BuildAsync(plan, folder);
            string consumer = """
                using TrainerStudio.Generated.Orbit;
                public static class UseSdk
                {
                    public static Player Read(Game game, GameCollection<Player> players)
                    {
                        Player player = game.Player;
                        Actor actor = player;
                        actor.Health = game.Types.UpperState.Enabled ? 1 : 2;
                        player.Heal(value: 5);
                        player.HealItems(null);
                        player.HealItems2(null);
                        player.Odd(arg0: 0, arg1: 0, @event: 0, arg3: 0);
                        Mode mode = Mode.AB2;
                        return players.At(0);
                    }
                }
                """;
            var refs = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
                .Where(path => !Path.GetFileName(path).Equals("TrainerStudio.HelperRuntime.dll", StringComparison.OrdinalIgnoreCase))
                .Append(built.DllPath).Distinct(StringComparer.OrdinalIgnoreCase).Select(path => MetadataReference.CreateFromFile(path));
            var compiled = CSharpCompilation.Create("SdkCaller", [CSharpSyntaxTree.ParseText(consumer)], refs,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)).Emit(Stream.Null);
            Assert.True(compiled.Success, string.Join("\n", compiled.Diagnostics));
            var sdk = Assembly.Load(File.ReadAllBytes(built.DllPath));
            var api = new RecordingApi();
            object game = Activator.CreateInstance(sdk.GetType(ns + ".Game")!, api)!;
            object player = game.GetType().GetProperty("Player")!.GetValue(game)!;
            Assert.Equal(7, player.GetType().GetMethod("Heal")!.Invoke(player, [7]));
            var invoke = Assert.Single(api.Calls);
            Assert.Equal(plan.RuntimeCatalog.Members.Single(m => m.Name == "heal").Id, invoke.MemberId);
            Assert.Equal(plan.RuntimeCatalog.Members.Single(m => m.Name == "localPlayer").Id, Assert.Single(invoke.Target!.Path).MemberId);
            using var completion = new ScriptCompletionService();
            string script = "#r " + Microsoft.CodeAnalysis.CSharp.SymbolDisplay.FormatLiteral(built.DllPath.Replace('\\', '/'), true)
                + "\nusing " + ns + ";\nvar game = new Game(Api);\ngame.Player.He";
            var matches = await completion.GetCompletionsAsync(script, script.Length, includeDescriptions: false);
            Assert.Contains(matches!.Items, item => item.Text == "Heal");
            Assert.Contains(matches.Items, item => item.Text == "Health");
        }
        finally { if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true); }
    }

    [Theory]
    [InlineData("Actors.bzUPlayer", true)]
    [InlineData("Actors.AIPlayer", false)]
    [InlineData("Actors.CharacterBody", false)]
    public void PlayerRoleRequiresADiscoveredLocalRoot(string raw, bool eligible)
    {
        Assert.Equal(eligible, SdkNaming.IsPlayerNameCandidate(raw));
        var names = SdkNaming.TypeNames([("Game.dll", raw)], new HashSet<string>(StringComparer.Ordinal));
        Assert.Equal(SdkNaming.Type(raw), names[("Game.dll", raw)]);
    }

    [Fact]
    public void AnOpaqueNameByItselfDoesNotCreateAShortPlayerAlias()
    {
        if (RustHelperEmitter.Enabled) return;
        var metadata = Fixture();
        var noWorld = metadata with { Types = metadata.Types.Where(type => type.FullName != "Game.World").ToArray() };
        var plan = Plan(noWorld, readable: true);
        Assert.Null(plan.Player);
        var rows = JsonSerializer.Deserialize<List<RuntimeMemberIndex>>(plan.MemberIndexJson!, JsonDefaults.Options)!;
        var heal = Assert.Single(rows, row => row.Type == "Game.bzUPlayer" && row.Member == "heal");
        Assert.Equal("TrainerStudio.Generated.Orbit.BzUPlayer", heal.ReceiverType);
        Assert.Null(heal.AccessPath);
    }

    [Theory]
    [InlineData("System")]
    [InlineData("TrainerStudio")]
    [InlineData("ITrainerScriptApi")]
    public void ProjectNamespaceDoesNotShadowSupportTypesAndHookAliasesStaySearchable(string project)
    {
        if (RustHelperEmitter.Enabled) return;
        var metadata = Fixture();
        metadata = metadata with { Types = metadata.Types.Select(type => type.FullName == "Game.Actor"
            ? type with { Fields = type.Fields.Append(new("tileRangeX", "tileRangeX", "System.Int32", true, false, false, false, "")).ToArray() } : type).ToArray() };
        var plan = RuntimeHelperGenerator.Plan(metadata, project, "Terraria.exe", HelperRuntimeKind.ClrFramework,
            [new() { RelativePath = "Terraria.exe", Sha256 = HelperRuntimeValidation.TerrariaAssemblySha256 }], readableNames: true);
        var refs = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Where(path => !Path.GetFileName(path).Equals("TrainerStudio.HelperRuntime.dll", StringComparison.OrdinalIgnoreCase))
            .Select(path => MetadataReference.CreateFromFile(path));
        var compiled = CSharpCompilation.Create("StandAloneGameHelper", [CSharpSyntaxTree.ParseText(plan.SourceOverride!)], refs,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)).Emit(Stream.Null);
        Assert.True(compiled.Success, string.Join("\n", compiled.Diagnostics));
        var rows = JsonSerializer.Deserialize<List<RuntimeMemberIndex>>(plan.MemberIndexJson!, JsonDefaults.Options)!;
        var field = Assert.Single(rows, row => row.Type == "Game.Actor" && row.Member == "tileRangeX");
        Assert.Equal("game.Types.Actor.TileRangeX", field.AccessPath);
        Assert.Contains("game.Player.TileRangeX", field.AlternatePaths!);
    }

    private static GameHelperPlan Plan(ManagedGameCatalog metadata, bool readable) => RuntimeHelperGenerator.Plan(metadata,
        "Orbit", "Game.dll", HelperRuntimeKind.UnityMono, [new() { RelativePath = "Game.dll", Sha256 = new string('a', 64) }], readableNames: readable);

    private static ManagedGameCatalog Fixture()
    {
        int token = 0;
        ManagedCatalogField Field(string name, string type = "System.Int32", bool statics = false, string? literal = null) =>
            new(name, name, type, statics, false, literal is not null, false, "") { MetadataToken = 0x04000000 + ++token, ConstantValue = literal };
        ManagedCatalogMethod Method(string name, string result, string[] parameters, string[] names) =>
            new(name, result, parameters, false, false, 0x06000000 + ++token, "") { ParameterNames = names };
        ManagedCatalogType Type(string name, string parent, params ManagedCatalogField[] fields) =>
            new("Game", "Game.dll", name, parent, false, false, false, fields, [], []);
        return new([new("Game", "Game.dll", "Game.dll", 8)],
        [
            Type("Game.bzUPlayer", "Game.Actor", Field("health")) with { MethodSignatures = [
                Method("heal", "System.Int32", ["System.Int32"], ["value"]),
                Method("heal_items", "System.Void", ["System.Int32[]"], ["items"]),
                Method("heal_items", "System.Void", ["System.Collections.Generic.List`1<System.Int32>"], ["other"]),
                Method("odd", "System.Void", Enumerable.Repeat("System.Int32", 4).ToArray(), ["", "arg0", "event", "event"])] },
            Type("Game.Actor", "System.Object", Field("m_health")),
            Type("Game.World", "System.Object", Field("localPlayer", "Game.bzUPlayer", true)),
            Type("Game.AIPlayer", "System.Object", Field("health")),
            Type("Game.Convert", "System.Object"),
            Type("Upper.State", "System.Object", Field("enabled", "System.Boolean", true)),
            Type("Lower.State", "System.Object", Field("enabled", "System.Boolean", true)),
            Type("Game.Mode", "System.Enum", Field("value__"), Field("a-b", "Game.Mode", true, "1"), Field("a b", "Game.Mode", true, "2"))
                with { IsEnum = true, IsValueType = true }
        ], [], [], false);
    }

    private sealed class RecordingApi : ITrainerScriptApi
    {
        public List<RuntimeMemberRequest> Calls { get; } = [];
        public CancellationToken Cancellation => CancellationToken.None;
        public RuntimeMemberResult RuntimeMember(RuntimeMemberRequest request)
        {
            Calls.Add(request);
            return new() { Success = true, Value = Assert.Single(request.Arguments) };
        }
        public ulong Resolve(AddressRecipe recipe) => throw new NotSupportedException();
        public T Read<T>(ulong address) where T : struct => throw new NotSupportedException();
        public void Write<T>(ulong address, T value) where T : struct => throw new NotSupportedException();
        public void Log(object? value) { }
        public void ReportState(string key, string label, string value, string? subject = null) { }
        public Task Delay(int milliseconds) => Task.CompletedTask;
    }
}
