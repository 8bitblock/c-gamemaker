using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.Text;

namespace TrainerStudio.TrainerWorker;

/// <summary>
/// Loads a native runtime DLL into a running game and calls its exported <c>Start</c> with a configuration path.
/// Shared by the attached IL2CPP and Mono runtimes; the game is launched normally and nothing is written to its folder.
/// </summary>
internal static class AttachedRuntimeInjection
{
    /// <param name="label">How messages name the runtime, for example "IL2CPP runtime".</param>
    internal static void Inject(int pid, long started, string executable, string runtime, string config, string? logPath,
        Func<string, bool> ownRuntime, string label, TimeSpan startTimeout, Action? validateAuthorization = null, bool exactStartTime = false)
    {
        validateAuthorization?.Invoke();
        const uint access = 0x0002 | 0x0008 | 0x0010 | 0x0020 | 0x0400 | 0x00100000; // create thread, VM operation/read/write, query, synchronize
        using var handle = Native.OpenProcess(access, false, pid);
        if (handle.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not open the game process for runtime attachment.");
        if (!Native.GetProcessTimes(handle, out long creation, out _, out _, out _) ||
            Math.Abs(DateTime.FromFileTimeUtc(creation).Ticks - started) > (exactStartTime ? 0 : TimeSpan.TicksPerSecond))
            throw new InvalidOperationException("The game process changed before runtime attachment.");
        var image = new StringBuilder(32768); int imageLength = image.Capacity;
        if (!Native.QueryFullProcessImageName(handle, 0, image, ref imageLength) || !string.Equals(Path.GetFullPath(image.ToString()), Path.GetFullPath(executable), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The game process path changed before runtime attachment.");
        if (!Native.IsWow64Process(handle, out bool wow64)) throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not identify the target architecture.");
        Machine machine = wow64 ? Machine.I386 : Machine.Amd64;
        var (remoteRuntime, loadedRuntime) = FindRemoteModule(handle, ownRuntime);
        int startRva = ExportRva(remoteRuntime == IntPtr.Zero ? runtime : loadedRuntime, machine, "Start");
        if (remoteRuntime == IntPtr.Zero)
        {
            string system = Environment.GetFolderPath(wow64 ? Environment.SpecialFolder.SystemX86 : Environment.SpecialFolder.System);
            string kernel = Path.Combine(system, "KernelBase.dll");
            // WOW64 may record the redirected system DLL using its logical System32 path.
            string logicalKernel = Path.Combine(Environment.SystemDirectory, "KernelBase.dll");
            var (remoteKernel, _) = FindRemoteModule(handle, path => path.Equals(kernel, StringComparison.OrdinalIgnoreCase) ||
                (wow64 && path.Equals(logicalKernel, StringComparison.OrdinalIgnoreCase)), wow64 ? 0x01u : 0x02u);
            if (remoteKernel == IntPtr.Zero) throw new InvalidOperationException("The game's KernelBase.dll could not be located.");
            uint exit = RunRemote(handle, remoteKernel + ExportRva(kernel, machine, "LoadLibraryW"), runtime, TimeSpan.FromSeconds(15), "load the " + label, validateAuthorization);
            if (exit == 0) throw new InvalidOperationException("The game could not load the " + label + " from " + runtime + ".");
            string wanted = Path.GetFullPath(runtime);
            (remoteRuntime, loadedRuntime) = FindRemoteModule(handle, path => path.Equals(wanted, StringComparison.OrdinalIgnoreCase));
            if (remoteRuntime == IntPtr.Zero) throw new InvalidOperationException("The " + label + " loaded but its module could not be located.");
        }
        uint result = RunRemote(handle, remoteRuntime + startRva, config, startTimeout, "start the " + label, validateAuthorization);
        if (result != 0)
        {
            if (logPath is null) throw new InvalidOperationException($"The {label} could not initialize in the game (code {result}).");
            string detail = "";
            try { detail = File.ReadLines(logPath).Where(line => line.Contains("Start failed", StringComparison.Ordinal)).LastOrDefault() ?? ""; } catch (IOException) { }
            int marker = detail.IndexOf("Start failed: ", StringComparison.Ordinal);
            throw new InvalidOperationException("The " + label + " did not start" + (marker >= 0 ? ": " + detail[(marker + 14)..] : " (code " + result.ToString(CultureInfo.InvariantCulture) + "). See " + logPath));
        }
    }

    // The memory worker is x64 even for WOW64 games. Resolve direct exports against the
    // target's own PE image rather than loading an incompatible module into this worker.
    private static int ExportRva(string path, Machine machine, string name)
    {
        using var stream = File.OpenRead(path);
        using var pe = new PEReader(stream);
        var exports = pe.PEHeaders.PEHeader?.ExportTableDirectory ?? default;
        if (pe.PEHeaders.CoffHeader.Machine != machine || exports.Size < 40)
            throw new BadImageFormatException($"Expected a {machine} DLL with exports.", path);
        var directory = pe.GetSectionData(exports.RelativeVirtualAddress).GetReader(0, 40);
        directory.Offset = 20;
        int functions = directory.ReadInt32(), names = directory.ReadInt32();
        var addresses = pe.GetSectionData(directory.ReadInt32()).GetReader(0, checked(functions * 4));
        var strings = pe.GetSectionData(directory.ReadInt32()).GetReader(0, checked(names * 4));
        var ordinals = pe.GetSectionData(directory.ReadInt32()).GetReader(0, checked(names * 2));
        for (int i = 0; i < names; i++)
        {
            var text = pe.GetSectionData(strings.ReadInt32()).GetReader();
            int ordinal = ordinals.ReadUInt16();
            if (text.RemainingBytes <= name.Length || text.ReadUTF8(name.Length) != name || text.ReadByte() != 0) continue;
            addresses.Offset = checked(ordinal * 4);
            int rva = addresses.ReadInt32();
            // A forwarder is a string, not a valid remote thread entry point.
            if (rva > 0 && (rva < exports.RelativeVirtualAddress || rva - exports.RelativeVirtualAddress >= exports.Size) &&
                pe.PEHeaders.SectionHeaders.Any(section => (section.SectionCharacteristics & SectionCharacteristics.MemExecute) != 0 &&
                    rva >= section.VirtualAddress && rva - section.VirtualAddress < section.VirtualSize))
                return rva;
            break;
        }
        throw new InvalidDataException($"{Path.GetFileName(path)} has no executable {name} export.");
    }

    internal static bool RemoteModuleLoaded(int pid, Func<string, bool> match)
    {
        using var handle = Native.OpenProcess(0x0400 | 0x0010, false, pid);
        return !handle.IsInvalid && FindRemoteModule(handle, match).Base != IntPtr.Zero;
    }

    private static uint RunRemote(SafeProcessHandle process, IntPtr entry, string argument, TimeSpan timeout, string purpose, Action? validateAuthorization)
    {
        byte[] text = Encoding.Unicode.GetBytes(argument + "\0");
        validateAuthorization?.Invoke();
        IntPtr memory = Native.VirtualAllocEx(process, IntPtr.Zero, (nuint)text.Length, 0x3000, 0x04);
        if (memory == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not allocate the runtime argument in the game.");
        bool release = true;
        try
        {
            validateAuthorization?.Invoke();
            if (!Native.WriteProcessMemory(process, memory, text, (nuint)text.Length, out _)) throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not write the runtime argument to the game.");
            validateAuthorization?.Invoke();
            using var thread = Native.CreateRemoteThread(process, IntPtr.Zero, 0, entry, memory, 0, out _);
            if (thread.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not create a game thread to " + purpose + ".");
            if (Native.WaitForSingleObject(thread, (uint)timeout.TotalMilliseconds) != 0)
            {
                // Never terminate a game thread or free memory it may still read.
                release = false;
                throw new TimeoutException("The game did not finish an attempt to " + purpose + " in time. It may still complete; inspect the runtime log before retrying.");
            }
            if (!Native.GetExitCodeThread(thread, out uint exit)) throw new Win32Exception(Marshal.GetLastWin32Error());
            return exit;
        }
        finally { if (release) Native.VirtualFreeEx(process, memory, 0, 0x8000); }
    }

    private static (IntPtr Base, string Path) FindRemoteModule(SafeProcessHandle process, Func<string, bool> match, uint filter = 0x03)
    {
        var modules = new IntPtr[1024];
        for (int attempt = 0; attempt < 3; attempt++)
        {
            if (!Native.EnumProcessModulesEx(process, modules, modules.Length * IntPtr.Size, out int needed, filter)) throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not list the game's modules.");
            if (needed > modules.Length * IntPtr.Size) { modules = new IntPtr[needed / IntPtr.Size + 64]; continue; }
            var name = new StringBuilder(32768);
            for (int i = 0; i < needed / IntPtr.Size; i++)
            {
                name.Clear();
                if (Native.GetModuleFileNameEx(process, modules[i], name, name.Capacity) > 0 && Path.GetFullPath(name.ToString()) is var path && match(path))
                    return (modules[i], path);
            }
            return (IntPtr.Zero, "");
        }
        return (IntPtr.Zero, "");
    }

    private sealed class SafeProcessHandle() : Microsoft.Win32.SafeHandles.SafeHandleZeroOrMinusOneIsInvalid(true)
    {
        protected override bool ReleaseHandle() => Native.CloseHandle(handle);
    }

    private static class Native
    {
        [DllImport("kernel32.dll", SetLastError = true)] internal static extern SafeProcessHandle OpenProcess(uint access, bool inherit, int processId);
        [DllImport("kernel32.dll", SetLastError = true)] internal static extern SafeProcessHandle CreateRemoteThread(SafeProcessHandle process, IntPtr attributes, nuint stackSize, IntPtr start, IntPtr parameter, uint flags, out uint threadId);
        [DllImport("kernel32.dll", SetLastError = true)] internal static extern IntPtr VirtualAllocEx(SafeProcessHandle process, IntPtr address, nuint size, uint type, uint protect);
        [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool VirtualFreeEx(SafeProcessHandle process, IntPtr address, nuint size, uint type);
        [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool WriteProcessMemory(SafeProcessHandle process, IntPtr address, byte[] buffer, nuint size, out nuint written);
        [DllImport("kernel32.dll", SetLastError = true)] internal static extern uint WaitForSingleObject(SafeProcessHandle handle, uint milliseconds);
        [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool GetExitCodeThread(SafeProcessHandle thread, out uint exitCode);
        [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool GetProcessTimes(SafeProcessHandle process, out long creation, out long exit, out long kernel, out long user);
        [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool IsWow64Process(SafeProcessHandle process, [MarshalAs(UnmanagedType.Bool)] out bool wow64);
        [DllImport("kernel32.dll", EntryPoint = "QueryFullProcessImageNameW", CharSet = CharSet.Unicode, SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool QueryFullProcessImageName(SafeProcessHandle process, uint flags, StringBuilder name, ref int size);
        [DllImport("kernel32.dll", EntryPoint = "K32EnumProcessModulesEx", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool EnumProcessModulesEx(SafeProcessHandle process, [Out] IntPtr[] modules, int size, out int needed, uint filter);
        [DllImport("kernel32.dll", EntryPoint = "K32GetModuleFileNameExW", CharSet = CharSet.Unicode, SetLastError = true)]
        internal static extern uint GetModuleFileNameEx(SafeProcessHandle process, IntPtr module, StringBuilder name, int size);
        [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool CloseHandle(IntPtr handle);
    }
}
