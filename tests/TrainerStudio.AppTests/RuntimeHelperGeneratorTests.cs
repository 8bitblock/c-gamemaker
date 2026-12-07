using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using TrainerStudio.App.Services;
using TrainerStudio.Core;
using Xunit;

namespace TrainerStudio.AppTests;

public sealed class RuntimeHelperGeneratorTests : IDisposable
{
    private readonly string directory = Path.Combine(Path.GetTempPath(), "RuntimeHelperGenerator-" + Guid.NewGuid().ToString("N"));
    public RuntimeHelperGeneratorTests() => Directory.CreateDirectory(directory);
    public void Dispose() => Directory.Delete(directory, true);

    [Fact]
    public async Task GeneratedMethodsPreserveOverloadsEnumsReadonlyAndUnsupportedMemberIndex()
    {
        string path = Path.Combine(directory, "Game.dll");
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator).Select(file => MetadataReference.CreateFromFile(file));
        var result = CSharpCompilation.Create("Game", [CSharpSyntaxTree.ParseText("""
            namespace Game;
            public enum Mode : byte { Normal = 0, Hard = 2 }
            public class Entity { public int id; }
            public struct UnsupportedStructure { public int value; public int GetValue() => value; }
            public class GenericType<T> { public int field; public int Method() => field; }
            public class Player : Entity {
                public int health; public readonly int stableId; public string name; public Mode mode;
                public int get_Shield; public int Shield;
                public int Property { get; set; }
                public int Heal(int amount) => amount; public float Heal(float amount) => amount;
                public void Inventory(int[] items) {}
                public void Inventory(System.Collections.Generic.List<int> items) {}
                public void Inventory2() {}
                public void Unsupported(ref int value) { } public T Generic<T>(T value) => value;
                public async void AsyncVoid() { await System.Threading.Tasks.Task.Yield(); }
                public System.Collections.IEnumerator Coroutine() { yield return null; }
            }
            public static class World { public static Player controlled; public static System.Collections.Generic.List<Player> players; public static UnityEngine.Vector3 position; public static System.Func<int> Factory() => () => 1; }
            """), CSharpSyntaxTree.ParseText("namespace UnityEngine; public struct Vector3 { public float x, y, z; public static int Dimension = 3; }")], references, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)).Emit(path);
        Assert.True(result.Success, string.Join("\n", result.Diagnostics));
        var catalog = await ManagedGameDiscovery.DiscoverAsync(path);
        var plan = RuntimeHelperGenerator.Plan(catalog, "Fixture", path, HelperRuntimeKind.UnityMono,
            [new() { RelativePath = "Game.dll", Sha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))) }]);
        Assert.Equal(2, plan.RuntimeCatalog!.Members.Count(member => member.Name == "Heal"));
        Assert.DoesNotContain(plan.RuntimeCatalog.Members, member => member.Name is "Generic" or "AsyncVoid" or "Coroutine");
        // The attached native IL2CPP runtime binds the original catalog shape: no by-reference parameters, delegates or struct members.
        var narrow = RuntimeHelperGenerator.Plan(catalog, "Fixture", path, HelperRuntimeKind.UnityIl2Cpp,
            [new() { RelativePath = "Game.dll", Sha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))) }]);
        Assert.DoesNotContain(narrow.RuntimeCatalog!.Members, member => member.Name is "Unsupported" or "Factory" or ".ctor" or "Dimension" || member.Module == "TrainerStudio.Runtime");
        Assert.Contains("Unsupported argument", narrow.MemberIndexJson);
        Assert.Contains("Members on value-type declaring types", narrow.MemberIndexJson);
        Assert.Contains(plan.RuntimeCatalog.Members, member => member.Name == "Unsupported" && member.ParameterTypes.Single() == "System.Int32&");
        Assert.Contains(plan.RuntimeCatalog.Members, member => member.Name == "Factory" && member.ValueType == "System.Func`1<System.Int32>");
        Assert.Contains(plan.RuntimeCatalog.Members, member => member.Name == ".ctor" && member.DeclaringType == "Game.Player" && member.IsStatic && member.ValueType == "Game.Player");
        Assert.Equal(8, plan.RuntimeCatalog.Members.Count(member => member.Module == "TrainerStudio.Runtime" && member.DeclaringType == "TrainerStudio.Runtime.Intrinsics"));
        // The game is told which structs travel by value; Unity's vectors are always by value.
        Assert.Equal("Game.UnsupportedStructure", Assert.Single(plan.RuntimeCatalog.Members, member => member.DeclaringType == "TrainerStudio.Runtime.FlatStruct").Name);
        var index = JsonSerializer.Deserialize<List<RuntimeMemberIndex>>(plan.MemberIndexJson!, JsonDefaults.Options)!;
        Assert.Contains(index, member => member.Member == "AsyncVoid" && !member.Available && member.Reason.Contains("Asynchronous"));
        Assert.Contains(index, member => member.Member == "Coroutine" && !member.Available && member.Reason.Contains("coroutine"));
        Assert.All(index, member => { Assert.Equal("Game.dll", member.Module); Assert.NotEqual(0, member.MetadataToken); Assert.NotEmpty(member.Kind); });
        Assert.Contains(index, member => member.Type == "Game.Mode" && member.Member == "Hard" && member.Available && member.Reason == "Compile-time enum value");
        Assert.Contains(index, member => member.Type == "Game.GenericType`1" && member.Member == "field" && !member.Available && member.Reason.Contains("Generic declaring"));
        Assert.Contains(index, member => member.Type == "Game.UnsupportedStructure" && member.Member == "GetValue" && !member.Available && member.Reason.Contains("passed by value"));
        Assert.Contains(index, member => member.Member == "Unsupported" && member.HelperSignature == "void game.Player.Unsupported(ref int arg0)");
        Assert.Contains(index, member => member.Type == "Game.Player" && member.Member == ".ctor" && member.HelperSignature == "FixturePlayer game.Types.Player.New()");
        Assert.Contains(index, member => member.Type.Contains('<') && !member.Available && member.Reason.Contains("Compiler-generated"));
        Assert.Contains(index, member => member.Member == "get_Property" && member.HelperSignature == "int game.Player.get_Property2()");
        Assert.Contains(index, member => member.Member == "Shield" && member.HelperSignature == "int game.Player.Shield2 { get; set; }" && member.HelperName == "Shield2");
        Assert.Contains(index, member => member.Type == "UnityEngine.Vector3" && member.Member == "x" && member.Available && member.HelperSignature == "float GameVector3.X { get; init; }" && member.HelperName == "X");
        Assert.Contains(index, member => member.Type == "UnityEngine.Vector3" && member.Member == "Dimension" && member.Available && member.HelperSignature == "int game.Types.Vector3.Dimension { get; set; }");
        Assert.Contains(index, member => member.Member == "id" && member.HelperSignature == "int ((FixtureEntity)game.Player).id { get; set; }");
        Assert.Contains(index, member => member.Member == "stableId" && member.HelperSignature == "int game.Player.stableId { get; }");
        Assert.Contains(index, member => member.Member == "players" && member.Kind == "Collection" && member.HelperSignature == "GameCollection<FixturePlayer> game.Types.World.players { get; set; }");
        Assert.Contains(index, member => member.Member == "value" && member.Available && member.HelperSignature == "int FixtureUnsupportedStructure.value { get; init; }");
        var collapsed = index.Where(member => member.Member == "Inventory").ToArray();
        Assert.Equal(new[] { "void game.Player.Inventory(GameCollection<int> arg0)", "void game.Player.Inventory3(GameCollection<int> arg0)" },
            collapsed.Select(row => row.HelperSignature));
        Assert.Equal("Inventory3", collapsed[1].HelperName);
        Assert.Contains("// Log(game.Player.health);", plan.StarterOverride);
        var build = await GameHelperGenerator.BuildAsync(plan, Path.Combine(directory, "out"));
        var assembly = Assembly.Load(File.ReadAllBytes(build.DllPath));
        var api = new RuntimeApi(plan.RuntimeCatalog);
        object game = Activator.CreateInstance(assembly.GetType("FixtureGame")!, api)!;
        object player = game.GetType().GetProperty("Player")!.GetValue(game)!;
        Assert.NotNull(player.GetType().GetProperty("Shield2"));
        Assert.Equal(typeof(float), assembly.GetType("GameVector3")!.GetProperty("X")!.PropertyType);
        Assert.Empty(api.Requests);
        Assert.Equal(7, player.GetType().GetMethod("Heal", [typeof(int)])!.Invoke(player, [7]));
        Assert.Equal(2.5f, player.GetType().GetMethod("Heal", [typeof(float)])!.Invoke(player, [2.5f]));
        Assert.Equal(new[] { "System.Int32", "System.Single" }, api.Requests.Select(request => api.Catalog.Members.Single(member => member.Id == request.MemberId).ParameterTypes.Single()));
        api.Requests.Clear();
        foreach (string alias in new[] { "Inventory", "Inventory3" }) player.GetType().GetMethod(alias)!.Invoke(player, [null]);
        Assert.Equal(new[] { "System.Int32[]", "System.Collections.Generic.List`1<System.Int32>" },
            api.Requests.Select(request => api.Catalog.Members.Single(member => member.Id == request.MemberId).ParameterTypes.Single()));
        Assert.Null(player.GetType().GetProperty("stableId")!.SetMethod);
        Assert.NotNull(player.GetType().GetProperty("id"));
        Assert.True(player.GetType().GetProperty("mode")!.PropertyType.IsEnum);
        Assert.NotNull(player.GetType().GetProperty("Property"));
        Assert.NotNull(player.GetType().GetMethod("get_Property2"));
        Assert.Null(player.GetType().GetMethod("After"));
        Assert.Null(player.GetType().GetMethod("ClearAfter"));
        Assert.DoesNotMatch(@"(?m)^\s*Log\(", File.ReadAllText(build.ExamplePath));
        Assert.True(File.Exists(Path.Combine(build.Directory, "members.json")));
    }

    [Fact]
    public async Task FrameworkHelperKeepsAfterOverridesExplicitTypedAndBoundToStablePaths()
    {
        string path = Path.Combine(directory, "Terraria.exe");
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator).Select(file => MetadataReference.CreateFromFile(file));
        var result = CSharpCompilation.Create("Terraria", [CSharpSyntaxTree.ParseText("""
            namespace Terraria;
            public class Entity {
                public int blockRange; public readonly int stableId;
                public static int tileRangeX = 5, tileRangeY = 3;
                public static readonly int fixedRange = 7;
                public static string label;
                public void ResetEffects() { } public void ResetEffects(int value) { }
                public int ReadEffects() => 0; public static void ResetStatic() { }
            }
            public class Player : Entity {
                public int health; public int After;
                public void ClearAfter() { } public void Heal() { }
            }
            public static class Main { public static Player[] player; public static int myPlayer; }
            """)], references, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)).Emit(path);
        Assert.True(result.Success, string.Join("\n", result.Diagnostics));
        var metadata = await ManagedGameDiscovery.DiscoverAsync(path);
        // Only generation is exercised here. The real runtime verifies actual file bytes before loading after attachment.
        var plan = RuntimeHelperGenerator.Plan(metadata, "Framework", path, HelperRuntimeKind.ClrFramework,
            [new() { RelativePath = "Terraria.exe", Sha256 = "960a03bff6050cf7be16dfc1a7b19e10fc2c4f8f835a6a3b135a50dd9e6ba2f3" }]);
        var build = await GameHelperGenerator.BuildAsync(plan, Path.Combine(directory, "framework-out"));
        var assembly = Assembly.Load(File.ReadAllBytes(build.DllPath));
        var api = new HookApi();
        object game = Activator.CreateInstance(assembly.GetType("FrameworkGame")!, api)!;
        object player = game.GetType().GetProperty("Player")!.GetValue(game)!;
        Type proxy = player.GetType();
        Assert.Empty(api.Requests);
        Assert.NotNull(proxy.GetProperty("After2"));
        Assert.NotNull(proxy.GetMethod("ClearAfter2"));

        proxy.GetProperty("blockRange")!.SetValue(player, 3);
        Assert.Equal(RuntimeMemberOperation.WriteField, api.Requests.Single().Operation);
        Assert.Empty(api.Requests.Single().HookMemberId);
        api.Requests.Clear();

        object after = proxy.GetMethod("After", [typeof(string)])!.Invoke(player, ["ResetEffects"])!;
        Assert.Equal(proxy, after.GetType());
        Assert.Empty(api.Requests);
        proxy.GetProperty("blockRange")!.SetValue(after, 15);
        var set = Assert.Single(api.Requests);
        Assert.Equal(RuntimeMemberOperation.SetAfterMethod, set.Operation);
        Assert.Equal("15", Assert.Single(set.Arguments).Text);
        Assert.Equal("ResetEffects", plan.RuntimeCatalog!.Members.Single(member => member.Id == set.HookMemberId).Name);
        Assert.Empty(plan.RuntimeCatalog.Members.Single(member => member.Id == set.HookMemberId).ParameterTypes);
        Assert.Equal("Terraria.Entity", plan.RuntimeCatalog.Members.Single(member => member.Id == set.MemberId).DeclaringType);
        Assert.Equal("blockRange", plan.RuntimeCatalog.Members.Single(member => member.Id == set.MemberId).Name);
        Assert.Equal(2, set.Target!.Path.Count);
        Assert.Empty(set.Target.Handle);

        proxy.GetMethod("ClearAfter", [typeof(string), typeof(string)])!.Invoke(player, ["ResetEffects", "blockRange"]);
        var clear = api.Requests.Last();
        Assert.Equal(RuntimeMemberOperation.ClearAfterMethod, clear.Operation);
        Assert.Equal(set.MemberId, clear.MemberId); Assert.Equal(set.HookMemberId, clear.HookMemberId);
        Assert.Empty(clear.Arguments); Assert.Same(set.Target, clear.Target);

        int before = api.Requests.Count;
        foreach (string invalid in new[] { "ReadEffects", "ResetStatic", "missing" })
            Assert.IsType<ArgumentException>(Assert.Throws<TargetInvocationException>(() => proxy.GetMethod("After", [typeof(string)])!.Invoke(player, [invalid])).InnerException);
        Assert.IsType<ArgumentException>(Assert.Throws<TargetInvocationException>(() => proxy.GetMethod("ClearAfter", [typeof(string), typeof(string)])!.Invoke(player, ["ResetEffects", "stableId"])).InnerException);
        object leased = proxy.GetConstructor(BindingFlags.NonPublic | BindingFlags.Instance, null,
            [typeof(ITrainerScriptApi), typeof(RuntimeTarget), typeof(string)], null)!.Invoke([api, new RuntimeTarget { Handle = "temporary" }, ""]);
        Assert.IsType<InvalidOperationException>(Assert.Throws<TargetInvocationException>(() => proxy.GetMethod("After", [typeof(string)])!.Invoke(leased, ["ResetEffects"])).InnerException);
        Assert.Equal(before, api.Requests.Count);

        // Creating an After proxy does not change the original proxy's ordinary setter semantics.
        proxy.GetProperty("blockRange")!.SetValue(player, 4);
        Assert.Equal(RuntimeMemberOperation.WriteField, api.Requests.Last().Operation);

        // Static aliases on the inherited instance facade remain ordinary static
        // operations until assigned through a stable instance's After proxy.
        Assert.Null(proxy.GetProperty("fixedRange"));
        Assert.Null(proxy.GetProperty("label"));
        foreach (var (fieldName, value) in new[] { ("tileRangeX", 20), ("tileRangeY", 18) })
        {
            var field = proxy.GetProperty(fieldName)!;
            field.SetValue(player, value);
            var direct = api.Requests.Last();
            Assert.Equal(RuntimeMemberOperation.WriteField, direct.Operation);
            Assert.Null(direct.Target); Assert.Empty(direct.HookMemberId);
            Assert.True(plan.RuntimeCatalog.Members.Single(member => member.Id == direct.MemberId).IsStatic);

            Assert.Equal(0, field.GetValue(after));
            var read = api.Requests.Last();
            Assert.Equal(RuntimeMemberOperation.ReadField, read.Operation);
            Assert.Null(read.Target); Assert.Empty(read.HookMemberId);

            field.SetValue(after, value);
            var persistent = api.Requests.Last();
            Assert.Equal(RuntimeMemberOperation.SetAfterMethod, persistent.Operation);
            Assert.Equal(direct.MemberId, persistent.MemberId);
            Assert.Equal(set.HookMemberId, persistent.HookMemberId);
            Assert.Same(set.Target, persistent.Target);
            Assert.Equal(value.ToString(), Assert.Single(persistent.Arguments).Text);

            proxy.GetMethod("ClearAfter", [typeof(string), typeof(string)])!.Invoke(player, ["ResetEffects", fieldName]);
            var clearStatic = api.Requests.Last();
            Assert.Equal(RuntimeMemberOperation.ClearAfterMethod, clearStatic.Operation);
            Assert.Equal(direct.MemberId, clearStatic.MemberId);
            Assert.Equal(set.HookMemberId, clearStatic.HookMemberId);
            Assert.Same(set.Target, clearStatic.Target);
        }

        object roots = game.GetType().GetProperty("Types")!.GetValue(game)!;
        object staticEntity = roots.GetType().GetProperty("Entity")!.GetValue(roots)!;
        staticEntity.GetType().GetProperty("tileRangeX")!.SetValue(staticEntity, 5);
        Assert.Equal(RuntimeMemberOperation.WriteField, api.Requests.Last().Operation);
        Assert.Null(api.Requests.Last().Target);
        Assert.NotNull(staticEntity.GetType().GetProperty("fixedRange"));
    }

    [Fact]
    public void MemberIndexKeepsModuleIdentityForRepeatedTypeNamesAndReportsAmbiguousReferences()
    {
        var field = new ManagedCatalogField("health", "health", "System.Int32", false, false, false, false, "") { MetadataToken = 0x04000001 };
        var first = new ManagedCatalogType("First", "First.dll", "Shared.Player", "System.Object", false, false, false, [field], [], []);
        var second = first with { Assembly = "Second", Module = "Second.dll" };
        var root = new ManagedCatalogType("Root", "Root.dll", "Game.World", "System.Object", false, false, false,
            [new("unknownPlayer", "unknownPlayer", "Shared.Player", true, false, false, false, "") { MetadataToken = 0x04000002 }], [], []);
        var catalog = new ManagedGameCatalog([], [first, second, root], [], [], false);
        var plan = RuntimeHelperGenerator.Plan(catalog, "Fixture", Path.Combine(directory, "Root.dll"), HelperRuntimeKind.UnityMono,
            [new() { RelativePath = "Root.dll", Sha256 = new string('a', 64) }]);
        var index = JsonSerializer.Deserialize<List<RuntimeMemberIndex>>(plan.MemberIndexJson!, JsonDefaults.Options)!;
        var identicalNames = index.Where(member => member.Type == "Shared.Player" && member.Member == "health").ToArray();
        Assert.Equal(new[] { "First.dll", "Second.dll" }, identicalNames.Select(member => member.Module));
        Assert.All(identicalNames, member => Assert.Equal(0x04000001, member.MetadataToken));
        // Which of the two types the field holds is only known in the game: it is a plain object the script narrows with As<T>().
        Assert.Contains(index, member => member.Module == "Root.dll" && member.Member == "unknownPlayer" && member.HelperSignature == "GameObject game.Types.World.unknownPlayer { get; set; }");
        var narrow = RuntimeHelperGenerator.Plan(catalog, "Fixture", Path.Combine(directory, "Root.dll"), HelperRuntimeKind.UnityIl2Cpp,
            [new() { RelativePath = "Root.dll", Sha256 = new string('a', 64) }]);
        Assert.Contains(JsonSerializer.Deserialize<List<RuntimeMemberIndex>>(narrow.MemberIndexJson!, JsonDefaults.Options)!, member => member.Module == "Root.dll" && member.Member == "unknownPlayer" && !member.Available);
        Assert.DoesNotContain(narrow.RuntimeCatalog!.Members, member => member.Name == "unknownPlayer");
    }

    [Fact]
    public void ObfuscatedMetadataIsIndexedWithoutBreakingOtherRuntimeBindings()
    {
        ManagedCatalogField Field(string name, string type, int token) => new(name, name, type, true, false, false, false, "") { MetadataToken = token };
        var game = new ManagedCatalogType("Game", "Game.dll", "Flight", "System.Object", false, false, false,
            [Field("altitude", "System.Double", 0x04000001), Field("\u001e", "System.Int32", 0x04000002), Field("hidden", "A.\u0003", 0x04000003)], [], []);
        var hidden = game with { FullName = "A.\u0003", Fields = [Field("speed", "System.Single", 0x04000004)] };
        var catalog = new ManagedGameCatalog([new("Game", "Game.dll", Path.Combine(directory, "Game.dll"), 4)], [game, hidden], [], [], false);
        var plan = RuntimeHelperGenerator.Plan(catalog, "Fixture", Path.Combine(directory, "Game.exe"), HelperRuntimeKind.UnityMono,
            [new() { RelativePath = "Game.dll", Sha256 = new string('a', 64) }]);
        Assert.Equal("altitude", Assert.Single(plan.RuntimeCatalog!.Members, member => member.Module != "TrainerStudio.Runtime").Name);
        var index = JsonSerializer.Deserialize<List<RuntimeMemberIndex>>(plan.MemberIndexJson!, JsonDefaults.Options)!;
        Assert.Equal(3, index.Count(entry => !entry.Available && entry.Reason.Contains("Metadata signature")));
        Assert.Contains(index, entry => entry.Member == "altitude" && entry.Available && entry.HelperSignature is not null);
    }

    [Fact]
    public void LargeGamesKeepTheirOwnModulesWithinTheRuntimeModuleLimit()
    {
        ManagedCatalogType State(string module, int fields) => new(Path.GetFileNameWithoutExtension(module), module, Path.GetFileNameWithoutExtension(module) + ".State", "System.Object", false, false, false,
            Enumerable.Range(0, fields).Select(i => new ManagedCatalogField("value" + i, "value" + i, "System.Int32", true, false, false, false, "") { MetadataToken = 0x04000001 + i }).ToArray(), [], []);
        var libraries = Enumerable.Range(0, 130).Select(i => $"Lib{i:000}.dll").ToArray();
        var types = libraries.Select(module => State(module, 1)).Append(State("Assembly-CSharp.dll", 3)).Append(State("UnityEngine.CoreModule.dll", 8))
            .Append(new ManagedCatalogType("Constants", "Constants.dll", "Constants.Mode", "System.Enum", true, true, false,
                [new("value__", "value__", "System.Int32", false, false, false, false, "") { MetadataToken = 0x04000001 }], [], [])).ToArray();
        var catalog = new ManagedGameCatalog(types.Select(type => new ManagedCatalogAssembly(type.Assembly, type.Module, Path.Combine(directory, type.Module), 1)).ToArray(), types, [], [], false);
        RuntimeModuleIdentity Module(string path) => new() { RelativePath = path, Sha256 = new string('a', 64) };
        var offered = new[] { "Game.exe", "UnityPlayer.dll" }.Concat(types.Select(type => "Game_Data/Managed/" + type.Module)).Select(Module).ToArray();
        Assert.True(offered.Length > 128);

        var plan = RuntimeHelperGenerator.Plan(catalog, "Fixture", Path.Combine(directory, "Game.exe"), HelperRuntimeKind.UnityMono, offered);
        var modules = plan.RuntimeCatalog!.Modules.Select(module => module.RelativePath).ToArray();
        Assert.Equal(128, modules.Length);
        Assert.Contains("Game.exe", modules); Assert.Contains("UnityPlayer.dll", modules);
        Assert.Contains("Game_Data/Managed/Assembly-CSharp.dll", modules); Assert.Contains("Game_Data/Managed/Lib124.dll", modules);
        // Engine libraries and modules without bindable members are left out before the game's own code.
        Assert.DoesNotContain("Game_Data/Managed/UnityEngine.CoreModule.dll", modules); Assert.DoesNotContain("Game_Data/Managed/Constants.dll", modules);
        Assert.DoesNotContain("Game_Data/Managed/Lib125.dll", modules);
        Assert.All(plan.RuntimeCatalog.Members.Where(member => member.Module != "TrainerStudio.Runtime"), member => Assert.Contains("Game_Data/Managed/" + member.Module, modules));
        var index = JsonSerializer.Deserialize<List<RuntimeMemberIndex>>(plan.MemberIndexJson!, JsonDefaults.Options)!;
        Assert.Contains(index, member => member.Module == "Lib129.dll" && !member.Available && member.Reason.Contains("at most 128"));
        Assert.Contains(plan.Notes, note => note.Contains("were left out", StringComparison.Ordinal));

        var anchors = Enumerable.Range(0, 129).Select(i => Module($"native{i}.dll")).ToArray();
        var error = Assert.Throws<InvalidOperationException>(() => RuntimeHelperGenerator.Plan(catalog, "Fixture", Path.Combine(directory, "Game.exe"), HelperRuntimeKind.UnityMono, anchors));
        Assert.Contains("at most 128", error.Message);
    }

    [Fact]
    public async Task KnownLocalPlayerPathThroughAListSlotBecomesThePlayerAlias()
    {
        ManagedCatalogField Field(string name, string type, bool isStatic = false, int token = 0x04000001) => new(name, name, type, isStatic, false, false, false, "") { MetadataToken = token };
        ManagedCatalogType Type(string name, string baseType, params ManagedCatalogField[] fields) => new("RoR2", "RoR2.dll", name, baseType, false, false, false, fields, [], []);
        ManagedGameCatalog Catalog(string bodyType) => new([new("RoR2", "RoR2.dll", Path.Combine(directory, "RoR2.dll"), 4)],
        [
            Type("RoR2.LocalUserManager", "System.Object", Field("localUsersList", "System.Collections.Generic.List`1<RoR2.LocalUser>", isStatic: true)),
            Type("RoR2.LocalUser", "System.Object", Field("<cachedBody>k__BackingField", bodyType, token: 0x04000002)),
            Type("RoR2.CharacterBody", "UnityEngine.MonoBehaviour", Field("baseMoveSpeed", "System.Single", token: 0x04000003), Field("<healthComponent>k__BackingField", "RoR2.HealthComponent", token: 0x04000004)),
            Type("RoR2.HealthComponent", "UnityEngine.MonoBehaviour", Field("health", "System.Single", token: 0x04000005)),
        ], [], [], false);
        RuntimeModuleIdentity[] modules = [new() { RelativePath = "Risk of Rain 2_Data/Managed/RoR2.dll", Sha256 = new string('a', 64) }];

        var plan = RuntimeHelperGenerator.Plan(Catalog("RoR2.CharacterBody"), "Risk of Rain 2", Path.Combine(directory, "Risk of Rain 2.exe"), HelperRuntimeKind.UnityMono, modules);
        Assert.Equal("RoR2.CharacterBody", plan.Player!.PlayerType);
        Assert.Equal(new GameHelperPlayerHop(0, "RoR2.dll", "RoR2.LocalUser", "<cachedBody>k__BackingField"), plan.Player.Hop);
        Assert.Equal(2, plan.PlayerValueCount);
        Assert.Contains(plan.Notes, note => note.Contains("known Risk of Rain 2 path", StringComparison.Ordinal));
        Assert.Contains("var me = game.Player; // LocalUserManager.localUsersList[0].cachedBody", plan.StarterOverride);
        var build = await GameHelperGenerator.BuildAsync(plan, Path.Combine(directory, "ror2"));
        var api = new RuntimeApi(plan.RuntimeCatalog!);
        object game = Activator.CreateInstance(Assembly.Load(File.ReadAllBytes(build.DllPath)).GetType("RiskOfRain2Game")!, api)!;
        object player = game.GetType().GetProperty("Player")!.GetValue(game)!;
        player.GetType().GetProperty("baseMoveSpeed")!.SetValue(player, 7f);
        // Resolved anew on the game thread: the static list, its first slot, then that local user's current body.
        var path = Assert.Single(api.Requests).Target!.Path;
        string Id(string type, string name) => plan.RuntimeCatalog!.Members.Single(member => member.DeclaringType == type && member.Name == name).Id;
        Assert.Equal(Id("RoR2.LocalUserManager", "localUsersList"), path[0].MemberId);
        Assert.Equal(0, path[1].Index);
        Assert.Equal(Id("RoR2.LocalUser", "<cachedBody>k__BackingField"), path[2].MemberId);
        Assert.Equal(3, path.Count);

        // A different shape is never guessed into a player alias.
        var other = RuntimeHelperGenerator.Plan(Catalog("RoR2.HealthComponent"), "Risk of Rain 2", Path.Combine(directory, "Risk of Rain 2.exe"), HelperRuntimeKind.UnityMono, modules);
        Assert.Null(other.Player); Assert.Equal(0, other.PlayerValueCount);
        Assert.DoesNotContain("game.Player", other.StarterOverride);
    }

    private sealed class RuntimeApi(RuntimeBindingCatalog catalog) : ITrainerScriptApi
    {
        public RuntimeBindingCatalog Catalog => catalog;
        public List<RuntimeMemberRequest> Requests { get; } = [];
        public CancellationToken Cancellation => CancellationToken.None;
        public RuntimeMemberResult RuntimeMember(RuntimeMemberRequest request)
        {
            HelperRuntimeValidation.Validate(request); Requests.Add(request);
            Assert.Equal(catalog.BindingId, request.BindingId); Assert.NotEmpty(request.Target!.Path);
            return new() { Success = true, Value = request.Arguments.Single() };
        }
        public ulong Resolve(AddressRecipe recipe) => throw new NotSupportedException();
        public T Read<T>(ulong address) where T : struct => throw new NotSupportedException();
        public void Write<T>(ulong address, T value) where T : struct => throw new NotSupportedException();
        public void Log(object? value) { }
        public void ReportState(string key, string label, string value, string? subject = null) { }
        public Task Delay(int milliseconds) => Task.CompletedTask;
    }

    private sealed class HookApi : ITrainerScriptApi
    {
        public List<RuntimeMemberRequest> Requests { get; } = [];
        public CancellationToken Cancellation => CancellationToken.None;
        public RuntimeMemberResult RuntimeMember(RuntimeMemberRequest request)
        {
            HelperRuntimeValidation.Validate(request); Requests.Add(request);
            return new() { Success = true, Value = RuntimeValue.From(0) };
        }
        public ulong Resolve(AddressRecipe recipe) => throw new NotSupportedException();
        public T Read<T>(ulong address) where T : struct => throw new NotSupportedException();
        public void Write<T>(ulong address, T value) where T : struct => throw new NotSupportedException();
        public void Log(object? value) { }
        public void ReportState(string key, string label, string value, string? subject = null) { }
        public Task Delay(int milliseconds) => Task.CompletedTask;
    }
}
