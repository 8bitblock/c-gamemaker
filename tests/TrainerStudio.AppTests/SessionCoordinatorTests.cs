using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text.Json;
using TrainerStudio.App.Services;
using TrainerStudio.Core;
using Xunit;

[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace TrainerStudio.AppTests;

public sealed class SessionCoordinatorTests
{
    [Fact]
    public async Task TargetExitClearsCoordinatorAndNextAttachHasFreshIdentity()
    {
        await using var first = await TestTarget.StartAsync();
        await using var coordinator = new SessionCoordinator();
        await coordinator.AttachMemoryAsync(first.Entry);
        var initial = coordinator.MemoryState!.SessionId;
        await first.ExitAsync();
        await EventuallyAsync(() => Task.FromResult(coordinator.MemoryState is null && coordinator.Target is null));
        await using var second = await TestTarget.StartAsync();
        await coordinator.AttachMemoryAsync(second.Entry);
        Assert.NotEqual(initial, coordinator.MemoryState!.SessionId);
        Assert.Equal(second.Entry.ProcessId, coordinator.Target!.ProcessId);
        await Assert.ThrowsAsync<InvalidOperationException>(() => coordinator.WriteMemoryAsync(new(second.Address, "5", SessionId: initial)));
        await coordinator.WriteMemoryAsync(new(second.Address, "7", SessionId: coordinator.MemoryState.SessionId));
        Assert.Equal("7", await second.CommandAsync("read"));
    }

    [Fact]
    public async Task DebugStateEventsGateWritesAndFailedDetachRequiresSessionReset()
    {
        await using var target = await TestTarget.StartAsync();
        await using var coordinator = new SessionCoordinator();
        await coordinator.AttachMemoryAsync(target.Entry);
        await using var eventSource = new RpcClient(TestTarget.FindBuilt("src", "TrainerStudio.TrainerWorker", ".exe"));
        typeof(SessionCoordinator).GetProperty(nameof(SessionCoordinator.Debugger))!.SetValue(coordinator, eventSource);
        await DeliverDebugStateAsync(coordinator, new("Stopped", ProcessId: target.Entry.ProcessId));
        await Assert.ThrowsAsync<InvalidOperationException>(() => coordinator.WriteMemoryAsync(new(target.Address, "555", SessionId: coordinator.MemoryState!.SessionId)));
        Assert.Equal("100", await target.CommandAsync("read"));
        await DeliverDebugStateAsync(coordinator, new("Running", ProcessId: target.Entry.ProcessId));
        await coordinator.WriteMemoryAsync(new(target.Address, "666", SessionId: coordinator.MemoryState!.SessionId));
        Assert.Equal("666", await target.CommandAsync("read"));
        await DeliverDebugStateAsync(coordinator, new("Stopped", ProcessId: target.Entry.ProcessId));
        // This event-only stand-in intentionally rejects debug.detach. A failed
        // transport detach must retain the write barrier instead of silently resuming.
        await Assert.ThrowsAsync<InvalidOperationException>(() => coordinator.DetachDebuggerAsync());
        Assert.Equal("Error", coordinator.DebugState.Status);
        await Assert.ThrowsAsync<InvalidOperationException>(() => coordinator.WriteMemoryAsync(new(target.Address, "777", SessionId: coordinator.MemoryState!.SessionId)));
        Assert.Equal("666", await target.CommandAsync("read"));
        var previousSession = coordinator.MemoryState!.SessionId;
        await coordinator.DetachAsync();
        await coordinator.AttachMemoryAsync(target.Entry);
        Assert.NotEqual(previousSession, coordinator.MemoryState!.SessionId);
        await coordinator.WriteMemoryAsync(new(target.Address, "777", SessionId: coordinator.MemoryState!.SessionId));
        Assert.Equal("777", await target.CommandAsync("read"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UiWorkerDisconnectCleansUpScriptForegroundThreadsWithoutTerminatingTarget(bool abruptWorkerExit)
    {
        await using var target = await TestTarget.StartAsync();
        await using var coordinator = new SessionCoordinator();
        await coordinator.AttachMemoryAsync(target.Entry);
        var scriptPid = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        coordinator.EventReceived += (name, data) =>
        {
            if (name == "script.log" && int.TryParse(data.Deserialize<ScriptLog>(JsonDefaults.Options)!.Message, out int id)) scriptPid.TrySetResult(id);
        };
        await coordinator.RequireTrainer().InvokeAsync<OperationResult>("script.run", new ScriptRunRequest("new Thread(() => { while (true) Thread.Sleep(1000); }).Start(); Log(Environment.ProcessId);"));
        using var ownedScript = Process.GetProcessById(await scriptPid.Task.WaitAsync(TimeSpan.FromSeconds(15)));
        if (abruptWorkerExit)
        {
            // Kill only the owned trainer transport, leaving its script child alive
            // long enough to verify that parent EOF ends the script lifetime job.
            var ownedTrainer = (Process)typeof(RpcClient).GetField("process", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(coordinator.Trainer)!;
            ownedTrainer.Kill(entireProcessTree: false);
            await ownedTrainer.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
        else await coordinator.Trainer!.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(15));
        await ownedScript.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("100", await target.CommandAsync("read"));
        Assert.Null(coordinator.MemoryState);
    }

    private static Task DeliverDebugStateAsync(SessionCoordinator coordinator, DebugState state)
    {
        // Exercise the event coordinator against the real trainer worker without
        // requiring a second managed-debugger attachment to the fixture.
        var handler = typeof(SessionCoordinator).GetMethod("HandleDebugStateAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        return (Task)handler.Invoke(coordinator, [coordinator.Debugger!, JsonSerializer.SerializeToElement(state, JsonDefaults.Options)])!;
    }
    private static async Task EventuallyAsync(Func<Task<bool>> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        do { if (await condition()) return; await Task.Delay(40); } while (DateTime.UtcNow < deadline);
        Assert.Fail("The session did not reach the expected state within 10 seconds.");
    }
}

internal sealed class TestTarget(Process process, ulong address) : IAsyncDisposable
{
    internal ulong Address => address;
    internal ProcessEntry Entry => new(process.Id, process.ProcessName, process.MainModule!.FileName, process.StartTime.ToUniversalTime().Ticks, "x64");
    internal static async Task<TestTarget> StartAsync()
    {
        var start = new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet", "dotnet.exe")) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add(FindBuilt("tests", "TrainerStudio.MemoryFixture", ".dll"));
        var process = Process.Start(start)!;
        string? line = await process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10));
        if (line is null) throw new InvalidOperationException(await process.StandardError.ReadToEndAsync());
        using var doc = JsonDocument.Parse(line);
        return new(process, doc.RootElement.GetProperty("valueAddress").GetUInt64());
    }
    internal async Task<string> CommandAsync(string command)
    {
        await process.StandardInput.WriteLineAsync(command); await process.StandardInput.FlushAsync();
        return await process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5)) ?? throw new IOException("Target exited unexpectedly.");
    }
    internal async Task ExitAsync()
    {
        if (process.HasExited) return;
        await process.StandardInput.WriteLineAsync("exit"); await process.StandardInput.FlushAsync();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
    }
    public async ValueTask DisposeAsync()
    {
        try { await ExitAsync(); } catch { if (!process.HasExited) process.Kill(); }
        process.Dispose();
    }
    internal static string FindBuilt(string category, string project, string extension, string framework = "net10.0-windows")
    {
        string configuration = AppContext.BaseDirectory.Contains(Path.DirectorySeparatorChar + "Release" + Path.DirectorySeparatorChar) ? "Release" : "Debug";
        for (DirectoryInfo? root = new(AppContext.BaseDirectory); root is not null; root = root.Parent)
        {
            string path = Path.Combine(root.FullName, category, project, "bin", configuration, framework, project + extension);
            if (File.Exists(path)) return path;
        }
        throw new FileNotFoundException($"Build {project} before running integration tests.");
    }
}
