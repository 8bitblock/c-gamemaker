using System.ComponentModel;
using System.Diagnostics;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;
using TrainerStudio.Core;

namespace BloonsTD6.Loader;

internal sealed class LoaderUncertainException(string message) : Exception(message);
internal sealed record LoaderResult(string Status, int ProcessId, long StartTimeUtcTicks, string TargetPath, string DllPath,
    string BuildSha256, string DllSha256, uint ThreadExitCode, bool PathBufferReleased, string Message);

internal static class LoaderRunner
{
    private const uint TimeoutMilliseconds = 10_000;

    internal static async Task<LoaderResult> LoadAsync(LoaderOptions options)
    {
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess) throw new PlatformNotSupportedException("This loader requires 64-bit Windows and its x64 executable.");
        // Lock this exact DLL against modification/deletion through the load
        // attempt. No target handle with write/thread rights is opened yet.
        using var dll = new FileStream(options.DllPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        string dllHash = Convert.ToHexString(await SHA256.HashDataAsync(dll));
        if (!dllHash.Equals(options.DllSha256, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("The adapter DLL SHA-256 does not match the explicit expected hash. Nothing was loaded.");
        dll.Position = 0;
        using (var pe = new PEReader(dll, PEStreamOptions.LeaveOpen))
            if (pe.PEHeaders.CoffHeader.Machine != Machine.Amd64 || pe.PEHeaders.PEHeader?.Magic != PEMagic.PE32Plus ||
                (pe.PEHeaders.CoffHeader.Characteristics & Characteristics.Dll) == 0 || pe.HasMetadata)
                throw new InvalidOperationException("The adapter must be a native x64 PE DLL. Nothing was loaded.");

        var before = ReadTarget(options);
        RejectExistingAdapter(before.Modules, options.DllPath);
        await VerifyBuildAsync(before.Executable, options.ExpectedBuild);
        using var current = Process.GetCurrentProcess();
        var localModules = Modules(current);
        nint kernel = NativeMethods.GetModuleHandle("kernel32.dll");
        if (kernel == 0) throw Error("GetModuleHandle(kernel32.dll) failed");
        nint loadLibrary = NativeMethods.GetProcAddress(kernel, "LoadLibraryW");
        if (loadLibrary == 0) throw Error("GetProcAddress(LoadLibraryW) failed");
        _ = ModuleAddress.Resolve((ulong)(nuint)loadLibrary, localModules, before.Modules);

        var identity = new ProcessEntry(options.ProcessId, Path.GetFileNameWithoutExtension(before.Executable),
            before.Executable, options.StartTimeUtcTicks, "x64");
        using var coordinatorLease = TargetLease.Acquire(identity);
        using var workerLease = TargetLease.AcquireWorker(identity);
        using var process = NativeMethods.OpenProcess(NativeMethods.ProcessAccess, false, options.ProcessId);
        if (process.IsInvalid) throw Error("Could not open the verified game process");
        VerifyHandleIdentity(process, options, before.Executable);
        await VerifyBuildAsync(before.Executable, options.ExpectedBuild);
        var after = ReadTarget(options);
        if (!ModuleAddress.SamePath(before.Executable, after.Executable)) throw new InvalidOperationException("The target executable changed. Nothing was loaded.");
        RejectExistingAdapter(after.Modules, options.DllPath);
        ulong entry = ModuleAddress.Resolve((ulong)(nuint)loadLibrary, localModules, after.Modules);
        if (entry > long.MaxValue) throw new InvalidOperationException("The resolved system function address is invalid.");
        VerifyHandleIdentity(process, options, before.Executable);

        byte[] path = Encoding.Unicode.GetBytes(options.DllPath + '\0');
        nint remotePath = 0;
        bool threadMayBeRunning = false, released = false;
        uint exitCode = 0;
        try
        {
            remotePath = NativeMethods.VirtualAllocEx(process, 0, (nuint)path.Length, 0x1000 | 0x2000, 0x04);
            if (remotePath == 0) throw Error("Could not allocate the DLL path in the verified game process");
            if (!NativeMethods.WriteProcessMemory(process, remotePath, path, (nuint)path.Length, out nuint written) || written != (nuint)path.Length)
                throw Error("Could not write the complete DLL path");
            VerifyHandleIdentity(process, options, before.Executable);
            using var thread = NativeMethods.CreateRemoteThread(process, 0, 0, (nint)entry, remotePath, 0, out _);
            if (thread.IsInvalid) throw Error("Could not start the fixed LoadLibraryW call");
            threadMayBeRunning = true;
            uint wait = NativeMethods.WaitForSingleObject(thread, TimeoutMilliseconds);
            if (wait != NativeMethods.WaitCompleted)
            {
                string reason = wait == NativeMethods.WaitTimeout ? "LoadLibraryW did not finish within 10 seconds." : "The loader could not confirm completion of the LoadLibraryW thread.";
                throw new LoaderUncertainException(reason + " The DLL may load later. No retry, unload, or thread termination was attempted. The remote path buffer was intentionally retained while the thread may still need it. Inspect the game and restart it before another load attempt.");
            }
            threadMayBeRunning = false;
            if (!NativeMethods.GetExitCodeThread(thread, out exitCode)) throw Error("The load thread completed, but its result could not be read; do not retry without inspecting the game");
            VerifyHandleIdentity(process, options, before.Executable);
            var completed = ReadTarget(options);
            if (!completed.Modules.Any(module => ModuleAddress.SamePath(module.Path, options.DllPath)))
                throw new InvalidOperationException($"The load thread completed (exit code 0x{exitCode:X8}), but the exact adapter module path is absent. No automatic retry was made; inspect the game before trying again.");
            // The DWORD thread exit code truncates a 64-bit HMODULE. Module-path
            // confirmation, rather than treating it as a pointer, establishes load.
        }
        finally
        {
            if (remotePath != 0 && !threadMayBeRunning)
            {
                released = NativeMethods.VirtualFreeEx(process, remotePath, 0, 0x8000);
                if (!released) Console.Error.WriteLine("The LoadLibraryW thread is no longer pending, but its path buffer could not be released. No retry was made.");
            }
        }
        return new("module-loaded", options.ProcessId, options.StartTimeUtcTicks, before.Executable, options.DllPath,
            options.ExpectedBuild, dllHash, exitCode, released, "Exact adapter module path confirmed. Adapter readiness and gameplay integration are unverified; use its separate diagnostic handshake before any game action.");
    }

    private static async Task VerifyBuildAsync(string executable, string expected)
    {
        string directory = Path.GetDirectoryName(executable)!;
        if (!File.Exists(Path.Combine(directory, "UnityPlayer.dll")) || !File.Exists(Path.Combine(directory, "GameAssembly.dll")))
            throw new InvalidOperationException("The target is missing its Unity IL2CPP modules. Nothing was loaded.");
        if (!expected.Equals(await BuildFingerprint.ComputeAsync(executable), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The game build does not match the explicit accepted fingerprint. Review this game update before loading an adapter.");
    }

    private static (string Executable, IReadOnlyList<ModuleImage> Modules) ReadTarget(LoaderOptions options)
    {
        using var process = Process.GetProcessById(options.ProcessId);
        process.Refresh();
        if (process.HasExited || process.StartTime.ToUniversalTime().Ticks != options.StartTimeUtcTicks)
            throw new InvalidOperationException("The target process exited or its start time changed.");
        string executable = Path.GetFullPath(process.MainModule?.FileName ?? throw new InvalidOperationException("Cannot identify the target executable."));
        if (!Path.GetFileName(executable).Equals(LoaderOptions.TargetFileName, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("This loader only accepts BloonsTD6.exe.");
        return (executable, Modules(process));
    }

    private static IReadOnlyList<ModuleImage> Modules(Process process) => process.Modules.Cast<ProcessModule>()
        .Select(module => new ModuleImage(Path.GetFullPath(module.FileName), (ulong)(nuint)module.BaseAddress, checked((uint)module.ModuleMemorySize))).ToArray();

    private static void RejectExistingAdapter(IReadOnlyList<ModuleImage> modules, string path)
    {
        if (modules.Any(module => ModuleAddress.SamePath(module.Path, path) || Path.GetFileName(module.Path).Equals(LoaderOptions.AdapterFileName, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("This adapter is already loaded in the target process. It will not be loaded or executed again; restart the game before testing a different adapter build.");
    }

    private static void VerifyHandleIdentity(SafeProcessHandle process, LoaderOptions options, string executable)
    {
        uint wait = NativeMethods.WaitForSingleObject(process, 0);
        if (wait == NativeMethods.WaitFailed) throw Error("Could not check the target process lifetime");
        if (wait != NativeMethods.WaitTimeout || NativeMethods.GetProcessId(process) != (uint)options.ProcessId)
            throw new InvalidOperationException("The verified target process is no longer running.");
        if (!NativeMethods.GetProcessTimes(process, out var creation, out _, out _, out _)) throw Error("Could not recheck the target start time");
        long fileTime = ((long)(uint)creation.dwHighDateTime << 32) | (uint)creation.dwLowDateTime;
        if (DateTime.FromFileTimeUtc(fileTime).Ticks != options.StartTimeUtcTicks) throw new InvalidOperationException("The target process start time no longer matches.");
        var path = new StringBuilder(32768); uint length = (uint)path.Capacity;
        if (!NativeMethods.QueryFullProcessImageName(process, 0, path, ref length)) throw Error("Could not recheck the target executable path");
        if (!ModuleAddress.SamePath(path.ToString(), executable)) throw new InvalidOperationException("The process handle belongs to a different executable.");
        if (!NativeMethods.IsWow64Process2(process, out ushort machine, out ushort native)) throw Error("Could not verify the target architecture");
        if (machine != 0 || native != 0x8664) throw new NotSupportedException("The loader accepts only a native x64 game process on x64 Windows.");
    }

    private static Win32Exception Error(string message) => new(Marshal.GetLastWin32Error(), message);
}
