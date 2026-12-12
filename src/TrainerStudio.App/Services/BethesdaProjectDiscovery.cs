using System.IO;
using TrainerStudio.Core;

namespace TrainerStudio.App.Services;

/// <summary>Indexes Creation Engine / Gamebryo plugin masters (.esm/.esp/.esl), archives (.ba2/.bsa), Papyrus scripts and INI configs offline.</summary>
internal static class BethesdaProjectDiscovery
{
    private const int MaximumVisitedEntries = 24_000;
    private const int MaximumCatalogEntries = 16_384;

    public static EngineProjectCatalog? Read(string executable, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        string selected = Path.GetFullPath(executable);
        string? install = Path.GetDirectoryName(selected);
        if (string.IsNullOrEmpty(install) || !File.Exists(selected) || IsLink(selected)) return null;

        string dataDir = Path.Combine(install, "Data");
        if (!Directory.Exists(dataDir) || IsLink(dataDir)) return null;

        // Require at least one Creation Engine master/plugin/archive signature in Data/.
        bool hasBethesdaPlugin = false;
        try
        {
            foreach (string file in Directory.EnumerateFiles(dataDir).Take(256))
            {
                string ext = Path.GetExtension(file);
                if (ext.Equals(".esm", StringComparison.OrdinalIgnoreCase) ||
                    ext.Equals(".esp", StringComparison.OrdinalIgnoreCase) ||
                    ext.Equals(".esl", StringComparison.OrdinalIgnoreCase) ||
                    ext.Equals(".ba2", StringComparison.OrdinalIgnoreCase) ||
                    ext.Equals(".bsa", StringComparison.OrdinalIgnoreCase))
                {
                    hasBethesdaPlugin = true;
                    break;
                }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
        if (!hasBethesdaPlugin) return null;

        var entries = new List<EngineProjectEntry>();
        var notes = new List<string>
        {
            "Creation Engine / Gamebryo Data directory indexed offline (plugins, BA2/BSA archives, Papyrus scripts, strings and INI configs).",
            "Plugin load order index reflects alphabetical discovery; check plugins.txt for runtime load order."
        };

        int visited = 0, pluginOrder = 0, skipped = 0;
        bool truncated = false;

        // Root .ini configs
        try
        {
            foreach (string ini in Directory.EnumerateFiles(install, "*.ini").Take(64))
            {
                if (IsLink(ini)) continue;
                string name = Path.GetFileName(ini);
                entries.Add(new EngineProjectEntry("Config", name, name) { EnginePath = name });
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { skipped++; }

        var pending = new Queue<string>();
        pending.Enqueue(dataDir);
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
                            if (dirName.Equals("Scripts", StringComparison.OrdinalIgnoreCase) ||
                                dirName.Equals("Strings", StringComparison.OrdinalIgnoreCase) ||
                                dirName.Equals("Interface", StringComparison.OrdinalIgnoreCase) ||
                                dirName.Equals("SKSE", StringComparison.OrdinalIgnoreCase) ||
                                dirName.Equals("F4SE", StringComparison.OrdinalIgnoreCase) ||
                                dirName.Equals("SFSE", StringComparison.OrdinalIgnoreCase))
                                pending.Enqueue(path);
                            continue;
                        }
                        string relative = Path.GetRelativePath(install, path).Replace('\\', '/');
                        string fileName = Path.GetFileName(path);
                        string ext = Path.GetExtension(fileName).ToLowerInvariant();
                        string? kind = ext switch
                        {
                            ".esm" or ".esp" or ".esl" => "Plugin",
                            ".ba2" or ".bsa" => "Archive",
                            ".pex" or ".psc" => "Script",
                            ".strings" or ".dlstrings" or ".ilstrings" => "Localization",
                            ".swf" => "Interface",
                            ".ini" or ".json" or ".toml" => "Config",
                            _ => null
                        };
                        if (kind is null) continue;
                        int? id = kind == "Plugin" ? pluginOrder++ : null;
                        entries.Add(new EngineProjectEntry(kind, fileName, relative, id)
                        {
                            EnginePath = relative.StartsWith("Data/", StringComparison.OrdinalIgnoreCase) ? relative[5..] : relative
                        });
                    }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException) { skipped++; }
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { skipped++; }
        }

        if (truncated) notes.Add($"Creation Engine discovery reached its indexing budget ({MaximumCatalogEntries:N0} entries).");
        if (skipped > 0) notes.Add($"Skipped {skipped:N0} unreadable or linked entries.");
        entries.Sort((a, b) =>
        {
            int cmp = StringComparer.Ordinal.Compare(a.Kind, b.Kind);
            return cmp != 0 ? cmp : StringComparer.Ordinal.Compare(a.Location, b.Location);
        });
        return new EngineProjectCatalog("Creation Engine", entries, notes);
    }

    private static bool IsLink(string path)
    {
        try { return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return true; }
    }
}
