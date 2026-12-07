using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Security;
using System.Text.RegularExpressions;
using System.Windows.Forms;
using Microsoft.Win32;

namespace YomiPractice
{
    internal static class Program
    {
        [DllImport("user32.dll")]
        private static extern bool SetProcessDPIAware();

        [STAThread]
        private static void Main()
        {
            SetProcessDPIAware();
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new TrainerForm());
        }
    }

    internal static class GameLocator
    {
        internal const string Executable = "YourOnlyMoveIsHUSTLE.exe";
        private const string Pack = "YourOnlyMoveIsHUSTLE.pck";
        private const string DefaultGameFolder = "YourOnlyMoveIsHUSTLE";
        private const string Manifest = "appmanifest_2212330.acf";

        internal static bool HasGameFiles(string exe)
        {
            return File.Exists(exe) && string.Equals(Path.GetFileName(exe), Executable, StringComparison.OrdinalIgnoreCase)
                && File.Exists(Path.Combine(Path.GetDirectoryName(exe), Pack));
        }

        private static void AddRoot(List<string> paths, string candidate)
        {
            if (string.IsNullOrWhiteSpace(candidate)) return;
            try
            {
                if (!Path.IsPathRooted(candidate)) return;
                string full = Path.GetFullPath(candidate.Replace('/', Path.DirectorySeparatorChar));
                if (!paths.Exists(path => string.Equals(path, full, StringComparison.OrdinalIgnoreCase)))
                    paths.Add(full);
            }
            catch (ArgumentException) { }
            catch (NotSupportedException) { }
            catch (IOException) { }
            catch (SecurityException) { }
        }

        private static string ReadSteamFile(string path)
        {
            try
            {
                var file = new FileInfo(path);
                return file.Exists && file.Length <= 1024 * 1024 ? File.ReadAllText(path) : string.Empty;
            }
            catch (IOException) { return string.Empty; }
            catch (UnauthorizedAccessException) { return string.Empty; }
            catch (SecurityException) { return string.Empty; }
        }

        private static string RegistryPath(string key, string value)
        {
            try { return Registry.GetValue(key, value, null) as string; }
            catch (SecurityException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
            catch (IOException) { return null; }
        }

        internal static string FindInstalled()
        {
            var roots = new List<string>();
            AddRoot(roots, RegistryPath(@"HKEY_CURRENT_USER\Software\Valve\Steam", "SteamPath"));
            AddRoot(roots, RegistryPath(@"HKEY_LOCAL_MACHINE\Software\WOW6432Node\Valve\Steam", "InstallPath"));
            AddRoot(roots, RegistryPath(@"HKEY_LOCAL_MACHINE\Software\Valve\Steam", "InstallPath"));
            AddRoot(roots, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Steam"));
            foreach (string root in roots.ToArray())
            {
                string libraries = ReadSteamFile(Path.Combine(root, "steamapps", "libraryfolders.vdf"));
                // Older Steam files store a library path directly under its numbered key.
                foreach (Match entry in Regex.Matches(libraries, @"(?im)^\s*""(?:path|[0-9]+)""\s+""([^""]+)"""))
                    AddRoot(roots, entry.Groups[1].Value.Replace(@"\\", @"\"));
            }
            foreach (string root in roots)
            {
                string apps = Path.Combine(root, "steamapps");
                string manifest = ReadSteamFile(Path.Combine(apps, Manifest));
                var folder = Regex.Match(manifest, @"(?im)^\s*""installdir""\s+""([^""\\/]+)""");
                string installDir = folder.Success ? folder.Groups[1].Value : DefaultGameFolder;
                if (installDir == "." || installDir == ".." || installDir.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                    continue;
                string exe = Path.Combine(apps, "common", installDir, Executable);
                if (HasGameFiles(exe)) return exe;
            }
            return null;
        }
    }
}
