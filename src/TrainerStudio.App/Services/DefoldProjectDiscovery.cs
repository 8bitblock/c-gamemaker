using System.IO;
using TrainerStudio.Core;

namespace TrainerStudio.App.Services;

/// <summary>Indexes Defold packaged games (game.projectc, game.dmanifest, game.arci, game.arcd) offline.</summary>
internal static class DefoldProjectDiscovery
{
    public static EngineProjectCatalog? Read(string executable, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        string selected = Path.GetFullPath(executable);
        string? install = Path.GetDirectoryName(selected);
        if (string.IsNullOrEmpty(install) || !File.Exists(selected) || IsLink(selected)) return null;

        string projectFile = Path.Combine(install, "game.projectc");
        string manifestFile = Path.Combine(install, "game.dmanifest");
        if (!File.Exists(projectFile) && !File.Exists(manifestFile)) return null;

        var entries = new List<EngineProjectEntry>();
        var notes = new List<string>
        {
            "Defold packaged bundle indexed offline from game.projectc / game.dmanifest / archive files."
        };

        try
        {
            foreach (string path in Directory.EnumerateFiles(install).Take(512))
            {
                cancellation.ThrowIfCancellationRequested();
                if (IsLink(path)) continue;
                string name = Path.GetFileName(path);
                string? kind = Path.GetExtension(name).ToLowerInvariant() switch
                {
                    ".projectc" => "Project",
                    ".dmanifest" => "Manifest",
                    ".arci" or ".arcd" => "Archive",
                    ".lua" => "Script",
                    ".json" or ".cfg" => "Config",
                    _ => null
                };
                if (kind is null) continue;
                entries.Add(new EngineProjectEntry(kind, name, name) { EnginePath = name });
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }

        if (entries.Count == 0) return null;
        entries.Sort((a, b) => StringComparer.Ordinal.Compare(a.Location, b.Location));
        return new EngineProjectCatalog("Defold", entries, notes);
    }

    private static bool IsLink(string path)
    {
        try { return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return true; }
    }
}
