using System.IO;
using TrainerStudio.App.Services;
using Xunit;

namespace TrainerStudio.AppTests;

public sealed class MakerInstanceCoordinatorTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "TrainerStudio.AppTests", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task SecondInstanceForwardsProjectToPrimaryWithoutTakingOwnership()
    {
        var received = new TaskCompletionSource<Guid?>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var primary = new MakerInstanceCoordinator(root);
        await using var secondary = new MakerInstanceCoordinator(root);
        Assert.True(primary.TryAcquirePrimary((id, _) => { received.TrySetResult(id); return Task.CompletedTask; }));
        Assert.False(secondary.TryAcquirePrimary((_, _) => throw new InvalidOperationException("Secondary must not handle requests.")));
        Guid project = Guid.NewGuid();
        await secondary.ForwardAsync(project);
        Assert.Equal(project, await received.Task.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task ActivationWithoutProfileAndQueuedRequestsAreDeliveredInOrder()
    {
        var received = new List<Guid?>();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var primary = new MakerInstanceCoordinator(root);
        await using var secondary = new MakerInstanceCoordinator(root);
        Assert.True(primary.TryAcquirePrimary(async (id, cancellation) =>
        {
            received.Add(id);
            if (received.Count == 1) await release.Task.WaitAsync(cancellation);
            if (received.Count == 3) done.TrySetResult();
        }));
        Guid first = Guid.NewGuid(), second = Guid.NewGuid();
        await secondary.ForwardAsync(null);
        await secondary.ForwardAsync(first);
        await secondary.ForwardAsync(second);
        release.TrySetResult();
        await done.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(new Guid?[] { null, first, second }, received);
    }

    [Fact]
    public async Task ClosingPrimaryReleasesOwnershipForTheNextInstance()
    {
        var primary = new MakerInstanceCoordinator(root);
        await using var next = new MakerInstanceCoordinator(root);
        Assert.True(primary.TryAcquirePrimary((_, _) => Task.CompletedTask));
        Assert.False(next.TryAcquirePrimary((_, _) => Task.CompletedTask));
        await primary.DisposeAsync();
        Assert.True(next.TryAcquirePrimary((_, _) => Task.CompletedTask));
    }

    [Fact]
    public async Task DifferentDataFoldersCanHaveSeparateMakerInstances()
    {
        await using var first = new MakerInstanceCoordinator(root);
        await using var second = new MakerInstanceCoordinator(Path.Combine(root, "other"));
        Assert.True(first.TryAcquirePrimary((_, _) => Task.CompletedTask));
        Assert.True(second.TryAcquirePrimary((_, _) => Task.CompletedTask));
    }

    public void Dispose()
    {
        string expectedParent = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "TrainerStudio.AppTests")) + Path.DirectorySeparatorChar;
        string target = Path.GetFullPath(root);
        if (target.StartsWith(expectedParent, StringComparison.OrdinalIgnoreCase) && Directory.Exists(target)) Directory.Delete(target, recursive: true);
    }
}
