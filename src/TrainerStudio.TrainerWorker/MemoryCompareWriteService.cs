using System.Diagnostics;
using TrainerStudio.Core;
using TrainerStudio.Memory;

namespace TrainerStudio.TrainerWorker;

internal static class MemoryCompareWriteService
{
    internal static MemoryCompareWriteResult Execute(MemorySession session, MemoryCompareWriteRequest request,
        CancellationToken cancellation = default, Func<bool>? authorized = null)
    {
        MemoryCompareValidation.Validate(request);
        // Own the request's arrays for the whole stop/commit, including direct in-process callers.
        request = request with { Ranges = request.Ranges.Select(range => range with
            { Expected = (byte[])range.Expected.Clone(), Replacement = range.Replacement is null ? null : (byte[])range.Replacement.Clone() }).ToArray(),
            ForbiddenCodeRanges = request.ForbiddenCodeRanges?.ToArray() };
        if (!string.Equals(Path.GetFileNameWithoutExtension(Environment.ProcessPath), "TrainerStudio.TrainerWorker", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Compare-write must run inside the disposable trainer worker.");
        Guid identity = session.Id;
        using var process = Process.GetProcessById(session.ProcessId);
        long started = process.StartTime.ToUniversalTime().Ticks;
        _ = process.Handle;
        Check();
        var elapsed = Stopwatch.StartNew();
        return NativeStoppedProcess.Run(session.ProcessId, () => session.WithWriteTransaction(() =>
        {
            Check(); process.Refresh();
            if (process.HasExited || process.StartTime.ToUniversalTime().Ticks != started ||
                !string.Equals(process.MainModule?.FileName, session.ExecutablePath, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("The attached process identity changed during compare-write.");
            // Reserve two seconds for the bounded thread scan and two more for commit/rollback.
            string? reason = NativeCodeIntegrity.BlockReason(session, request.ForbiddenCodeRanges ?? [], cancellation,
                () => elapsed.ElapsedMilliseconds < 8_000 && authorized?.Invoke() != false && session.IsAlive);
            if (reason is not null) return new MemoryCompareWriteResult(MemoryCompareWriteOutcome.NotApplied, reason, identity);
            reason = NativeThreadQuiescence.BlockReason(session, request.ForbiddenCodeRanges ?? [], cancellation);
            if (reason is not null) return new MemoryCompareWriteResult(MemoryCompareWriteOutcome.NotApplied, reason, identity);
            Check();
            // Leave at least two seconds of the native-stop watchdog for the small commit/rollback.
            return session.CompareWrite(request with { SessionId = identity }, cancellation,
                () => elapsed.ElapsedMilliseconds < 10_000 && authorized?.Invoke() != false && session.IsAlive);
        }));

        void Check()
        {
            cancellation.ThrowIfCancellationRequested();
            if (!session.IsAlive || request.SessionId is { } expected && expected != identity || authorized?.Invoke() == false)
                throw new InvalidOperationException("The compare-write is no longer authorized for this process session.");
            if (!session.CanWrite || session.WritesPaused) throw new InvalidOperationException("Compare-write is unavailable while writes are paused or the process is read-only.");
        }
    }
}
