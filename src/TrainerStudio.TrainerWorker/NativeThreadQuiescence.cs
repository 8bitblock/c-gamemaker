using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using TrainerStudio.Core;
using TrainerStudio.Memory;

namespace TrainerStudio.TrainerWorker;

internal sealed record NativeThreadBlock(int ThreadId, string Kind, ulong Address, ulong? StackAddress = null);

// Called only inside NativeStoppedProcess.Run. A pause alone is insufficient for
// a multi-field value: a suspended reader could hold the old half in a register.
// This conservative check rejects active code AND any possible return address
// into that code on each thread's entire active native stack. False positives
// deliberately result in no write. It does not infer which game code to protect.
internal static class NativeThreadQuiescence
{
    private const int MaximumThreads = 256;
    private const int MaximumThreadStack = 2 * 1024 * 1024;
    private const int MaximumTotalStack = 16 * 1024 * 1024;
    internal static string? BlockReason(MemorySession session, IReadOnlyList<MemoryCodeRange> ranges, CancellationToken cancellation,
        Action<NativeThreadBlock>? onBlock = null)
    {
        if (ranges.Count == 0) return null;
        if (session.PointerSize != 8) return "Thread quiescence requires an x64 target; no changes applied.";
        if (ranges.Count > 128) throw new ArgumentException("At most 128 protected code ranges are allowed.");
        var modules = session.Modules();
        var absolute = new List<(ulong Start, ulong End)>();
        foreach (var range in ranges)
        {
            if (range is null || string.IsNullOrWhiteSpace(range.Module) || Path.GetFileName(range.Module) != range.Module || range.Length == 0)
                throw new ArgumentException("A protected code range needs a module basename and nonempty RVA span.");
            var matches = modules.Where(m => string.Equals(m.Name, range.Module, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (matches.Length != 1 || (ulong)range.Rva + range.Length > matches[0].Size)
                return "A protected code range is absent, ambiguous, or outside its module; no changes applied.";
            absolute.Add((checked(matches[0].Address + range.Rva), checked(matches[0].Address + range.Rva + range.Length)));
        }
        var timer = Stopwatch.StartNew();
        int total = 0;
        using var process = Process.GetProcessById(session.ProcessId);
        var threads = process.Threads.Cast<ProcessThread>().ToArray();
        try
        {
            if (threads.Length is 0 or > MaximumThreads) return "The complete target thread set exceeds the inspection bound; no changes applied.";
            foreach (var thread in threads)
            {
                cancellation.ThrowIfCancellationRequested();
                if (timer.ElapsedMilliseconds > 2000) return "Thread inspection exceeded its two-second bound; no changes applied.";
                nint handle = OpenThread(0x0008 | 0x0040, false, (uint)thread.Id); // GET_CONTEXT | QUERY_INFORMATION
                if (handle == 0) return "A target thread could not be inspected; no changes applied.";
                try
                {
                    if (GetProcessIdOfThread(handle) != (uint)session.ProcessId)
                        return "A target thread identity changed; no changes applied.";
                    // AMD64 CONTEXT requires 16-byte alignment. Only CONTROL is
                    // requested; offsets are the Windows x64 ABI, not game data.
                    nint allocation = Marshal.AllocHGlobal(1232 + 15);
                    ulong ip, sp;
                    try
                    {
                        nint context = (nint)(((long)allocation + 15) & ~15L);
                        Marshal.Copy(new byte[1232], 0, context, 1232);
                        Marshal.WriteInt32(context, 48, 0x00100001);
                        if (!GetThreadContext(handle, context)) return "A stopped thread context is unavailable; no changes applied.";
                        sp = unchecked((ulong)Marshal.ReadInt64(context, 152));
                        ip = unchecked((ulong)Marshal.ReadInt64(context, 248));
                    }
                    finally { Marshal.FreeHGlobal(allocation); }
                    if (Contains(ip, absolute))
                    {
                        Report(new(thread.Id, "rip", ip));
                        return "A game value reader or writer is in progress; no changes applied. Activate again after it finishes.";
                    }
                    if (NtQueryInformationThread(handle, 0, out var basic, Marshal.SizeOf<ThreadBasicInformation>(), out _) != 0 || basic.Teb == 0)
                        return "The thread stack bounds could not be established; no changes applied.";
                    byte[] tib = session.Read(checked((ulong)basic.Teb + 8), 48);
                    if (BinaryPrimitives.ReadUInt64LittleEndian(tib.AsSpan(40)) != (ulong)basic.Teb)
                        return "The native thread information block is inconsistent; no changes applied.";
                    // NT_TIB.FiberData/Version is the public SDK union at +0x20.
                    // A real fiber object is a user pointer above the reserved
                    // first 64 KiB. Low values are the non-pointer Version arm.
                    // Dormant fiber stacks cannot be inspected by this service.
                    if (BinaryPrimitives.ReadUInt64LittleEndian(tib.AsSpan(24)) >= 65536)
                        return "A thread has fiber state with potentially uninspected stacks; no changes applied.";
                    ulong stackBase = BinaryPrimitives.ReadUInt64LittleEndian(tib), stackLimit = BinaryPrimitives.ReadUInt64LittleEndian(tib.AsSpan(8));
                    if ((sp & 7) != 0 || sp < stackLimit || sp >= stackBase || stackBase - sp > MaximumThreadStack || stackBase > 0x0000_8000_0000_0000UL)
                        return "A thread uses unsupported or oversized stack bounds; no changes applied.";
                    int size = checked((int)(stackBase - sp));
                    total = checked(total + size);
                    if (total > MaximumTotalStack) return "The total active stack inspection bound was exceeded; no changes applied.";
                    for (int offset = 0; offset < size; offset += 65536)
                    {
                        cancellation.ThrowIfCancellationRequested();
                        if (timer.ElapsedMilliseconds > 2000) return "Thread inspection exceeded its two-second bound; no changes applied.";
                        byte[] stack = session.Read(sp + (ulong)offset, Math.Min(65536, size - offset));
                        if (TryFindReturnAddress(stack, absolute, out ulong address, out int slot))
                        {
                            Report(new(thread.Id, "stack", address, checked(sp + (ulong)offset + (ulong)slot)));
                            return "A possible game value operation remains on a thread stack; no changes applied. Activate again after it finishes.";
                        }
                    }
                }
                finally { CloseHandle(handle); }
            }
            return null;
        }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException or ArgumentOutOfRangeException or OverflowException)
        {
            return "Complete thread quiescence could not be established; no changes applied. " + error.Message;
        }
        finally { foreach (var thread in threads) thread.Dispose(); }
        void Report(NativeThreadBlock block)
        {
            try { onBlock?.Invoke(block); }
            catch { /* Diagnostic observers cannot change the default refusal behavior. */ }
        }
    }

    private static bool Contains(ulong value, IReadOnlyList<(ulong Start, ulong End)> ranges) => ranges.Any(range => value >= range.Start && value <= range.End);
    internal static bool ContainsReturnAddress(ReadOnlySpan<byte> stack, IReadOnlyList<(ulong Start, ulong End)> ranges)
        => TryFindReturnAddress(stack, ranges, out _, out _);
    internal static bool TryFindReturnAddress(ReadOnlySpan<byte> stack, IReadOnlyList<(ulong Start, ulong End)> ranges, out ulong address, out int offset)
    {
        for (int i = 0; i + 8 <= stack.Length; i += 8)
        {
            ulong candidate = BinaryPrimitives.ReadUInt64LittleEndian(stack[i..]);
            if (Contains(candidate, ranges)) { address = candidate; offset = i; return true; }
        }
        address = 0; offset = -1; return false;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct ThreadBasicInformation
    {
        internal nint ExitStatus, Teb, ProcessId, ThreadId, Affinity;
        internal int Priority, BasePriority;
    }
    [DllImport("kernel32.dll", SetLastError = true)] private static extern nint OpenThread(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint id);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetThreadContext(nint thread, nint context);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern uint GetProcessIdOfThread(nint thread);
    [DllImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool CloseHandle(nint handle);
    [DllImport("ntdll.dll")] private static extern int NtQueryInformationThread(nint thread, int informationClass, out ThreadBasicInformation information, int length, out int returnedLength);
}
