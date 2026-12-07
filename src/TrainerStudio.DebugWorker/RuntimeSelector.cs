using System.Diagnostics;
using System.Reflection.PortableExecutable;
using TrainerStudio.Core;

namespace TrainerStudio.DebugWorker;

internal static class RuntimeSelector
{
    private const string Il2CppMessage = "This Unity player uses IL2CPP. Use native or IL2CPP recovery to inspect its compiled game code.";

    public static DebuggerBackend ForProcess(int processId)
    {
        using var process = Process.GetProcessById(processId);
        return ForModules(process.Modules.Cast<ProcessModule>().Select(m => m.ModuleName));
    }

    internal static DebuggerBackend ForModules(IEnumerable<string> moduleNames)
    {
        var names = moduleNames.ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (names.Contains("coreclr.dll") || names.Contains("clr.dll")) return DebuggerBackend.Clr;
        if (names.Contains("mono.dll") || names.Any(n => n.StartsWith("mono-", StringComparison.OrdinalIgnoreCase))) return DebuggerBackend.Mono;
        if (names.Contains("UnityPlayer.dll") && names.Contains("GameAssembly.dll")) throw new NotSupportedException(Il2CppMessage);
        return DebuggerBackend.Clr;
    }

    public static DebuggerBackend ForLaunch(string executablePath)
    {
        string directory = Path.GetDirectoryName(Path.GetFullPath(executablePath))!;
        string data = Path.Combine(directory, Path.GetFileNameWithoutExtension(executablePath) + "_Data");
        if (File.Exists(Path.Combine(directory, "GameAssembly.dll")))
        {
            if (Directory.Exists(data) && (File.Exists(Path.Combine(directory, "UnityPlayer.dll")) || Directory.Exists(Path.Combine(data, "il2cpp_data"))))
                throw new NotSupportedException(Il2CppMessage);
            return DebuggerBackend.Clr;
        }
        if (!Directory.Exists(data)) return DebuggerBackend.Clr;
        using var player = new PEReader(File.OpenRead(executablePath));
        return FindUnityMonoRuntime(directory, data, player.PEHeaders.CoffHeader.Machine) != null ? DebuggerBackend.Mono : DebuggerBackend.Clr;
    }

    internal static string? FindUnityMonoRuntime(string directory, string data, Machine playerMachine)
    {
        // Shared runtime directories also sit beside crash handlers and launchers.
        if (!Directory.Exists(data)) return null;
        string[] candidates =
        [
            Path.Combine(directory, "MonoBleedingEdge", "EmbedRuntime", "mono-2.0-bdwgc.dll"),
            Path.Combine(data, "MonoBleedingEdge", "EmbedRuntime", "mono-2.0-bdwgc.dll"),
            Path.Combine(data, "Mono", "EmbedRuntime", "mono.dll"),
            Path.Combine(data, "Mono", "mono.dll"),
            Path.Combine(directory, "Mono", "EmbedRuntime", "mono.dll")
        ];
        foreach (string candidate in candidates)
        {
            if (!File.Exists(candidate)) continue;
            try
            {
                using var runtime = new PEReader(File.OpenRead(candidate));
                var header = runtime.PEHeaders.CoffHeader;
                if (header.Machine == playerMachine && header.Characteristics.HasFlag(Characteristics.Dll) &&
                    runtime.PEHeaders.PEHeader is not null && !runtime.HasMetadata) return candidate;
            }
            catch (BadImageFormatException) { }
            catch (IOException) { }
        }
        return null;
    }
}
