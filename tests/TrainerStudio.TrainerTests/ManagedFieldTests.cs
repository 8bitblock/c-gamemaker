using System.Globalization;
using System.Diagnostics;
using System.Text.Json;
using TrainerStudio.Core;
using Xunit;

namespace TrainerStudio.TrainerTests;

public sealed class ManagedFieldTests
{
    private const string Module = "TrainerStudio.MemoryFixture.dll";
    private const string RootType = "TrainerStudio.MemoryFixture.ManagedFixtureState";
    private const string Player = "TrainerStudio.MemoryFixture.Player";

    [Fact]
    public async Task LiveStaticReadSetAddAndEnumUseCurrentMetadataWithoutSourceOrOffsets()
    {
        await using var fixture = await Fixture.StartAsync();
        await using var worker = Worker();
        var session = await worker.InvokeAsync<MemoryStatus>("memory.attach", new AttachRequest(fixture.Info.ProcessId));
        var money = Scalar("Money", "System.Int32", ValueKind.Int32);
        Assert.Equal("100", (await Call(worker, money, session.SessionId)).Value);
        var added = await worker.InvokeAsync<ManagedFieldValue>("managed.field", new ManagedFieldRequest(money, ManagedFieldOperation.Add, "25", Minimum: "0", Maximum: "1000", SessionId: session.SessionId));
        Assert.Equal("100", added.PreviousValue); Assert.Equal("125", added.Value); Assert.Equal(session.SessionId, added.SessionId);
        Assert.Equal("125", await fixture.CommandAsync("managed-money"));
        var visibility = Scalar("Visibility", "TrainerStudio.MemoryFixture.VisibilityMode", ValueKind.Int16) with { EnumTypeName = "TrainerStudio.MemoryFixture.VisibilityMode" };
        Assert.Equal("2", (await Call(worker, visibility, session.SessionId)).Value);
        await worker.InvokeAsync<ManagedFieldValue>("managed.field", new ManagedFieldRequest(visibility, ManagedFieldOperation.Set, "1", SessionId: session.SessionId));
        Assert.Equal("1", await fixture.CommandAsync("managed-enum"));
        var wide = Scalar("Wide", "System.UInt64", ValueKind.UInt64);
        Assert.Equal((ulong.MaxValue - 1).ToString(CultureInfo.InvariantCulture), (await worker.InvokeAsync<ManagedFieldValue>("managed.field", new ManagedFieldRequest(wide, ManagedFieldOperation.Add, "1", SessionId: session.SessionId))).Value);
    }

    [Fact]
    public async Task LiveNamedObjectStructAndHiddenBaseFieldsFollowReplacementAndGc()
    {
        await using var fixture = await Fixture.StartAsync(); await using var worker = Worker();
        var session = await worker.InvokeAsync<MemoryStatus>("memory.attach", new AttachRequest(fixture.Info.ProcessId));
        var health = ObjectField("Health", "System.Int32", ValueKind.Int32);
        Assert.Equal("100", (await Call(worker, health, session.SessionId)).Value);
        var baseHealth = health with { FieldPath = [Step("TrainerStudio.MemoryFixture.BasePlayer", "Health", "System.Int32")] };
        Assert.Equal("80", (await Call(worker, baseHealth, session.SessionId)).Value);
        var polymorphic = health with { StaticField = "Polymorphic", StaticFieldType = "TrainerStudio.MemoryFixture.BasePlayer" };
        Assert.Equal("300", (await Call(worker, polymorphic, session.SessionId)).Value);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Call(worker, polymorphic with { StaticField = "BaseOnly" }, session.SessionId));
        var boolean = ObjectField("GodMode", "System.Boolean", ValueKind.UInt8) with { IsBoolean = true };
        await worker.InvokeAsync<ManagedFieldValue>("managed.field", new ManagedFieldRequest(boolean, ManagedFieldOperation.Toggle, "true", "false", SessionId: session.SessionId));
        Assert.Equal("true", await fixture.CommandAsync("managed-bool"));
        var coordinate = health with { ValueKind = ValueKind.Float64, FieldPath = [Step(Player, "Stats", "TrainerStudio.MemoryFixture.PlayerStats"), Step("TrainerStudio.MemoryFixture.PlayerStats", "Position", "TrainerStudio.MemoryFixture.Position"), Step("TrainerStudio.MemoryFixture.Position", "X", "System.Double")] };
        Assert.Equal("1.5", (await Call(worker, coordinate, session.SessionId)).Value);
        await worker.InvokeAsync<ManagedFieldValue>("managed.field", new ManagedFieldRequest(coordinate, ManagedFieldOperation.Set, "17.25", SessionId: session.SessionId));
        Assert.Equal("17.25", await fixture.CommandAsync("managed-x"));
        await fixture.CommandAsync("managed-replace");
        Assert.Equal("250", (await Call(worker, health, session.SessionId)).Value);
        Assert.Equal("12.5", (await Call(worker, coordinate, session.SessionId)).Value);
        await worker.InvokeAsync<ManagedFieldValue>("managed.field", new ManagedFieldRequest(health, ManagedFieldOperation.Add, "5", SessionId: session.SessionId));
        Assert.Equal("255", await fixture.CommandAsync("managed-health"));
        Assert.Equal("80", await fixture.CommandAsync("managed-base-health"));
    }

    [Fact]
    public async Task LiveFailuresResumeTargetAndDoNotWriteWithWrongTypesBoundsReadonlyOrStaleSession()
    {
        await using var fixture = await Fixture.StartAsync(); await using var worker = Worker();
        var session = await worker.InvokeAsync<MemoryStatus>("memory.attach", new AttachRequest(fixture.Info.ProcessId));
        var health = ObjectField("Health", "System.Int32", ValueKind.Int32);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Call(worker, health, Guid.NewGuid()));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Call(worker, health with { FieldPath = [Step(Player, "Health", "System.Single")] }, session.SessionId));
        await Assert.ThrowsAsync<InvalidOperationException>(() => worker.InvokeAsync<ManagedFieldValue>("managed.field", new ManagedFieldRequest(health, ManagedFieldOperation.Set, "999", Minimum: "0", Maximum: "300", SessionId: session.SessionId)));
        var readOnly = ObjectField("ReadonlyCount", "System.Int32", ValueKind.Int32);
        await Assert.ThrowsAsync<InvalidOperationException>(() => worker.InvokeAsync<ManagedFieldValue>("managed.field", new ManagedFieldRequest(readOnly, ManagedFieldOperation.Set, "12", SessionId: session.SessionId)));
        var readonlyStruct = Scalar("ReadonlyStats", "TrainerStudio.MemoryFixture.PlayerStats", ValueKind.Float32) with { FieldPath = [Step("TrainerStudio.MemoryFixture.PlayerStats", "Oxygen", "System.Single")] };
        await Assert.ThrowsAsync<InvalidOperationException>(() => worker.InvokeAsync<ManagedFieldValue>("managed.field", new ManagedFieldRequest(readonlyStruct, ManagedFieldOperation.Set, "12", SessionId: session.SessionId)));
        var readonlyReference = health with { StaticField = "ReadonlyReference" };
        Assert.Equal("111", (await worker.InvokeAsync<ManagedFieldValue>("managed.field", new ManagedFieldRequest(readonlyReference, ManagedFieldOperation.Set, "111", SessionId: session.SessionId))).Value);
        Assert.Equal("100", await fixture.CommandAsync("managed-health"));
        await worker.InvokeAsync<OperationResult>("session.pauseWrites", new PauseWritesRequest(true));
        await Assert.ThrowsAsync<InvalidOperationException>(() => worker.InvokeAsync<ManagedFieldValue>("managed.field", new ManagedFieldRequest(health, ManagedFieldOperation.Set, "12", SessionId: session.SessionId)));
        await worker.InvokeAsync<OperationResult>("session.pauseWrites", new PauseWritesRequest(false));
        await fixture.CommandAsync("managed-null");
        await Assert.ThrowsAsync<InvalidOperationException>(() => Call(worker, health, session.SessionId));
        Assert.Equal("null", await fixture.CommandAsync("managed-health"));
        await worker.InvokeAsync<OperationResult>("memory.detach");
        Assert.Equal("100", await fixture.CommandAsync("read"));
    }

    [Fact]
    public async Task ScriptApiUsesAtomicManagedBrokerWithoutExposingAddresses()
    {
        await using var fixture = await Fixture.StartAsync(); await using var worker = Worker();
        await worker.InvokeAsync<MemoryStatus>("memory.attach", new AttachRequest(fixture.Info.ProcessId));
        string json = JsonSerializer.Serialize(new ManagedFieldRequest(Scalar("Money", "System.Int32", ValueKind.Int32), ManagedFieldOperation.Add, "20"), JsonDefaults.Options);
        string script = "var request = System.Text.Json.JsonSerializer.Deserialize<TrainerStudio.Core.ManagedFieldRequest>(" + JsonSerializer.Serialize(json) + ", TrainerStudio.Core.JsonDefaults.Options); var result = Api.Managed(request); Log(result.Value);";
        var compile = await worker.InvokeAsync<ScriptCompileResult>("script.compile", new ScriptCompileRequest(script));
        Assert.True(compile.Success, string.Join("\n", compile.Diagnostics.Select(x => x.Message)));
        await worker.InvokeAsync<OperationResult>("script.run", new ScriptRunRequest(script));
        for (int i = 0; i < 150 && (await worker.InvokeAsync<ScriptStatus>("script.status")).Running; i++) await Task.Delay(40);
        var result = await worker.InvokeAsync<ScriptStatus>("script.status");
        Assert.True(result.State == "completed", result.Error ?? result.State); Assert.Null(result.Error);
        Assert.Equal("120", await fixture.CommandAsync("managed-money"));
    }

    [Fact]
    public void ExactNumericArithmeticRejectsOverflowAndBooleanAdd()
    {
        foreach (var kind in Enum.GetValues<ValueKind>())
            Assert.Equal("3", ManagedFieldValidation.Add(new() { ValueKind = kind }, "1", "2"));
        Assert.Equal("18446744073709551615", ManagedFieldValidation.Add(new() { ValueKind = ValueKind.UInt64 }, "18446744073709551614", "1"));
        Assert.Throws<OverflowException>(() => ManagedFieldValidation.Add(new() { ValueKind = ValueKind.Int32 }, int.MaxValue.ToString(), "1"));
        Assert.Throws<ArgumentException>(() => ManagedFieldValidation.Add(new() { ValueKind = ValueKind.UInt8, IsBoolean = true }, "false", "true"));
        Assert.Throws<FormatException>(() => ManagedFieldValidation.NormalizeValue(new() { ValueKind = ValueKind.Float64 }, "NaN"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WorkerTerminationAndWatchdogAlwaysResumeTheOwnedTarget(bool watchdog)
    {
        await using var fixture = await Fixture.StartAsync();
        var start = new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet", "dotnet.exe"))
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add(TrainerIntegrationTests.FindBuilt("tests", "TrainerStudio.MemoryFixture", ".dll"));
        start.ArgumentList.Add("--pause-owner"); start.ArgumentList.Add(fixture.Info.ProcessId.ToString(CultureInfo.InvariantCulture));
        start.ArgumentList.Add(watchdog ? "1500" : "10000");
        using var owner = Process.Start(start)!;
        try
        {
            Assert.Equal("STOPPED", await owner.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5)));
            if (!watchdog) owner.Kill(entireProcessTree: true);
            await owner.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("100", await fixture.CommandAsync("managed-money"));
        }
        finally { if (!owner.HasExited) { owner.Kill(entireProcessTree: true); await owner.WaitForExitAsync(); } }
    }

    private static ManagedFieldRecipe Scalar(string field, string type, ValueKind kind) => new()
    { Module = Module, TypeName = RootType, StaticField = field, StaticFieldType = type, ValueKind = kind };
    private static ManagedFieldRecipe ObjectField(string name, string type, ValueKind kind) => Scalar("Current", Player, kind) with { FieldPath = [Step(Player, name, type)] };
    private static ManagedFieldStep Step(string declaring, string name, string type) => new() { DeclaringModule = Module, DeclaringType = declaring, Name = name, FieldType = type };
    private static RpcClient Worker() => new(TrainerIntegrationTests.FindBuilt("src", "TrainerStudio.TrainerWorker", ".exe"));
    private static Task<ManagedFieldValue> Call(RpcClient worker, ManagedFieldRecipe recipe, Guid? session) => worker.InvokeAsync<ManagedFieldValue>("managed.field", new ManagedFieldRequest(recipe, SessionId: session));
}
