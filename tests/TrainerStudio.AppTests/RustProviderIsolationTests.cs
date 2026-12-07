using System.IO;
using System.Reflection;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Scripting;
using Microsoft.CodeAnalysis.Scripting;
using Microsoft.CodeAnalysis.Scripting.Hosting;
using TrainerStudio.App.Services;
using TrainerStudio.Core;
using Xunit;

namespace TrainerStudio.AppTests;

public sealed class RustProviderIsolationTests
{
    [Fact]
    public async Task EmittedVectorAndFlatStructsKeepWithDeconstructionAndValueOperators()
    {
        string folder = Path.Combine(Path.GetTempPath(), "TrainerStudio.ProviderValues-" + Guid.NewGuid().ToString("N"));
        try
        {
            var point = new ManagedCatalogType("Values", "Values.dll", "Game.Point", "System.ValueType", true, false, false,
                [new("x", "x", "System.Int32", false, false, false, false, ""), new("y", "y", "System.Int32", false, false, false, false, "")], [], []);
            var world = new ManagedCatalogType("Values", "Values.dll", "Game.World", "System.Object", false, false, false,
                [new("point", "point", "Game.Point", true, false, false, false, "")], [], []);
            var plan = RuntimeHelperGenerator.Plan(new([], [world, point], [], [], false), "ValueSurface", "Values.dll", HelperRuntimeKind.UnityMono,
                [new() { RelativePath = "Values.dll", Sha256 = new('c', 64) }]);
            var build = await GameHelperGenerator.BuildAsync(plan, folder);
            byte[] image = await File.ReadAllBytesAsync(build.DllPath);
            using var loader = new InteractiveAssemblyLoader();
            loader.RegisterDependency(Assembly.Load(image));
            var options = ScriptOptions.Default.AddReferences(typeof(RustRuntimeContext).Assembly).AddReferences(MetadataReference.CreateFromImage(image)).AddImports("System");
            var script = CSharpScript.Create<string>("""
                var vector = new GameVector3(1, 2, 3);
                var changed = vector with { Y = 4 };
                var (x, y, z) = changed;
                if (x != 1 || y != 4 || z != 3 || vector == changed || !(vector != changed)) throw new Exception("Vector operations failed");
                var same = new GameVector3(1, 4, 3);
                if (!changed.Equals(same) || !changed.Equals((object)same) || changed.GetHashCode() != same.GetHashCode()) throw new Exception("Vector value equality failed");
                var point = new ValueSurfacePoint(4, 5) with { x = 6 };
                var (px, py) = point;
                if (px != 6 || py != 5 || point != new ValueSurfacePoint(6, 5)) throw new Exception("Flat struct operations failed");
                var serialized = ((IGameStruct)point).ToRuntimeValue("Game.Point");
                if (serialized.TypeName != "Game.Point" || serialized.Components["x"] != "6" || serialized.Components["y"] != "5") throw new Exception("Flat struct interface failed");
                changed.ToString() + " / " + point.ToString()
                """, options, assemblyLoader: loader);
            string result = (await script.RunAsync()).ReturnValue;
            Assert.Equal("GameVector3 { X = 1, Y = 4, Z = 3 } / ValueSurfacePoint { x = 6, y = 5 }", result);
        }
        finally { if (Directory.Exists(folder)) Directory.Delete(folder, true); }
    }

    [Fact]
    public async Task LoadedHelpersKeepTheirOwnBindingAndCollectionKeyResources()
    {
        string folder = Path.Combine(Path.GetTempPath(), "TrainerStudio.ProviderIsolation-" + Guid.NewGuid().ToString("N"));
        try
        {
            var loaded = new List<(object Collection, IsolationApi Api)>();
            foreach (string name in new[] { "Alpha", "Beta" })
            {
                string module = name + ".dll";
                var world = new ManagedCatalogType(name, module, "Game.World", "System.Object", false, false, false,
                    [new("players", "players", "System.Collections.Generic.List`1<Game.Player>", true, false, false, false, "")], [], []);
                var player = new ManagedCatalogType(name, module, "Game.Player", "System.Object", false, false, false,
                    [new("Id", "Id", "System.Int32", false, false, false, false, ""), new("Health", "Health", "System.Int32", false, false, false, false, "")], [], []);
                var plan = RuntimeHelperGenerator.Plan(new([], [world, player], [], [], false), name, module, HelperRuntimeKind.UnityMono,
                    [new() { RelativePath = module, Sha256 = new(name == "Alpha" ? 'a' : 'b', 64) }]);
                var build = await GameHelperGenerator.BuildAsync(plan, Path.Combine(folder, name));
                var assembly = Assembly.Load(await File.ReadAllBytesAsync(build.DllPath));
                var api = new IsolationApi(plan.RuntimeCatalog!);
                object game = Activator.CreateInstance(assembly.GetType(name + "Game")!, api)!;
                object types = game.GetType().GetProperty("Types")!.GetValue(game)!;
                object staticWorld = types.GetType().GetProperty("World")!.GetValue(types)!;
                loaded.Add((staticWorld.GetType().GetProperty("players")!.GetValue(staticWorld)!, api));
            }
            Assert.NotEqual(loaded[0].Api.Catalog.BindingId, loaded[1].Api.Catalog.BindingId);
            foreach (int index in new[] { 0, 1, 0 })
            {
                var (collection, api) = loaded[index];
                object selected = collection.GetType().GetMethod("ByKey")!.Invoke(collection, ["Id", 7])!;
                Assert.Equal(321, selected.GetType().GetProperty("Health")!.GetValue(selected));
                Assert.Contains(api.Requests, request => request.Operation == RuntimeMemberOperation.ResolveObject && request.Target!.Path.Single().KeyMemberId == api.Catalog.Members.Single(member => member.Name == "Id").Id);
                Assert.All(api.Requests, request => Assert.Equal(api.Catalog.BindingId, request.BindingId));
            }
        }
        finally { if (Directory.Exists(folder)) Directory.Delete(folder, true); }
    }
    private sealed class IsolationApi(RuntimeBindingCatalog catalog) : ITrainerScriptApi
    {
        public RuntimeBindingCatalog Catalog => catalog;
        public List<RuntimeMemberRequest> Requests { get; } = [];
        public CancellationToken Cancellation => CancellationToken.None;
        public RuntimeMemberResult RuntimeMember(RuntimeMemberRequest request)
        {
            HelperRuntimeValidation.Validate(request);
            Assert.Equal(catalog.BindingId, request.BindingId);
            Requests.Add(request);
            RuntimeValue value = request.Operation switch
            {
                RuntimeMemberOperation.ReadField when request.MemberId == catalog.Members.Single(member => member.Name == "players").Id => new() { Handle = "owned-collection" },
                RuntimeMemberOperation.ResolveObject => new() { Handle = "owned-player" },
                RuntimeMemberOperation.ReadField when request.MemberId == catalog.Members.Single(member => member.Name == "Health").Id => RuntimeValue.From(321),
                _ => throw new InvalidOperationException("Unexpected cross-helper request.")
            };
            return new() { Success = true, Value = value };
        }
        public ulong Resolve(AddressRecipe recipe) => throw new NotSupportedException();
        public T Read<T>(ulong address) where T : struct => throw new NotSupportedException();
        public void Write<T>(ulong address, T value) where T : struct => throw new NotSupportedException();
        public void Log(object? value) { }
        public void ReportState(string key, string label, string value, string? subject = null) { }
        public Task Delay(int milliseconds) => Task.CompletedTask;
    }
}
