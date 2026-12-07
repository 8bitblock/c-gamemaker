using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Text;

namespace TrainerStudio.TrainerWorker;

// This is deliberately internal. No caller can retain a pause scope or an address
// after the callback returns. The dedicated debugger thread owns the OS debug object.
internal static class NativeStoppedProcess
{
    private static readonly object Gate = new();

    internal static T Run<T>(int processId, Func<T> action, int deadlineMilliseconds = 12000)
    {
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess)
            throw new PlatformNotSupportedException("The Managed field helper requires a 64-bit Windows trainer worker.");
        if (processId == Environment.ProcessId) throw new ArgumentException("Cannot inspect the helper's own process.");
        if (!Monitor.TryEnter(Gate)) throw new InvalidOperationException("A managed field operation is already running.");
        try
        {
            T? result = default;
            ExceptionDispatchInfo? failure = null;
            var owner = new Thread(() =>
            {
                try { result = RunOnDebuggerThread(processId, action, deadlineMilliseconds); }
                catch (Exception ex) { failure = ExceptionDispatchInfo.Capture(ex); }
            }) { IsBackground = true, Name = "Managed field bounded inspection" };
            owner.Start();
            owner.Join(); // Thread exit is also the OS auto-detach fallback.
            failure?.Throw();
            return result!;
        }
        finally { Monitor.Exit(Gate); }
    }

    private static T RunOnDebuggerThread<T>(int processId, Func<T> action, int deadlineMilliseconds)
    {
        ProcessInformation anchor = default;
        nint anchorJob = 0;
        bool attached = false;
        DebugEvent stoppedEvent = default;
        using var finished = new ManualResetEventSlim();
        Thread? deadline = null;
        try
        {
            // DebugSetProcessKillOnExit requires a pre-existing debug connection.
            // Start our own executable SUSPENDED: none of its managed code runs.
            // If we crash before setting the policy, only this disposable child dies.
            var startup = new StartupInfo { Size = (uint)Marshal.SizeOf<StartupInfo>() };
            string executable = Environment.ProcessPath ?? throw new InvalidOperationException("Cannot identify the trainer worker executable.");
            anchorJob = CreateJobObject(0, null);
            if (anchorJob == 0) throw Error("Could not own the suspended helper child");
            var jobLimits = new ExtendedLimitInformation { Basic = new BasicLimitInformation { LimitFlags = 0x2000 } };
            if (!SetInformationJobObject(anchorJob, 9, ref jobLimits, (uint)Marshal.SizeOf<ExtendedLimitInformation>()))
                throw Error("Could not configure helper-child cleanup");
            if (!CreateProcess(executable, new StringBuilder('"' + executable + '"'), 0, 0, false,
                    0x00000002 | 0x00000004 | 0x08000000, 0, null, ref startup, out anchor))
                throw Error("Could not establish the helper's safe debugger owner");
            if (!AssignProcessToJobObject(anchorJob, anchor.Process))
                throw Error("Could not contain the suspended helper child");
            if (!DebugSetProcessKillOnExit(false))
                throw Error("Could not configure automatic detach on helper exit");

            // This watchdog is allowed to terminate ONLY its own disposable trainer
            // worker. Windows releases the debug object and resumes the target even
            // if CLRMD or a synchronous broker callback never returns.
            deadline = new Thread(() =>
            {
                if (!finished.Wait(deadlineMilliseconds)) TerminateProcess(GetCurrentProcess(), 0xBABA0001);
            }) { IsBackground = true, Name = "Managed field inspection deadline" };
            deadline.Start();
            if (!DebugActiveProcess((uint)processId))
                throw Error("Could not briefly stop the target for managed inspection; detach any other debugger first");
            attached = true;

            var elapsed = Stopwatch.StartNew();
            while (true)
            {
                if (!WaitForDebugEvent(out var next, 100))
                {
                    if (Marshal.GetLastWin32Error() != 121) throw Error("Could not receive the target stop");
                    if (elapsed.ElapsedMilliseconds > 5000) throw new TimeoutException("Timed out waiting for the target stop.");
                    continue;
                }
                // Windows gives the debugger ownership of these file handles.
                if (next.Code is 3 or 6 && next.Handle != 0) CloseHandle(next.Handle);
                if (next.ProcessId == (uint)processId && next.Code == 1 && next.ExceptionCode == 0x80000003)
                {
                    stoppedEvent = next;
                    break;
                }
                bool targetExited = next.ProcessId == (uint)processId && next.Code == 5;
                uint disposition = next.Code == 1 ? 0x80010001u : 0x00010002u;
                if (!ContinueDebugEvent(next.ProcessId, next.ThreadId, disposition))
                    throw Error("Could not continue a startup debug event");
                if (targetExited) throw new InvalidOperationException("The target exited before inspection.");
            }
            return action();
        }
        finally
        {
            // All target reads/writes finished before this point. Holding the native
            // breakpoint prevents its CLR GC from relocating the inspected objects.
            if (stoppedEvent.ProcessId != 0)
                ContinueDebugEvent(stoppedEvent.ProcessId, stoppedEvent.ThreadId, 0x00010002);
            if (attached) DebugActiveProcessStop((uint)processId);
            if (anchor.Process != 0)
            {
                TerminateProcess(anchor.Process, 0);
                DebugActiveProcessStop(anchor.ProcessId);
                CloseHandle(anchor.Thread);
                CloseHandle(anchor.Process);
            }
            if (anchorJob != 0) CloseHandle(anchorJob);
            finished.Set();
            deadline?.Join();
        }
    }

    private static Win32Exception Error(string message) => new(Marshal.GetLastWin32Error(), message);

    [StructLayout(LayoutKind.Explicit, Size = 176)]
    private struct DebugEvent
    {
        [FieldOffset(0)] internal uint Code;
        [FieldOffset(4)] internal uint ProcessId;
        [FieldOffset(8)] internal uint ThreadId;
        [FieldOffset(16)] internal nint Handle;
        [FieldOffset(16)] internal uint ExceptionCode;
    }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StartupInfo
    {
        internal uint Size;
        internal nint Reserved, Desktop, Title;
        internal uint X, Y, Width, Height, CountX, CountY, FillAttribute, Flags;
        internal ushort ShowWindow, Reserved2;
        internal nint ReservedPointer, StandardInput, StandardOutput, StandardError;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        internal nint Process, Thread;
        internal uint ProcessId, ThreadId;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct BasicLimitInformation
    {
        internal long PerProcessUserTimeLimit, PerJobUserTimeLimit;
        internal uint LimitFlags;
        internal nuint MinimumWorkingSetSize, MaximumWorkingSetSize;
        internal uint ActiveProcessLimit;
        internal nuint Affinity;
        internal uint PriorityClass, SchedulingClass;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        internal ulong ReadOperationCount, WriteOperationCount, OtherOperationCount, ReadTransferCount, WriteTransferCount, OtherTransferCount;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct ExtendedLimitInformation
    {
        internal BasicLimitInformation Basic;
        internal IoCounters Io;
        internal nuint ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
    }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateJobObject(nint attributes, string? name);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(nint job, int informationClass, ref ExtendedLimitInformation information, uint length);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(nint job, nint process);
    [DllImport("kernel32.dll", EntryPoint = "CreateProcessW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateProcess(string application, StringBuilder commandLine, nint processAttributes,
        nint threadAttributes, [MarshalAs(UnmanagedType.Bool)] bool inheritHandles, uint flags, nint environment,
        string? directory, ref StartupInfo startup, out ProcessInformation information);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DebugSetProcessKillOnExit([MarshalAs(UnmanagedType.Bool)] bool killOnExit);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DebugActiveProcess(uint processId);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DebugActiveProcessStop(uint processId);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WaitForDebugEvent(out DebugEvent debugEvent, uint milliseconds);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ContinueDebugEvent(uint processId, uint threadId, uint status);
    [DllImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(nint handle);
    [DllImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TerminateProcess(nint process, uint exitCode);
    [DllImport("kernel32.dll")] private static extern nint GetCurrentProcess();
}
