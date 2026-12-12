using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using TrainerStudio.Core;

namespace TrainerStudio.Memory;

public sealed record MemoryRegion(ulong Address, ulong Size, bool Writable);
public sealed record TargetModule(string Name, string Path, ulong Address, uint Size);

public sealed partial class MemorySession : IDisposable
{
    private readonly object gate = new();
    private readonly object writeTransactionGate = new();
    private readonly SafeProcessHandle handle;
    private bool disposed;
    public Guid Id { get; } = Guid.NewGuid();
    public int ProcessId { get; }
    public int PointerSize { get; }
    public bool CanWrite { get; }
    public bool WritesPaused { get; private set; }
    public string ExecutablePath { get; }
    public bool IsAlive { get { lock (gate) return !disposed && NativeMethods.WaitForSingleObject(handle, 0) == 258; } }
    public MemorySession(AttachRequest request)
    {
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess) throw new PlatformNotSupportedException("The memory worker requires 64-bit Windows.");
        ProcessId = request.ProcessId;
        using var process = Process.GetProcessById(request.ProcessId);
        if (request.StartTimeUtcTicks is { } expected && process.StartTime.ToUniversalTime().Ticks != expected) throw new InvalidOperationException("That process has exited; select its new instance.");
        ExecutablePath = process.MainModule?.FileName ?? "";
        handle = NativeMethods.OpenProcess(NativeMethods.Query | NativeMethods.Read | NativeMethods.Write | NativeMethods.Operation | NativeMethods.Synchronize, false, ProcessId);
        CanWrite = !handle.IsInvalid;
        if (handle.IsInvalid)
        {
            handle.Dispose();
            handle = NativeMethods.OpenProcess(NativeMethods.Query | NativeMethods.Read | NativeMethods.Synchronize, false, ProcessId);
        }
        if (handle.IsInvalid) { handle.Dispose(); throw new Win32Exception(Marshal.GetLastWin32Error(), "Unable to open this process. Its permissions may require running Trainer Studio as administrator."); }
        if (!NativeMethods.IsWow64Process2(handle, out ushort machine, out ushort native)) { handle.Dispose(); throw new Win32Exception(Marshal.GetLastWin32Error()); }
        if (machine != 0 && machine != 0x014c || machine == 0 && native != 0x8664) { handle.Dispose(); throw new NotSupportedException("Only x86 and x64 target processes are supported."); }
        PointerSize = machine == 0x014c ? 4 : 8;
        if (!IsAlive) { Dispose(); throw new InvalidOperationException("The selected process has exited."); }
    }
    public MemoryStatus Status => new(Id, ProcessId, PointerSize == 4 ? "x86" : "x64", IsAlive, CanWrite, WritesPaused, ExecutablePath);
    public void PauseWrites(bool paused) { lock (gate) { Check(); WritesPaused = paused; } }
    private void Check(Guid? expected = null)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (expected is { } id && id != Id) throw new InvalidOperationException("This address belongs to an earlier process session. Resolve it again.");
        if (NativeMethods.WaitForSingleObject(handle, 0) != 258) throw new InvalidOperationException("The target process has exited.");
    }
    public byte[] Read(ulong address, int count, Guid? expected = null)
    {
        if (count < 1 || count > 1024 * 1024) throw new ArgumentOutOfRangeException(nameof(count));
        lock (gate)
        {
            Check(expected); ValidateRange(address, count);
            var data = new byte[count];
            if (!NativeMethods.ReadProcessMemory(handle, (nint)address, data, (nuint)count, out var read) || read != (nuint)count) throw new Win32Exception(Marshal.GetLastWin32Error(), $"Could not read {count} bytes at 0x{address:X}.");
            return data;
        }
    }
    public bool TryRead(ulong address, int count, out byte[] data)
    {
        try { data = Read(address, count); return true; }
        catch (Win32Exception) { data = []; return false; }
    }
    /// <summary>Reads directly into a caller-owned buffer without allocating. Used by the scanner's pooled chunk and refine passes.</summary>
    public bool TryReadInto(ulong address, byte[] buffer, int count, Guid? expected = null)
    {
        if (count < 1 || count > 1024 * 1024 || count > buffer.Length) throw new ArgumentOutOfRangeException(nameof(count));
        lock (gate)
        {
            Check(expected); ValidateRange(address, count);
            return NativeMethods.ReadProcessMemory(handle, (nint)address, buffer, (nuint)count, out var read) && read == (nuint)count;
        }
    }
    public void Write(ulong address, byte[] bytes, Guid? expected = null, bool skipWhenPaused = false)
    {
        if (bytes.Length < 1 || bytes.Length > 1024 * 1024) throw new ArgumentOutOfRangeException(nameof(bytes));
        lock (writeTransactionGate)
        lock (gate)
        {
            Check(expected); ValidateRange(address, bytes.Length);
            if (!CanWrite) throw new UnauthorizedAccessException("The target was opened read-only.");
            if (WritesPaused) { if (skipWhenPaused) return; throw new InvalidOperationException("Trainer writes are paused while the debugger is stopped."); }
            ulong end = address + (ulong)bytes.Length;
            for (ulong cursor = address; cursor < end;)
            {
                if (NativeMethods.VirtualQueryEx(handle, (nint)cursor, out var region, (nuint)Marshal.SizeOf<NativeMethods.MemoryBasicInformation>()) == 0 || region.State != 0x1000 || !Writable(region.Protect)) throw new InvalidOperationException($"Address 0x{cursor:X} is not writable data memory.");
                ulong next = (ulong)region.BaseAddress + region.RegionSize;
                if (next <= cursor) throw new InvalidOperationException("Invalid memory region.");
                cursor = next;
            }
            if (!NativeMethods.WriteProcessMemory(handle, (nint)address, bytes, (nuint)bytes.Length, out var written) || written != (nuint)bytes.Length) throw new Win32Exception(Marshal.GetLastWin32Error(), $"Could not write {bytes.Length} bytes at 0x{address:X}.");
        }
    }
    /// <summary>Serializes a managed read/modify/read-back transaction against brokered writes. PauseWrites remains an immediate barrier.</summary>
    public T WithWriteTransaction<T>(Func<T> action)
    {
        ArgumentNullException.ThrowIfNull(action);
        lock (writeTransactionGate) return action();
    }
    private void ValidateRange(ulong address, int count)
    {
        ulong maximum = PointerSize == 4 ? 0x1_0000_0000UL : 0x0000_8000_0000_0000UL;
        if (address >= maximum || (ulong)count > maximum - address) throw new ArgumentOutOfRangeException(nameof(address), "Address is outside the target's address space.");
    }
    private static bool Readable(uint protect) => (protect & 0x101) == 0 && (protect & 0xEE) != 0;
    private static bool Writable(uint protect) => (protect & 0x101) == 0 && (protect & 0xCC) != 0;
    public IEnumerable<MemoryRegion> Regions(ulong start = 0, ulong end = 0, bool writableOnly = false, bool requireComplete = false)
    {
        ulong maximum = PointerSize == 4 ? 0x1_0000_0000UL : 0x0000_8000_0000_0000UL;
        if (requireComplete && (start >= maximum || end > maximum || end != 0 && end < start))
            throw new ArgumentOutOfRangeException(nameof(end), "The entire module must be inside the target address space to confirm a unique signature.");
        end = end == 0 ? maximum : Math.Min(maximum, end);
        for (ulong cursor = start; cursor < end;)
        {
            NativeMethods.MemoryBasicInformation info;
            lock (gate)
            {
                Check();
                if (NativeMethods.VirtualQueryEx(handle, (nint)cursor, out info, (nuint)Marshal.SizeOf<NativeMethods.MemoryBasicInformation>()) == 0)
                {
                    if (requireComplete) throw new Win32Exception(Marshal.GetLastWin32Error(), "The module memory regions could not be enumerated completely. A unique signature cannot be confirmed.");
                    yield break;
                }
            }
            ulong regionEnd = (ulong)info.BaseAddress + info.RegionSize;
            if (regionEnd <= cursor)
            {
                if (requireComplete) throw new InvalidOperationException("The module memory region was invalid. A unique signature cannot be confirmed.");
                yield break;
            }
            if (info.State == 0x1000 && Readable(info.Protect) && (!writableOnly || Writable(info.Protect))) yield return new(cursor, Math.Min(regionEnd, end) - cursor, Writable(info.Protect));
            cursor = regionEnd;
        }
    }
    public IReadOnlyList<TargetModule> Modules()
    {
        lock (gate)
        {
            Check();
            for (int attempt = 0; attempt < 5; attempt++)
            {
                using var snapshot = NativeMethods.CreateToolhelp32Snapshot(PointerSize == 4 ? 0x18u : 0x8u, (uint)ProcessId);
                if (snapshot.IsInvalid) { if (Marshal.GetLastWin32Error() == 24) continue; throw new Win32Exception(Marshal.GetLastWin32Error()); }
                var modules = new List<TargetModule>();
                var entry = new NativeMethods.ModuleEntry { Size = (uint)Marshal.SizeOf<NativeMethods.ModuleEntry>(), ModuleName = "", ExePath = "" };
                if (!NativeMethods.Module32FirstW(snapshot, ref entry)) throw new Win32Exception(Marshal.GetLastWin32Error());
                do { modules.Add(new(entry.ModuleName, entry.ExePath, (ulong)entry.BaseAddress, entry.BaseSize)); } while (NativeMethods.Module32NextW(snapshot, ref entry));
                // A WOW64 snapshot may also contain its native 64-bit host modules.
                return modules.Where(x => PointerSize != 4 || x.Address <= uint.MaxValue).DistinctBy(x => x.Address).ToArray();
            }
            throw new InvalidOperationException("The target's module list is changing. Try again.");
        }
    }
    public ulong Resolve(AddressRecipe recipe, CancellationToken cancellation = default) =>
        AddressRecipeResolver.Resolve(new SessionRecipeMemory(this), recipe, cancellation);
    public static ulong AddOffset(ulong address, long offset) => offset >= 0 ? checked(address + (ulong)offset) : checked(address - (ulong)(-(offset + 1)) - 1);
    public ulong FindUniquePattern(TargetModule module, string pattern, CancellationToken cancellation = default) =>
        AddressRecipeResolver.FindUniquePattern(new SessionRecipeMemory(this), module, pattern, cancellation);
    public void Dispose() { lock (gate) { if (disposed) return; disposed = true; handle.Dispose(); } }
}
