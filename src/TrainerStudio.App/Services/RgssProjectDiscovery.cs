using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using TrainerStudio.Core;

namespace TrainerStudio.App.Services;

/// <summary>Reads RGSS project metadata and the primitive-only Scripts table, without loading Ruby objects or executing code.</summary>
internal static partial class RgssProjectDiscovery
{
    private const int MaximumFiles = 20_000, MaximumDirectories = 2048, MaximumScripts = 16_384;
    private const int MaximumScriptBytes = 32 * 1024 * 1024;
    private const int MaximumScriptNameBytes = 4 * 1024 * 1024;
    private static readonly UTF8Encoding Utf8 = new(false, true);

    public static EngineProjectCatalog? Read(string executable, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        string install = Path.GetDirectoryName(Path.GetFullPath(executable))!, ini = Path.Combine(install, "Game.ini");
        if (!File.Exists(ini) || !LocalFile(ini, install)) return null;
        Dictionary<string, string> settings;
        try
        {
            using var input = new FileStream(ini, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (input.Length > 64 * 1024) return null;
            using var reader = new StreamReader(input, Utf8, detectEncodingFromByteOrderMarks: true, leaveOpen: true);
            try { settings = ReadSettings(reader, cancellation); }
            catch (DecoderFallbackException)
            {
                // Legacy RGSS projects often have an ANSI/Shift-JIS Title or comment.
                // Those fields do not select files. Preserve ASCII path settings only;
                // never guess an encoding for a non-ASCII Library or Scripts path.
                input.Position = 0;
                using var legacy = new StreamReader(input, Encoding.Latin1, detectEncodingFromByteOrderMarks: false);
                settings = ReadSettings(legacy, cancellation);
                if (settings.Values.Any(value => value.Any(character => character > 127))) return null;
            }
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or DecoderFallbackException) { return null; }
        if (!settings.TryGetValue("Library", out string? library) || !settings.TryGetValue("Scripts", out string? scriptPath) ||
            !ProjectFileStore.SafeRelativePath(library) || !ProjectFileStore.SafeRelativePath(scriptPath)) return null;
        var match = LibraryName().Match(Path.GetFileName(library));
        if (!match.Success) return null;
        string generation = match.Groups[1].Value;
        string extension = generation switch { "1" => ".rxdata", "2" => ".rvdata", _ => ".rvdata2" };
        if (!Path.GetExtension(scriptPath).Equals(extension, StringComparison.OrdinalIgnoreCase)) return null;
        string engine = generation switch { "1" => "RPG Maker XP", "2" => "RPG Maker VX", _ => "RPG Maker VX Ace" };
        scriptPath = scriptPath.Replace('\\', '/');
        var entries = new List<EngineProjectEntry> { new("Config", "Game.ini", "Game.ini") };
        var notes = new List<string>
        {
            $"Game.ini identifies RGSS{generation} with {Path.GetFileName(library)} and {scriptPath}.",
            "Script names and data files describe the saved project. Ruby code is never executed or deserialized as game objects; live variables and methods require a verified runtime mapping."
        };
        string archiveExtension = generation switch { "1" => ".rgssad", "2" => ".rgss2a", _ => ".rgss3a" };
        string archive = Path.Combine(install, "Game" + archiveExtension);
        bool archived = File.Exists(archive);
        if (archived)
        {
            entries.Add(new("Archive", Path.GetFileName(archive), Path.GetFileName(archive)));
            notes.Add("The encrypted game archive is present. Its contents were not decoded; a loose Scripts table is not treated as the active script catalog. Loose resource files may cover only part of the game.");
        }
        string scripts = Path.Combine(install, scriptPath);
        if (!archived && File.Exists(scripts))
        {
            if (!LocalFile(scripts, install)) notes.Add("The configured Scripts path is a filesystem link and was not followed.");
            else
            {
                try
                {
                    using var input = new FileStream(scripts, FileMode.Open, FileAccess.Read, FileShare.Read);
                    if (input.Length > MaximumScriptBytes) throw new InvalidDataException("The Scripts table exceeds 32 MiB.");
                    var scriptEntries = new ScriptTable(input, cancellation).Read(scriptPath);
                    entries.AddRange(scriptEntries);
                    notes.Add($"Indexed {scriptEntries.Count:N0} script sections in their stored order. Section IDs identify saved script records, not live methods or object instances.");
                }
                catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or DecoderFallbackException)
                { notes.Add("The configured Scripts table could not be indexed: " + error.Message); }
            }
        }
        else if (!archived) notes.Add("The configured Scripts table is not present; only available loose project files were indexed.");

        var pending = new Queue<string>();
        foreach (string name in new[] { "Data", "Graphics", "Audio", "Fonts" })
            if (Directory.Exists(Path.Combine(install, name))) pending.Enqueue(Path.Combine(install, name));
        int visited = 0, directories = pending.Count, skipped = 0;
        bool truncated = false;
        while (pending.TryDequeue(out string? directory) && !truncated)
        {
            cancellation.ThrowIfCancellationRequested();
            try
            {
                if (!LocalFile(directory, install)) { skipped++; continue; }
                foreach (string path in Directory.EnumerateFileSystemEntries(directory))
                {
                    cancellation.ThrowIfCancellationRequested();
                    if (++visited > MaximumFiles || entries.Count >= MaximumFiles) { truncated = true; break; }
                    try
                    {
                        var attributes = File.GetAttributes(path);
                        if ((attributes & FileAttributes.ReparsePoint) != 0) { skipped++; continue; }
                        if ((attributes & FileAttributes.Directory) != 0)
                        {
                            if (directories >= MaximumDirectories) { truncated = true; break; }
                            pending.Enqueue(path); directories++; continue;
                        }
                        string relative = Path.GetRelativePath(install, path).Replace('\\', '/');
                        if (!ProjectFileStore.SafeRelativePath(relative)) { skipped++; continue; }
                        string ext = Path.GetExtension(path).ToLowerInvariant();
                        string? kind = ext == extension ? "Database" : ext switch
                        {
                            ".rb" => "Script", ".png" or ".jpg" or ".jpeg" or ".bmp" => "Image",
                            ".ogg" or ".wav" or ".mp3" or ".mid" or ".midi" or ".wma" => "Audio",
                            ".ttf" or ".otf" => "Font", _ => null
                        };
                        if (kind is null) continue;
                        if (relative.Equals(scriptPath, StringComparison.OrdinalIgnoreCase)) kind = "Script archive";
                        int? id = null;
                        if (ext == extension && MapName().Match(Path.GetFileNameWithoutExtension(path)) is { Success: true } map &&
                            int.TryParse(map.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int mapId))
                        { kind = "Map"; id = mapId; }
                        entries.Add(new(kind, Path.GetFileName(path), relative, id) { EnginePath = relative });
                    }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException) { skipped++; }
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { skipped++; }
        }
        if (truncated) notes.Add("Loose resource discovery reached its 20,000-entry or 2,048-directory limit.");
        if (skipped != 0) notes.Add($"Skipped {skipped:N0} linked, invalid or unreadable paths.");
        return new(engine, entries, notes);
    }

    private static Dictionary<string, string> ReadSettings(TextReader reader, CancellationToken cancellation)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        bool game = false;
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            cancellation.ThrowIfCancellationRequested();
            line = line.Trim();
            if (line.Length == 0 || line[0] is ';' or '#') continue;
            if (line.StartsWith('[')) { game = line.Equals("[Game]", StringComparison.OrdinalIgnoreCase); continue; }
            int equal = line.IndexOf('=');
            if (!game || equal <= 0) continue;
            string key = line[..equal].Trim();
            if (!key.Equals("Library", StringComparison.OrdinalIgnoreCase) && !key.Equals("Scripts", StringComparison.OrdinalIgnoreCase)) continue;
            string value = line[(equal + 1)..].Trim();
            if (value.Length >= 2 && value[0] == '"' && value[^1] == '"') value = value[1..^1];
            if (!result.TryAdd(key, value)) throw new InvalidDataException("Ambiguous duplicate RGSS setting.");
        }
        return result;
    }

    private static bool LocalFile(string path, string root)
    {
        try
        {
            string full = Path.GetFullPath(path);
            if (!full.StartsWith(root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) return false;
            for (string? current = full; current is not null; current = Path.GetDirectoryName(current))
            {
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) return false;
                if (current.Equals(root, StringComparison.OrdinalIgnoreCase)) return true;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        return false;
    }

    [GeneratedRegex(@"^RGSS([123])[0-9]{2}[EJ]?\.dll$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LibraryName();
    [GeneratedRegex(@"^Map([0-9]{3,9})$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex MapName();

    // Ruby Marshal 4.8: https://docs.ruby-lang.org/en/3.4/marshal_rdoc.html
    // Only primitive arrays/strings/integers, encoding tags and references are accepted.
    // No Ruby runtime, custom object loading, decompression or arbitrary type construction.
    private sealed class ScriptTable(Stream stream, CancellationToken cancellation)
    {
        private readonly List<object> objects = [];
        private readonly List<string> symbols = [];
        private int nodes;

        public IReadOnlyList<EngineProjectEntry> Read(string location)
        {
            if (Byte() != 4 || Byte() != 8) throw new InvalidDataException("Expected Ruby Marshal 4.8.");
            if (Value(0) is not List<object?> rows || rows.Count > MaximumScripts || stream.Position != stream.Length)
                throw new InvalidDataException("Expected one bounded script-section array.");
            var result = new List<EngineProjectEntry>();
            int nameBytesTotal = 0;
            for (int index = 0; index < rows.Count; index++)
            {
                if (rows[index] is not List<object?> { Count: 3 } row || row[0] is not int id ||
                    row[1] is not byte[] nameBytes || nameBytes.Length > 4096 || row[2] is not byte[])
                    throw new InvalidDataException("A script section must contain an ID, name and compressed-source string.");
                // References can reuse one large name thousands of times in a tiny
                // Marshal file. Bound expanded metadata before generating C#/XML/JSON.
                if (nameBytesTotal > MaximumScriptNameBytes - nameBytes.Length)
                    throw new InvalidDataException("The expanded script names exceed the 4 MiB metadata budget.");
                nameBytesTotal += nameBytes.Length;
                string name = Utf8.GetString(nameBytes);
                if (name.Any(char.IsControl)) throw new InvalidDataException("A script name contains control characters.");
                if (string.IsNullOrWhiteSpace(name)) name = "Script section " + index.ToString(CultureInfo.InvariantCulture);
                result.Add(new("Script", name, location + "#/" + index.ToString(CultureInfo.InvariantCulture), id >= 0 ? id : null));
            }
            return result;
        }

        private int Byte() => stream.ReadByte() is int value && value >= 0 ? value : throw new EndOfStreamException("The Scripts table is truncated.");
        private int Integer()
        {
            int prefix = (sbyte)Byte();
            if (prefix == 0) return 0;
            if (prefix > 4) return prefix - 5;
            if (prefix < -4) return prefix + 5;
            uint value = prefix < 0 ? uint.MaxValue : 0;
            for (int i = 0; i < Math.Abs(prefix); i++) value = (value & ~(255u << (8 * i))) | (uint)Byte() << (8 * i);
            return unchecked((int)value);
        }
        private int Count(int maximum)
        {
            int count = Integer();
            return count >= 0 && count <= maximum ? count : throw new InvalidDataException("A Scripts table length exceeds its limit.");
        }
        private byte[] Bytes(int maximum)
        {
            int count = Count(maximum);
            if (count > stream.Length - stream.Position) throw new EndOfStreamException("The Scripts table is truncated.");
            var bytes = new byte[count]; stream.ReadExactly(bytes); return bytes;
        }
        private string Symbol()
        {
            int tag = Byte();
            if (tag == ':' && symbols.Count < 128)
            { string symbol = Utf8.GetString(Bytes(256)); symbols.Add(symbol); return symbol; }
            if (tag == ';')
            { int index = Count(127); if (index < symbols.Count) return symbols[index]; }
            throw new InvalidDataException("Invalid script encoding symbol.");
        }
        private object? Value(int depth)
        {
            cancellation.ThrowIfCancellationRequested();
            if (depth > 12 || ++nodes > MaximumScripts * 12) throw new InvalidDataException("The Scripts table exceeds its nesting or item limit.");
            switch (Byte())
            {
                case 'i': return Integer();
                case 'T': return true;
                case 'F': return false;
                case '0': return null;
                case '"': { var bytes = Bytes(16 * 1024 * 1024); objects.Add(bytes); return bytes; }
                case '[':
                {
                    int count = Count(MaximumScripts); var array = new List<object?>(); objects.Add(array);
                    for (int i = 0; i < count; i++) array.Add(Value(depth + 1));
                    return array;
                }
                case '@':
                {
                    int index = Count(MaximumScripts * 4);
                    if (index >= objects.Count) throw new InvalidDataException("Invalid script object reference.");
                    return objects[index];
                }
                case 'I':
                {
                    var item = Value(depth + 1);
                    if (item is not byte[]) throw new InvalidDataException("Only string encoding tags are supported.");
                    int count = Count(2);
                    for (int i = 0; i < count; i++)
                    {
                        string name = Symbol(); object? value = Value(depth + 1);
                        if (!(name == "E" && value is bool) && !(name == "encoding" && value is byte[] encoding &&
                            (Encoding.ASCII.GetString(encoding) is "UTF-8" or "US-ASCII" or "ASCII-8BIT")))
                            throw new InvalidDataException("Unsupported script string encoding metadata.");
                    }
                    return item;
                }
                default: throw new InvalidDataException("Unsupported Ruby object type in the Scripts table; no objects were loaded.");
            }
        }
    }
}
