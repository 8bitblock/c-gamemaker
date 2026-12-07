using System.IO;
using System.Reflection;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using TrainerStudio.App.Services;
using TrainerStudio.Core;
using Xunit;

namespace TrainerStudio.AppTests;

/// <summary>
/// A helper generated from a compiled fixture game runs a script against the real game-side runtime, with the
/// fixture loaded in this process. Nothing is mocked between the script and the game objects it changes.
/// </summary>
public sealed class GeneratedHelperLiveRuntimeTests
{
    private const string GameSource = """
        using System;
        using System.Collections.Generic;
        namespace UnityEngine
        {
            public class Object
            {
                public static List<Object> Loaded = new List<Object>();
                public string name = "";
                public static Object[] FindObjectsOfType(Type type) => Loaded.FindAll(item => type.IsInstanceOfType(item)).ToArray();
            }
            public class Component : Object { }
            public class MonoBehaviour : Component { }
            public struct Vector3
            {
                public float x, y, z;
                public static float Dot(Vector3 a, Vector3 b) => a.x * b.x + a.y * b.y + a.z * b.z;
            }
        }
        namespace Live
        {
            public enum Team : byte { Red = 1, Blue = 2 }
            public interface IDamageable { }
            public struct Cell { public int x, y; }
            public struct Stats
            {
                public int power; public string title; public UnityEngine.Vector3 origin;
                public Stats(int power, string title) { this.power = power; this.title = title; origin = default; }
                public int Total() => power * 2;
                public void Boost(int by) => power += by;
            }
            public class Item
            {
                public string id = ""; public int count;
                public Item() { }
                public Item(string id, int count) { this.id = id; this.count = count; }
            }
            public class Actor : UnityEngine.MonoBehaviour, IDamageable
            {
                public const int MaxHealth = 250; public const string Kind = "actor"; public const float Scale = 1.5f; public const Team DefaultTeam = Team.Blue;
                public int health = 100; public Team team = Team.Red; public Stats stats = new Stats(4, "first"); public Cell cell;
                public List<Item> items = new List<Item>(); public Dictionary<string, int> scores = new Dictionary<string, int>();
                public HashSet<int> seen = new HashSet<int> { 1, 2, 3 }; public int[][] grid = { new[] { 1, 2 }, new[] { 3 } };
                public int? bonus; public char grade = 'a'; public Func<int> onHit = () => 41; public StringComparison mode = StringComparison.Ordinal;
                public int Level => health / 10;
                public virtual string Describe() => "actor";
                public bool TryTake(string id, out Item found) { found = items.Find(item => item.id == id); return found != null; }
                public void Swap(ref int left, ref int right) { int kept = left; left = right; right = kept; }
                public string Format(object value) => value == null ? "null" : value.GetType().Name + ":" + value;
                public string Compare(StringComparison comparison) => comparison.ToString();
            }
            public class Player : Actor { public int coins = 5; }
            public class Boss : Actor { public int rage = 7; public override string Describe() => "boss"; }
            public static class World
            {
                public static Player localPlayer; public static Actor current; public static Actor nobody;
                public static List<Actor> actors = new List<Actor>();
                public static void Reset()
                {
                    UnityEngine.Object.Loaded.Clear();
                    var player = new Player { name = "hero" }; var boss = new Boss { name = "boss", health = 900 }; var spare = new Player { name = "spare", coins = 9 };
                    UnityEngine.Object.Loaded.AddRange(new UnityEngine.Object[] { player, boss, spare });
                    localPlayer = player; current = boss; nobody = null; actors = new List<Actor> { player, boss, spare };
                }
            }
        }
        """;

    // What a trainer author would write. Each Check names what it proves; the first failure ends the run.
    private const string ScriptSource = """
        using System;
        using System.Collections.Generic;
        using System.Linq;
        using TrainerStudio.Core;
        public static class Probe
        {
            private static void Check(bool condition, string what) { if (!condition) throw new Exception("Failed: " + what); }
            public static string Run(ITrainerScriptApi api)
            {
                var game = new LiveGame(api);
                var world = game.Types.World;

                // A path such as game.Player is followed again on every use.
                Check(game.Player.Exists() && game.Player.coins == 5, "the player path resolves");
                var held = game.Player.Pin();
                world.localPlayer = null!;
                Check(!game.Player.Exists(), "a null path does not exist");
                Check(!world.nobody.Exists(), "a null field does not exist");
                Check(held.Exists() && held.coins == 5, "a pinned object survives its path changing");
                world.localPlayer = held;
                Check(game.Player.Exists(), "the path resolves again");

                // The declared type is Actor; the object is a Boss.
                var current = world.current;
                Check(current.RuntimeTypeName() == "Live.Boss", "the runtime type is reported");
                Check(current.Is<LiveBoss>() && current.Is<LiveActor>() && !current.Is<LivePlayer>() && !current.Is<LiveItem>(), "Is follows the class hierarchy");
                Check(current.Is<LiveIDamageable>(), "Is answers for an interface");
                Check(current.As<LiveBoss>().rage == 7 && current.TryAs<LivePlayer>() is null, "As narrows and TryAs returns null");
                bool refused = false;
                try { current.As<LiveItem>(); } catch (InvalidCastException) { refused = true; }
                Check(refused, "As refuses an unrelated type");

                // Collections count, enumerate and nest.
                Check(world.actors.Count == 3 && world.actors.Count(actor => actor.Is<LivePlayer>()) == 2, "Count and LINQ");
                var names = new List<string>();
                foreach (var actor in world.actors) names.Add(actor.name);
                Check(string.Join(",", names) == "hero,boss,spare", "foreach reads every element");
                Check(current.grid.Count == 2 && current.grid.At(1).At(0) == 3 && current.grid.SelectMany(row => row).Sum() == 6, "a jagged array nests");
                Check(current.seen.Count == 3 && current.seen.OrderBy(value => value).First() == 1, "a set is listed");
                current.seen.Add(9);
                Check(current.seen.Contains(9), "a set accepts Add");

                // Constants never contact the game.
                var actors = game.Types.Actor;
                Check(actors.MaxHealth == 250 && actors.Kind == "actor" && actors.Scale == 1.5f && actors.DefaultTeam == LiveTeam.Blue, "constants");

                // A struct is a copy with its own fields and methods; assigning it back applies it.
                var stats = current.stats;
                Check(stats.power == 4 && stats.title == "first" && stats.Total() == 8, "a struct copy is read");
                stats.power = 9; stats.Boost(1); stats.origin = new GameVector3(1, 2, 3);
                Check(current.stats.power == 4, "changing the copy leaves the game alone");
                current.stats = stats;
                Check(current.stats.Total() == 20 && current.stats.origin == new GameVector3(1, 2, 3), "assigning the copy applies it");
                current.stats = game.Types.Stats.New(3, "made");
                Check(current.stats.title == "made" && game.Types.Stats.New().power == 0, "struct constructors and the empty struct");
                current.cell = new LiveCell(2, 3);
                Check(current.cell == new LiveCell(2, 3), "a small struct still travels by value");
                Check(game.Types.Vector3.Dot(new GameVector3(1, 2, 3), new GameVector3(1, 1, 1)) == 6, "static members of a by-value struct");

                // Constructors, list changes, ref and out.
                var potion = game.Types.Item.New("potion", 2);
                current.items.Add(potion); current.items.Insert(0, game.Types.Item.New());
                Check(current.items.Count == 2 && current.items.At(1).id == "potion", "constructed objects join a list");
                LiveItem found = null!;
                Check(current.TryTake("potion", ref found) && found.count == 2, "an out parameter comes back");
                Check(!current.TryTake("missing", ref found) && found is null, "an out parameter can come back null");
                int left = 1, right = 2;
                current.Swap(ref left, ref right);
                Check(left == 2 && right == 1, "ref parameters come back");
                current.items.RemoveAt(0);
                Check(current.items.Remove(potion) && current.items.Count == 0, "Remove and RemoveAt");

                // Dictionaries, nullable values, characters and enums outside the game's own assemblies.
                current.scores["kills"] = 12; current.scores["deaths"] = 1;
                Check(current.scores.Count == 2 && current.scores["kills"] == 12 && current.scores.ContainsKey("deaths"), "a dictionary is read and written");
                Check(current.scores.TryGetValue("kills", out int kills) && kills == 12 && !current.scores.TryGetValue("none", out _), "TryGetValue");
                Check(string.Join(",", current.scores.Keys.OrderBy(key => key)) == "deaths,kills" && current.scores.Values.Sum() == 13, "Keys and Values");
                Check(current.scores.Remove("deaths") && current.scores.Count == 1, "a dictionary entry is removed");
                Check(current.bonus is null, "a nullable starts empty");
                current.bonus = 5; current.grade = 'z'; current.team = LiveTeam.Blue;
                Check(current.bonus == 5 && current.grade == 'z' && current.team == LiveTeam.Blue, "nullable, character and enum fields");
                current.bonus = null;
                Check(current.bonus is null, "a nullable is cleared");
                Check(current.Compare(current.mode) == "Ordinal" && current.Compare(game.Box(StringComparison.OrdinalIgnoreCase)) == "OrdinalIgnoreCase", "a framework enum passes through");
                Check(current.Format(game.Box(5)) == "Int32:5" && current.Format(game.Box("hi")) == "String:hi" && current.Format(null!) == "null", "an Object parameter takes a boxed value");

                // Anything else is reached by name.
                Check(current.Dynamic().Get("Level").As<int>() == 90 && current.Dynamic().Call("Describe").As<string>() == "boss", "a property and a virtual method by name");
                Check(current.onHit.Dynamic().Call("Invoke").As<int>() == 41, "an existing delegate is invoked");
                var worldType = game.Dynamic.Type("Live.World");
                Check(worldType.Get("actors").Object!.Dynamic().Get("Count").As<int>() == 3, "a generic list's own property");
                worldType.Call("Reset");
                Check(game.Types.World.actors.Count == 3 && game.Types.World.current.health == 900, "a static method by name");
                var made = game.Dynamic.Type<LiveItem>().New("gem", 4).As<LiveItem>();
                Check(made.id == "gem" && made.count == 4, "construction by name returns a typed object");
                bool unknown = false;
                try { game.Dynamic.Type("Live.Nowhere").Get("x"); } catch (InvalidOperationException) { unknown = true; }
                Check(unknown, "an unknown type is a script error");

                // Unity objects are found through the engine.
                var players = game.FindObjects<LivePlayer>();
                Check(players.Count == 2 && players.Sum(player => player.coins) == 14, "FindObjects returns typed objects");
                Check(game.FindObject<LiveBoss>()!.rage == 7 && game.FindObject<LiveItem>() is null, "FindObject returns the first or null");

                // Releasing handles frees the game's table; paths resolve again afterwards.
                var before = game.Types.World.current;
                game.ReleaseHandles();
                bool expired = false;
                try { _ = before.health; } catch (InvalidOperationException) { expired = true; }
                Check(expired && !before.Exists() && game.Player.coins == 5, "released handles expire and paths still resolve");
                return "ok";
            }
        }
        """;

    [Fact]
    public async Task A_generated_helper_drives_the_real_game_side_runtime()
    {
        string directory = Path.Combine(Path.GetTempPath(), "LiveHelper-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var platform = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator).Select(file => (MetadataReference)MetadataReference.CreateFromFile(file)).ToArray();
            string gamePath = Path.Combine(directory, "LiveFixture.dll");
            var game = CSharpCompilation.Create("LiveFixture", [CSharpSyntaxTree.ParseText(GameSource)], platform, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)).Emit(gamePath);
            Assert.True(game.Success, string.Join("\n", game.Diagnostics));

            var metadata = await ManagedGameDiscovery.DiscoverAsync(gamePath);
            var plan = RuntimeHelperGenerator.Plan(metadata, "Live", gamePath, HelperRuntimeKind.UnityMono,
                [new() { RelativePath = "LiveFixture.dll", Sha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(gamePath))) }]);
            Assert.Contains("LocalPlayer", plan.Player!.Reason, StringComparison.OrdinalIgnoreCase);
            var build = await GameHelperGenerator.BuildAsync(plan, Path.Combine(directory, "out"));

            string scriptPath = Path.Combine(directory, "Probe.dll");
            var script = CSharpCompilation.Create("Probe", [CSharpSyntaxTree.ParseText(ScriptSource)],
                platform.Append(MetadataReference.CreateFromFile(typeof(ITrainerScriptApi).Assembly.Location)).Append(MetadataReference.CreateFromFile(build.DllPath)),
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable)).Emit(scriptPath);
            Assert.True(script.Success, string.Join("\n", script.Diagnostics.Where(item => item.Severity == DiagnosticSeverity.Error)));

            // Loaded from memory so the temporary folder can be removed afterwards. One context lets the script find the helper.
            var context = new AssemblyLoadContext("live-helper");
            Assembly Load(string path) { using var stream = new MemoryStream(File.ReadAllBytes(path)); return context.LoadFromStream(stream); }
            var fixture = Load(gamePath); Load(build.DllPath);
            var probe = Load(scriptPath).GetType("Probe")!.GetMethod("Run")!;
            // The game-side runtime compiles its own copy of the wire contracts, so it stays out of this project's references.
            var engine = Load(GameSideRuntime()).GetType("TrainerStudio.HelperRuntime.RuntimeReflectionEngine")!;

            // Everything from here runs on one thread, as it does on the game's update thread.
            var result = Task.Run(() =>
            {
                fixture.GetType("Live.World")!.GetMethod("Reset")!.Invoke(null, null);
                var api = new EngineApi(engine, plan.RuntimeCatalog!);
                try { return (string)probe.Invoke(null, [api])!; }
                catch (TargetInvocationException error) { return error.InnerException!.ToString(); }
            }).GetAwaiter().GetResult();
            Assert.Equal("ok", result);
        }
        finally { Directory.Delete(directory, true); }
    }

    [Fact]
    public async Task A_readable_sdk_offers_the_game_properties_as_properties()
    {
        string directory = Path.Combine(Path.GetTempPath(), "LiveHelper-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var platform = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator).Select(file => (MetadataReference)MetadataReference.CreateFromFile(file)).ToArray();
            string gamePath = Path.Combine(directory, "LiveFixture.dll");
            Assert.True(CSharpCompilation.Create("LiveFixture", [CSharpSyntaxTree.ParseText(GameSource)], platform, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)).Emit(gamePath).Success);
            var plan = RuntimeHelperGenerator.Plan(await ManagedGameDiscovery.DiscoverAsync(gamePath), "Live", gamePath, HelperRuntimeKind.UnityMono,
                [new() { RelativePath = "LiveFixture.dll", Sha256 = new string('a', 64) }], readableNames: true);
            var build = await GameHelperGenerator.BuildAsync(plan, Path.Combine(directory, "out"));
            var helper = Assembly.Load(File.ReadAllBytes(build.DllPath));
            var actor = helper.GetType("TrainerStudio.Generated.Live.Actor")!;
            // The accessor stays callable as a method; the property is the name the game's author gave it.
            Assert.NotNull(actor.GetMethod("GetLevel"));
            Assert.Equal(typeof(int), actor.GetProperty("Level")!.PropertyType);
            Assert.Null(actor.GetProperty("Level")!.SetMethod);
            Assert.NotNull(helper.GetType("TrainerStudio.Generated.Live.ActorStatics")!.GetProperty("MaxHealth"));
            Assert.NotNull(helper.GetType("TrainerStudio.Generated.Live.GameObjectExtensions")!.GetMethod("Dynamic"));
            Assert.NotNull(helper.GetType("TrainerStudio.Generated.Live.Game")!.GetMethod("FindObjects"));
        }
        finally { Directory.Delete(directory, true); }
    }

    private static string GameSideRuntime()
    {
        // tests/TrainerStudio.AppTests/bin/<configuration>/<framework>/
        var output = new DirectoryInfo(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar));
        string configuration = output.Parent!.Name;
        string path = Path.Combine(output.Parent.Parent!.Parent!.Parent!.Parent!.FullName, "src", "TrainerStudio.HelperRuntime", "bin", configuration, "net8.0", "TrainerStudio.HelperRuntime.dll");
        Assert.True(File.Exists(path), "The game-side runtime was not built: " + path);
        return path;
    }

    /// <summary>Carries each request to the game-side engine as JSON, the way the named pipe does, and reports failures as a script sees them.</summary>
    private sealed class EngineApi : ITrainerScriptApi
    {
        private readonly object engine;
        private readonly MethodInfo execute;
        private readonly Type requestType;
        private readonly Guid lease = Guid.NewGuid();
        public EngineApi(Type engineType, RuntimeBindingCatalog catalog)
        {
            execute = engineType.GetMethod("Execute")!;
            requestType = execute.GetParameters()[1].ParameterType;
            var catalogType = requestType.Assembly.GetType("TrainerStudio.Core.RuntimeBindingCatalog")!;
            var catalogs = Array.CreateInstance(catalogType, 1);
            catalogs.SetValue(JsonSerializer.Deserialize(JsonSerializer.Serialize(catalog, JsonDefaults.Options), catalogType, JsonDefaults.Options), 0);
            engine = Activator.CreateInstance(engineType, catalogs, null, null, null)!;
            engineType.GetMethod("BindCurrentThread")!.Invoke(engine, null);
        }
        public CancellationToken Cancellation => CancellationToken.None;
        public RuntimeMemberResult RuntimeMember(RuntimeMemberRequest request)
        {
            HelperRuntimeValidation.Validate(request);
            object wire = JsonSerializer.Deserialize(JsonSerializer.Serialize(request, JsonDefaults.Options), requestType, JsonDefaults.Options)!;
            object result;
            try { result = execute.Invoke(engine, [lease, wire, (Action)(() => { })])!; }
            catch (TargetInvocationException error) { throw new InvalidOperationException(error.GetBaseException().Message); }
            var reply = JsonSerializer.Deserialize<RuntimeMemberResult>(JsonSerializer.Serialize(result, result.GetType(), JsonDefaults.Options), JsonDefaults.Options)!;
            if (reply.Value is { } value) HelperRuntimeValidation.Validate(value);
            foreach (var item in reply.Items) HelperRuntimeValidation.Validate(item);
            return reply;
        }
        public ulong Resolve(AddressRecipe recipe) => throw new NotSupportedException();
        public T Read<T>(ulong address) where T : struct => throw new NotSupportedException();
        public void Write<T>(ulong address, T value) where T : struct => throw new NotSupportedException();
        public void Log(object? value) { }
        public void ReportState(string key, string label, string value, string? subject = null) { }
        public Task Delay(int milliseconds) => Task.CompletedTask;
    }
}
