using System.IO;
using System.Reflection;
using TrainerStudio.App.Services;
using TrainerStudio.Core;
using Xunit;

namespace TrainerStudio.AppTests;

public sealed class GeneratedHelperHandleTests
{
    [Fact]
    public async Task Object_argument_keeps_the_handle_returned_for_a_boxed_value()
    {
        var type = new ManagedCatalogType("Game", "Game.dll", "Game.World", "System.Object", false, false, false,
            [new("tag", "tag", "System.Object", true, false, false, false, "")], [], [])
        {
            MethodSignatures = [new("Accept", "System.Boolean", ["System.Object"], true, false, 0x06000001, "")]
        };
        var plan = RuntimeHelperGenerator.Plan(new([], [type], [], [], false), "Handle", "Game.dll", HelperRuntimeKind.UnityMono,
            [new() { RelativePath = "Game.dll", Sha256 = new('a', 64) }]);
        string folder = Path.Combine(Path.GetTempPath(), "TrainerStudio.HandleTest-" + Guid.NewGuid().ToString("N"));
        try
        {
            var build = await GameHelperGenerator.BuildAsync(plan, folder);
            var assembly = Assembly.Load(await File.ReadAllBytesAsync(build.DllPath));
            var api = new BoxedApi();
            object game = Activator.CreateInstance(assembly.GetType("HandleGame")!, api)!;
            object types = game.GetType().GetProperty("Types")!.GetValue(game)!;
            object world = types.GetType().GetProperty("World")!.GetValue(types)!;
            object tag = world.GetType().GetProperty("tag")!.GetValue(world)!;
            Assert.Equal(true, world.GetType().GetMethod("Accept")!.Invoke(world, [tag]));
            Assert.Equal(new[] { RuntimeMemberOperation.ReadField, RuntimeMemberOperation.InvokeMethod }, api.Operations);
        }
        finally { if (Directory.Exists(folder)) Directory.Delete(folder, true); }
    }

    private sealed class BoxedApi : ITrainerScriptApi
    {
        public List<RuntimeMemberOperation> Operations { get; } = [];
        public CancellationToken Cancellation => CancellationToken.None;
        public RuntimeMemberResult RuntimeMember(RuntimeMemberRequest request)
        {
            HelperRuntimeValidation.Validate(request);
            Operations.Add(request.Operation);
            var result = request.Operation switch
            {
                RuntimeMemberOperation.ReadField => new RuntimeValue { TypeName = "System.Object", Handle = "leased-box" },
                // Resolving by the concrete type yields the int payload, not the object identity.
                RuntimeMemberOperation.ResolveObject => RuntimeValue.From(42),
                RuntimeMemberOperation.InvokeMethod => RuntimeValue.From(request.Arguments.Single() is { Handle: "leased-box", TypeName: "System.Object" }),
                _ => throw new NotSupportedException()
            };
            return new() { Success = true, Value = result };
        }
        public ulong Resolve(AddressRecipe recipe) => throw new NotSupportedException();
        public T Read<T>(ulong address) where T : struct => throw new NotSupportedException();
        public void Write<T>(ulong address, T value) where T : struct => throw new NotSupportedException();
        public void Log(object? value) { }
        public void ReportState(string key, string label, string value, string? subject = null) { }
        public Task Delay(int milliseconds) => Task.CompletedTask;
    }
}
