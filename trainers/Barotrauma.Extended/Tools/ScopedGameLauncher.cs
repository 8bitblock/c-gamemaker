using System.ComponentModel;
using System.Diagnostics;
using System.IO;

namespace Barotrauma.Extended.Tools;

internal static class ScopedGameLauncher
{
    internal static int Launch(string gamePath)
    {
        string executable = Path.GetFullPath(gamePath);
        string bridge = Path.Combine(AppContext.BaseDirectory, "Barotrauma.Extended.Bridge.dll");
        if (!File.Exists(executable) || !Path.GetFileName(executable).Equals("Barotrauma.exe", StringComparison.OrdinalIgnoreCase))
            throw new FileNotFoundException("Choose the installed Barotrauma.exe.", executable);
        if (!File.Exists(Path.Combine(Path.GetDirectoryName(executable)!, "Barotrauma.dll")))
            throw new FileNotFoundException("Barotrauma.dll is missing beside the game executable. Choose the installed game folder.");
        if (!File.Exists(bridge))
            throw new FileNotFoundException("The game bridge is missing. Reinstall the complete Barotrauma Extended helper folder.", bridge);
        foreach (var process in Process.GetProcessesByName("Barotrauma"))
        {
            using (process)
            {
                bool matches;
                try { matches = !process.HasExited && string.Equals(process.MainModule?.FileName, executable, StringComparison.OrdinalIgnoreCase); }
                catch (Win32Exception) { throw new InvalidOperationException("A running Barotrauma process could not be checked. Close it before launching with the helper."); }
                catch (InvalidOperationException) { continue; }
                if (matches) throw new InvalidOperationException("Barotrauma is already running. Close it, then use Launch with helper so the new session can load the bridge.");
            }
        }
        using var child = Process.Start(CreateStartInfo(executable, bridge, Environment.GetEnvironmentVariable("DOTNET_STARTUP_HOOKS")))
            ?? throw new IOException("Barotrauma could not be started.");
        return child.Id;
    }

    internal static ProcessStartInfo CreateStartInfo(string executable, string bridge, string? inheritedHooks)
    {
        executable = Path.GetFullPath(executable);
        bridge = Path.GetFullPath(bridge);
        if (bridge.Contains(Path.PathSeparator))
            throw new ArgumentException("The helper folder contains a startup-hook separator. Move the helper to a folder without semicolons.");
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            WorkingDirectory = Path.GetDirectoryName(executable)!
        };
        string[] hooks = string.IsNullOrWhiteSpace(inheritedHooks) ? [] : inheritedHooks.Split(Path.PathSeparator);
        start.Environment["DOTNET_STARTUP_HOOKS"] = hooks.Any(hook => hook.Equals(bridge, StringComparison.OrdinalIgnoreCase))
            ? inheritedHooks!
            : string.IsNullOrWhiteSpace(inheritedHooks) ? bridge : inheritedHooks + Path.PathSeparator + bridge;
        return start;
    }
}
