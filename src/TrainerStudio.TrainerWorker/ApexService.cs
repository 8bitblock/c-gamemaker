using System.Diagnostics;
using TrainerStudio.Core;
using TrainerStudio.Memory;

namespace TrainerStudio.TrainerWorker;

internal static class ApexService
{
    internal static async Task<ApexResult> ExecuteAsync(MemorySession session, ApexRequest request,
        Func<bool> stillAuthorized, CancellationToken cancellation)
    {
        ApexValidation.Validate(request);
        bool mutates = ApexValidation.IsMutation(request.Operation);
        void Check()
        {
            cancellation.ThrowIfCancellationRequested();
            if (!stillAuthorized() || !session.IsAlive)
                throw new InvalidOperationException("This theHunter operation belongs to an expired attachment or script run.");
            if (session.PointerSize != 8) throw new NotSupportedException("theHunter helpers require an x64 target.");
            if (mutates && (!session.CanWrite || session.WritesPaused))
                throw new InvalidOperationException("theHunter changes are unavailable while writes are paused or the target is read-only.");
        }
        Check();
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
            return await NativeGameRuntimeClient.ExecuteAsync(session.ProcessId, started, runtime.Token, request, Check, lifetime.Token);
        }
        finally { lifetime.Cancel(); await monitor; }
    }
}
