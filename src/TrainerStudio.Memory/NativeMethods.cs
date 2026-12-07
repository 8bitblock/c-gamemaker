using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace TrainerStudio.Memory;

internal static partial class NativeMethods
{
    internal const uint Query = 0x0400, Read = 0x0010, Write = 0x0020, Operation = 0x0008, Synchronize = 0x00100000;
    [DllImport("kernel32", SetLastError = true)] internal static extern SafeProcessHandle OpenProcess(uint access, bool inherit, int processId);
    [DllImport("kernel32", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool ReadProcessMemory(SafeProcessHandle process, nint address, [Out] byte[] buffer, nuint size, out nuint read);
    [DllImport("kernel32", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool WriteProcessMemory(SafeProcessHandle process, nint address, byte[] buffer, nuint size, out nuint written);
    [DllImport("kernel32", SetLastError = true)] internal static extern nuint VirtualQueryEx(SafeProcessHandle process, nint address, out MemoryBasicInformation information, nuint length);
    [DllImport("kernel32", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool IsWow64Process2(SafeProcessHandle process, out ushort processMachine, out ushort nativeMachine);
    [DllImport("kernel32", SetLastError = true)] internal static extern uint WaitForSingleObject(SafeProcessHandle handle, uint milliseconds);
    [DllImport("kernel32", SetLastError = true)] internal static extern SafeSnapshotHandle CreateToolhelp32Snapshot(uint flags, uint processId);
    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool Module32FirstW(SafeSnapshotHandle snapshot, ref ModuleEntry entry);
    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool Module32NextW(SafeSnapshotHandle snapshot, ref ModuleEntry entry);
    [DllImport("kernel32", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool CloseHandle(nint handle);
    [StructLayout(LayoutKind.Sequential)] internal struct MemoryBasicInformation { internal nint BaseAddress, AllocationBase; internal uint AllocationProtect; internal ushort PartitionId; internal nuint RegionSize; internal uint State, Protect, Type; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] internal struct ModuleEntry
    {
        internal uint Size, ModuleId, ProcessId, GlobalUsage, ProcessUsage;
        internal nint BaseAddress; internal uint BaseSize; internal nint Module;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] internal string ModuleName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] internal string ExePath;
    }
    internal sealed class SafeSnapshotHandle : SafeHandleZeroOrMinusOneIsInvalid { public SafeSnapshotHandle() : base(true) { } protected override bool ReleaseHandle() => CloseHandle(handle); }
}
