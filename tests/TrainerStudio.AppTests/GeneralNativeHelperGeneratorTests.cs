using System.IO;
using System.Reflection;
using System.Text;
using System.Text.Json;
using TrainerStudio.App.Services;
using TrainerStudio.Core;
using Xunit;

namespace TrainerStudio.AppTests;

public sealed class GeneralNativeHelperGeneratorTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UnknownNativeEngineProducesAnOfflineCatalogAndCheckedTypedRecipeAccess(bool x64)
    {
        using var fixture = new NativeBinaryRecoveryTests.NativeFixture(x64);
        Encoding.ASCII.GetBytes(".?AVUnknownPlayer@@\0.?AVUnknownPlayer@@\0.?AVBadCandidate\0").CopyTo(fixture.Bytes, 0x900);
        var profile = Profile(fixture);
        var plan = await GeneralNativeHelperGenerator.PlanAsync(profile);
        var build = await GameHelperGenerator.BuildAsync(plan, Path.Combine(fixture.Directory, "helper"));
        var assembly = Assembly.Load(File.ReadAllBytes(build.DllPath));
        var api = new MemoryApi(x64);
        object game = Activator.CreateInstance(assembly.GetType(plan.Prefix + "Game")!, api)!;

        Assert.Contains("General native helper", (string)Call(game, "Describe")!);
        string catalog = (string)Call(game, "GetCatalogJson")!;
        using var parsed = JsonDocument.Parse(catalog);
        Assert.Equal("GeneralNative", parsed.RootElement.GetProperty("provider").GetString());
        Assert.Contains("GetTickCount", catalog);
        Assert.Contains("UnknownPlayer", catalog);
        Assert.Empty(api.Requests);
        Assert.Equal(0, api.Reads);
        Assert.Equal(0, api.Writes);

        var index = JsonSerializer.Deserialize<RuntimeMemberIndex[]>(plan.MemberIndexJson!, JsonDefaults.Options)!;
        Assert.All(index.Where(entry => entry.Kind.StartsWith("Native", StringComparison.Ordinal)), entry => Assert.False(entry.Available));
        var type = Assert.Single(index, entry => entry.Kind == "NativeType" && entry.Member == ".?AVUnknownPlayer@@");
        Assert.Contains("no object layout", type.Reason);
        Assert.Contains(index, entry => entry.Kind == "NativeString" && entry.Member == ".?AVBadCandidate");
        Assert.DoesNotContain(index, entry => entry.Kind == "NativeType" && entry.Member == ".?AVBadCandidate");
        Assert.Contains(index, entry => entry.Kind == "NativeExport" && entry.Member == "GetValue" && !entry.Available);
        Assert.Null(game.GetType().GetMethod("GetValue"));
        Assert.Null(game.GetType().GetProperty("Player"));
        Assert.Equal(0, plan.PlayerValueCount);

        Assert.Equal(42, Generic<int>(game, "Read", Recipe()));
        Assert.Equal(87, Generic<int>(game, "Set", Recipe(), 87));
        Assert.Equal(87, api.Value);
        Assert.Equal(1, api.Writes);
        Assert.All(api.Requests, request =>
        {
            Assert.Equal("game.exe", request.ExpectedModule);
            Assert.Equal(x64 ? 8 : 4, request.ExpectedPointerSize);
            Assert.Equal(64, request.ExpectedSha256.Length);
        });
        Assert.True(api.Requests.Count >= api.Reads + api.Writes + api.Resolves);
        Assert.Contains("no engine setter", File.ReadAllText(build.SourcePath));
        Assert.Contains("No atomic snapshot", File.ReadAllText(Path.Combine(build.Directory, "README.txt")));
        Assert.Equal(fixture.Bytes, File.ReadAllBytes(profile.ExecutablePath));
    }

    [Fact]
    public async Task InvalidRecipesAndNumericValuesFailBeforeAnyTargetAccess()
    {
        using var fixture = new NativeBinaryRecoveryTests.NativeFixture();
        var plan = await GeneralNativeHelperGenerator.PlanAsync(Profile(fixture));
        var build = await GameHelperGenerator.BuildAsync(plan, Path.Combine(fixture.Directory, "helper"));
        var api = new MemoryApi();
        object game = CreateGame(build, api);

        Assert.IsType<ArgumentException>(Failure(() => Generic<int>(game, "Read", new AddressRecipe { Kind = AddressKind.Absolute, Address = 0x3008 })));
        Assert.IsType<ArgumentException>(Failure(() => Generic<int>(game, "Read", Recipe() with { Kind = AddressKind.Pattern, Pattern = "?? ??" })));
        Assert.IsType<ArgumentException>(Failure(() => Generic<int>(game, "Read", Recipe() with { Kind = AddressKind.PointerChain })));
        Assert.IsType<NotSupportedException>(Failure(() => Generic<bool>(game, "Read", Recipe())));
        Assert.IsType<ArgumentOutOfRangeException>(Failure(() => Generic<float>(game, "Set", Recipe(), float.NaN)));
        Assert.Empty(api.Requests);
        Assert.Equal(0, api.Resolves);
        Assert.Equal(0, api.Reads);
        Assert.Equal(0, api.Writes);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NamedDataExportsAreSearchableOfflineAndUseTheBoundModuleRecipe(bool x64)
    {
        using var fixture = new NativeBinaryRecoveryTests.NativeFixture(x64);
        fixture.U32(0x634, 0x3020); // Move the exported variable clear of the fixture's IAT.
        var plan = await GeneralNativeHelperGenerator.PlanAsync(Profile(fixture));
        var build = await GameHelperGenerator.BuildAsync(plan, Path.Combine(fixture.Directory, "helper"));
        var api = new MemoryApi(x64);
        var game = Assert.IsAssignableFrom<NativeCatalogGame>(CreateGame(build, api));

        var data = Assert.Single(game.FindDataExports("VAL"));
        Assert.Equal(new NativeDataExport("DataValue", 0x3020, ".data", true, 8), data);
        Assert.Empty(game.FindDataExports("", 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => game.FindDataExports(count: 201));
        Assert.Throws<ArgumentException>(() => game.ReadDataExport<int>("datavalue"));
        Assert.Throws<ArgumentException>(() => game.SetDataExport("GetValue", 5));
        Assert.Throws<ArgumentException>(() => game.ReadDataExport<byte>("Forwarded"));
        Assert.Throws<NotSupportedException>(() => game.ReadDataExport<bool>("DataValue"));
        Assert.Empty(api.Requests);
        Assert.Equal(0, api.Resolves);

        Assert.Equal(42, game.ReadDataExport<int>("DataValue"));
        Assert.Equal(AddressKind.ModuleOffset, api.LastRecipe!.Kind);
        Assert.Equal("game.exe", api.LastRecipe.Module);
        Assert.Equal(0x3020, api.LastRecipe.Offset);
        Assert.Equal(81, game.SetDataExport("DataValue", 81));
        Assert.Equal(81, api.Value);
        Assert.Equal(1, api.Writes);
        api.Target = api.Target with { SessionId = Guid.NewGuid() };
        Assert.Throws<InvalidOperationException>(() => game.SetDataExport("DataValue", 99));
        Assert.Equal(1, api.Writes);

        var index = JsonSerializer.Deserialize<RuntimeMemberIndex[]>(plan.MemberIndexJson!, JsonDefaults.Options)!;
        foreach (string method in new[] { "FindDataExports", "ReadDataExport", "SetDataExport" })
            Assert.Contains(index, entry => entry.HelperName == "game." + method && entry.Available);
        var available = Assert.Single(index, entry => entry.Kind == "DataExport");
        Assert.True(available.Available);
        Assert.Equal(data.Name, available.Member);
        Assert.Null(available.HelperName);
        Assert.Equal(typeof(NativeDataExport).FullName, available.HelperType);
        Assert.Equal("game.ReadDataExport<T>(\"DataValue\")", available.HelperSignature);
        Assert.Contains("game.SetDataExport", available.Reason);
        Assert.Contains(".data read/write, RVA 0x00003020", available.Signature);
        Assert.Contains(index, entry => entry.Kind == "NativeExport" && entry.Member == data.Name && !entry.Available);
    }

    [Fact]
    public async Task DataExportsRespectImageSectionsAndAdjacentSymbolsBeforeAccess()
    {
        using var fixture = new NativeBinaryRecoveryTests.NativeFixture();
        fixture.U32(0x630, 0x3022); // A second exported variable two bytes after DataValue.
        fixture.U32(0x634, 0x3020);
        fixture.U32(0x638, 0x23FF); // Last byte of the read-only section.
        var plan = await GeneralNativeHelperGenerator.PlanAsync(Profile(fixture));
        var build = await GameHelperGenerator.BuildAsync(plan, Path.Combine(fixture.Directory, "helper"));
        var api = new MemoryApi();
        var game = Assert.IsAssignableFrom<NativeCatalogGame>(CreateGame(build, api));
        Assert.Equal(2, Assert.Single(game.FindDataExports("DataValue")).MaxScalarBytes);
        var readOnly = Assert.Single(game.FindDataExports("Forwarded"));
        Assert.False(readOnly.Writable);
        Assert.Equal(1, readOnly.MaxScalarBytes);
        Assert.Throws<ArgumentOutOfRangeException>(() => game.ReadDataExport<int>("DataValue"));
        Assert.Throws<ArgumentOutOfRangeException>(() => game.ReadDataExport<short>(readOnly.Name));
        Assert.Throws<InvalidOperationException>(() => game.SetDataExport(readOnly.Name, (byte)5));
        Assert.Empty(api.Requests);
        var index = JsonSerializer.Deserialize<RuntimeMemberIndex[]>(plan.MemberIndexJson!, JsonDefaults.Options)!;
        var row = Assert.Single(index, item => item.Kind == "DataExport" && item.Member == readOnly.Name);
        Assert.Contains(".rdata read-only", row.Signature);
        Assert.DoesNotContain("SetDataExport", row.Reason);
    }

    [Fact]
    public async Task AmbiguousExportNamesDoNotSelectTheFirstAddress()
    {
        using var fixture = new NativeBinaryRecoveryTests.NativeFixture();
        fixture.U32(0x640, 0x2070); // Both the code and data exports now have the name "DataValue".
        var plan = await GeneralNativeHelperGenerator.PlanAsync(Profile(fixture));
        var build = await GameHelperGenerator.BuildAsync(plan, Path.Combine(fixture.Directory, "helper"));
        var api = new MemoryApi();
        var game = Assert.IsAssignableFrom<NativeCatalogGame>(CreateGame(build, api));
        Assert.Empty(game.FindDataExports());
        Assert.Throws<ArgumentException>(() => game.SetDataExport("DataValue", 8));
        Assert.Empty(api.Requests);
        Assert.DoesNotContain("\"kind\":\"DataExport\"", plan.MemberIndexJson!);
    }

    [Fact]
    public async Task BuildRejectionAndChangedAttachmentPreventReadsAndWrites()
    {
        using var fixture = new NativeBinaryRecoveryTests.NativeFixture();
        var plan = await GeneralNativeHelperGenerator.PlanAsync(Profile(fixture));
        var build = await GameHelperGenerator.BuildAsync(plan, Path.Combine(fixture.Directory, "helper"));
        var api = new MemoryApi { TargetFailure = new InvalidOperationException("The executable hash changed.") };
        object game = CreateGame(build, api);
        Assert.Contains("hash changed", Failure(() => Generic<int>(game, "Read", Recipe())).Message);
        Assert.Equal(0, api.Resolves);
        Assert.Equal(0, api.Reads);

        api.TargetFailure = null;
        api.AfterResolve = () => api.Target = api.Target with { SessionId = Guid.NewGuid() };
        Assert.Contains("earlier game attachment", Failure(() => Generic<int>(game, "Read", Recipe())).Message);
        Assert.Equal(0, api.Reads);

        api = new MemoryApi();
        game = CreateGame(build, api);
        api.AfterRead = () => api.Target = api.Target with { ProcessId = api.Target.ProcessId + 1 };
        Assert.Contains("earlier game attachment", Failure(() => Generic<int>(game, "Set", Recipe(), 88)).Message);
        Assert.Equal(42, api.Value);
        Assert.Equal(0, api.Writes);
    }

    [Fact]
    public async Task SavedRecipeGroupsRetainTypedBoundsAndCannotBypassBuildBindingWhenConstructedDirectly()
    {
        using var fixture = new NativeBinaryRecoveryTests.NativeFixture();
        var profile = Profile(fixture);
        var definition = new TrainerHelperDefinition
        {
            ClassName = "Stats",
            Fields = [new TrainerHelperField { Name = "Score", Recipe = Recipe(), Minimum = "0", Maximum = "100" }]
        };
        profile.Helpers.Add(definition);
        profile.Helpers.Add(definition with { Id = Guid.NewGuid(), Fields = [new TrainerHelperField { Name = "SecondScore", Recipe = Recipe() }] });
        string original = JsonSerializer.Serialize(profile.Helpers, JsonDefaults.Options);
        var plan = await GeneralNativeHelperGenerator.PlanAsync(profile);
        var build = await GameHelperGenerator.BuildAsync(plan, Path.Combine(fixture.Directory, "helper"));
        Assert.Equal(original, JsonSerializer.Serialize(profile.Helpers, JsonDefaults.Options));
        Assert.Equal(2, plan.RootValueCount);
        var api = new MemoryApi();
        object game = CreateGame(build, api);
        object recipes = game.GetType().GetProperty("Recipes")!.GetValue(game)!;
        object stats = recipes.GetType().GetProperty("Stats")!.GetValue(recipes)!;
        Assert.NotNull(recipes.GetType().GetProperty("Stats2"));
        Assert.Equal(42, Call(stats, "ReadScore"));
        Assert.Equal(50, Call(stats, "AddScore", 8));
        Assert.Equal(60, Call(stats, "ToggleScore", 50, 60));
        int writes = api.Writes;
        Assert.IsType<ArgumentOutOfRangeException>(Failure(() => Call(stats, "SetScore", 101)));
        Assert.Equal(writes, api.Writes);
        Assert.NotNull(stats.GetType().GetMethod("FreezeScore"));
        Assert.Contains("game.Recipes.Stats.ReadScore", File.ReadAllText(build.ExamplePath));
        var index = JsonSerializer.Deserialize<RuntimeMemberIndex[]>(plan.MemberIndexJson!, JsonDefaults.Options)!;
        Assert.Contains(index, entry => entry.HelperSignature == "int game.Recipes.Stats.ReadScore()");

        var deniedApi = new MemoryApi { TargetFailure = new InvalidOperationException("Wrong executable.") };
        object direct = Activator.CreateInstance(stats.GetType(), deniedApi)!;
        Assert.Contains("Wrong executable", Failure(() => Call(direct, "SetScore", 25)).Message);
        Assert.Equal(0, deniedApi.Resolves);
        Assert.Equal(0, deniedApi.Reads);
        Assert.Equal(0, deniedApi.Writes);
    }

    [Fact]
    public async Task ReadbackMismatchIsReportedAndTheWriteIsNotRetried()
    {
        using var fixture = new NativeBinaryRecoveryTests.NativeFixture();
        var plan = await GeneralNativeHelperGenerator.PlanAsync(Profile(fixture));
        var build = await GameHelperGenerator.BuildAsync(plan, Path.Combine(fixture.Directory, "helper"));
        var api = new MemoryApi { IgnoreWrites = true };
        object game = CreateGame(build, api);
        Assert.Contains("Read-back did not match", Failure(() => Generic<int>(game, "Set", Recipe(), 100)).Message);
        Assert.Equal(1, api.Writes);
        Assert.Equal(42, api.Value);
    }

    [Fact]
    public async Task CancellationStopsTheNextMemoryOperation()
    {
        using var fixture = new NativeBinaryRecoveryTests.NativeFixture();
        var plan = await GeneralNativeHelperGenerator.PlanAsync(Profile(fixture));
        var build = await GameHelperGenerator.BuildAsync(plan, Path.Combine(fixture.Directory, "helper"));
        using var cancellation = new CancellationTokenSource();
        var api = new MemoryApi { Cancellation = cancellation.Token };
        object game = CreateGame(build, api);
        cancellation.Cancel();
        Assert.IsAssignableFrom<OperationCanceledException>(Failure(() => Generic<int>(game, "Read", Recipe())));
        Assert.Empty(api.Requests);
        Assert.Equal(0, api.Reads);
        Assert.Equal(0, api.Writes);
    }

    [Fact]
    public async Task CancellationDuringTargetValidationPreventsResolution()
    {
        using var fixture = new NativeBinaryRecoveryTests.NativeFixture();
        var plan = await GeneralNativeHelperGenerator.PlanAsync(Profile(fixture));
        var build = await GameHelperGenerator.BuildAsync(plan, Path.Combine(fixture.Directory, "helper"));
        using var cancellation = new CancellationTokenSource();
        var api = new MemoryApi { Cancellation = cancellation.Token, AfterTarget = cancellation.Cancel };
        object game = CreateGame(build, api);
        Assert.IsAssignableFrom<OperationCanceledException>(Failure(() => Generic<int>(game, "Read", Recipe())));
        Assert.Single(api.Requests);
        Assert.Equal(0, api.Resolves);
        Assert.Equal(0, api.Reads);
        Assert.Equal(0, api.Writes);
    }

    [Fact]
    public async Task NamedFreezeStopsOnCancellationAndLeavesTheLastWrittenValue()
    {
        using var fixture = new NativeBinaryRecoveryTests.NativeFixture();
        var profile = Profile(fixture);
        profile.Helpers.Add(new TrainerHelperDefinition { ClassName = "Stats", Fields = [new TrainerHelperField { Name = "Score", Recipe = Recipe() }] });
        var plan = await GeneralNativeHelperGenerator.PlanAsync(profile);
        var build = await GameHelperGenerator.BuildAsync(plan, Path.Combine(fixture.Directory, "helper"));
        using var cancellation = new CancellationTokenSource();
        var api = new MemoryApi { Cancellation = cancellation.Token, BeforeDelay = cancellation.Cancel };
        object game = CreateGame(build, api);
        object recipes = game.GetType().GetProperty("Recipes")!.GetValue(game)!;
        object stats = recipes.GetType().GetProperty("Stats")!.GetValue(recipes)!;
        var freeze = (Task)Call(stats, "FreezeScore", 77, 30)!;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => freeze);
        Assert.Equal(1, api.Writes);
        Assert.Equal(77, api.Value);
    }

    private static GameProfile Profile(NativeBinaryRecoveryTests.NativeFixture fixture)
    {
        string executable = Path.Combine(fixture.Directory, "game.exe");
        File.WriteAllBytes(executable, fixture.Bytes);
        return new() { DisplayName = "Unknown Native", ExecutablePath = executable };
    }

    private static AddressRecipe Recipe() => new() { Kind = AddressKind.ModuleOffset, Module = "game.exe", Offset = 0x3008 };
    private static object CreateGame(GameHelperBuild build, ITrainerScriptApi api) =>
        Activator.CreateInstance(Assembly.Load(File.ReadAllBytes(build.DllPath)).GetType(build.Plan.Prefix + "Game")!, api)!;
    private static object? Call(object receiver, string name, params object?[] arguments) => receiver.GetType().GetMethod(name)!.Invoke(receiver, arguments);
    private static T Generic<T>(object receiver, string name, params object?[] arguments) =>
        (T)receiver.GetType().GetMethod(name)!.MakeGenericMethod(typeof(T)).Invoke(receiver, arguments)!;
    private static Exception Failure(Action action) => Assert.IsType<TargetInvocationException>(Record.Exception(action)).InnerException!;

    private sealed class MemoryApi(bool x64 = true) : ITrainerScriptApi
    {
        public CancellationToken Cancellation { get; init; }
        public NativeTargetInfo Target { get; set; } = new(0x140000000, 0x5000, Guid.NewGuid(), 741, x64 ? 8 : 4);
        public List<NativeTargetRequest> Requests { get; } = [];
        public Exception? TargetFailure { get; set; }
        public Action? AfterResolve { get; set; }
        public Action? AfterRead { get; set; }
        public Action? AfterTarget { get; init; }
        public Action? BeforeDelay { get; init; }
        public int Value { get; private set; } = 42;
        public int Resolves { get; private set; }
        public AddressRecipe? LastRecipe { get; private set; }
        public int Reads { get; private set; }
        public int Writes { get; private set; }
        public bool IgnoreWrites { get; init; }
        public NativeTargetInfo NativeTarget(NativeTargetRequest request)
        {
            Requests.Add(request);
            if (TargetFailure is not null) throw TargetFailure;
            AfterTarget?.Invoke();
            return Target;
        }
        public ulong Resolve(AddressRecipe recipe) { Resolves++; LastRecipe = recipe; AfterResolve?.Invoke(); return Target.BaseAddress + (ulong)recipe.Offset; }
        public T Read<T>(ulong address) where T : struct { Reads++; AfterRead?.Invoke(); return (T)(object)Value; }
        public void Write<T>(ulong address, T value) where T : struct { Writes++; if (!IgnoreWrites) Value = (int)(object)value; }
        public void Log(object? value) { }
        public void ReportState(string key, string label, string value, string? subject = null) { }
        public Task Delay(int milliseconds) { BeforeDelay?.Invoke(); return Task.Delay(milliseconds, Cancellation); }
    }
}
