using System.Diagnostics;
using TrainerStudio.Core;
using TrainerStudio.Memory;

namespace TrainerStudio.TrainerWorker;

internal static class AdapterService
{
    internal static async Task<AdapterCallResult> ExecuteAsync(MemorySession session, IReadOnlyList<AdapterDefinition> adapters,
        string? acceptedFingerprint, AdapterCallRequest request, Func<bool> stillAuthorized, CancellationToken cancellation)
    {
        if (!stillAuthorized() || request.SessionId is { } expected && expected != session.Id) throw new InvalidOperationException("This adapter request belongs to an expired game session.");
        var adapter = adapters.SingleOrDefault(adapter => adapter.Id == request.AdapterId) ?? throw new InvalidOperationException("This script has no saved adapter with that identity.");
        if (session.PointerSize != 8) throw new NotSupportedException("Game adapters currently support x64 targets.");
        AdapterAssetStore.Verify(adapter);
        if (acceptedFingerprint is null || !acceptedFingerprint.Equals(adapter.ExpectedTargetSha256, StringComparison.OrdinalIgnoreCase) ||
            !acceptedFingerprint.Equals(await BuildFingerprint.ComputeAsync(session.ExecutablePath), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Adapter actions require their exact accepted game build. Review and rebuild the adapter for this version.");
        AdapterAssetStore.VerifyTargetModules(adapter, session.ExecutablePath);
        _ = AdapterValidation.Arguments(adapter, request);
        bool mutates = adapter.Commands.Any(command => command.Id == request.CommandId && command.Mutates);
        if (session.WritesPaused || mutates && !session.CanWrite) throw new InvalidOperationException("Adapter actions are unavailable while writes are paused or the target is read-only.");
        using var process = Process.GetProcessById(session.ProcessId);
        long started = process.StartTime.ToUniversalTime().Ticks;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        // Keep an outstanding pipe call tied to this exact attachment, including debugger pauses.
        var monitor = Task.Run(async () =>
        {
            try
            {
                while (!lifetime.IsCancellationRequested)
                {
                    await Task.Delay(20, lifetime.Token);
                    if (!stillAuthorized() || !session.IsAlive || session.WritesPaused) { lifetime.Cancel(); return; }
                }
            }
            catch (OperationCanceledException) { }
            catch (ObjectDisposedException) { lifetime.Cancel(); }
        }, CancellationToken.None);
        try
        {
            if (!stillAuthorized() || session.WritesPaused) throw new OperationCanceledException("The adapter session changed.");
            return await AdapterClient.ExecuteAsync(adapter, session.ProcessId, started, request, lifetime.Token);
        }
        finally { lifetime.Cancel(); await monitor; }
    }
}
