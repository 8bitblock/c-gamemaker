using System.IO;
using System.Reflection;
using System.Text.Json;
using TrainerStudio.App.Services;
using TrainerStudio.Core;
using Xunit;

namespace TrainerStudio.AppTests;

public sealed class GlacierHelperTests
{
    [Theory]
    [InlineData(GlacierNativeBuild.Sha256)]
    [InlineData(GlacierNativeBuild.UpdatedSha256)]
    public async Task ClosedGameGeneratorBuildsOwnRuntimeHelperAndAdvertisesQualifiedOperations(string executableHash)
    {
        string directory = Path.Combine(Path.GetTempPath(), "GlacierHelperTests-" + Guid.NewGuid().ToString("N"));
        try
        {
            var plan = GlacierHelperGenerator.Plan(Path.Combine(directory, "HITMAN3.exe"), "Fixture HITMAN", executableHash);
            var build = await GameHelperGenerator.BuildAsync(plan, directory);
            Assert.Contains("Trainer Studio", plan.AccessInstructions);
            Assert.Contains("No game SDK", plan.AccessInstructions);
            Assert.DoesNotContain("ZHMModSDK", plan.AccessInstructions);
            Assert.Contains(executableHash, File.ReadAllText(build.SourcePath));
            Assert.Contains("game.Player.Inspect()", File.ReadAllText(build.ExamplePath));
            Assert.DoesNotContain("game.Player.Set", File.ReadAllText(build.ExamplePath));
            var index = JsonSerializer.Deserialize<RuntimeMemberIndex[]>(plan.MemberIndexJson!, JsonDefaults.Options)!;
            Assert.Contains(index, item => item.HelperSignature == "GlacierVector3 game.Player.Position { get; set; }");
            Assert.All(index.Where(item => item.Member is "SignalInput" or "SignalOutput"), item => Assert.True(item.Available));
            Assert.Contains(index, item => item.Member == "InputPins" && item.Available);
            Assert.Contains(index, item => item.Member == "OutputPins" && item.Available);
            Assert.DoesNotContain(index, item => item.Member.Contains("Health", StringComparison.OrdinalIgnoreCase));
            var api = new FixtureApi();
            var assembly = Assembly.Load(File.ReadAllBytes(build.DllPath));
            var game = (GlacierGame)Activator.CreateInstance(assembly.GetType(plan.Prefix + "Game")!, api)!;
            Assert.True(game.Describe().Ready);
            Assert.Equal(executableHash, Assert.Single(api.Requests).ExpectedSha256);
            api.Requests.Clear();
            Assert.Equal(7, game.Player.Get<int>("fixtureCount"));
            Assert.Equal(GlacierEntityKind.Player, Assert.Single(api.Requests).Entity!.Kind);
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
    }

    [Fact]
    public void UnknownBuildCannotGenerateAnUnsafeNativeHelper()
    {
        var error = Assert.Throws<NotSupportedException>(() => GlacierHelperGenerator.Plan("HITMAN3.exe", "HITMAN", new string('A', 64)));
        Assert.Contains("qualified", error.Message);
    }

    [Fact]
    public void NativeSelectorsCarrySceneGenerationWithoutOverloadingBlueprints()
    {
        var entity = new GlacierEntitySnapshot { Id = "0000000000000001", Source = "native", SceneGeneration = "0123456789ABCDEF" };
        GlacierValidation.Validate(entity.Selector);
        Assert.Equal("", entity.Selector.Tblu);
        Assert.Equal(entity.SceneGeneration, entity.Selector.SceneGeneration);
        Assert.Throws<ArgumentException>(() => GlacierValidation.Validate(entity.Selector with { SceneGeneration = "" }));
        var api = new FixtureApi();
        var game = new GlacierGame(api, GlacierNativeBuild.Module, GlacierNativeBuild.Sha256);
        game.Entities.Get(entity).Inspect();
        Assert.Equal(entity.Selector, Assert.Single(api.Requests).Entity);
    }

    [Fact]
    public void PositionUsesOneMutationRequestAndInvalidCoordinatesAreRejected()
    {
        var api = new FixtureApi();
        var game = new GlacierGame(api, GlacierNativeBuild.Module, GlacierNativeBuild.Sha256);
        game.Player.Position = new(100, 200, 300);
        var request = Assert.Single(api.Requests);
        Assert.Equal(GlacierOperation.SetPosition, request.Operation);
        Assert.Equal(new GlacierVector3(100, 200, 300), request.Position);
        Assert.True(GlacierValidation.IsMutation(request.Operation));
        Assert.Throws<ArgumentException>(() => game.Player.Position = new(double.NaN, 0, 0));
        Assert.Single(api.Requests);
    }

    [Fact]
    public void ScalarFacadeRequiresConfirmedReadBack()
    {
        var api = new FixtureApi();
        var game = new GlacierGame(api, GlacierNativeBuild.Module, GlacierNativeBuild.Sha256);
        Assert.Equal(7, game.Player.Set("fixtureCount", 7));
        api.Confirm = false;
        Assert.Throws<InvalidOperationException>(() => game.Player.Set("fixtureCount", 7));
        Assert.Equal(2, api.Requests.Count);
    }

    [Fact]
    public void StructuredPropertiesUseNativeFieldNamesAndRoundTripTypedValues()
    {
        var api = new FixtureApi();
        var game = new GlacierGame(api, GlacierNativeBuild.Module, GlacierNativeBuild.Sha256);
        var vector = new GlacierVector3(1.5, -2, 3);
        Assert.Equal(vector, game.Player.Set("direction", vector));
        var request = Assert.Single(api.Requests);
        Assert.Equal(1.5, request.Value!.Value.GetProperty("x").GetDouble());
        Assert.False(request.Value.Value.TryGetProperty("X", out _));
        Assert.Equal(new GlacierColorRgba(.25, .5, .75, 1), game.Player.Set("tint", new GlacierColorRgba(.25, .5, .75, 1)));
        Assert.Equal("A \"quoted\" label", game.Player.Set("label", "A \"quoted\" label"));
        Assert.Throws<ArgumentException>(() => game.Player.Set("direction", new GlacierVector3(double.NaN, 0, 0)));
        Assert.Equal(3, api.Requests.Count);
    }

    [Fact]
    public void PinFacadePreservesDispatchCompletionWithoutClaimingGameplayConfirmation()
    {
        var api = new FixtureApi();
        var game = new GlacierGame(api, GlacierNativeBuild.Module, GlacierNativeBuild.Sha256);
        Assert.Equal(new[] { "Activate" }, game.Player.InputPins);
        Assert.Equal(new[] { "Activated" }, game.Player.OutputPins);
        var input = game.Player.SignalInput("Activate");
        var output = game.Player.SignalOutput("Activated");
        Assert.True(input.DispatchCompleted);
        Assert.True(output.DispatchCompleted);
        Assert.False(input.Confirmed);
        Assert.False(output.Confirmed);
        Assert.Equal(1, api.Requests.Count(request => request.Operation == GlacierOperation.SignalInput));
        Assert.Equal(1, api.Requests.Count(request => request.Operation == GlacierOperation.SignalOutput));
        Assert.Throws<ArgumentException>(() => GlacierValidation.Validate(new GlacierRequest(GlacierOperation.SignalInput,
            GlacierNativeBuild.Module, GlacierNativeBuild.Sha256, new(GlacierEntityKind.Player), "Activate", JsonSerializer.SerializeToElement(1))));
    }

    private sealed class FixtureApi : ITrainerScriptApi
    {
        internal readonly List<GlacierRequest> Requests = [];
        internal bool Confirm = true;
        public GlacierResult Glacier(GlacierRequest request)
        {
            Requests.Add(request);
            if (request.Operation is GlacierOperation.SignalInput or GlacierOperation.SignalOutput)
                return new() { Confirmed = false, DispatchCompleted = true, Message = "Dispatch completed; gameplay effect is not confirmed." };
            var properties = new Dictionary<string, GlacierPropertyValue> { ["fixtureCount"] = new("int32", JsonSerializer.SerializeToElement(7)) };
            if (request.Operation == GlacierOperation.SetProperty && request.Property != "fixtureCount")
                properties[request.Property] = new("fixture", request.Value!.Value);
            return new() { Ready = true, Confirmed = Confirm, Entity = new() { Id = "0000000000000001", Source = "native", SceneGeneration = "0123456789ABCDEF",
                Properties = properties, InputPins = ["Activate"], OutputPins = ["Activated"] } };
        }
        public CancellationToken Cancellation => CancellationToken.None;
        public ulong Resolve(AddressRecipe recipe) => throw new NotSupportedException();
        public T Read<T>(ulong address) where T : struct => throw new NotSupportedException();
        public void Write<T>(ulong address, T value) where T : struct => throw new NotSupportedException();
        public void Log(object? value) { }
        public void ReportState(string key, string label, string value, string? subject = null) { }
        public Task Delay(int milliseconds) => Task.Delay(milliseconds);
    }
}
