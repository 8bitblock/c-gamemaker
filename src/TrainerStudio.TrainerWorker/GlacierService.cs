using System.Diagnostics;
using System.Text.Json;
using TrainerStudio.Core;
using TrainerStudio.Memory;

namespace TrainerStudio.TrainerWorker;

internal static class GlacierService
{
    internal static async Task<GlacierResult> ExecuteAsync(MemorySession session, GlacierRequest request,
        Func<bool> stillAuthorized, CancellationToken cancellation, GlacierAbilityPersistence? abilities = null)
    {
        GlacierValidation.Validate(request);
        bool mutates = GlacierValidation.IsMutation(request.Operation);
        void Check()
        {
            cancellation.ThrowIfCancellationRequested();
            if (!stillAuthorized() || !session.IsAlive)
                throw new InvalidOperationException("This HITMAN operation belongs to an expired attachment or script run.");
            if (session.PointerSize != 8) throw new NotSupportedException("HITMAN helpers require an x64 target.");
            if (mutates && (!session.CanWrite || session.WritesPaused))
                throw new InvalidOperationException("HITMAN changes are unavailable while writes are paused or the target is read-only.");
        }
        Check();
        if (request.Property == GlacierAbilityPersistence.Command)
        {
            if (abilities?.SessionId != session.Id) throw new InvalidOperationException("Ability reapply needs the current WOA attachment.");
            return await abilities.SetAsync(request, (next, token) => ExecuteAsync(session, next, stillAuthorized, token), Check, cancellation);
        }
        using var operation = NativeGameOperationRegistry.Enter(session.Id, mutates, cancellation);
        using var process = Process.GetProcessById(session.ProcessId);
        long started = process.StartTime.ToUniversalTime().Ticks;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(operation.Cancellation);
        var monitor = Task.Run(async () =>
        {
            try
            {
                while (!lifetime.IsCancellationRequested)
                {
                    await Task.Delay(25, lifetime.Token);
                    if (!stillAuthorized() || !session.IsAlive || mutates && (session.WritesPaused || !session.CanWrite))
                    { lifetime.Cancel(); return; }
                }
            }
            catch (OperationCanceledException) { }
            catch (ObjectDisposedException) { lifetime.Cancel(); }
        }, CancellationToken.None);
        try
        {
            var runtime = await NativeGameRuntimeAttach.EnsureAsync(session, started, request, Check, lifetime.Token);
            var result = await NativeGameRuntimeClient.ExecuteAsync(session.ProcessId, started, runtime.Token, request, Check, lifetime.Token);
            if (abilities?.SessionId == session.Id && request.Operation == GlacierOperation.GetEntity &&
                request.Entity?.Kind == GlacierEntityKind.Player && request.Property.Length == 0 && result.Entity is { } player)
            {
                var properties = new Dictionary<string, GlacierPropertyValue>(player.Properties)
                {
                    [GlacierAbilityPersistence.StatusProperty] = new("ZString", JsonSerializer.SerializeToElement(abilities.Status))
                };
                result = result with { Entity = player with { Properties = properties } };
            }
            return result;
        }
        finally { lifetime.Cancel(); await monitor; }
    }
}
