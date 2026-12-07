using System.Globalization;
using System.IO;
using System.Reflection;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using TrainerStudio.App.Services;
using TrainerStudio.Core;
using Xunit;

namespace TrainerStudio.AppTests;

public sealed class GameHelperGeneratorTests : IDisposable
{
    private readonly string directory = Path.Combine(Path.GetTempPath(), "TrainerStudio.GameHelperTests." + Guid.NewGuid().ToString("N"));
    public GameHelperGeneratorTests() => Directory.CreateDirectory(directory);
    public void Dispose() => Directory.Delete(directory, recursive: true);

    private const string GameSource = """
        namespace Game
        {
            public enum Mode : byte { Normal, Hard }
            public class Entity { public int whoAmI; public bool active; }
            public class Player : Entity
            {
                public int statLife; public int statLifeMax2; public float speed; public Mode mode; public readonly int id;
                public int <Gold>k__BackingField; public int[] buffs; public Item held;
                public int get_Shield; public int Shield; public int set_Slot;
                public int MyGamePlayer; public int At; public int _api;   // names the generated class already uses
            }
            public class Item { public int stack; }
            public static class Main
            {
                public static Player[] player = new Player[255];
                public static Player clientPlayer = new Player();   // a network copy: must not be chosen
                public static Player[] playerVisualClone = new Player[255];
                public static int myPlayer;
                public static bool dayTime; public static double time; public const int MaxPlayers = 255; public static int MyGameMain;
                public static int get_score; public static int score;
            }
        }
        """;

    [Fact]
    public async Task OneClickHelperFollowsTheIndexedLocalPlayerAndCompilesTypedProperties()
    {
        string game = Compile("Game", GameSource);
        Compile("GameServer", GameSource); // a server build beside the game defines the same types
        var catalog = await ManagedGameDiscovery.DiscoverAsync(game);
        var plan = GameHelperGenerator.Plan(catalog, "My game", game);

        Assert.Equal(("Game.dll", "Game.Main", "player", "myPlayer"), (plan.Player!.Module, plan.Player.DeclaringType, plan.Player.Field, plan.Player.IndexField));
        Assert.Contains(plan.Notes, note => note.Contains("clientPlayer", StringComparison.Ordinal) && note.Contains("copy", StringComparison.Ordinal));
        Assert.DoesNotContain("Not used: Main.player[Main.myPlayer]", plan.Notes); // the server copy of the chosen path is not listed again
        var members = plan.PlayerMembers.ToDictionary(member => member.Property);
        Assert.Equal("Game.Entity", members["whoAmI"].Path[0].DeclaringType); // inherited fields keep their declaring type
        Assert.Equal(("byte", "Game.Mode"), (members["mode"].CSharpType, members["mode"].EnumTypeName));
        Assert.True(members["id"].ReadOnly);
        Assert.Equal("Shield", members["Shield2"].Path[0].Name);
        Assert.Equal("set_Slot", members["set_Slot2"].Path[0].Name);
        Assert.Contains(plan.RootMembers, member => member.Property == "score2" && member.Path[0].Name == "score");
        Assert.Contains("Gold", members.Keys);                                 // auto-property backing field
        Assert.DoesNotContain("buffs", members.Keys); Assert.DoesNotContain("held", members.Keys);
        Assert.DoesNotContain(plan.RootMembers, member => member.Property == "MaxPlayers"); // constants have no storage
        // A member named like its class (CS0542) or like the class's own members would not compile.
        foreach (string reserved in new[] { "MyGamePlayer", "At", "_api" }) Assert.DoesNotContain(reserved, members.Keys);
        Assert.DoesNotContain(plan.RootMembers, member => member.Property == "MyGameMain");

        var build = await GameHelperGenerator.BuildAsync(plan, Path.Combine(directory, "out"));
        HelperSymbols.AssertMatches(build.DllPath, build.PdbPath, new Dictionary<string, string> { [Path.GetFileName(build.SourcePath)] = File.ReadAllText(build.SourcePath) });
        Assert.Contains($"var game = new MyGameGame(Api);", File.ReadAllText(build.ExamplePath));
        var assembly = Assembly.Load(File.ReadAllBytes(build.DllPath));
        var api = new StubApi();
        api.Values["Game.Main.myPlayer"] = "3";
        api.Values["Game.Main.player[3].statLife"] = "40";
        api.Values["Game.Main.player[3].active"] = "true";
        api.Values["Game.Main.dayTime"] = "false";
        object helper = Activator.CreateInstance(assembly.GetType("MyGameGame")!, api)!;
        object player = helper.GetType().GetProperty("Player")!.GetValue(helper)!;
        Assert.Empty(api.Requests); // Selecting the local player does not read or retain an index.
        Assert.Equal(-1, player.GetType().GetProperty("Slot")!.GetValue(player));
        Assert.Equal(40, player.GetType().GetProperty("statLife")!.GetValue(player));
        var localRead = Assert.Single(api.Requests);
        var localSelector = localRead.Recipe.FieldPath[0].Selector!;
        Assert.Equal(ManagedElementSelection.StaticFieldIndex, localSelector.Kind);
        Assert.Equal(new ManagedStaticIndex("Game.dll", "Game.Main", "myPlayer"), localSelector.StaticIndex);
        Assert.Equal(true, player.GetType().GetProperty("active")!.GetValue(player));
        player.GetType().GetProperty("statLife")!.SetValue(player, 100);
        Assert.Equal("100", api.Values["Game.Main.player[3].statLife"]);
        Assert.Equal(3, api.Requests.Count); // Each property access is one atomic broker request.

        // A retained Player object follows the current local index, including writes.
        api.Values["Game.Main.myPlayer"] = "4";
        api.Values["Game.Main.player[4].statLife"] = "55";
        Assert.Equal(55, player.GetType().GetProperty("statLife")!.GetValue(player));
        player.GetType().GetProperty("statLife")!.SetValue(player, 120);
        Assert.Equal("120", api.Values["Game.Main.player[4].statLife"]);
        Assert.Equal("100", api.Values["Game.Main.player[3].statLife"]);
        Assert.Equal(5, api.Requests.Count);
        Assert.All(api.Requests, request => Assert.Equal(ManagedElementSelection.StaticFieldIndex, request.Recipe.FieldPath[0].Selector!.Kind));

        object explicitPlayer = helper.GetType().GetMethod("PlayerAt")!.Invoke(helper, [3])!;
        Assert.Equal(3, explicitPlayer.GetType().GetProperty("Slot")!.GetValue(explicitPlayer));
        Assert.Equal(100, explicitPlayer.GetType().GetProperty("statLife")!.GetValue(explicitPlayer));
        Assert.Equal(ManagedElementSelection.Index, api.Requests[^1].Recipe.FieldPath[0].Selector!.Kind);
        Assert.Equal(3, api.Requests[^1].Recipe.FieldPath[0].Selector!.Index);
        Assert.Null(player.GetType().GetProperty("id")!.SetMethod);
        object main = helper.GetType().GetProperty("Main")!.GetValue(helper)!;
        main.GetType().GetProperty("dayTime")!.SetValue(main, true);
        Assert.Equal("true", api.Values["Game.Main.dayTime"]);
        Assert.All(api.Requests, request => Assert.Equal("Game.dll", request.Recipe.Module));
    }

    [Fact]
    public async Task SingleControlledReferenceIsUsedWhenThereIsNoPlayerArray()
    {
        string game = Compile("Sub", """
            public class Character { public float Oxygen; public bool GodMode; }
            public static class World { public static Character controlled; public static Character dummyCharacter; }
            """);
        var plan = GameHelperGenerator.Plan(await ManagedGameDiscovery.DiscoverAsync(game), "Sub", game);
        Assert.Equal(("controlled", null), (plan.Player!.Field, plan.Player.IndexField));
        var build = await GameHelperGenerator.BuildAsync(plan, Path.Combine(directory, "out"));
        var api = new StubApi(); api.Values["World.controlled.Oxygen"] = "12.5";
        object helper = Activator.CreateInstance(Assembly.Load(File.ReadAllBytes(build.DllPath)).GetType("SubGame")!, api)!;
        object player = helper.GetType().GetProperty("Player")!.GetValue(helper)!;
        Assert.Equal(12.5f, player.GetType().GetProperty("Oxygen")!.GetValue(player));
    }

    [Fact]
    public async Task NestedManagedObjectsKeepOriginalNamesAndResolveTheirRootOnEveryAccess()
    {
        string game = Compile("Puzzle", """
            public class Item { public int amount; public readonly int id; }
            public class Container { public Item held; }
            public static class Board { public static Container current; }
            """);
        var plan = GameHelperGenerator.Plan(await ManagedGameDiscovery.DiscoverAsync(game), "Puzzle", game);
        var build = await GameHelperGenerator.BuildAsync(plan, Path.Combine(directory, "out"));
        var api = new StubApi(); api.Values["Board.current.held.amount"] = "7";
        object helper = Activator.CreateInstance(Assembly.Load(File.ReadAllBytes(build.DllPath)).GetType("PuzzleGame")!, api)!;
        object statics = helper.GetType().GetProperty("Statics")!.GetValue(helper)!;
        object board = statics.GetType().GetProperty("Board")!.GetValue(statics)!;
        object current = board.GetType().GetProperty("current")!.GetValue(board)!;
        object held = current.GetType().GetProperty("held")!.GetValue(current)!;
        Assert.Empty(api.Requests);
        Assert.Equal(7, held.GetType().GetProperty("amount")!.GetValue(held));
        api.Values["Board.current.held.amount"] = "19";
        Assert.Equal(19, held.GetType().GetProperty("amount")!.GetValue(held));
        held.GetType().GetProperty("amount")!.SetValue(held, 23);
        Assert.Equal("23", api.Values["Board.current.held.amount"]);
        Assert.Null(held.GetType().GetProperty("id")!.SetMethod);
        Assert.Equal(3, api.Requests.Count);
    }

    [Fact]
    public async Task GamesWithoutAPlayerRootBuildAReadableAndWritableStaticApi()
    {
        string game = Compile("Puzzle", "public static class Board { public static int score; }");
        var plan = GameHelperGenerator.Plan(await ManagedGameDiscovery.DiscoverAsync(game), "Puzzle", game);
        Assert.Null(plan.Player);
        Assert.Contains(plan.Notes, note => note.Contains("game.Statics", StringComparison.Ordinal));
        Assert.Contains(plan.ReachableMembers, member => member.Recipe.TypeName == "Board" && member.Recipe.StaticField == "score");
        var build = await GameHelperGenerator.BuildAsync(plan, Path.Combine(directory, "out"));
        HelperSymbols.AssertMatches(build.DllPath, build.PdbPath, new Dictionary<string, string> { [Path.GetFileName(build.SourcePath)] = File.ReadAllText(build.SourcePath) });
        var api = new StubApi(); api.Values["Board.score"] = "17";
        var type = Assembly.Load(File.ReadAllBytes(build.DllPath)).GetType("PuzzleGame")!;
        object helper = Activator.CreateInstance(type, api)!;
        Assert.Null(type.GetProperty("Player"));
        object statics = type.GetProperty("Statics")!.GetValue(helper)!;
        object board = statics.GetType().GetProperty("Board")!.GetValue(statics)!;
        Assert.Empty(api.Requests);
        Assert.Equal(17, board.GetType().GetProperty("score")!.GetValue(board));
        board.GetType().GetProperty("score")!.SetValue(board, 23);
        Assert.Equal("23", api.Values["Board.score"]);
        Assert.Equal(2, api.Requests.Count);
        Assert.All(api.Requests, request =>
        {
            Assert.Equal(("Puzzle.dll", "Board", "score"), (request.Recipe.Module, request.Recipe.TypeName, request.Recipe.StaticField));
            Assert.Empty(request.Recipe.FieldPath);
        });
        string example = await File.ReadAllTextAsync(build.ExamplePath);
        Assert.Contains("new PuzzleGame(Api)", example);
        Assert.DoesNotContain("game.Player", example);
    }

    [Theory]
    [InlineData("public static int localIndex;", "Several local indices")]
    [InlineData("public static Player controlled;", "Several local player roots")]
    public async Task DifferentlyRankedRootsAndMultipleIndicesNeverChooseAnArbitraryPlayer(string extra, string explanation)
    {
        string path = Compile("Ambiguous", "namespace Game; public class Player { public int health; } public static class Main { public static Player[] players; public static int myPlayer; " + extra + " }");
        var catalog = await ManagedGameDiscovery.DiscoverAsync(path);
        var plan = GameHelperGenerator.Plan(catalog, "Ambiguous", path);
        Assert.Null(plan.Player);
        Assert.Contains(plan.Notes, note => note.Contains(explanation, StringComparison.Ordinal));
        var build = await GameHelperGenerator.BuildAsync(plan, Path.Combine(directory, "ambiguous-helper"));
        Assert.True(File.Exists(build.DllPath));
        Assert.DoesNotContain("game.Player", await File.ReadAllTextAsync(build.ExamplePath));
    }

    [Fact]
    public async Task ALocalSelectorDoesNotTurnACachedPlayerArrayIntoTheLocalPlayer()
    {
        string path = Compile("Cached", "namespace Game; public class Player { public int health; } public static class Main { public static Player[] cachedPlayers; public static int myPlayer; }");
        var plan = GameHelperGenerator.Plan(await ManagedGameDiscovery.DiscoverAsync(path), "Cached", path);
        Assert.Null(plan.Player);
        Assert.NotEmpty(plan.Collections);
        Assert.True(File.Exists((await GameHelperGenerator.BuildAsync(plan, Path.Combine(directory, "cached-helper"))).DllPath));
    }

    private string Compile(string name, string source)
    {
        string path = Path.Combine(directory, name + ".dll");
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator).Select(file => MetadataReference.CreateFromFile(file));
        var result = CSharpCompilation.Create(name, [CSharpSyntaxTree.ParseText(source.Replace("public int <Gold>k__BackingField;", "public int Gold { get; set; }"))], references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)).Emit(path);
        Assert.True(result.Success, string.Join(Environment.NewLine, result.Diagnostics));
        return path;
    }

    /// <summary>Applies the core's real recipe validation and stores values by their readable path.</summary>
    private sealed class StubApi : ITrainerScriptApi
    {
        public Dictionary<string, string> Values { get; } = [];
        public List<ManagedFieldRequest> Requests { get; } = [];
        public CancellationToken Cancellation => CancellationToken.None;
        public ManagedFieldValue Managed(ManagedFieldRequest request)
        {
            ManagedFieldValidation.Validate(request);
            Requests.Add(request);
            // The real broker resolves StaticFieldIndex inside its atomic operation.
            // Materialize it only for this fake storage lookup, preserving the request.
            var resolved = request.Recipe with { FieldPath = request.Recipe.FieldPath.Select(step =>
                step.Selector is { Kind: ManagedElementSelection.StaticFieldIndex, StaticIndex: { } index }
                    ? step with { Selector = new() { Kind = ManagedElementSelection.Index, Index = int.Parse(Values[index.TypeName + "." + index.Field], CultureInfo.InvariantCulture) } }
                    : step).ToList() };
            ManagedFieldValidation.Validate(resolved);
            string path = ManagedCollectionValidation.PathName(resolved);
            if (request.Operation == ManagedFieldOperation.Set) Values[path] = ManagedFieldValidation.NormalizeValue(request.Recipe, request.Value);
            if (!Values.TryGetValue(path, out var value)) throw new InvalidOperationException("No stub value for " + path);
            return new(value, null, request.Recipe.ValueKind, request.Recipe.IsBoolean, path, Guid.Empty);
        }
        public ulong Resolve(AddressRecipe recipe) => throw new NotSupportedException();
        public T Read<T>(ulong address) where T : struct => throw new NotSupportedException();
        public void Write<T>(ulong address, T value) where T : struct => throw new NotSupportedException();
        public void Log(object? value) { }
        public void ReportState(string key, string label, string value, string? subject = null) { }
        public Task Delay(int milliseconds) => Task.CompletedTask;
    }
}
