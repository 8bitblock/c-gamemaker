using System.IO;
using System.Text.Json;
using TrainerStudio.App.Services;
using TrainerStudio.Core;
using Xunit;

namespace TrainerStudio.AppTests;

public sealed class DebuggerWorkspaceTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "TrainerStudio.DebuggerWorkspaceTests", Guid.NewGuid().ToString("N"));

    [Fact]
    public void ExpansionKeepsRootAndNestedValuesInOrderAcrossChildPages()
    {
        var rows = new DebuggerValueRows();
        rows.AddRoot(new("items", "Item[]", "120 items", 4, 120));
        rows.AddRoot(new("watch", "Int32", "42"));
        var root = rows[0];
        var firstPage = Enumerable.Range(0, 100).Select(i => new DebugValue($"[{i}]", "Item", "", i + 10, 1)).ToArray();
        rows.ShowChildren(root, firstPage);
        Assert.Null(root.Request);
        var more = rows[101];
        Assert.Equal(new DebugChildrenRequest(4, 100), more.Request);
        rows.ShowChildren(rows[1], [new("Health", "Int32", "80")]);
        rows.ShowChildren(more, Enumerable.Range(100, 20).Select(i => new DebugValue($"[{i}]", "", "")).ToArray());
        Assert.Equal(123, rows.Count);
        Assert.Equal("    Health", rows[2].Name);
        Assert.Equal("  [119]", rows[^2].Name); Assert.Equal("watch", rows[^1].Name);
        Assert.DoesNotContain(more, rows);
        rows.Clear();
        rows.ShowChildren(more, [new("stale", "", "")]);
        Assert.Empty(rows);
    }

    [Fact]
    public async Task ProjectPreferencesPreserveSourceAndMethodBreakpointsWatchesAndExceptionPolicy()
    {
        var store = new DebuggerPreferencesStore(root);
        var firstProject = Guid.NewGuid(); var secondProject = Guid.NewGuid();
        var preferences = new DebuggerPreferences
        {
            BreakOnThrown = true,
            Breakpoints =
            [
                new() { Path = Path.Combine(root, "Game.cs"), Line = 25 },
                new() { Path = Path.Combine(root, "Game.dll"), MethodToken = 0x06000002, IlOffset = 9, ModuleSha256 = "build-fingerprint" }
            ],
            Watches = ["player.Health", "inventory[2].Count"]
        };
        await store.SaveAsync(firstProject, preferences);
        await store.SaveAsync(secondProject, new() { Watches = ["score"] });
        var loaded = await new DebuggerPreferencesStore(root).LoadAsync(firstProject);
        Assert.True(loaded.BreakOnThrown);
        Assert.Equal(preferences.Breakpoints.Select(b => b.Id), loaded.Breakpoints.Select(b => b.Id));
        Assert.Equal(25, loaded.Breakpoints[0].Line);
        Assert.False(loaded.Breakpoints[0].IsMethod);
        Assert.Equal(0x06000002, loaded.Breakpoints[1].MethodToken);
        Assert.Equal(9, loaded.Breakpoints[1].IlOffset);
        Assert.Equal("build-fingerprint", loaded.Breakpoints[1].ModuleSha256);
        Assert.Equal(preferences.Watches, loaded.Watches);
        var second = await store.LoadAsync(secondProject);
        Assert.False(second.BreakOnThrown); Assert.Empty(second.Breakpoints); Assert.Equal("score", Assert.Single(second.Watches));
        Assert.False(File.Exists(Path.Combine(root, "profiles.json")));
    }

    [Fact]
    public async Task SavesCaptureAWholeSnapshotAndKeepThePreviousVersion()
    {
        var store = new DebuggerPreferencesStore(root); var project = Guid.NewGuid();
        var preferences = new DebuggerPreferences { Watches = ["original"] };
        var firstSave = store.SaveAsync(project, preferences);
        preferences.Watches[0] = "next";
        var secondSave = store.SaveAsync(project, preferences);
        await Task.WhenAll(firstSave, secondSave);
        var backup = JsonSerializer.Deserialize<DebuggerPreferences>(await File.ReadAllTextAsync(store.FilePath(project) + ".bak"), JsonDefaults.Options)!;
        Assert.Equal("original", Assert.Single(backup.Watches));
        Assert.Equal("next", Assert.Single((await store.LoadAsync(project)).Watches));
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(root, "debugger"), "*.tmp"));
    }

    [Theory]
    [InlineData("{\"schemaVersion\":99,\"futureData\":true}")]
    [InlineData("{\"schemaVersion\":1,\"breakpoints\":null}")]
    [InlineData("{\"schemaVersion\":1,\"watches\":[\"\"]}")]
    public async Task UnknownAndMalformedPreferencesArePreserved(string original)
    {
        var store = new DebuggerPreferencesStore(root); var project = Guid.NewGuid();
        Directory.CreateDirectory(Path.GetDirectoryName(store.FilePath(project))!);
        await File.WriteAllTextAsync(store.FilePath(project), original);
        await Assert.ThrowsAsync<InvalidDataException>(() => store.LoadAsync(project));
        Assert.Equal(original, await File.ReadAllTextAsync(store.FilePath(project)));
        Assert.False(File.Exists(store.FilePath(project) + ".bak"));
    }

    [Fact]
    public void PendingInspectionCannotSurviveResumeAnotherStopOrSelectionChange()
    {
        var lifetime = new DebuggerViewLifetime();
        var stopped = new DebugState("Stopped", 123, Generation: 4);
        long version = lifetime.Version;
        Assert.True(lifetime.IsCurrent(version, stopped, stopped));
        Assert.False(lifetime.IsCurrent(version, stopped, stopped with { Status = "Running" }));
        Assert.False(lifetime.IsCurrent(version, stopped, stopped with { Generation = 5 }));
        Assert.False(lifetime.IsCurrent(version, stopped, stopped with { ProcessId = 456 }));
        lifetime.Invalidate();
        Assert.False(lifetime.IsCurrent(version, stopped, stopped));
    }

    [Fact]
    public async Task SavedExceptionPolicyIsAppliedToTheWorkerOnAttachAndReattach()
    {
        var store = new DebuggerPreferencesStore(root); var projectId = Guid.NewGuid();
        await store.SaveAsync(projectId, new() { BreakOnThrown = true });
        await using var target = await TestTarget.StartAsync();
        await using var coordinator = new SessionCoordinator();
        var profile = new GameProfile { Id = projectId, DisplayName = "Exception fixture", ExecutablePath = target.Entry.ExecutablePath };
        TaskCompletionSource<DebugState>? exceptionStop = null;
        coordinator.EventReceived += (name, payload) =>
        {
            if (name != "debug.state") return;
            var state = payload.Deserialize<DebugState>(JsonDefaults.Options)!;
            if (state.Status == "Stopped" && state.Reason.Contains("FIRST_CHANCE", StringComparison.Ordinal)) exceptionStop?.TrySetResult(state);
        };
        for (int attachment = 0; attachment < 2; attachment++)
        {
            var preferences = await store.LoadAsync(projectId);
            await coordinator.AttachDebuggerAsync(target.Entry, profile, new DebugExceptionRequest(preferences.BreakOnThrown));
            exceptionStop = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var command = target.CommandAsync("throw");
            var stopped = await exceptionStop.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(target.Entry.ProcessId, stopped.ProcessId);
            Assert.False(command.IsCompleted);
            await coordinator.ContinueAsync();
            Assert.Equal("ok", await command);
            await coordinator.DetachDebuggerAsync();
            Assert.Equal("100", await target.CommandAsync("read"));
        }
        // Turning the preference off must also reach the fresh worker.
        await coordinator.AttachDebuggerAsync(target.Entry, profile, new DebugExceptionRequest(false));
        exceptionStop = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Assert.Equal("ok", await target.CommandAsync("throw"));
        Assert.False(exceptionStop.Task.IsCompleted);
    }

    public void Dispose() { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
}

public sealed class WorkerLocatorTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "TrainerStudio.WorkerLocatorTests", Guid.NewGuid().ToString("N"));
    private const string Project = "TrainerStudio.TrainerWorker";
    private string Touch(params string[] segments)
    {
        string path = Path.Combine([root, .. segments]);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!); File.WriteAllText(path, "fixture"); return path;
    }

    [Fact]
    public void SourceRunsUseCurrentBuildBeforeDevelopmentAndPortableCopies()
    {
        Touch("TrainerStudio.sln");
        var built = Touch("src", Project, "bin", "Debug", "net10.0-windows", Project + ".exe");
        Touch("src", Project, "bin", "Debug", "net10.0-windows", "win-x64", Project + ".exe");
        Touch("artifacts", "dev", "workers", "memory", Project + ".exe");
        Touch("artifacts", "portable", "workers", "memory", Project + ".exe");
        Assert.Equal(built, WorkerLocator.ResolvePath("memory", Project, Path.Combine(root, "src", "TrainerStudio.App", "bin", "Debug", "net10.0-windows"), root));
    }

    [Fact]
    public void DeployedAppsKeepTheirBundledWorkersEvenInsideASourceCheckout()
    {
        Touch("TrainerStudio.sln");
        Touch("src", Project, "bin", "Debug", "net10.0-windows", Project + ".exe");
        var bundled = Touch("artifacts", "portable", "workers", "memory", Project + ".exe");
        Assert.Equal(bundled, WorkerLocator.ResolvePath("memory", Project, Path.Combine(root, "artifacts", "portable"), root));
    }

    [Fact]
    public void ReleaseRunsUseReleaseBuildsAndX86NeverUsesAnUnqualifiedWorker()
    {
        Touch("TrainerStudio.sln");
        Touch("src", Project, "bin", "Debug", "net10.0-windows", Project + ".exe");
        var release = Touch("src", Project, "bin", "Release", "net10.0-windows", Project + ".exe");
        Assert.Equal(release, WorkerLocator.ResolvePath("memory", Project, Path.Combine(root, "bin", "Release"), root));
        Assert.Throws<FileNotFoundException>(() => WorkerLocator.ResolvePath("debug-x86", Project, Path.Combine(root, "bin", "Release"), root));
        var x86 = Touch("src", Project, "bin", "Release", "net10.0-windows", "win-x86", Project + ".exe");
        Assert.Equal(x86, WorkerLocator.ResolvePath("debug-x86", Project, Path.Combine(root, "bin", "Release"), root));
    }

    public void Dispose() { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
}
