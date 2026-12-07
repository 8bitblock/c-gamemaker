using System.Runtime.InteropServices;
using TrainerStudio.Core;

namespace TrainerStudio.Memory;

public sealed partial class MemorySession
{
    /// <summary>Called by the stopped-process broker. The short commit/rollback excludes PauseWrites and disposal.</summary>
    public MemoryCompareWriteResult CompareWrite(MemoryCompareWriteRequest request, CancellationToken cancellation = default,
        Func<bool>? authorized = null)
    {
        MemoryCompareValidation.Validate(request);
        lock (writeTransactionGate)
        lock (gate)
        {
            Check(request.SessionId);
            if (!CanWrite || WritesPaused) throw new InvalidOperationException("Compare-write is unavailable while writes are paused or the process is read-only.");
            return MemoryCompareEngine.Execute(new CompareMemory(this), request, Id, cancellation, authorized);
        }
    }

    private void RequireWritableData(ulong address, int count)
    {
        Check(); ValidateRange(address, count);
        ulong end = checked(address + (ulong)count);
        for (ulong cursor = address; cursor < end;)
        {
            if (NativeMethods.VirtualQueryEx(handle, (nint)cursor, out var region, (nuint)Marshal.SizeOf<NativeMethods.MemoryBasicInformation>()) == 0 ||
                region.State != 0x1000 || !Writable(region.Protect) || (region.Protect & 0xF0) != 0)
                throw new InvalidOperationException($"Address 0x{cursor:X} is not committed writable non-executable data.");
            ulong next = checked((ulong)region.BaseAddress + region.RegionSize);
            if (next <= cursor) throw new InvalidOperationException("Invalid memory region.");
            cursor = next;
        }
    }

    private sealed class CompareMemory(MemorySession session) : ICompareMemory
    {
        public byte[] Read(ulong address, int count) => session.Read(address, count, session.Id);
        public void ValidateWrite(ulong address, int count) => session.RequireWritableData(address, count);
        public void Write(ulong address, byte[] bytes) => session.Write(address, bytes, session.Id);
    }
}

internal interface ICompareMemory
{
    byte[] Read(ulong address, int count);
    void ValidateWrite(ulong address, int count);
    void Write(ulong address, byte[] bytes);
}

/// <summary>All target/thread locking belongs to the caller; this engine never retries a failed write.</summary>
internal static class MemoryCompareEngine
{
    internal static MemoryCompareWriteResult Execute(ICompareMemory memory, MemoryCompareWriteRequest request, Guid sessionId,
        CancellationToken cancellation = default, Func<bool>? authorized = null)
    {
        MemoryCompareValidation.Validate(request);
        var patches = new List<(MemoryCompareRange Range, byte[] Original)>();
        try
        {
            foreach (var range in request.Ranges)
            {
                cancellation.ThrowIfCancellationRequested();
                if (authorized?.Invoke() == false) return Result(MemoryCompareWriteOutcome.NotApplied, "The operation is no longer authorized; no changes applied.");
                byte[] original = memory.Read(range.Address, range.Expected.Length);
                if (!original.AsSpan().SequenceEqual(range.Expected))
                    return Result(MemoryCompareWriteOutcome.NotApplied, $"Expected bytes changed at 0x{range.Address:X}; no changes applied.");
                if (range.Replacement is not null)
                {
                    memory.ValidateWrite(range.Address, range.Replacement.Length);
                    patches.Add((range, original));
                }
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { return Result(MemoryCompareWriteOutcome.NotApplied, "Preflight failed; no changes applied: " + ex.GetBaseException().Message); }
        cancellation.ThrowIfCancellationRequested();
        if (authorized?.Invoke() == false) return Result(MemoryCompareWriteOutcome.NotApplied, "The operation is no longer authorized; no changes applied.");

        // From the first attempted write onward, cancellation must not interrupt restoration.
        // The caller retains the native stop and session gate through this entire section.
        int attempted = 0;
        try
        {
            foreach (var patch in patches)
            {
                attempted++;
                memory.Write(patch.Range.Address, patch.Range.Replacement!);
            }
            foreach (var patch in patches)
                if (!memory.Read(patch.Range.Address, patch.Range.Replacement!.Length).AsSpan().SequenceEqual(patch.Range.Replacement))
                    throw new IOException($"Read-back differed at 0x{patch.Range.Address:X}.");
            return Result(MemoryCompareWriteOutcome.Applied, "All replacements were applied and read back while the target was stopped.");
        }
        catch (Exception ex)
        {
            for (int index = attempted - 1; index >= 0; index--)
            {
                var patch = patches[index];
                try { memory.Write(patch.Range.Address, patch.Original); } catch { /* Verify every restoration below. */ }
            }
            bool restored = true;
            foreach (var patch in patches.Take(attempted))
            {
                try { if (!memory.Read(patch.Range.Address, patch.Original.Length).AsSpan().SequenceEqual(patch.Original)) restored = false; }
                catch { restored = false; }
            }
            return Result(restored ? MemoryCompareWriteOutcome.RolledBack : MemoryCompareWriteOutcome.Uncertain,
                restored ? "The write failed; original bytes were restored and verified. Do not automatically retry. " + ex.GetBaseException().Message
                : "The write failed and restoration could not be verified. Target state is uncertain; do not retry. " + ex.GetBaseException().Message);
        }
        MemoryCompareWriteResult Result(MemoryCompareWriteOutcome outcome, string message) => new(outcome, message, sessionId);
    }
}
