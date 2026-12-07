using Microsoft.Win32;
using System.Security;
using System.Text.RegularExpressions;

namespace TrainerStudio.Core;

/// <summary>Bounded installation lookup. Names and install folders find candidates; hashes establish identity.</summary>
public static class GameInstallationDiscovery
{
    public static bool CanRefresh(GameProfile profile) => !AdapterLaunch.IsProjectFile(profile.LaunchExecutablePath) &&
        (profile.Controls.Any(RuntimeRebindingCompatibility.CanRebind) || profile.Controls.Any(TrainerCompatibility.CanRevalidate));

    public static async Task<string?> FindAsync(GameProfile profile, IEnumerable<string> runningExecutables,
        IEnumerable<string>? installationRoots = null, CancellationToken cancellation = default)
    {
        if (!HelperRuntimeValidation.IsHash(profile.ExpectedSha256 ?? "")) return null;
        GameDiscoveryIdentity identity;
        try { identity = profile.GameDiscovery ?? GameDiscoveryPaths.Capture(profile); GameDiscoveryPaths.Validate(identity); }
        catch (InvalidDataException) { return null; }
        var checkedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool canRefresh = CanRefresh(profile);
        async Task<(List<string> Exact, List<string> Updated)> Matching(IEnumerable<string> paths)
        {
            var matches = new List<string>(); var updates = new List<string>();
            foreach (string path in paths.Where(path => !string.IsNullOrWhiteSpace(path) && Path.IsPathFullyQualified(path) &&
                Path.GetFileName(path).Equals(identity.ExecutableName, StringComparison.OrdinalIgnoreCase)).Take(256))
            {
                cancellation.ThrowIfCancellationRequested();
                if (!File.Exists(path)) continue;
                string full = Path.GetFullPath(path);
                if (!checkedPaths.Add(full)) continue;
                try
                {
                    if ((await BuildFingerprint.ComputeAsync(full)).Equals(profile.ExpectedSha256, StringComparison.OrdinalIgnoreCase)) matches.Add(full);
                    else if (canRefresh && full.EndsWith(Path.DirectorySeparatorChar + Path.Combine(identity.InstallDirectoryName,
                        identity.ExecutableRelativePath.Replace('/', Path.DirectorySeparatorChar)), StringComparison.OrdinalIgnoreCase)) updates.Add(full);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            }
            return (matches, updates);
        }
        // A single running installation wins over a dormant second copy. Multiple
        // running installations are deliberately ambiguous, even with identical bytes.
        var running = await Matching(runningExecutables);
        if (running.Exact.Count != 0) return running.Exact.Count == 1 ? running.Exact[0] : null;
        if (running.Updated.Count != 0) return running.Updated.Count == 1 ? running.Updated[0] : null;
        var installed = await Matching(Candidates(identity, installationRoots ?? ReadInstallationRoots()));
        if (installed.Exact.Count != 0) return installed.Exact.Count == 1 ? installed.Exact[0] : null;
        // Changed builds need the original install-folder/layout hint as well as an
        // eligible control. Attachment still performs the normal signature/member
        // preflight and never changes ExpectedSha256 or enables unchecked controls.
        return installed.Updated.Count == 1 ? installed.Updated[0] : null;
    }

    public static IEnumerable<string> Candidates(GameDiscoveryIdentity identity, IEnumerable<string> installationRoots)
    {
        GameDiscoveryPaths.Validate(identity);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string root in installationRoots.Take(1024))
        {
            if (string.IsNullOrWhiteSpace(root) || !Path.IsPathFullyQualified(root)) continue;
            foreach (string relative in new[] { identity.ExecutableRelativePath, identity.ExecutableName,
                Path.Combine(identity.InstallDirectoryName, identity.ExecutableRelativePath) })
            {
                string candidate;
                try { candidate = Path.GetFullPath(Path.Combine(root, relative)); }
                catch (Exception error) when (error is ArgumentException or NotSupportedException or IOException) { continue; }
                if (seen.Add(candidate) && File.Exists(candidate)) yield return candidate;
            }
        }
    }

    public static IReadOnlyList<string> ReadInstallationRoots()
    {
        var roots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(string? path)
        {
            if (roots.Count >= 1024 || string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)) return;
            try { roots.Add(Path.GetFullPath(path)); }
            catch (Exception error) when (error is ArgumentException or NotSupportedException or IOException) { }
        }
        Add(AppContext.BaseDirectory);
        Add(Environment.CurrentDirectory);
        Add(Environment.GetEnvironmentVariable("TRAINER_STUDIO_PORTABLE_DIRECTORY"));
        var steam = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var hive in new[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine })
            foreach (var view in new[] { RegistryView.Registry32, RegistryView.Registry64 })
                try
                {
                    using var registry = RegistryKey.OpenBaseKey(hive, view);
                    using var valve = registry.OpenSubKey(@"Software\Valve\Steam");
                    foreach (string key in new[] { "SteamPath", "InstallPath" })
                        if (valve?.GetValue(key) is string path && Path.IsPathFullyQualified(path)) steam.Add(path);
                    using var uninstall = registry.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Uninstall");
                    foreach (string name in uninstall?.GetSubKeyNames().Take(1024) ?? [])
                    {
                        using var app = uninstall!.OpenSubKey(name);
                        Add(app?.GetValue("InstallLocation") as string);
                    }
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or SecurityException or ArgumentException) { }
        string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        if (programFiles.Length != 0) steam.Add(Path.Combine(programFiles, "Steam"));
        foreach (string path in steam.ToArray())
        {
            string configuration = Path.Combine(path, "steamapps", "libraryfolders.vdf");
            try
            {
                if (!File.Exists(configuration) || new FileInfo(configuration).Length > 1024 * 1024) continue;
                foreach (Match match in Regex.Matches(File.ReadAllText(configuration), "\"path\"\\s+\"([^\"]+)\"", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1)))
                {
                    string library = match.Groups[1].Value.Replace(@"\\", @"\");
                    if (steam.Count < 128 && Path.IsPathFullyQualified(library)) steam.Add(library);
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or RegexMatchTimeoutException) { }
        }
        foreach (string path in steam) Add(Path.Combine(path, "steamapps", "common"));
        return roots.ToArray();
    }
}
