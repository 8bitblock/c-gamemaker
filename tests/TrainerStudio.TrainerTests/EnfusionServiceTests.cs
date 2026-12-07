using TrainerStudio.Core;
using TrainerStudio.Memory;
using TrainerStudio.TrainerWorker;
using Xunit;

namespace TrainerStudio.TrainerTests;

public sealed class EnfusionServiceTests
{
    [Fact]
    public async Task ExpiredAndCancelledRequestsCannotReachRuntimePreparation()
    {
        await using var fixture = await Fixture.StartAsync();
        using var session = new MemorySession(new(fixture.Info.ProcessId));
        var request = new EnfusionRequest(EnfusionOperation.GetPlayer, EnfusionNativeBuild.Module, EnfusionNativeBuild.Sha256);
        var expired = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            EnfusionService.ExecuteAsync(session, request, () => false, CancellationToken.None));
        Assert.Contains("expired attachment", expired.Message);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            EnfusionService.ExecuteAsync(session, request, () => true, new CancellationToken(canceled: true)));
        Assert.DoesNotContain(session.Modules(), module => Path.GetFileName(module.Path) == NativeGameRuntimeAssets.RuntimeName);
        Assert.Equal("100", await fixture.CommandAsync("read"));
    }

    [Fact]
    public async Task PausedReadStillRejectsTheWrongExecutableBeforeLoadingAnything()
    {
        await using var fixture = await Fixture.StartAsync();
        using var session = new MemorySession(new(fixture.Info.ProcessId));
        session.PauseWrites(true);
        var request = new EnfusionRequest(EnfusionOperation.Describe, EnfusionNativeBuild.Module, EnfusionNativeBuild.Sha256);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            EnfusionService.ExecuteAsync(session, request, () => true, CancellationToken.None));
        Assert.Contains("different executable", error.Message);
        Assert.True(session.WritesPaused);
        Assert.DoesNotContain(session.Modules(), module => Path.GetFileName(module.Path) == NativeGameRuntimeAssets.RuntimeName);
        Assert.Equal("100", await fixture.CommandAsync("read"));
        session.Dispose();
        NativeGameOperationRegistry.Forget(session.Id);
    }
}
