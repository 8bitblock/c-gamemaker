using System.IO;
using System.Text;
using System.Text.Json;
using TrainerStudio.Core;

namespace TrainerStudio.App.Services;

/// <summary>Reads Unreal project filenames and unencrypted PAK/IoStore directories without loading assets or game code.</summary>
internal static class UnrealProjectDiscovery
{
    internal const int MaximumIndexBytes = UnrealContainers.MaximumIndexBytes;
    private const int MaximumIndexBudget = 64 * 1024 * 1024;
    private const int MaximumVisitedEntries = 40_000;
    private const int MaximumDirectories = 1_024;
    private const int MaximumCatalogEntries = 16_384;
    private const int MaximumCandidates = 262_144;
    private const int MaximumPathBytes = UnrealContainers.MaximumPathBytes;
    private const int MaximumNamedIssues = 8;
    private const int MinorKindShare = 1_024;
    // Names are repeated in generated JSON/XML; leave room for escaping below the helper file limit.
    private const int MaximumTotalPathBytes = 8 * 1024 * 1024;
    private static readonly HashSet<string> ExcludedDirectories = new(StringComparer.OrdinalIgnoreCase)
        { "Saved", "Intermediate", "DerivedDataCache", "Binaries", "Source", ".git", ".vs" };
    private sealed record Project(string Root, string Name, string? Descriptor);

    public static EngineProjectCatalog? Read(string executable, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        string selected = Path.GetFullPath(executable), install = Path.GetDirectoryName(selected)!;
        if (!File.Exists(selected) || HasLinkedAncestor(selected)) return null;
        var candidates = CandidateRoots(install, cancellation).Select(root => Identify(root, cancellation)).OfType<Project>()
            .DistinctBy(project => project.Root, StringComparer.OrdinalIgnoreCase).Take(2).ToArray();
        if (candidates.Length == 0) return null;
        if (candidates.Length != 1) return new("Unreal Engine", [],
            ["Multiple Unreal projects exist beside this executable. Select the game's actual Binaries/Win64 executable to choose its content."]);
        var scan = new Scan(candidates[0], cancellation);
        scan.Run();
        return scan.Result();
    }

    /// <summary>One discovery pass. Candidates are gathered first and retained by usefulness, so maps and configuration survive the catalog limit.</summary>
    private sealed class Scan(Project project, CancellationToken cancellation)
    {
        private sealed record Candidate(string Kind, string Location, string VirtualPath, int Order);
        private readonly List<Candidate> candidates = [];
        private readonly HashSet<string> locations = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> pluginRoots = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, int> kindCounts = new(StringComparer.Ordinal);
        private readonly SortedDictionary<string, (int Containers, int Paths)> indexed = new(StringComparer.Ordinal);
        private readonly Dictionary<string, List<string>> issues = new(StringComparer.Ordinal);
        private readonly List<string> diagnostics = [];
        private int skipped, budget = MaximumIndexBudget;
        private bool limited, directoryLimit, scanLimit;

        public void Run()
        {
            if (project.Descriptor is { } descriptor) Add("Project", Path.GetFileName(descriptor), Path.GetFileName(descriptor));
            var pending = new Queue<string>();
            int visited = 0, scheduled = 0;
            foreach (string name in new[] { "Config", "Content", "Shaders", "Plugins" })
            {
                string folder = Path.Combine(project.Root, name);
                if (Directory.Exists(folder) && !IsLink(folder)) { pending.Enqueue(folder); scheduled++; }
            }
            while (pending.TryDequeue(out string? folder))
            {
                if (visited >= MaximumVisitedEntries) { scanLimit = true; break; }
                cancellation.ThrowIfCancellationRequested();
                try
                {
                    if (IsLink(folder)) { skipped++; continue; }
                    foreach (string path in Directory.EnumerateFileSystemEntries(folder))
                    {
                        cancellation.ThrowIfCancellationRequested();
                        if (++visited > MaximumVisitedEntries) { scanLimit = true; break; }
                        try
                        {
                            var attributes = File.GetAttributes(path);
                            if ((attributes & FileAttributes.ReparsePoint) != 0) { skipped++; continue; }
                            if ((attributes & FileAttributes.Directory) != 0)
                            {
                                if (ExcludedDirectories.Contains(Path.GetFileName(path))) continue;
                                if (scheduled >= MaximumDirectories) { directoryLimit = true; continue; }
                                pending.Enqueue(path); scheduled++; continue;
                            }
                            Visit(path);
                        }
                        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { skipped++; }
                    }
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { skipped++; }
            }
            if (pending.Count > 0) scanLimit = true;
        }

        private void Visit(string path)
        {
            string relative = Path.GetRelativePath(project.Root, path).Replace('\\', '/');
            switch (Path.GetExtension(path).ToLowerInvariant())
            {
                case ".pak": Pak(path, relative); return;
                case ".utoc": IoStore(path, relative); return;
                case ".ucas": return; // Listed with its .utoc.
                case ".uplugin":
                    if (!ValidDescriptor(path, out bool content)) { skipped++; return; }
                    Add("Plugin", relative, relative);
                    string name = Path.GetFileNameWithoutExtension(path);
                    if (content && PackageSegment(name)) pluginRoots[relative[..^Path.GetFileName(path).Length] + "Content/"] = name;
                    return;
            }
            if (Kind(relative) is { } kind) Add(kind, relative, relative);
        }

        private void Pak(string path, string relative)
        {
            using var stream = Open(path);
            if (UnrealContainers.ReadPakFooter(stream) is not { } footer) { skipped++; return; }
            Add("Archive", relative, relative);
            try
            {
                var listing = UnrealContainers.ReadPakPaths(stream, footer, ref budget, cancellation);
                AddContainerPaths(relative, listing);
                Count($"SHA-1-verified PAK v{footer.Version}", listing.Paths.Count);
            }
            catch (NotSupportedException error) { Issue(footer.Encrypted ? "encrypted PAK" : "unsupported PAK", $"{relative}: {error.Message}"); }
            catch (Exception error) when (error is InvalidDataException or EndOfStreamException or DecoderFallbackException or OverflowException)
            { Issue("unreadable", $"{relative}: directory was not indexed: {error.Message}"); }
        }

        private void IoStore(string path, string relative)
        {
            UnrealContainers.IoStoreToc? toc;
            using var stream = Open(path);
            toc = UnrealContainers.ReadIoStoreToc(stream);
            if (toc is null) { skipped++; return; }
            Add("Container", relative, relative);
            string data = Path.ChangeExtension(path, ".ucas");
            if (File.Exists(data) && !IsLink(data)) Add("Container", Path.ChangeExtension(relative, ".ucas"), Path.ChangeExtension(relative, ".ucas"));
            string identity = $"{relative}: IoStore v{toc.Version}, {toc.Chunks:N0} chunks";
            try
            {
                if (toc.DirectoryOffset < 0 && toc.Unsupported is null && !toc.Encrypted)
                {
                    // Global and script-object containers legitimately have no filename directory.
                    if (toc.Chunks > 1) Issue("no directory", identity + ": no filename directory is stored.");
                    return;
                }
                var listing = UnrealContainers.ReadIoStorePaths(stream, toc, ref budget, cancellation);
                AddContainerPaths(relative, listing);
                Count($"IoStore v{toc.Version}", listing.Paths.Count);
            }
            catch (NotSupportedException error) { Issue(toc.Encrypted ? "encrypted IoStore" : "unsupported IoStore", $"{identity}: {error.Message}"); }
            catch (Exception error) when (error is InvalidDataException or EndOfStreamException or DecoderFallbackException or OverflowException)
            { Issue("unreadable", $"{identity}: directory was not indexed: {error.Message}"); }
        }

        private void AddContainerPaths(string relative, UnrealContainers.Listing listing)
        {
            skipped += listing.Invalid;
            foreach (string virtualPath in listing.Paths)
            {
                cancellation.ThrowIfCancellationRequested();
                if (ContainerKind(virtualPath) is not { } kind) continue;
                // A packaged descriptor proves where the plugin's content mounts; its JSON is compressed, so mount it only when content is present.
                if (kind == "Plugin" && PackageSegment(Path.GetFileNameWithoutExtension(virtualPath)))
                    pluginRoots.TryAdd(virtualPath[..^Path.GetFileName(virtualPath).Length] + "Content/", Path.GetFileNameWithoutExtension(virtualPath));
                Add(kind, relative + "!/" + virtualPath, virtualPath);
            }
        }

        private void Add(string kind, string location, string virtualPath)
        {
            if (candidates.Count >= MaximumCandidates) { limited = true; return; }
            if (Encoding.UTF8.GetByteCount(location) > MaximumPathBytes || location.Any(char.IsControl)) { limited = true; return; }
            if (!locations.Add(location)) return;
            int seen = kindCounts[kind] = kindCounts.GetValueOrDefault(kind) + 1;
            candidates.Add(new(kind, location, virtualPath, kind switch
            {
                "Project" or "Archive" or "Container" => 0, "Plugin" or "Config" or "AssetRegistry" => 1, "Map" => 2,
                // Bundled web UI or localization can hold tens of thousands of files; keep a sample ahead of assets, the rest after.
                "Localization" or "Script" or "Shader" => seen <= MinorKindShare ? 3 : 5, _ => 4
            }));
        }

        private void Count(string format, int paths)
        {
            var (containers, total) = indexed.GetValueOrDefault(format);
            indexed[format] = (containers + 1, total + paths);
        }

        private void Issue(string category, string message)
        {
            if (!issues.TryGetValue(category, out var list)) issues[category] = list = [];
            list.Add(message.Length <= MaximumPathBytes ? message : message[..MaximumPathBytes]);
        }

        public EngineProjectCatalog Result()
        {
            var notes = new List<string>
            {
                "Unreal project resources were read offline. Locations are relative to the project directory; container locations include their archive and virtual filename.",
                "ResourcePath identifies a conventional /Game/, /Engine/ or plugin package when its content root is known. Package paths do not identify live actors, Blueprint classes, fields or methods; use game.Unreal after attaching for live objects."
            };
            foreach (var (format, (containers, paths)) in indexed)
            {
                string summary = $"Indexed {containers:N0} {format} filename director{(containers == 1 ? "y" : "ies")} ({paths:N0} files)";
                notes.Add(format.StartsWith("IoStore", StringComparison.Ordinal)
                    ? summary + ". IoStore directories carry no checksum, so their trees were bounds- and cycle-checked; signatures and package payloads were not read."
                    : summary + "; asset payloads were not decompressed or executed.");
            }
            foreach (var (category, messages) in issues.OrderBy(pair => pair.Key, StringComparer.Ordinal))
            {
                notes.AddRange(messages.Take(MaximumNamedIssues));
                if (messages.Count > MaximumNamedIssues) notes.Add($"{messages.Count - MaximumNamedIssues:N0} more containers reported the same {category} result.");
            }
            if (issues.ContainsKey("encrypted PAK") && indexed.Keys.Any(format => format.StartsWith("IoStore", StringComparison.Ordinal)))
                notes.Add("Packaged UE5 games often encrypt the small .pak beside each .utoc; the .utoc directory still supplies package names.");

            // Keep the most useful kinds within the catalog and generated-source budgets.
            var retained = new List<Candidate>();
            int bytes = 0;
            foreach (var candidate in candidates.OrderBy(candidate => candidate.Order))
            {
                int size = Encoding.UTF8.GetByteCount(candidate.Location);
                if (retained.Count >= MaximumCatalogEntries || bytes > MaximumTotalPathBytes - size) { limited = true; continue; }
                bytes += size;
                retained.Add(candidate);
            }
            if (scanLimit) notes.Add($"Unreal discovery reached its scan budget of {MaximumVisitedEntries:N0} filesystem entries; later folders were not read.");
            if (limited) notes.Add($"Unreal discovery retained {retained.Count:N0} of {candidates.Count:N0}{(candidates.Count >= MaximumCandidates ? "+" : "")} resources " +
                $"(limit {MaximumCatalogEntries:N0}). Configuration, plugins and maps are retained before ordinary assets.");
            if (directoryLimit) notes.Add($"Unreal discovery retained the first {MaximumDirectories:N0} directories for scanning.");
            if (skipped > 0) notes.Add($"Skipped {skipped:N0} unreadable, linked, unrelated or invalid paths.");
            if (retained.Any(item => item.Kind == "AssetRegistry")) notes.Add("AssetRegistry filenames are listed; binary registry classes, tags and dependencies are not decoded.");
            var entries = retained.Select(item => new EngineProjectEntry(item.Kind, Path.GetFileName(item.VirtualPath), item.Location)
                { EnginePath = EnginePath(item.VirtualPath, project.Name, pluginRoots) })
                .OrderBy(entry => entry.Kind == "Map" ? 0 : entry.Kind == "Asset" ? 1 : 2)
                .ThenBy(entry => entry.Location, StringComparer.Ordinal).ToArray();
            return new("Unreal Engine", entries, notes.Take(160).ToArray());
        }
    }

    private static IEnumerable<string> CandidateRoots(string install, CancellationToken cancellation)
    {
        var directory = new DirectoryInfo(install);
        if ((directory.Name.Equals("Win64", StringComparison.OrdinalIgnoreCase) || directory.Name.Equals("Win32", StringComparison.OrdinalIgnoreCase)) &&
            directory.Parent?.Name.Equals("Binaries", StringComparison.OrdinalIgnoreCase) == true)
        {
            if (directory.Parent.Parent is { } project && !IsLink(directory.Parent.FullName) && !IsLink(project.FullName)) yield return project.FullName;
            yield break;
        }
        yield return install;
        // A packaged bootstrap can sit above Project/Binaries/Win64. Never search an entire drive or recurse into sibling installations.
        string[] children;
        try { children = Directory.EnumerateDirectories(install).Take(128).ToArray(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { yield break; }
        foreach (string child in children)
        {
            cancellation.ThrowIfCancellationRequested();
            if (Path.GetFileName(child).Equals("Engine", StringComparison.OrdinalIgnoreCase) || IsLink(child)) continue;
            string binaries = Path.Combine(child, "Binaries");
            if (Directory.Exists(binaries) && !IsLink(binaries) && new[] { "Win64", "Win32" }.Any(platform =>
                Directory.Exists(Path.Combine(binaries, platform)) && !IsLink(Path.Combine(binaries, platform)))) yield return child;
        }
    }

    private static Project? Identify(string root, CancellationToken cancellation)
    {
        try
        {
            if (IsLink(root) || !Directory.Exists(Path.Combine(root, "Content")) || IsLink(Path.Combine(root, "Content"))) return null;
            var descriptors = Directory.EnumerateFiles(root, "*.uproject").Take(16).Where(path => !IsLink(path) && ValidDescriptor(path, out _)).Take(2).ToArray();
            if (descriptors.Length == 1) return new(root, Path.GetFileNameWithoutExtension(descriptors[0]), descriptors[0]);
            if (descriptors.Length > 1) return null;
            string paks = Path.Combine(root, "Content", "Paks");
            if (!Directory.Exists(paks) || IsLink(paks)) return null;
            foreach (string path in Directory.EnumerateFiles(paks).Take(256))
            {
                cancellation.ThrowIfCancellationRequested();
                if (IsLink(path)) continue;
                string extension = Path.GetExtension(path);
                if (!extension.Equals(".utoc", StringComparison.OrdinalIgnoreCase) && !extension.Equals(".pak", StringComparison.OrdinalIgnoreCase)) continue;
                using var stream = Open(path);
                if (extension.Equals(".utoc", StringComparison.OrdinalIgnoreCase) ? UnrealContainers.ReadIoStoreToc(stream) is not null
                    : UnrealContainers.ReadPakFooter(stream) is not null)
                    return new(root, Path.GetFileName(root), null);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { }
        return null;
    }

    private static bool ValidDescriptor(string path, out bool containsContent)
    {
        containsContent = false;
        if (IsLink(path)) return false;
        using var stream = Open(path);
        if (stream.Length is < 2 or > 1024 * 1024) return false;
        try
        {
            using var document = JsonDocument.Parse(stream, new() { MaxDepth = 32 });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("FileVersion", out var version) ||
                version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out int number) || number is < 1 or > 100) return false;
            containsContent = root.TryGetProperty("CanContainContent", out var content) && content.ValueKind == JsonValueKind.True;
            return true;
        }
        catch (JsonException) { return false; }
    }

    private static string? Kind(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".umap" => "Map", ".uasset" => "Asset", ".ini" => "Config", ".usf" or ".ush" => "Shader",
        ".locres" or ".locmeta" => "Localization", ".lua" or ".luac" or ".js" => "Script",
        ".bin" when Path.GetFileName(path).Equals("AssetRegistry.bin", StringComparison.OrdinalIgnoreCase) ||
            Path.GetFileName(path).Equals("DevelopmentAssetRegistry.bin", StringComparison.OrdinalIgnoreCase) => "AssetRegistry",
        _ => null
    };

    /// <summary>Container listings also carry the packaged project and plugin descriptors.</summary>
    private static string? ContainerKind(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".uplugin" => "Plugin", ".uproject" => "Project", _ => Kind(path)
    };

    private static string? EnginePath(string virtualPath, string projectName, IReadOnlyDictionary<string, string> plugins)
    {
        if (Path.GetExtension(virtualPath).ToLowerInvariant() is not (".umap" or ".uasset")) return null;
        string? path = UnrealContainers.NormalizeVirtualPath(virtualPath);
        if (path is null) return null;
        string? relative = null, mount = null;
        if (path.StartsWith(projectName + "/Content/", StringComparison.Ordinal)) { relative = path[(projectName.Length + 9)..]; mount = "Game"; }
        else if (path.StartsWith("Content/", StringComparison.Ordinal)) { relative = path[8..]; mount = "Game"; }
        else if (path.StartsWith("Engine/Content/", StringComparison.Ordinal)) { relative = path[15..]; mount = "Engine"; }
        else
        {
            string local = path.StartsWith(projectName + "/", StringComparison.Ordinal) ? path[(projectName.Length + 1)..] : path;
            foreach (var plugin in plugins)
            {
                // Loose plugin roots are project-relative; packaged roots keep their project or Engine prefix.
                if (local.StartsWith(plugin.Key, StringComparison.Ordinal)) { relative = local[plugin.Key.Length..]; mount = plugin.Value; break; }
                if (path.StartsWith(plugin.Key, StringComparison.Ordinal)) { relative = path[plugin.Key.Length..]; mount = plugin.Value; break; }
            }
        }
        if (relative is null) return null;
        string package = relative[..relative.LastIndexOf('.')];
        return package.Split('/').All(PackageSegment) ? "/" + mount + "/" + package : null;
    }

    private static bool PackageSegment(string value) => value.Length > 0 && value.All(character => char.IsLetterOrDigit(character) || character == '_');
    private static bool HasLinkedAncestor(string path)
    {
        for (string? current = path; current is not null; current = Path.GetDirectoryName(current))
            if (IsLink(current)) return true;
        return false;
    }
    private static bool IsLink(string path)
    {
        try { return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return true; }
    }
    private static FileStream Open(string path) => new(path, FileMode.Open, FileAccess.Read, FileShare.Read);
}
