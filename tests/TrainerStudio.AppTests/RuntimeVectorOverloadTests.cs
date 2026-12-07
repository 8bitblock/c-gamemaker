using System.IO;
using System.Reflection;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using TrainerStudio.App.Services;
using TrainerStudio.Core;
using Xunit;

namespace TrainerStudio.AppTests;

public sealed class RuntimeVectorOverloadTests
{
    [Fact]
    public async Task DistinctVectorAndQuaternionOverloadsKeepTheirTypesAndComponents()
    {
        string directory = Path.Combine(Path.GetTempPath(), "RuntimeVectors-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            string path = Path.Combine(directory, "Game.dll");
            var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
                .Select(file => MetadataReference.CreateFromFile(file));
            var result = CSharpCompilation.Create("Game", [CSharpSyntaxTree.ParseText("""
                namespace UnityEngine { public struct Vector2 {} public struct Vector4 {} public struct Quaternion {} }
                namespace Microsoft.Xna.Framework { public struct Vector2 {} }
                namespace Game {
                    public static class World {
                        public static UnityEngine.Vector2 Echo(UnityEngine.Vector2 value) => value;
                        public static Microsoft.Xna.Framework.Vector2 Echo(Microsoft.Xna.Framework.Vector2 value) => value;
                        public static UnityEngine.Vector4 Echo(UnityEngine.Vector4 value) => value;
                        public static UnityEngine.Quaternion Echo(UnityEngine.Quaternion value) => value;
                    }
                }
                """)], references, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)).Emit(path);
            Assert.True(result.Success, string.Join("\n", result.Diagnostics));
            var metadata = await ManagedGameDiscovery.DiscoverAsync(path);
            var plan = RuntimeHelperGenerator.Plan(metadata, "Vectors", path, HelperRuntimeKind.UnityMono,
                [new() { RelativePath = "Game.dll", Sha256 = new string('a', 64) }]);
            var build = await GameHelperGenerator.BuildAsync(plan, Path.Combine(directory, "out"));
            var assembly = Assembly.Load(File.ReadAllBytes(build.DllPath));
            var api = new EchoApi();
            object game = Activator.CreateInstance(assembly.GetType("VectorsGame")!, api)!;
            object types = game.GetType().GetProperty("Types")!.GetValue(game)!;
            object world = types.GetType().GetProperty("World")!.GetValue(types)!;
            var overloads = world.GetType().GetMethods().Where(method => method.Name == "Echo").ToArray();
            Assert.Equal(4, overloads.Length);
            foreach (var (generated, original, components) in new[] {
                ("GameVector2", "UnityEngine.Vector2", new[] { "x", "y" }),
                ("GameXnaVector2", "Microsoft.Xna.Framework.Vector2", new[] { "X", "Y" }),
                ("GameVector4", "UnityEngine.Vector4", new[] { "x", "y", "z", "w" }),
                ("GameQuaternion", "UnityEngine.Quaternion", new[] { "x", "y", "z", "w" }) })
            {
                var type = assembly.GetType(generated)!;
                object value = Activator.CreateInstance(type, components.Select((_, i) => (object)(i + 1.25f)).ToArray())!;
                var method = world.GetType().GetMethod("Echo", [type])!;
                Assert.Equal(type, method.ReturnType);
                Assert.Equal(value, method.Invoke(world, [value]));
                Assert.Equal(original, api.LastValue!.TypeName);
                Assert.Equal(components, api.LastValue.Components.Keys);
            }
        }
        finally { Directory.Delete(directory, true); }
    }

    [Fact]
    public async Task SmallScalarStructsRoundTripByFieldNameAndWiderStructsStayUnavailable()
    {
        string directory = Path.Combine(Path.GetTempPath(), "RuntimeStructs-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            string path = Path.Combine(directory, "Game.dll");
            var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
                .Select(file => MetadataReference.CreateFromFile(file));
            var result = CSharpCompilation.Create("Game", [CSharpSyntaxTree.ParseText("""
                namespace Game {
                    public struct ObjectId { public const uint kInvalidData = 4294967295; public uint data; }
                    public struct Placement { public float x; public float y; public bool valid; }
                    public struct Wide { public int a, b, c, d, e; }
                    public struct Named { public string text; }
                    public static class World {
                        public static ObjectId Echo(ObjectId value) => value;
                        public static Placement Echo(Placement value) => value;
                        public static Wide Echo(Wide value) => value;
                        public static Named Echo(Named value) => value;
                    }
                }
                """)], references, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)).Emit(path);
            Assert.True(result.Success, string.Join("\n", result.Diagnostics));
            var metadata = await ManagedGameDiscovery.DiscoverAsync(path);
            var plan = RuntimeHelperGenerator.Plan(metadata, "Structs", path, HelperRuntimeKind.UnityMono,
                [new() { RelativePath = "Game.dll", Sha256 = new string('a', 64) }]);
            var index = System.Text.Json.JsonSerializer.Deserialize<List<RuntimeMemberIndex>>(plan.MemberIndexJson!, JsonDefaults.Options)!;
            // Small scalar structs travel by value. The managed runtimes lease the wider ones as copies; the native IL2CPP runtime does not.
            Assert.Equal(4, index.Count(member => member.Member == "Echo" && member.Available));
            Assert.Equal(new[] { "Game.ObjectId", "Game.Placement" }, plan.RuntimeCatalog!.Members.Where(member => member.DeclaringType == "TrainerStudio.Runtime.FlatStruct").Select(member => member.Name).Order());
            Assert.Contains(index, member => member.Member == "kInvalidData" && member.Available && member.HelperSignature == "uint game.Types.ObjectId.kInvalidData { get; }");
            var narrow = System.Text.Json.JsonSerializer.Deserialize<List<RuntimeMemberIndex>>(RuntimeHelperGenerator.Plan(metadata, "Structs", path, HelperRuntimeKind.UnityIl2Cpp,
                [new() { RelativePath = "Game.dll", Sha256 = new string('a', 64) }]).MemberIndexJson!, JsonDefaults.Options)!;
            Assert.Equal(2, narrow.Count(member => member.Member == "Echo" && member.Available));
            Assert.Equal(2, narrow.Count(member => member.Member == "Echo" && !member.Available));
            var build = await GameHelperGenerator.BuildAsync(plan, Path.Combine(directory, "out"));
            var assembly = Assembly.Load(File.ReadAllBytes(build.DllPath));
            var api = new EchoApi();
            object game = Activator.CreateInstance(assembly.GetType("StructsGame")!, api)!;
            object types = game.GetType().GetProperty("Types")!.GetValue(game)!;
            object world = types.GetType().GetProperty("World")!.GetValue(types)!;
            foreach (var (generated, original, arguments, components) in new[] {
                ("StructsObjectId", "Game.ObjectId", new object[] { uint.MaxValue }, new Dictionary<string, string> { ["data"] = "4294967295" }),
                ("StructsPlacement", "Game.Placement", new object[] { 1.25f, -2f, true }, new Dictionary<string, string> { ["x"] = "1.25", ["y"] = "-2", ["valid"] = "true" }) })
            {
                var type = assembly.GetType(generated)!;
                object value = Activator.CreateInstance(type, arguments)!;
                var method = world.GetType().GetMethod("Echo", [type])!;
                Assert.Equal(type, method.ReturnType);
                Assert.Equal(value, method.Invoke(world, [value]));
                Assert.Equal(original, api.LastValue!.TypeName);
                Assert.Equal(components, api.LastValue.Components);
            }
        }
        finally { Directory.Delete(directory, true); }
    }

    [Fact]
    public void Il2CppSerializerIdentityConflictsAreExplainedInsteadOfAdvertisedAsCallable()
    {
        var serializer = new ManagedCatalogType("Newtonsoft.Json", "Newtonsoft.Json.dll", "Newtonsoft.Json.Token", "System.Object", false, false, false,
            [new("size", "size", "System.Int32", false, false, false, false, "")], [], [])
        {
            MethodSignatures = [new("Count", "System.Int32", [], false, false, 0x06000001, "")]
        };
        var world = new ManagedCatalogType("Game", "Game.dll", "Game.World", "System.Object", false, false, false, [], [], [])
        {
            MethodSignatures = [new("Parse", "System.String", ["Newtonsoft.Json.Token"], true, false, 0x06000002, "")]
        };
        var metadata = new ManagedGameCatalog([], [serializer, world], [], [], false);
        var plan = RuntimeHelperGenerator.Plan(metadata, "Conflict", "Game.exe", HelperRuntimeKind.UnityIl2Cpp,
            [new() { RelativePath = "GameAssembly.dll", Sha256 = new string('a', 64) }]);
        Assert.Empty(plan.RuntimeCatalog!.Members);
        var index = System.Text.Json.JsonSerializer.Deserialize<List<RuntimeMemberIndex>>(plan.MemberIndexJson!, JsonDefaults.Options)!;
        Assert.All(index, member => Assert.False(member.Available));
        Assert.All(index.Where(member => member.Module == "Newtonsoft.Json.dll"), member => Assert.Contains("identity conflicts", member.Reason));
        var mono = RuntimeHelperGenerator.Plan(metadata, "Conflict", "Game.exe", HelperRuntimeKind.UnityMono,
            [new() { RelativePath = "Game.dll", Sha256 = new string('a', 64) }]);
        Assert.Equal(3, mono.RuntimeCatalog!.Members.Count(member => member.Module != "TrainerStudio.Runtime"));
    }

    private sealed class EchoApi : ITrainerScriptApi
    {
        public RuntimeValue? LastValue { get; private set; }
        public CancellationToken Cancellation => CancellationToken.None;
        public RuntimeMemberResult RuntimeMember(RuntimeMemberRequest request)
        {
            HelperRuntimeValidation.Validate(request);
            LastValue = request.Arguments.Single();
            return new() { Success = true, Value = LastValue };
        }
        public ulong Resolve(AddressRecipe recipe) => throw new NotSupportedException();
        public T Read<T>(ulong address) where T : struct => throw new NotSupportedException();
        public void Write<T>(ulong address, T value) where T : struct => throw new NotSupportedException();
        public void Log(object? value) { }
        public void ReportState(string key, string label, string value, string? subject = null) { }
        public Task Delay(int milliseconds) => Task.CompletedTask;
    }
}
