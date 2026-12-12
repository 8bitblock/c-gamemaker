using System.IO;
using TrainerStudio.Core;

namespace TrainerStudio.App.Services;

/// <summary>Indexes Unity standalone *_Data layouts (Mono and IL2CPP) offline without loading game assemblies.</summary>
internal static class UnityProjectDiscovery
{
    private const int MaximumVisitedEntries = 24_000;
    private const int MaximumCatalogEntries = 16_384;
    private const int MaximumDirectories = 512;

    public static EngineProjectCatalog? Read(string executable, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        string selected = Path.GetFullPath(executable);
        string? install = Path.GetDirectoryName(selected);
        if (string.IsNullOrEmpty(install) || !File.Exists(selected) || IsLink(selected)) return null;

        string stem = Path.GetFileNameWithoutExtension(selected);
        string dataDir = Path.Combine(install, stem + "_Data");
        if (!Directory.Exists(dataDir) || IsLink(dataDir))
        {
            string? fallback = null;
            try
            {
                foreach (string dir in Directory.EnumerateDirectories(install, "*_Data").Take(8))
                {
                    if (IsLink(dir) || !HasUnityMarker(dir)) continue;
                    if (fallback is not null) return null; // Ambiguous multiple *_Data directories
                    fallback = dir;
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
            if (fallback is null) return null;
            dataDir = fallback;
        }
        else if (!HasUnityMarker(dataDir))
        {
            return null;
        }

        string dataName = Path.GetFileName(dataDir);
        bool il2cpp = File.Exists(Path.Combine(install, "GameAssembly.dll")) ||
            Directory.Exists(Path.Combine(dataDir, "il2cpp_data"));
        bool mono = Directory.Exists(Path.Combine(dataDir, "Managed"));

        var entries = new List<EngineProjectEntry>();
        var notes = new List<string>
        {
            $"Unity {(il2cpp ? "IL2CPP" : mono ? "Mono" : "Standalone")} project layout indexed offline from '{dataName}'.",
            "Entries represent packaged Unity scenes, asset bundles, StreamingAssets, assemblies and metadata files."
        };

        var pending = new Queue<string>();
        pending.Enqueue(dataDir);
        int visited = 0, scheduled = 1, skipped = 0;
        bool truncated = false;

        while (pending.TryDequeue(out string? folder))
        {
            cancellation.ThrowIfCancellationRequested();
            if (visited >= MaximumVisitedEntries || entries.Count >= MaximumCatalogEntries) { truncated = true; break; }
            try
            {
                if (IsLink(folder)) { skipped++; continue; }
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
                            if (dirName.Equals("MonoBleedingEdge", StringComparison.OrdinalIgnoreCase) ||
                                dirName.Equals("Plugins", StringComparison.OrdinalIgnoreCase)) continue;
                            if (scheduled < MaximumDirectories) { pending.Enqueue(path); scheduled++; }
                            continue;
                        }

                        string relative = Path.GetRelativePath(install, path).Replace('\\', '/');
                        string fileName = Path.GetFileName(path);
                        string? kind = Classify(relative, fileName);
                        if (kind is null) continue;
                        int? sceneIndex = kind == "Scene" && fileName.StartsWith("level", StringComparison.OrdinalIgnoreCase) &&
                            int.TryParse(fileName.AsSpan(5), out int lvl) ? lvl : null;
                        entries.Add(new EngineProjectEntry(kind, fileName, relative, sceneIndex)
                        {
                            EnginePath = relative.StartsWith(dataName + "/", StringComparison.OrdinalIgnoreCase)
                                ? relative[(dataName.Length + 1)..] : relative
                        });
                    }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException) { skipped++; }
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { skipped++; }
        }

        if (truncated) notes.Add($"Unity discovery reached its indexing budget ({MaximumCatalogEntries:N0} entries / {MaximumVisitedEntries:N0} paths).");
        if (skipped > 0) notes.Add($"Skipped {skipped:N0} unreadable or linked entries.");
        entries.Sort((a, b) =>
        {
            int cmp = StringComparer.Ordinal.Compare(a.Kind, b.Kind);
            return cmp != 0 ? cmp : StringComparer.Ordinal.Compare(a.Location, b.Location);
        });
        return new EngineProjectCatalog("Unity", entries, notes);
    }

    private static bool HasUnityMarker(string dataDir) =>
        File.Exists(Path.Combine(dataDir, "globalgamemanagers")) ||
        File.Exists(Path.Combine(dataDir, "data.unity3d")) ||
        File.Exists(Path.Combine(dataDir, "RuntimeInitializeOnLoads.json")) ||
        File.Exists(Path.Combine(dataDir, "il2cpp_data", "Metadata", "global-metadata.dat")) ||
        Directory.Exists(Path.Combine(dataDir, "Managed"));

    private static string? Classify(string relative, string fileName)
    {
        if (fileName.Equals("globalgamemanagers", StringComparison.OrdinalIgnoreCase) ||
            fileName.Equals("globalgamemanagers.assets", StringComparison.OrdinalIgnoreCase) ||
            fileName.Equals("global-metadata.dat", StringComparison.OrdinalIgnoreCase) ||
            fileName.Equals("boot.config", StringComparison.OrdinalIgnoreCase))
            return "Config";
        if (fileName.StartsWith("level", StringComparison.OrdinalIgnoreCase) && !fileName.Contains('.'))
            return "Scene";
        if (fileName.EndsWith(".assets", StringComparison.OrdinalIgnoreCase) ||
            fileName.EndsWith(".unity3d", StringComparison.OrdinalIgnoreCase) ||
            fileName.EndsWith(".bundle", StringComparison.OrdinalIgnoreCase) ||
            fileName.EndsWith(".ress", StringComparison.OrdinalIgnoreCase))
            return "Asset";
        if (fileName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) &&
            relative.Contains("/Managed/", StringComparison.OrdinalIgnoreCase))
            return "Assembly";
        if (relative.Contains("/StreamingAssets/", StringComparison.OrdinalIgnoreCase))
            return Path.GetExtension(fileName).ToLowerInvariant() switch
            {
                ".json" or ".xml" or ".cfg" or ".ini" or ".csv" or ".yaml" or ".yml" => "Data",
                ".lua" or ".js" => "Script",
                _ => "StreamingAsset"
            };
        return null;
    }

    private static bool IsLink(string path)
    {
        try { return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return true; }
    }
}
