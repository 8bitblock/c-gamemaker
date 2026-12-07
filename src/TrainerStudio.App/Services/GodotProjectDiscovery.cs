using System.Buffers.Binary;
using System.IO;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.Text;
using TrainerStudio.Core;

namespace TrainerStudio.App.Services;

/// <summary>Reads Godot pack directories without loading the game or unpacking assets.</summary>
internal static class GodotProjectDiscovery
{
    private const uint Magic = 0x43504447; // GDPC, little-endian
    private const int MaximumDirectoryBytes = 16 * 1024 * 1024;
    private const int MaximumDirectoryEntries = 100_000;
    private const int MaximumCatalogEntries = 16_384;
    private const int MaximumPathBytes = 4096;
    private static readonly UTF8Encoding Utf8 = new(false, true);

    // These Godot switches consume their next argument even when that value starts with "--".
    private static readonly HashSet<string> ValueArguments = new(StringComparer.Ordinal)
    {
        "--audio-driver", "--audio-output-latency", "--text-driver", "--display-driver", "--rendering-method",
        "--rendering-driver", "--gpu-index", "--tablet-driver", "--delta-smoothing", "--accessibility", "--accessibility-driver",
        "--resolution", "--position", "--screen", "--wid", "--log-file", "-l", "--language", "--remote-fs",
        "--remote-fs-password", "--render-thread", "--debug-server", "--validate-extension-api", "--patches", "--gdscript-docs",
        "--quit-after", "-b", "--breakpoints", "--max-fps", "--frame-delay", "--time-scale", "--remote-debug", "--editor-pid",
        "--fixed-fps", "--write-movie", "--xr-mode", "--benchmark-file", "--lsp-port", "--dap-port"
    };

    public static EngineProjectCatalog? Read(GameProfile profile, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        string selected = Path.GetFullPath(profile.ExecutablePath);
        // Launch arguments belong to a separate launcher when one is configured. Do not
        // attribute that launcher's pack choices to the game executable being inspected.
        if (!string.IsNullOrWhiteSpace(profile.LaunchExecutablePath))
        {
            if (!Path.IsPathFullyQualified(profile.LaunchExecutablePath) || AdapterLaunch.IsProjectFile(profile.LaunchExecutablePath))
                return Read(selected, cancellation);
            try
            {
                if (!Path.GetFullPath(profile.LaunchExecutablePath).Equals(selected, StringComparison.OrdinalIgnoreCase))
                    return Read(selected, cancellation);
            }
            catch (ArgumentException) { return Read(selected, cancellation); }
        }
        string arguments = profile.LaunchArguments ?? "";
        if (!arguments.Contains("--main-pack", StringComparison.Ordinal)) return Read(selected, cancellation);
        try
        {
            if (arguments.Length > 32_000 || arguments.Contains('\0'))
                return MainPackUnavailable("The launch arguments exceed the supported Windows command-line size or contain a NUL character.");
            string directory = string.IsNullOrWhiteSpace(profile.WorkingDirectory)
                ? Path.GetDirectoryName(selected)! : Path.GetFullPath(profile.WorkingDirectory);
            string? mainPack = null;
            string? argumentError = null;
            bool sawMainPack = false;
            var tokens = SplitArguments(arguments);
            for (int index = 0; index < tokens.Length; index++)
            {
                cancellation.ThrowIfCancellationRequested();
                string token = tokens[index];
                if (token is "--" or "++") break;
                if (token is "--main-pack" or "--path")
                {
                    if (token == "--main-pack") sawMainPack = true;
                    if (++index == tokens.Length)
                    {
                        argumentError = $"The {token} launch argument is missing its value.";
                        break;
                    }
                    if (token == "--main-pack") mainPack = tokens[index]; // Godot uses the last occurrence.
                    else
                    {
                        directory = Path.GetFullPath(tokens[index], directory);
                        if (!Directory.Exists(directory)) argumentError = "The --path launch directory does not exist.";
                    }
                }
                else if (ValueArguments.Contains(token)) index++;
                else if (token.EndsWith("project.godot", StringComparison.Ordinal))
                {
                    // Godot also changes its working directory for a positional project.godot.
                    string projectDirectory = Path.GetDirectoryName(Path.GetFullPath(token, directory))!;
                    if (Directory.Exists(projectDirectory)) directory = projectDirectory;
                }
            }
            if (!sawMainPack) return Read(selected, cancellation);
            if (argumentError is not null) return MainPackUnavailable(argumentError);
            // An explicit empty value resets main_pack and restores Godot's normal lookup.
            if (string.IsNullOrEmpty(mainPack)) return Read(selected, cancellation);
            return ReadMainPack(Path.GetFullPath(mainPack, directory), cancellation);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return MainPackUnavailable("The --main-pack launch path could not be resolved or read. " + error.Message);
        }
    }

    private static string[] SplitArguments(string arguments)
    {
        // Godot's Windows entry point uses this same parser. A dummy executable prevents
        // the first user argument from being treated as the specially parsed argv[0].
        nint argv = CommandLineToArgvW("TrainerStudio.exe " + arguments, out int count);
        if (argv == 0) throw new IOException("Windows could not parse the launch arguments.");
        try
        {
            var result = new string[Math.Max(0, count - 1)];
            for (int index = 1; index < count; index++)
                result[index - 1] = Marshal.PtrToStringUni(Marshal.ReadIntPtr(argv, index * nint.Size)) ?? "";
            return result;
        }
        finally { LocalFree(argv); }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint CommandLineToArgvW(string commandLine, out int argumentCount);
    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern nint LocalFree(nint memory);

    private static EngineProjectCatalog MainPackUnavailable(string reason) => new("Godot", [],
        [reason, "The explicit --main-pack setting takes priority. Default packs were not indexed; check the project's launch settings."]);

    private static EngineProjectCatalog ReadMainPack(string path, CancellationToken cancellation)
    {
        using var file = File.OpenRead(path);
        EngineProjectCatalog? catalog = ReadPack(file, 0, file.Length, cancellation);
        if (catalog is null && FindEmbeddedPack(file) is { } embedded)
            catalog = ReadPack(file, embedded.Start, embedded.End, cancellation);
        if (catalog is null && Path.GetExtension(path).ToLowerInvariant() is ".zip" or ".pcz")
            catalog = ReadZip(file, cancellation);
        return catalog is null ? MainPackUnavailable("The --main-pack file is not a supported Godot PCK, ZIP or PCZ project pack.") :
            catalog with { Notes = [.. catalog.Notes, "The saved --main-pack launch argument selected this pack."] };
    }

    private static EngineProjectCatalog ReadZip(FileStream file, CancellationToken cancellation)
    {
        // Read only the bounded ZIP directory. ZipArchive.Entries would first materialize
        // the entire directory, before we could apply our entry/name limits.
        const int endRecordSize = 22;
        if (file.Length < endRecordSize) return MainPackUnavailable("The ZIP pack has no complete directory.");
        byte[] tail = new byte[(int)Math.Min(file.Length, endRecordSize + ushort.MaxValue)];
        file.Position = file.Length - tail.Length;
        file.ReadExactly(tail);
        var search = tail.AsSpan();
        long start = -1, archiveStart = -1;
        int count = 0;
        uint size = 0;
        int index;
        while ((index = search.LastIndexOf("PK\u0005\u0006"u8)) >= 0)
        {
            cancellation.ThrowIfCancellationRequested();
            var record = tail.AsSpan(index);
            search = search[..index];
            if (record.Length < endRecordSize || record.Length != endRecordSize + BinaryPrimitives.ReadUInt16LittleEndian(record[20..])) continue;
            count = BinaryPrimitives.ReadUInt16LittleEndian(record[10..]);
            size = BinaryPrimitives.ReadUInt32LittleEndian(record[12..]);
            uint offset = BinaryPrimitives.ReadUInt32LittleEndian(record[16..]);
            if (count == ushort.MaxValue || size == uint.MaxValue || offset == uint.MaxValue ||
                BinaryPrimitives.ReadUInt32LittleEndian(record[4..]) != 0 || count != BinaryPrimitives.ReadUInt16LittleEndian(record[8..]))
                return MainPackUnavailable("ZIP64 and split ZIP project directories are not supported by this indexer.");
            if (size > MaximumDirectoryBytes || count > MaximumDirectoryEntries)
                return MainPackUnavailable($"The ZIP project directory exceeds the {MaximumDirectoryBytes / (1024 * 1024)} MiB or {MaximumDirectoryEntries:N0}-entry indexing limit.");
            start = file.Length - record.Length - size;
            archiveStart = start - offset;
            if (archiveStart < 0 || count * 46L > size)
                return MainPackUnavailable("The ZIP project directory is outside the archive.");
            break;
        }
        if (start < 0) return MainPackUnavailable("The ZIP pack has no readable central directory.");
        var entries = new Dictionary<string, EngineProjectEntry>(StringComparer.Ordinal);
        var notes = new List<string> { $"Godot ZIP project directory in {Path.GetFileName(file.Name)}. Asset contents were not extracted." };
        bool projectSettings = false;
        int skipped = 0;
        long next = start, end = start + size;
        Span<byte> header = stackalloc byte[46];
        byte[] pathBytes = new byte[MaximumPathBytes];
        for (index = 0; index < count; index++)
        {
            cancellation.ThrowIfCancellationRequested();
            if (next > end - header.Length)
            {
                notes.Add("ZIP indexing stopped at a truncated directory record.");
                break;
            }
            file.Position = next;
            file.ReadExactly(header);
            int nameLength = BinaryPrimitives.ReadUInt16LittleEndian(header[28..]);
            int length = header.Length + nameLength + BinaryPrimitives.ReadUInt16LittleEndian(header[30..]) + BinaryPrimitives.ReadUInt16LittleEndian(header[32..]);
            if (!header.StartsWith("PK\u0001\u0002"u8) || length > end - next)
            {
                notes.Add("ZIP indexing stopped at an invalid directory record.");
                break;
            }
            next += length;
            if (nameLength is 0 or > MaximumPathBytes || BinaryPrimitives.ReadUInt16LittleEndian(header[34..]) != 0)
            {
                skipped++;
                continue;
            }
            var name = pathBytes.AsSpan(0, nameLength);
            file.ReadExactly(name);
            if (name[^1] == (byte)'/') continue;
            string? path = name.Contains((byte)':') ? null : ResourcePath(name);
            uint compressedSize = BinaryPrimitives.ReadUInt32LittleEndian(header[20..]);
            uint relativeHeader = BinaryPrimitives.ReadUInt32LittleEndian(header[42..]);
            if (path is null || compressedSize == uint.MaxValue || relativeHeader == uint.MaxValue ||
                !MatchesZipLocalRecord(file, archiveStart + relativeHeader, start, name, compressedSize, header))
            {
                skipped++;
                continue;
            }
            if (path is "res://project.godot" or "res://project.binary")
            {
                // A main project needs readable settings; encrypted/unsupported entries
                // cannot establish a runnable project merely by advertising that name.
                ushort flags = BinaryPrimitives.ReadUInt16LittleEndian(header[8..]);
                ushort method = BinaryPrimitives.ReadUInt16LittleEndian(header[10..]);
                if ((flags & 1) == 0 && method is 0 or 8) projectSettings = true;
            }
            AddResource(entries, path);
        }
        if (skipped != 0) notes.Add($"Skipped {skipped:N0} ZIP records with invalid paths or data ranges.");
        if (!projectSettings) return MainPackUnavailable("The ZIP pack has no readable root project.godot or project.binary entry. " + string.Join(" ", notes));
        return Catalog(entries, notes);
    }

    private static bool MatchesZipLocalRecord(FileStream file, long offset, long directoryStart, ReadOnlySpan<byte> name,
        uint compressedSize, ReadOnlySpan<byte> central)
    {
        if (offset < 0 || offset > directoryStart - 30) return false;
        file.Position = offset;
        Span<byte> header = stackalloc byte[30];
        file.ReadExactly(header);
        int nameLength = BinaryPrimitives.ReadUInt16LittleEndian(header[26..]);
        int extraLength = BinaryPrimitives.ReadUInt16LittleEndian(header[28..]);
        if (!header.StartsWith("PK\u0003\u0004"u8) || nameLength != name.Length ||
            BinaryPrimitives.ReadUInt32LittleEndian(header[6..]) != BinaryPrimitives.ReadUInt32LittleEndian(central[8..]) ||
            offset + 30L + nameLength + extraLength + compressedSize > directoryStart) return false;
        Span<byte> localName = stackalloc byte[name.Length];
        file.ReadExactly(localName);
        return localName.SequenceEqual(name);
    }

    public static EngineProjectCatalog? Read(string executable, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        string selected = Path.GetFullPath(executable);
        using (var file = File.OpenRead(selected))
        {
            if (FindEmbeddedPack(file) is { } pack &&
                ReadPack(file, pack.Start, pack.End, cancellation) is { } embedded)
                return embedded;
        }

        // Godot checks the embedded pack first, then both same-name sidecar conventions.
        foreach (string candidate in new[] { Path.ChangeExtension(selected, ".pck"), selected + ".pck" })
        {
            cancellation.ThrowIfCancellationRequested();
            if (!File.Exists(candidate)) continue;
            try
            {
                using var file = File.OpenRead(candidate);
                if (ReadPack(file, 0, file.Length, cancellation) is { } catalog) return catalog;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // The optional sidecar may have disappeared or be unreadable.
            }
        }
        return null;
    }

    private static (long Start, long End)? FindEmbeddedPack(FileStream file)
    {
        // A signed executable may have a certificate after its PCK footer. Godot patches
        // the PE section's raw file bounds and leaves its in-memory VirtualSize at 8.
        try
        {
            file.Position = 0; // A failed PCK header probe may have consumed the first bytes.
            using var pe = new PEReader(file, PEStreamOptions.LeaveOpen, (int)Math.Min(file.Length, int.MaxValue));
            Span<byte> prefix = stackalloc byte[11]; // The exporter allows 0–7 bytes of alignment.
            foreach (var section in pe.PEHeaders.SectionHeaders)
            {
                if (section.Name != "pck") continue;
                long raw = (uint)section.PointerToRawData;
                long size = (uint)section.SizeOfRawData;
                if (raw == 0 || size < 20 || raw > file.Length - size) break;
                file.Position = raw;
                file.ReadExactly(prefix);
                int padding = prefix.IndexOf("GDPC"u8);
                if (padding >= 0) return (raw + padding, raw + size);
            }
        }
        catch (BadImageFormatException) { }

        if (file.Length < 32) return null;
        file.Position = file.Length - 12;
        Span<byte> footer = stackalloc byte[12];
        file.ReadExactly(footer);
        if (BinaryPrimitives.ReadUInt32LittleEndian(footer[8..]) != Magic) return null;
        ulong length = BinaryPrimitives.ReadUInt64LittleEndian(footer);
        long end = file.Length - 12;
        return length >= 20 && length <= (ulong)end ? (end - (long)length, end) : null;
    }

    private static EngineProjectCatalog? ReadPack(FileStream file, long start, long end, CancellationToken cancellation)
    {
        if (end - start < 20) return null;
        file.Position = start;
        using var reader = new BinaryReader(file, Utf8, leaveOpen: true);
        if (reader.ReadUInt32() != Magic) return null;
        uint format = reader.ReadUInt32(), major = reader.ReadUInt32(), minor = reader.ReadUInt32(), patch = reader.ReadUInt32();
        if (format == 0 || major == 0) return null;
        var notes = new List<string> { $"Godot {major}.{minor}.{patch} PCK format {format} in {Path.GetFileName(file.Name)}." };
        var entries = new Dictionary<string, EngineProjectEntry>(StringComparer.Ordinal);
        try
        {
            if (format > 4) notes.Add($"The file directory layout for PCK format {format} is unsupported.");
            else
            {
                if (end - start < (format == 1 ? 88 : format == 2 ? 100 : 40))
                    throw new InvalidDataException("The PCK header is truncated.");
                uint flags = format == 1 ? 0 : reader.ReadUInt32();
                ulong fileBase = format == 1 ? 0 : reader.ReadUInt64();
                if (format >= 3 || (flags & 2) != 0) fileBase = checked(fileBase + (ulong)start);
                ulong directoryOffset = format switch { 1 => 84, 2 => 96, _ => reader.ReadUInt64() };
                if (directoryOffset < 40 || directoryOffset > (ulong)(end - start - 4))
                    throw new InvalidDataException("The PCK directory offset is outside the pack.");
                if ((flags & 1) != 0) notes.Add("The PCK directory is encrypted. Its resource names are unavailable.");
                else if ((flags & ~7u) != 0) notes.Add("The PCK uses unsupported directory flags.");
                else
                {
                    file.Position = start + (long)directoryOffset;
                    ReadDirectory(reader, start, end, format, fileBase, (flags & 4) != 0, entries, notes, cancellation);
                }
            }
        }
        catch (Exception error) when (error is InvalidDataException or EndOfStreamException or OverflowException)
        {
            notes.Add("PCK indexing stopped at an invalid directory record. " + error.Message);
        }

        return Catalog(entries, notes);
    }

    private static EngineProjectCatalog Catalog(Dictionary<string, EngineProjectEntry> entries, List<string> notes)
    {
        if (entries.Count > MaximumCatalogEntries)
            notes.Add($"The Godot catalog retained {MaximumCatalogEntries:N0} entries, prioritizing project scripts and scenes.");
        var result = entries.Values.OrderBy(item => item.Kind is "Script" or "Scene" ? 0 : item.Kind == "Resource" ? 2 : 1)
            .ThenBy(item => item.Location, StringComparer.Ordinal).Take(MaximumCatalogEntries).ToArray();
        return new("Godot", result, notes);
    }

    private static void ReadDirectory(BinaryReader reader, long start, long end, uint format, ulong fileBase, bool sparse,
        Dictionary<string, EngineProjectEntry> entries, List<string> notes, CancellationToken cancellation)
    {
        var file = reader.BaseStream;
        long directoryStart = file.Position;
        uint count = reader.ReadUInt32();
        int tailSize = format == 1 ? 32 : 36;
        byte[] pathBuffer = new byte[MaximumPathBytes];
        int skipped = 0;
        for (uint index = 0; index < count; index++)
        {
            cancellation.ThrowIfCancellationRequested();
            if (index == MaximumDirectoryEntries || file.Position - directoryStart + 4 > MaximumDirectoryBytes)
            {
                notes.Add($"Stopped after {index:N0} of {count:N0} PCK records at the directory scan limit.");
                break;
            }
            if (end - file.Position < 4) throw new InvalidDataException("The PCK path length is truncated.");
            uint length = reader.ReadUInt32();
            long recordSize = (long)length + tailSize;
            if (recordSize > end - file.Position) throw new InvalidDataException("A PCK file record extends outside the pack.");
            if (file.Position - directoryStart + recordSize > MaximumDirectoryBytes)
            {
                notes.Add($"Stopped after {index:N0} of {count:N0} PCK records at the directory scan limit.");
                break;
            }
            if (length is 0 or > MaximumPathBytes)
            {
                file.Position += recordSize;
                skipped++;
                continue;
            }
            var bytes = pathBuffer.AsSpan(0, (int)length);
            file.ReadExactly(bytes);
            string? path = ResourcePath(bytes.TrimEnd((byte)0));
            ulong offset = reader.ReadUInt64(), size = reader.ReadUInt64();
            file.Position += 16; // Content checksum. Only the directory is used here.
            uint flags = format == 1 ? 0 : reader.ReadUInt32();
            if (path is null) { skipped++; continue; }
            if ((flags & 2) != 0) { entries.Remove(path); continue; } // Removal record in a patch pack.
            if (!sparse && (fileBase > (ulong)end || offset > (ulong)end - fileBase ||
                fileBase + offset < (ulong)start || size > (ulong)end - fileBase - offset))
            {
                skipped++;
                continue;
            }
            AddResource(entries, path);
        }
        if (skipped != 0) notes.Add($"Skipped {skipped:N0} PCK records with invalid paths or data ranges.");
    }

    private static void AddResource(Dictionary<string, EngineProjectEntry> entries, string path)
    {
        // Import/export caches duplicate project paths. Preserve the real packed record
        // location while using its source filename for categories and named shortcuts.
        if (path.StartsWith("res://.import/", StringComparison.Ordinal) || path.StartsWith("res://.godot/", StringComparison.Ordinal)) return;
        string name = path[(path.LastIndexOf('/') + 1)..];
        if (name.EndsWith(".import", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".remap", StringComparison.OrdinalIgnoreCase))
            name = Path.GetFileNameWithoutExtension(name);
        string kind = Path.GetExtension(name).ToLowerInvariant() switch
        {
            ".gd" or ".gdc" or ".gde" or ".cs" => "Script",
            ".tscn" or ".scn" or ".escn" => "Scene",
            ".gdshader" or ".shader" => "Shader",
            ".gdshaderinc" => "ShaderInclude",
            _ => "Resource"
        };
        entries[path] = new(kind, name, path);
    }

    private static string? ResourcePath(ReadOnlySpan<byte> bytes)
    {
        string path;
        try { path = Utf8.GetString(bytes); }
        catch (DecoderFallbackException) { return null; }
        if (path.StartsWith("res://", StringComparison.Ordinal)) path = path[6..];
        if (path.Length == 0 || path.Contains(':') || path.Contains('\\') || path.Any(char.IsControl) ||
            path.Split('/').Any(segment => segment is "" or "." or ".."))
            return null;
        return "res://" + path;
    }
}
