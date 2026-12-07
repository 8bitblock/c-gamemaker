using System.IO;
using System.Text;
using TrainerStudio.Core;

namespace TrainerStudio.App.Services;

/// <summary>Indexes loose Ren'Py project filenames without reading scripts or deserializing archives.</summary>
internal static class RenPyProjectDiscovery
{
    private const int MaximumVisitedEntries = 40_000;
    private const int MaximumDirectories = 1_024;
    private const int MaximumCatalogEntries = 16_384;
    private const int MaximumPathBytes = 4_096;
    private const int MaximumTotalPathBytes = 16 * 1024 * 1024;
    private static readonly HashSet<string> RuntimeDirectories = new(StringComparer.OrdinalIgnoreCase)
        { "saves", "cache", "__pycache__", "log", "logs" };

    public static EngineProjectCatalog? Read(string executable, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        string install = Path.GetDirectoryName(Path.GetFullPath(executable))!;
        string engine = Path.Combine(install, "renpy");
        try
        {
            if (!Directory.Exists(engine) || IsLink(engine) ||
                !new[] { "bootstrap.py", "__init__.py" }.Any(name => File.Exists(Path.Combine(engine, name)) && !IsLink(Path.Combine(engine, name))))
                return null;
            string? game = GameDirectory(install, Path.GetFileNameWithoutExtension(executable));
            if (game is null) return null;
            var notes = new List<string>
            {
                $"Ren'Py loose project files in {Path.GetRelativePath(install, game).Replace('\\', '/')}/. Locations are relative to the executable directory.",
                "Script contents, labels, Python objects and live game state are not inspected. Ren'Py asset paths are relative to the game's content directory."
            };
            if (IsLinkedPath(game, install)) return new("Ren'Py", [], [.. notes, "The game directory is a filesystem link; its contents were not followed."]);
            var entries = new List<EngineProjectEntry>();
            var directories = new Queue<string>();
            directories.Enqueue(game);
            int visited = 0, scheduled = 1, totalPathBytes = 0, skipped = 0;
            bool directoryLimit = false, scanLimit = false;
            while (directories.TryDequeue(out string? directory) && !scanLimit)
            {
                cancellation.ThrowIfCancellationRequested();
                try
                {
                    if (IsLink(directory)) { skipped++; continue; }
                    foreach (string item in Directory.EnumerateFileSystemEntries(directory))
                    {
                        cancellation.ThrowIfCancellationRequested();
                        if (++visited > MaximumVisitedEntries) { scanLimit = true; break; }
                        try
                        {
                            var attributes = File.GetAttributes(item);
                            if ((attributes & FileAttributes.ReparsePoint) != 0) { skipped++; continue; }
                            string location = Path.GetRelativePath(install, item).Replace('\\', '/');
                            int pathBytes = Encoding.UTF8.GetByteCount(location);
                            if (pathBytes > MaximumPathBytes || location.Any(char.IsControl)) { skipped++; continue; }
                            if ((attributes & FileAttributes.Directory) != 0)
                            {
                                string name = Path.GetFileName(item);
                                if (RuntimeDirectories.Contains(name) || name.StartsWith('.')) continue;
                                if (scheduled == MaximumDirectories) { directoryLimit = true; continue; }
                                directories.Enqueue(item); scheduled++;
                                continue;
                            }
                            string? kind = Path.GetExtension(item).ToLowerInvariant() switch
                            {
                                ".rpy" or ".rpyc" => "Script",
                                ".png" or ".jpg" or ".jpeg" or ".webp" or ".avif" => "Image",
                                ".ogg" or ".opus" or ".mp3" or ".wav" or ".flac" => "Audio",
                                ".webm" or ".ogv" or ".mp4" or ".mkv" or ".avi" => "Video",
                                ".ttf" or ".otf" or ".ttc" => "Font",
                                ".rpa" => "Archive",
                                _ => null
                            };
                            if (kind is null) continue;
                            if ((totalPathBytes += pathBytes) > MaximumTotalPathBytes) { scanLimit = true; break; }
                            entries.Add(new(kind, Path.GetFileName(item), location));
                        }
                        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { skipped++; }
                    }
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { skipped++; }
            }
            if (entries.Any(entry => entry.Kind == "Archive"))
                notes.Add("RPA archive filenames are listed, but packed contents were not indexed or deserialized. Loose files may represent only part of the project.");
            if (scanLimit) notes.Add($"Ren'Py discovery stopped at its {MaximumVisitedEntries:N0}-entry or 16 MiB path-data scan limit.");
            if (directoryLimit) notes.Add($"Ren'Py discovery retained the first {MaximumDirectories:N0} directories for scanning.");
            if (skipped > 0) notes.Add($"Skipped {skipped:N0} unreadable, linked or invalid project paths.");
            if (entries.Count > MaximumCatalogEntries) notes.Add($"The catalog retained {MaximumCatalogEntries:N0} entries, prioritizing scripts and archive filenames.");
            var ordered = entries.OrderBy(entry => entry.Kind == "Script" ? 0 : entry.Kind == "Archive" ? 1 : 2)
                .ThenBy(entry => entry.Location, StringComparer.Ordinal).Take(MaximumCatalogEntries).ToArray();
            return new("Ren'Py", ordered, notes);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }

    private static bool IsLink(string path) => (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;

    private static bool IsLinkedPath(string path, string install)
    {
        for (string? current = path; current is not null && !current.Equals(install, StringComparison.OrdinalIgnoreCase); current = Path.GetDirectoryName(current))
            if (IsLink(current)) return true;
        return false;
    }

    private static string? GameDirectory(string install, string executableName)
    {
        // Stock renpy.py path_to_gamedir precedence. Do not scan the engine's own source
        // or fall back to the whole installation when there is no distinct game folder.
        var names = new List<string> { executableName };
        for (int index = 0; index < executableName.Length; index++)
            if (executableName[index] is ' ' or '_') names.Add(executableName[(index + 1)..]);
        names.AddRange(["game", "data", "launcher/game"]);
        foreach (string name in names.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (name.Length == 0 || name.Equals("renpy", StringComparison.OrdinalIgnoreCase)) continue;
            string path = Path.Combine(install, name);
            if (Directory.Exists(path)) return path;
        }
        return null;
    }
}
