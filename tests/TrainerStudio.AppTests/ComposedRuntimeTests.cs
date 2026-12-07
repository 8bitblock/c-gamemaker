using TrainerStudio.App.Services;
using TrainerStudio.Core;
using Xunit;

namespace TrainerStudio.AppTests;

public sealed class ComposedRuntimeTests
{
    [Fact]
    public async Task BoundedManagedRepeatResolvesEachOperationAndOffActionRestoresValue()
    {
        await using var target = await TestTarget.StartAsync();
        await using var worker = new RpcClient(TestTarget.FindBuilt("src", "TrainerStudio.TrainerWorker", ".exe"));
        await worker.InvokeAsync<MemoryStatus>("memory.attach", new AttachRequest(target.Entry.ProcessId, target.Entry.StartTimeUtcTicks));
        var field = new TrainerHelperField { Name = "Money", Managed = new()
        {
            Module = "TrainerStudio.MemoryFixture.dll", TypeName = "TrainerStudio.MemoryFixture.ManagedFixtureState",
            StaticField = "Money", StaticFieldType = "System.Int32", ValueKind = ValueKind.Int32
        } };
        var control = ActionComposerGenerator.GenerateControl("Repeat resource", new()
        {
            IsToggle = true, Fields = [field],
            OnSteps = [new() { Kind = ActionStepKind.Repeat, Value = ActionOperand.Literal("3"), Steps =
                [new() { Kind = ActionStepKind.Add, FieldId = field.Id, Value = new() { Kind = ActionOperandKind.Parameter, Value = "amount" } }] }],
            OffSteps = [new() { Kind = ActionStepKind.Set, FieldId = field.Id, Value = ActionOperand.Literal("100") }]
        }, [new() { Key = "amount", DefaultValue = "2" }]);
        foreach (var (source, expected) in new[] { (control.Script, "106"), (control.DisableScript, "100") })
        {
            Guid run = Guid.NewGuid();
            await worker.InvokeAsync<OperationResult>("script.run", new ScriptRunRequest(source, RunId: run, Parameters: control.Parameters));
            var result = await WaitAsync(worker, run);
            Assert.True(result.State == "completed", result.Error);
            var value = await worker.InvokeAsync<ManagedFieldValue>("managed.field", new ManagedFieldRequest(field.Managed));
            Assert.Equal(expected, value.Value);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ComposedDelayStopsBeforeTheNextStepOnDeadlineOrCancellation(bool stopExplicitly)
    {
        await using var target = await TestTarget.StartAsync();
        await using var worker = new RpcClient(TestTarget.FindBuilt("src", "TrainerStudio.TrainerWorker", ".exe"));
        await worker.InvokeAsync<MemoryStatus>("memory.attach", new AttachRequest(target.Entry.ProcessId, target.Entry.StartTimeUtcTicks));
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var forbidden = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        worker.EventReceived += (name, data) =>
        {
            if (name != "script.log") return;
            string message = data.GetProperty("message").GetString() ?? "";
            if (message == "before delay") reached.TrySetResult();
            if (message == "after delay") forbidden.TrySetResult();
        };
        var control = ActionComposerGenerator.GenerateControl("Deadline", new()
        {
            OnSteps = [new() { Kind = ActionStepKind.Log, Value = ActionOperand.Literal("before delay") },
                new() { Kind = ActionStepKind.Delay, Value = ActionOperand.Literal("10000") },
                new() { Kind = ActionStepKind.Log, Value = ActionOperand.Literal("after delay") }]
        }, timeoutSeconds: stopExplicitly ? 30 : 3);
        Guid run = Guid.NewGuid();
        await worker.InvokeAsync<OperationResult>("script.run", new ScriptRunRequest(control.Script, control.TimeoutSeconds, run));
        await reached.Task.WaitAsync(TimeSpan.FromSeconds(20));
        if (stopExplicitly) await worker.InvokeAsync<ScriptStatus>("script.stop");
        var result = await WaitAsync(worker, run);
        Assert.Equal(stopExplicitly ? "stopped" : "timedOut", result.State);
        Assert.False(forbidden.Task.IsCompleted);
        Assert.Equal("100", await target.CommandAsync("read"));
    }

    private static async Task<ScriptStatus> WaitAsync(RpcClient worker, Guid run)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        while (true)
        {
            var status = await worker.InvokeAsync<ScriptStatus>("script.status");
            if (status.RunId == run && !status.Running) return status;
            await Task.Delay(30, deadline.Token);
        }
    }
}
