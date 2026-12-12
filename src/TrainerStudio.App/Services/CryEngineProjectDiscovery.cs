using System.IO;
using TrainerStudio.Core;

namespace TrainerStudio.App.Services;

/// <summary>Indexes CryEngine / Lumberyard / O3DE project layouts (system.cfg, levels, scripts, PAKs) offline.</summary>
internal static class CryEngineProjectDiscovery
{
    private const int MaximumVisitedEntries = 20_000;
    private const int MaximumCatalogEntries = 16_384;

    public static EngineProjectCatalog? Read(string executable, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        string selected = Path.GetFullPath(executable);
        string? install = Path.GetDirectoryName(selected);
        if (string.IsNullOrEmpty(install) || !File.Exists(selected) || IsLink(selected)) return null;

        string? root = ResolveProjectRoot(install);
        if (root is null) return null;

        var entries = new List<EngineProjectEntry>();
        var notes = new List<string>
        {
            "CryEngine / O3DE project structure indexed offline (system configs, levels, LUA/XML scripts and PAK archives).",
            "PAK archive interiors are not decompressed during offline indexing."
        };

        var pending = new Queue<string>();
        pending.Enqueue(root);
        int visited = 0, skipped = 0;
        bool truncated = false;

        while (pending.TryDequeue(out string? folder))
        {
            cancellation.ThrowIfCancellationRequested();
            if (visited >= MaximumVisitedEntries || entries.Count >= MaximumCatalogEntries) { truncated = true; break; }
            try
            {
                foreach (string path in Directory.EnumerateFileSystemEntries(folder))
                {
                    cancellation.ThrowIfCancellationRequested();
                    if (++visited > MaximumVisitedEntries || entries.Count >= MaximumCatalogEntries) { truncated = true; break; }
                    try
                    {
                        var attrs = File.GetAttributes(path);
                        if ((attrs & FileAttributes.ReparsePoint) != 0) { skipped++; continue; }
                        if ((attrs & FileAttributes.Directory) != 0)
                        {
                            string dirName = Path.GetFileName(path);
                            if (dirName.Equals("bin", StringComparison.OrdinalIgnoreCase) ||
                                dirName.Equals("Bin64", StringComparison.OrdinalIgnoreCase) ||
                                dirName.Equals("Bin32", StringComparison.OrdinalIgnoreCase) ||
                                dirName.Equals("user", StringComparison.OrdinalIgnoreCase)) continue;
                            pending.Enqueue(path);
                            continue;
                        }
                        string relative = Path.GetRelativePath(root, path).Replace('\\', '/');
                        string fileName = Path.GetFileName(path);
                        string? kind = Path.GetExtension(fileName).ToLowerInvariant() switch
                        {
                            ".cfg" or ".cryproject" => "Config",
                            ".pak" => "Archive",
                            ".cry" or ".level" => "Level",
                            ".lua" or ".luac" => "Script",
                            ".xml" when relative.Contains("Libs/", StringComparison.OrdinalIgnoreCase) ||
                                relative.Contains("Scripts/", StringComparison.OrdinalIgnoreCase) => "Data",
                            _ => null
                        };
                        if (kind is null) continue;
                        entries.Add(new EngineProjectEntry(kind, fileName, relative) { EnginePath = relative });
                    }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException) { skipped++; }
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { skipped++; }
        }

        if (entries.Count == 0) return null;
        if (truncated) notes.Add($"CryEngine discovery reached its indexing budget ({MaximumCatalogEntries:N0} entries).");
        if (skipped > 0) notes.Add($"Skipped {skipped:N0} unreadable or linked entries.");
        entries.Sort((a, b) =>
        {
            int cmp = StringComparer.Ordinal.Compare(a.Kind, b.Kind);
            return cmp != 0 ? cmp : StringComparer.Ordinal.Compare(a.Location, b.Location);
        });
        return new EngineProjectCatalog("CryEngine", entries, notes);
    }

    private static string? ResolveProjectRoot(string install)
    {
        var candidates = new List<string> { install };
        var dir = new DirectoryInfo(install);
        if (dir.Parent is not null) candidates.Add(dir.Parent.FullName);
        if (dir.Parent?.Parent is not null) candidates.Add(dir.Parent.Parent.FullName);

        foreach (string candidate in candidates)
        {
            if (IsLink(candidate)) continue;
            bool hasCryDll = File.Exists(Path.Combine(install, "CrySystem.dll")) ||
                File.Exists(Path.Combine(candidate, "CrySystem.dll"));
            bool hasSystemCfg = File.Exists(Path.Combine(candidate, "system.cfg"));
            bool hasCryProject = Directory.EnumerateFiles(candidate, "*.cryproject").Any();
            bool hasGameSdk = Directory.Exists(Path.Combine(candidate, "GameSDK")) ||
                Directory.Exists(Path.Combine(candidate, "Engine"));
            if ((hasCryDll && (hasSystemCfg || hasGameSdk)) || hasCryProject || (hasSystemCfg && Directory.Exists(Path.Combine(candidate, "GameSDK"))))
                return candidate;
        }
        return null;
    }

    private static bool IsLink(string path)
    {
        try { return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return true; }
    }
}
