using System.Buffers.Binary;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using TrainerStudio.Core;

namespace TrainerStudio.App.Services;

/// <summary>Reads Source game manifests, loose resource names and VPK directories; never loads game code or extracts assets.</summary>
internal static class SourceProjectDiscovery
{
    private const int MaximumManifestBytes = 1024 * 1024;
    private const int MaximumTreeBytes = 32 * 1024 * 1024;
    private const int MaximumTreeBudget = 64 * 1024 * 1024;
    private const int MaximumTreeEntries = 250_000;
    private const int MaximumVisitedFiles = 40_000;
    private const int MaximumDirectories = 1024;
    private const int MaximumCatalogEntries = 16_384;
    private const int MaximumCatalogMetadataBytes = 8 * 1024 * 1024;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly HashSet<string> ExcludedDirectories = new(StringComparer.OrdinalIgnoreCase)
        { "bin", "save", "saves", "screenshots", "download", "downloads", "downloadlists", "logs", "cache", "workshop" };
    private sealed record Manifest(string Directory, string File, bool Source2);

    public static EngineProjectCatalog? Read(string executable, CancellationToken cancellation) =>
        Read(new GameProfile { ExecutablePath = executable }, cancellation);

    internal static bool HasExplicitSelection(GameProfile profile)
    {
        try { return Selection(profile).Specified; }
        catch (Exception error) when (error is ArgumentException or NotSupportedException) { return false; }
    }

    public static EngineProjectCatalog? Read(GameProfile profile, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        string executable = Path.GetFullPath(profile.ExecutablePath), executableDirectory = Path.GetDirectoryName(executable)!;
        string install = InstallationDirectory(executableDirectory);
        string? identifiedEngine = null;
        try
        {
            if (IsLinkedPath(executable)) return null;
            string[] runtimeDirectories = [executableDirectory, Path.Combine(install, "bin"), Path.Combine(install, "bin", "win64"), Path.Combine(install, "bin", "win32"),
                Path.Combine(install, "bin", "x64"), Path.Combine(install, "bin", "x86")];
            bool source1 = runtimeDirectories.Any(directory => SafeFile(Path.Combine(directory, "engine.dll")));
            bool source2 = runtimeDirectories.Any(directory => SafeFile(Path.Combine(directory, "engine2.dll")));
            if (!source1 && !source2) return null;
            string engine = source2 && !source1 ? "Source 2" : "Source";
            identifiedEngine = engine;
            var notes = new List<string>
            {
                "A Source engine runtime module was found. Resource names do not expose live entities, console commands or writable game state.",
                "Only the selected project's loose files and VPK directories are indexed. Cross-game mounts, workshop content, includes and conditional search-path expansion are not resolved."
            };
            var selection = Selection(profile);
            if (selection.Error is { } argumentError) return new(engine, [], [.. notes, argumentError]);
            var candidates = new List<Manifest>();
            if (selection.Specified)
            {
                if (string.IsNullOrWhiteSpace(selection.Path)) return new(engine, [], [.. notes, "The explicit Source project switch is missing its directory. Default projects were not indexed."]);
                string working = string.IsNullOrWhiteSpace(profile.WorkingDirectory) ? executableDirectory : Path.GetFullPath(profile.WorkingDirectory);
                string chosen = Path.GetFullPath(selection.Path, working);
                AddManifests(chosen);
                if (candidates.Count == 0)
                    return new(engine, [], [.. notes, "The explicit Source project has no readable matching gameinfo.txt/gameinfo.gi with FileSystem/SearchPaths. Default projects were not indexed."]);
                notes.Add("The saved -game/-vproject launch argument selected this project.");
            }
            else
            {
                AddManifests(install);
                int count = 0;
                foreach (string directory in Directory.EnumerateDirectories(install).Take(129).Order(StringComparer.OrdinalIgnoreCase))
                {
                    cancellation.ThrowIfCancellationRequested();
                    if (++count > 128) { notes.Add("Project discovery stopped after 128 immediate installation directories."); break; }
                    if (ExcludedDirectories.Contains(Path.GetFileName(directory)) || Path.GetFileName(directory).Equals("core", StringComparison.OrdinalIgnoreCase)) continue;
                    AddManifests(directory);
                }
                if (candidates.Count == 0) return new(engine, [], [.. notes, "No readable matching gameinfo project was found beside this engine. Save -game \"project-directory\" in the launch arguments if the content is elsewhere."]);
            }
            if (candidates.Count != 1)
                return new(engine, [], [.. notes, "Multiple Source projects are present (" + string.Join(", ", candidates.Select(candidate => Path.GetFileName(candidate.Directory)).Distinct()) +
                    "). Save -game \"project-directory\" to choose the intended content; no project was guessed."]);
            var project = candidates[0];
            engine = project.Source2 ? "Source 2" : "Source";
            string prefix = IsWithin(project.Directory, install) ? Path.GetRelativePath(install, project.Directory).Replace('\\', '/') : Path.GetFileName(project.Directory);
            if (prefix == ".") prefix = "";
            string Location(string path) => prefix.Length == 0 ? path : prefix + "/" + path;
            var resources = new Catalog();
            resources.Add(new("Config", Path.GetFileName(project.File), Location(Path.GetFileName(project.File))) { EnginePath = Path.GetFileName(project.File) });
            var directories = new Queue<string>(); directories.Enqueue(project.Directory);
            int visited = 0, scheduled = 1, archives = 0, skipped = 0, treeBudget = MaximumTreeBudget;
            bool scanLimit = false, directoryLimit = false, archiveLimit = false;
            while (directories.TryDequeue(out string? directory) && !scanLimit)
            {
                cancellation.ThrowIfCancellationRequested();
                try
                {
                    if (IsLink(directory)) { skipped++; continue; }
                    foreach (string item in Directory.EnumerateFileSystemEntries(directory).Take(MaximumVisitedFiles - visited + 1).Order(StringComparer.OrdinalIgnoreCase))
                    {
                        cancellation.ThrowIfCancellationRequested();
                        if (++visited > MaximumVisitedFiles) { scanLimit = true; break; }
                        try
                        {
                            FileAttributes attributes = File.GetAttributes(item);
                            if ((attributes & FileAttributes.ReparsePoint) != 0) { skipped++; continue; }
                            string path = Path.GetRelativePath(project.Directory, item).Replace('\\', '/');
                            if (!SafeResourcePath(path)) { skipped++; continue; }
                            if ((attributes & FileAttributes.Directory) != 0)
                            {
                                if (ExcludedDirectories.Contains(Path.GetFileName(item)) || Path.GetFileName(item).StartsWith('.')) continue;
                                if (scheduled >= MaximumDirectories) { directoryLimit = true; continue; }
                                directories.Enqueue(item); scheduled++; continue;
                            }
                            string extension = Path.GetExtension(item).ToLowerInvariant();
                            if (extension == ".vpk")
                            {
                                // Numbered files are VPK data chunks, not independent directories.
                                if (IsNumberedChunk(Path.GetFileNameWithoutExtension(item))) continue;
                                resources.Add(new("Archive", Path.GetFileName(item), Location(path)) { EnginePath = path });
                                if (++archives > 128) { archiveLimit = true; continue; }
                                try
                                {
                                    resources.AddRange(ReadVpk(item, Location(path), ref treeBudget, cancellation));
                                }
                                catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
                                { notes.Add("Skipped VPK directory '" + Location(path) + "': " + error.Message); }
                            }
                            else if (Kind(path) is { } kind)
                                resources.Add(new(kind, Path.GetFileName(path), Location(path)) { EnginePath = path });
                        }
                        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { skipped++; }
                    }
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { skipped++; }
            }
            notes.Add("VPK contents are directory metadata only; payloads, CRCs and signatures are not verified or decoded. Supported standard VPK versions are 1 and 2.");
            if (scanLimit) notes.Add("Loose project traversal reached its 40,000-entry limit.");
            if (archiveLimit) notes.Add("VPK directory reads stopped after 128 packages; loose project resources were still inspected.");
            if (directoryLimit) notes.Add("Loose project traversal reached its 1,024-directory limit.");
            if (skipped > 0) notes.Add($"Skipped {skipped:N0} unreadable, linked or invalid project paths.");
            if (resources.Truncated) notes.Add($"The catalog retained {resources.Count:N0} resources within its {MaximumCatalogEntries:N0}-entry and 8 MiB metadata budgets, prioritizing scripts, configuration and maps. One or more package directories or the combined project exceeded these budgets.");
            return new(engine, resources.Entries, notes.Distinct(StringComparer.Ordinal).ToArray());

            void AddManifests(string directory)
            {
                if (!Directory.Exists(directory) || IsLinkedPath(directory)) return;
                foreach (var (name, enabled, version2) in new[] { ("gameinfo.txt", source1, false), ("gameinfo.gi", source2, true) })
                {
                    string file = Path.Combine(directory, name);
                    if (!enabled || !SafeFile(file)) continue;
                    try { if (ReadManifest(file)) candidates.Add(new(directory, file, version2)); }
                    catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or DecoderFallbackException)
                    { notes.Add("Unreadable Source manifest '" + Path.GetFileName(directory) + "/" + name + "': " + error.Message); }
                }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        { return identifiedEngine is null ? null : new(identifiedEngine, [], ["The Source project could not be inspected: " + error.Message]); }
    }

    private static Catalog ReadVpk(string path, string location, ref int remainingBudget, CancellationToken cancellation)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        Span<byte> header = stackalloc byte[28];
        if (file.Length < 12) throw new InvalidDataException("The header is truncated.");
        file.ReadExactly(header[..12]);
        if (BinaryPrimitives.ReadUInt32LittleEndian(header) != 0x55AA1234) throw new InvalidDataException("The standard VPK signature is absent.");
        uint version = BinaryPrimitives.ReadUInt32LittleEndian(header[4..]);
        int headerSize = version switch { 1 => 12, 2 => 28, _ => throw new InvalidDataException($"VPK version {version} is unsupported (including custom/compressed variants).") };
        uint size = BinaryPrimitives.ReadUInt32LittleEndian(header[8..]);
        if (size is < 1 or > MaximumTreeBytes || size > remainingBudget) throw new InvalidDataException("The directory exceeds the 32 MiB per-package or 64 MiB total directory budget.");
        if (headerSize + (long)size > file.Length) throw new InvalidDataException("The directory extends beyond the file.");
        long embeddedLength = file.Length - headerSize - size;
        if (version == 2)
        {
            file.ReadExactly(header[12..]);
            embeddedLength = BinaryPrimitives.ReadUInt32LittleEndian(header[12..]);
            long sections = embeddedLength + BinaryPrimitives.ReadUInt32LittleEndian(header[16..]) +
                BinaryPrimitives.ReadUInt32LittleEndian(header[20..]) + BinaryPrimitives.ReadUInt32LittleEndian(header[24..]);
            if (sections > file.Length - headerSize - size) throw new InvalidDataException("A VPK section extends beyond the file.");
        }
        remainingBudget -= checked((int)size);
        byte[] tree = new byte[size]; file.ReadExactly(tree);
        var cursor = new TreeCursor(tree);
        var entries = new Catalog();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int count = 0;
        for (string extension = cursor.String(); extension.Length > 0; extension = cursor.String())
        {
            if (extension != " " && (!SafePart(extension) || extension.Contains('.'))) throw new InvalidDataException("A VPK extension is invalid.");
            for (string directory = cursor.String(); directory.Length > 0; directory = cursor.String())
            {
                if (directory != " " && !SafeResourcePath(directory)) throw new InvalidDataException("A VPK directory path is invalid.");
                for (string name = cursor.String(); name.Length > 0; name = cursor.String())
                {
                    cancellation.ThrowIfCancellationRequested();
                    if (++count > MaximumTreeEntries) throw new InvalidDataException("The directory exceeds 250,000 entries.");
                    if (!SafePart(name)) throw new InvalidDataException("A VPK filename is invalid.");
                    var metadata = cursor.Bytes(18);
                    int preload = BinaryPrimitives.ReadUInt16LittleEndian(metadata[4..]);
                    ushort archive = BinaryPrimitives.ReadUInt16LittleEndian(metadata[6..]);
                    uint offset = BinaryPrimitives.ReadUInt32LittleEndian(metadata[8..]);
                    uint length = BinaryPrimitives.ReadUInt32LittleEndian(metadata[12..]);
                    if (BinaryPrimitives.ReadUInt16LittleEndian(metadata[16..]) != 0xffff) throw new InvalidDataException("A VPK entry terminator is invalid.");
                    // Valve's empty entries may use UINT_MAX as an offset sentinel; no payload bytes are addressed in that case.
                    if (archive == 0x7fff && length != 0 && (long)offset + length > embeddedLength) throw new InvalidDataException("An embedded VPK entry extends beyond its data section.");
                    if (archive > 0x7fff) throw new InvalidDataException("A VPK entry names an unsupported archive index.");
                    cursor.Bytes(preload);
                    string resource = (directory == " " ? "" : directory + "/") + name + (extension == " " ? "" : "." + extension);
                    if (!SafeResourcePath(resource) || !names.Add(resource)) throw new InvalidDataException("A VPK path is invalid or duplicated.");
                    entries.Add(new(Kind(resource) ?? "Resource", Path.GetFileName(resource), location + "!/" + resource) { EnginePath = resource });
                }
            }
        }
        if (!cursor.Complete) throw new InvalidDataException("Unexpected bytes follow the VPK directory tree.");
        return entries;
    }

    private sealed class TreeCursor(byte[] bytes)
    {
        private int offset;
        public bool Complete => offset == bytes.Length;
        public ReadOnlySpan<byte> Bytes(int length)
        {
            if (length > bytes.Length - offset) throw new InvalidDataException("The VPK directory is truncated.");
            var result = bytes.AsSpan(offset, length); offset += length; return result;
        }
        public string String()
        {
            var remaining = bytes.AsSpan(offset);
            int end = remaining[..Math.Min(4097, remaining.Length)].IndexOf((byte)0);
            if (end < 0) throw new InvalidDataException("A VPK string is unterminated or exceeds 4,096 bytes.");
            try { string value = Utf8.GetString(remaining[..end]); offset += end + 1; return value; }
            catch (DecoderFallbackException error) { throw new InvalidDataException("A VPK path is not valid UTF-8.", error); }
        }
    }

    private sealed class Catalog
    {
        private readonly SortedSet<EngineProjectEntry> entries = new(Comparer<EngineProjectEntry>.Create((left, right) =>
        {
            int priority = Priority(left.Kind).CompareTo(Priority(right.Kind));
            return priority != 0 ? priority : StringComparer.Ordinal.Compare(left.Location, right.Location);
        }));
        private int metadataBytes;
        public int Count => entries.Count;
        public bool Truncated { get; private set; }
        public EngineProjectEntry[] Entries => entries.ToArray();
        public void Add(EngineProjectEntry entry)
        {
            if (!entries.Add(entry)) return;
            metadataBytes += MetadataSize(entry);
            while (entries.Count > MaximumCatalogEntries || metadataBytes > MaximumCatalogMetadataBytes)
            {
                var removed = entries.Max!;
                entries.Remove(removed);
                metadataBytes -= MetadataSize(removed);
                Truncated = true;
            }
        }
        public void AddRange(Catalog source)
        {
            Truncated |= source.Truncated;
            foreach (var entry in source.entries) Add(entry);
        }
        // Repeated archive folders expand into several captured strings, even when their directory tree is small.
        // Include fixed record overhead as well as every retained UTF-8 string, and evict by the same priority as the count cap.
        private static int MetadataSize(EngineProjectEntry entry) => 96 + Utf8.GetByteCount(entry.Kind) + Utf8.GetByteCount(entry.Name) +
            Utf8.GetByteCount(entry.Location) + (entry.EnginePath is { } path ? Utf8.GetByteCount(path) : 0);
        private static int Priority(string kind) => kind switch { "Script" => 0, "Config" => 1, "Map" => 2, "Archive" => 3, _ => 4 };
    }

    private static string? Kind(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".nut" or ".nuc" or ".lua" or ".luac" or ".vscript" or ".vts" => "Script",
        ".cfg" or ".vcfg" or ".ini" or ".kv" or ".kv3" or ".txt" or ".gi" => "Config",
        ".bsp" or ".vmf" or ".vmap" or ".vmap_c" or ".vwrld_c" => "Map",
        ".vmt" or ".vmat" or ".vmat_c" => "Material",
        ".vtf" or ".vtex" or ".vtex_c" or ".png" or ".jpg" or ".tga" => "Texture",
        ".mdl" or ".vmdl" or ".vmdl_c" => "Model",
        ".wav" or ".mp3" or ".ogg" or ".vsnd_c" or ".vsndevts_c" => "Audio",
        ".pcf" or ".vpcf" or ".vpcf_c" => "Particle",
        ".res" or ".vxml_c" or ".vcss_c" or ".vjs_c" => "UI",
        _ => null
    };

    private static bool SafePart(string value) => value.Length is > 0 and <= 4096 && value is not ("." or "..") &&
        !value.Any(character => char.IsControl(character) || character is '/' or '\\' or ':' or '!' or '<' or '>' or '"' or '|' or '?' or '*');
    private static bool SafeResourcePath(string path) => path.Length is > 0 and <= 4096 && !Path.IsPathRooted(path) && path.Split('/').All(SafePart);
    private static bool IsNumberedChunk(string stem) => stem.LastIndexOf('_') is int split && split >= 0 && stem.Length - split - 1 >= 3 && stem[(split + 1)..].All(char.IsAsciiDigit);
    private static bool IsWithin(string path, string directory) => path.Equals(directory, StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith(directory.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    private static bool SafeFile(string path) => File.Exists(path) && !IsLinkedPath(path);
    private static bool IsLink(string path) => (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
    private static bool IsLinkedPath(string path)
    {
        for (string? current = Path.GetFullPath(path); current is not null; current = Path.GetDirectoryName(current))
            if ((File.Exists(current) || Directory.Exists(current)) && IsLink(current)) return true;
        return false;
    }
    private static string InstallationDirectory(string directory)
    {
        var current = new DirectoryInfo(directory);
        if (current.Name.ToLowerInvariant() is "win64" or "win32" or "x64" or "x86" && current.Parent?.Name.Equals("bin", StringComparison.OrdinalIgnoreCase) == true)
            return current.Parent.Parent?.FullName ?? directory;
        return current.Name.Equals("bin", StringComparison.OrdinalIgnoreCase) ? current.Parent?.FullName ?? directory : directory;
    }

    private static (bool Specified, string? Path, string? Error) Selection(GameProfile profile)
    {
        if (!string.IsNullOrWhiteSpace(profile.LaunchExecutablePath) &&
            (!Path.IsPathFullyQualified(profile.LaunchExecutablePath) || !Path.GetFullPath(profile.LaunchExecutablePath).Equals(Path.GetFullPath(profile.ExecutablePath), StringComparison.OrdinalIgnoreCase))) return default;
        string arguments = profile.LaunchArguments ?? "";
        if (arguments.Length > 32_000 || arguments.Contains('\0')) return (false, null, "Source launch arguments are invalid or exceed the Windows command-line limit.");
        nint argv = CommandLineToArgvW("TrainerStudio.exe " + arguments, out int count);
        if (argv == 0) return (false, null, "Windows could not parse the Source launch arguments.");
        try
        {
            var tokens = Enumerable.Range(1, count - 1).Select(index => Marshal.PtrToStringUni(Marshal.ReadIntPtr(argv, index * nint.Size)) ?? "").ToArray();
            // Valve's SDK prioritizes -vproject over -game and uses the first matching parameter.
            foreach (string key in new[] { "-vproject", "-game" })
            {
                int index = Array.FindIndex(tokens, token => token.Equals(key, StringComparison.OrdinalIgnoreCase));
                if (index >= 0) return (true, index + 1 < tokens.Length && !tokens[index + 1].StartsWith('-') ? tokens[index + 1] : null, null);
            }
            return default;
        }
        finally { LocalFree(argv); }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint CommandLineToArgvW(string commandLine, out int argumentCount);
    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern nint LocalFree(nint memory);

    private static bool ReadManifest(string file)
    {
        using var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (input.Length is < 2 or > MaximumManifestBytes) throw new InvalidDataException("The manifest exceeds its 1 MiB limit or is empty.");
        using var reader = new StreamReader(input, Utf8, detectEncodingFromByteOrderMarks: true);
        var tokens = KeyValues(reader.ReadToEnd());
        int index = 0;
        while (index < tokens.Count && tokens[index].StartsWith('#')) index += 2; // Never follow #base/#include files.
        if (index + 1 >= tokens.Count || !tokens[index++].Equals("GameInfo", StringComparison.OrdinalIgnoreCase) || tokens[index++] != "{") return false;
        var stack = new List<string> { "GameInfo" }; bool searchPaths = false;
        while (index < tokens.Count && stack.Count > 0)
        {
            string key = tokens[index++];
            if (key == "}") { stack.RemoveAt(stack.Count - 1); continue; }
            if (key.StartsWith('[') && key.EndsWith(']')) continue;
            if (key == "{" || index == tokens.Count) throw new InvalidDataException("The manifest has invalid KeyValues nesting.");
            string value = tokens[index++];
            if (value == "{")
            {
                if (stack.Count >= 32) throw new InvalidDataException("The manifest exceeds 32 levels of nesting.");
                if (stack.Count == 2 && stack[1].Equals("FileSystem", StringComparison.OrdinalIgnoreCase) && key.Equals("SearchPaths", StringComparison.OrdinalIgnoreCase)) searchPaths = true;
                stack.Add(key);
            }
            else if (value == "}") throw new InvalidDataException("The manifest has a missing value.");
        }
        if (stack.Count != 0 || index != tokens.Count) throw new InvalidDataException("The manifest is truncated or has trailing KeyValues.");
        return searchPaths;
    }

    private static List<string> KeyValues(string text)
    {
        if (text.Contains('\0')) throw new InvalidDataException("The manifest contains NUL bytes.");
        var tokens = new List<string>(); int index = 0;
        while (index < text.Length)
        {
            if (char.IsWhiteSpace(text[index])) { index++; continue; }
            if (text[index] == '/' && index + 1 < text.Length && text[index + 1] == '/')
            { while (index < text.Length && text[index] != '\n') index++; continue; }
            if (tokens.Count >= 100_000) throw new InvalidDataException("The manifest has too many KeyValues tokens.");
            if (text[index] is '{' or '}') { tokens.Add(text[index++].ToString()); continue; }
            var token = new StringBuilder();
            if (text[index] == '"')
            {
                index++;
                while (index < text.Length && text[index] != '"')
                {
                    char current = text[index++];
                    if (current == '\\' && index < text.Length && text[index] is '\\' or '"') current = text[index++];
                    if (current == '\0') throw new InvalidDataException("The manifest contains NUL bytes.");
                    token.Append(current);
                }
                if (index == text.Length) throw new InvalidDataException("The manifest has an unterminated quoted value.");
                index++;
            }
            else while (index < text.Length && !char.IsWhiteSpace(text[index]) && text[index] is not ('{' or '}')) token.Append(text[index++]);
            tokens.Add(token.ToString());
        }
        return tokens;
    }
}
