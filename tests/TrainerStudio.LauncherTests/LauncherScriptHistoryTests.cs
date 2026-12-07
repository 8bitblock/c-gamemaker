using System.Text;
using TrainerStudio.Core;
using TrainerStudio.LauncherHost;
using Xunit;

namespace TrainerStudio.LauncherTests;

public sealed class LauncherScriptHistoryTests
{
    [Fact]
    public void FastOutputKeepsItsControlIdentityAndOnlyExplicitReportsCreateObservations()
    {
        var history = new LauncherScriptHistory();
        Guid trainerId = Guid.NewGuid(), controlId = Guid.NewGuid();
        history.Reset(trainerId);
        var run = history.Begin(trainerId, controlId, "Inspect fixture");
        var log = history.Add(new ScriptLog("God mode OFF", DateTimeOffset.UtcNow, run.RunId));
        Assert.Empty(history.Snapshot().Observations);
        var observation = history.Add(new ScriptObservation("fixture.value", "Readback", "100", "fixture", DateTimeOffset.UtcNow, run.RunId));
        var completed = history.Update(new(false, "completed", RunId: run.RunId));

        Assert.Equal(controlId, log!.ControlId);
        Assert.Equal("Inspect fixture", observation!.ControlName);
        Assert.Equal(trainerId, observation.TrainerId);
        Assert.Equal(run.RunId, completed!.RunId);
        Assert.True(run.Revision < log.Revision && log.Revision < observation.Revision && observation.Revision < completed.Revision);
        var replay = history.Snapshot();
        Assert.Equal("completed", replay.Run!.Status.State);
        Assert.Equal("100", Assert.Single(replay.Observations).Value);
        Assert.Equal(log, Assert.Single(replay.Logs));
    }

    [Theory]
    [InlineData("completed", null)]
    [InlineData("failed", "Line 1: invalid C#")]
    [InlineData("stopped", null)]
    [InlineData("timedOut", "Script exceeded its time limit.")]
    public void TerminalResultCannotBeOverwrittenByLateStateOrOutput(string state, string? error)
    {
        var history = new LauncherScriptHistory(); var trainer = Guid.NewGuid(); history.Reset(trainer);
        var run = history.Begin(trainer, Guid.NewGuid(), "Run");
        history.Update(new(false, state, error, run.RunId));
        long revision = history.Snapshot().Revision;

        Assert.Null(history.Update(new(true, "running", RunId: run.RunId)));
        Assert.Null(history.Update(new(false, "stopped", RunId: run.RunId)));
        Assert.Null(history.Add(new ScriptLog("late background log", DateTimeOffset.UtcNow, run.RunId)));
        Assert.Null(history.Add(new ScriptObservation("effect", "Effect", "on", null, DateTimeOffset.UtcNow, run.RunId)));

        Assert.Equal(revision, history.Snapshot().Revision);
        Assert.Equal(state, history.Snapshot().Run!.Status.State);
        Assert.Equal(error, history.Snapshot().Run!.Status.Error);
    }

    [Fact]
    public void RunAndAttachmentChangesRejectUncorrelatedEventsWithoutResettingSequence()
    {
        var history = new LauncherScriptHistory(); var trainer = Guid.NewGuid(); history.Reset(trainer);
        var first = history.Begin(trainer, Guid.NewGuid(), "First");
        var firstLog = history.Add(new ScriptLog("first", DateTimeOffset.UtcNow, first.RunId));
        history.Update(new(false, "completed", RunId: first.RunId));
        var second = history.Begin(trainer, Guid.NewGuid(), "Second");
        Assert.Null(history.Add(new ScriptLog("missing id", DateTimeOffset.UtcNow)));
        Assert.Null(history.Add(new ScriptLog("wrong id", DateTimeOffset.UtcNow, Guid.NewGuid())));
        Assert.Null(history.Update(new(false, "failed", "old error", first.RunId)));
        Assert.Null(history.Add(new ScriptObservation("effect", "Effect", "old", null, DateTimeOffset.UtcNow, first.RunId)));

        var cleared = history.Reset();
        Assert.Null(cleared.Run); Assert.Empty(cleared.Logs); Assert.Empty(cleared.Observations);
        Assert.Throws<InvalidOperationException>(() => history.Begin(trainer, Guid.NewGuid(), "Detached"));
        Assert.Null(history.Add(new ScriptLog("late after detach", DateTimeOffset.UtcNow, second.RunId)));
        history.Reset(trainer);
        var third = history.Begin(trainer, Guid.NewGuid(), "Reattached");
        var thirdLog = history.Add(new ScriptLog("third", DateTimeOffset.UtcNow, third.RunId));
        Assert.True(third.Generation > second.Generation);
        Assert.True(third.Revision > cleared.Revision);
        Assert.True(thirdLog!.Sequence > firstLog!.Sequence);
        Assert.Null(history.Add(new ScriptLog("old attachment", DateTimeOffset.UtcNow, second.RunId)));
        Assert.Equal(thirdLog, Assert.Single(history.Snapshot().Logs));
    }

    [Fact]
    public void ReplayBoundsUtf8LogsAndLatestObservationsPerKey()
    {
        var history = new LauncherScriptHistory(); var trainer = Guid.NewGuid(); history.Reset(trainer);
        var run = history.Begin(trainer, Guid.NewGuid(), "Bounded");
        for (int i = 0; i < 250; i++) history.Add(new ScriptLog(i + new string('界', 5000), DateTimeOffset.UtcNow, run.RunId));
        var logs = history.Snapshot().Logs;
        Assert.Equal(LauncherScriptHistory.MaximumLogs, logs.Count);
        Assert.StartsWith("50", logs[0].Message);
        Assert.All(logs, log => Assert.InRange(Encoding.UTF8.GetByteCount(log.Message), 1, LauncherScriptHistory.MaximumLogBytes));

        for (int i = 0; i < 80; i++) history.Add(new ScriptObservation("key" + i, new string('L', 500), new string('V', 500), new string('S', 500), DateTimeOffset.UtcNow, run.RunId));
        history.Add(new ScriptObservation("key79", "Current", "off", "new character", DateTimeOffset.UtcNow, run.RunId));
        var observations = history.Snapshot().Observations;
        Assert.Equal(LauncherScriptHistory.MaximumObservations, observations.Count);
        Assert.DoesNotContain(observations, observation => observation.Key == "key0");
        var latest = Assert.Single(observations, observation => observation.Key == "key79");
        Assert.Equal("off", latest.Value); Assert.Equal("new character", latest.Subject);
        Assert.All(observations, observation => { Assert.True(observation.Label.Length <= 128); Assert.True(observation.Value.Length <= 256); Assert.True(observation.Subject!.Length <= 256); });
        Assert.Null(history.Add(new ScriptObservation(new string('K', 65), "label", "value", null, DateTimeOffset.UtcNow, run.RunId)));
    }

    [Fact]
    public async Task ConcurrentWorkerCallbacksHaveUniqueOrderedReplayAndImmutableSnapshots()
    {
        var history = new LauncherScriptHistory(); var trainer = Guid.NewGuid(); history.Reset(trainer);
        var run = history.Begin(trainer, Guid.NewGuid(), "Parallel output");
        await Task.WhenAll(Enumerable.Range(0, 400).Select(i => Task.Run(() => history.Add(new ScriptLog(i.ToString(), DateTimeOffset.UtcNow, run.RunId)))));
        var snapshot = history.Snapshot();
        Assert.Equal(200, snapshot.Logs.Count);
        Assert.Equal(snapshot.Logs.OrderBy(log => log.Sequence), snapshot.Logs);
        Assert.Equal(200, snapshot.Logs.Select(log => log.Sequence).Distinct().Count());
        history.Reset(Guid.NewGuid());
        Assert.Equal(200, snapshot.Logs.Count);
        Assert.Empty(history.Snapshot().Logs);
    }
}
