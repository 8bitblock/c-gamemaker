using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace TrainerStudio.Core;

public sealed record EnfusionResourceEntry(string Addon, string Path, string Guid)
{
    private static readonly string[] ItemDirectories =
    [
        "Prefabs/Items/", "Prefabs/Weapons/", "Prefabs/Characters/HeadGear/", "Prefabs/Characters/Uniforms/",
        "Prefabs/Characters/Vests/", "Prefabs/Characters/Handwear/", "Prefabs/Characters/Footwear/", "Prefabs/Characters/Eyewear/"
    ];

    public string Name { get; } = System.IO.Path.GetFileNameWithoutExtension(Path);
    public string Category { get; } = Path[..Math.Max(0, Path.LastIndexOf('/'))];
    public bool IsItem { get; } = Path.EndsWith(".et", StringComparison.OrdinalIgnoreCase) &&
        ItemDirectories.Any(prefix => Path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
    public string ResourceName => $"{{{Guid}}}{Path}";
}

public sealed record EnfusionResourceIndex(IReadOnlyList<EnfusionResourceEntry> Resources, IReadOnlyList<string> Warnings);

/// <summary>Reads the installed Enfusion RDBC v7 resource indexes. Resource paths are engine names and never opened as files.</summary>
public static class EnfusionResourceDatabase
{
    private const int MaxDatabaseBytes = 64 * 1024 * 1024;
    private const int MaxInstallBytes = 128 * 1024 * 1024;
    private const int MaxAddons = 64;
    private const int MaxRows = 250_000;
    private const int MaxResources = 500_000;
    private static readonly UTF8Encoding Utf8 = new(false, true);

    public static EnfusionResourceIndex ReadInstall(string executablePath, CancellationToken token = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executablePath);
        token.ThrowIfCancellationRequested();
        string addons = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(executablePath))!, "addons");
        var rows = new List<EnfusionResourceEntry>();
        var warnings = new List<string>();
        try
        {
            RequireLocalEntry(addons);
            string[] folders = Directory.EnumerateDirectories(addons).Take(MaxAddons + 1).ToArray();
            if (folders.Length > MaxAddons)
                throw new InvalidDataException($"The install exceeds the {MaxAddons}-add-on inspection limit.");
            Array.Sort(folders, StringComparer.OrdinalIgnoreCase);
            if (!folders.Any(folder => Path.GetFileName(folder).Equals("data", StringComparison.OrdinalIgnoreCase)))
                warnings.Add("The base-game add-on data/resourceDatabase.rdb is missing.");
            long remainingBytes = MaxInstallBytes;
            foreach (string folder in folders)
            {
                token.ThrowIfCancellationRequested();
                string addon = Path.GetFileName(folder);
                try
                {
                    RequireLocalEntry(folder);
                    using var file = Open(Path.Combine(folder, "resourceDatabase.rdb"));
                    int bytes = CheckedLength(file);
                    if (bytes > remainingBytes) throw new InvalidDataException("The install exceeds the 128 MiB resource inspection limit.");
                    remainingBytes -= bytes;
                    rows.AddRange(Read(file, bytes, addon, MaxResources - rows.Count, token));
                }
                catch (FileNotFoundException) { warnings.Add($"{addon}/resourceDatabase.rdb is missing."); }
                catch (Exception error) when (IsDatabaseError(error)) { warnings.Add($"{addon}/resourceDatabase.rdb: {error.Message}"); }
            }
        }
        catch (DirectoryNotFoundException) { warnings.Add("The selected install has no addons directory."); }
        catch (FileNotFoundException) { warnings.Add("The selected install has no addons directory."); }
        catch (Exception error) when (IsDatabaseError(error)) { warnings.Add($"Reforger add-ons: {error.Message}"); }
        return new(rows, warnings);
    }

    public static IReadOnlyList<EnfusionResourceEntry> Read(string databasePath, CancellationToken token = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
        token.ThrowIfCancellationRequested();
        string path = Path.GetFullPath(databasePath);
        string directory = Path.GetDirectoryName(path)!;
        RequireLocalEntry(directory);
        using var file = Open(path);
        return Read(file, CheckedLength(file), Path.GetFileName(directory), MaxRows, token);
    }

    private static bool IsDatabaseError(Exception error) =>
        error is IOException or UnauthorizedAccessException or InvalidDataException;

    private static void RequireLocalEntry(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("Linked files and directories are outside the selected add-on.");
    }

    private static FileStream Open(string path)
    {
        RequireLocalEntry(path);
        return new(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.SequentialScan);
    }

    private static int CheckedLength(FileStream file)
    {
        long length = file.Length;
        if (length is < 32 or > MaxDatabaseBytes)
            throw new InvalidDataException("The RDBC file length is outside the supported range (32 bytes to 64 MiB).");
        return (int)length;
    }

    private static List<EnfusionResourceEntry> Read(FileStream file, int length, string addon, int remainingResources, CancellationToken token)
    {
        var bytes = new byte[length];
        for (int at = 0; at < bytes.Length; at += 64 * 1024)
        {
            token.ThrowIfCancellationRequested();
            file.ReadExactly(bytes.AsSpan(at, Math.Min(64 * 1024, bytes.Length - at)));
        }

        var cursor = new Cursor(bytes);
        if (!cursor.Take(4).SequenceEqual("FORM"u8) || BinaryPrimitives.ReadUInt32BigEndian(cursor.Take(4)) != bytes.Length - 8 ||
            !cursor.Take(4).SequenceEqual("RDBC"u8))
            throw new InvalidDataException("The resource file has an invalid FORM/RDBC header or length.");
        uint version = cursor.UInt32();
        if (version != 7) throw new InvalidDataException($"Unsupported RDBC version {version} (expected 7).");
        if (cursor.UInt64() != (ulong)bytes.Length) throw new InvalidDataException("The RDBC file-size field is invalid.");
        uint tags = cursor.UInt32();
        if (tags > 256) throw new InvalidDataException("The RDBC tag count exceeds 256.");
        for (int i = 0; i < tags; i++) cursor.String();
        uint count = cursor.UInt32();
        if (count > MaxRows) throw new InvalidDataException($"The RDBC row count exceeds {MaxRows}.");
        var resources = new List<EnfusionResourceEntry>();
        for (int i = 0; i < count; i++)
        {
            if ((i & 255) == 0) token.ThrowIfCancellationRequested();
            string path = cursor.String();
            ushort flags = BinaryPrimitives.ReadUInt16LittleEndian(cursor.Take(2));
            if (flags is not (4 or 5 or 6 or 7 or 22)) throw new InvalidDataException($"Unsupported RDBC entry flags 0x{flags:X}.");
            cursor.Take(4); // Build tag metadata
            ulong id = cursor.UInt64();
            if ((flags & 2) != 0) cursor.Take(8); // Resource metadata is also present on registered directories.
            if (path.Length == 0 && (flags & 1) != 0) continue; // The root directory has an empty name.
            if (!ValidPath(path)) throw new InvalidDataException("The RDBC contains an invalid virtual path.");
            if (flags is not (6 or 22) || id == 0) continue;
            if (resources.Count >= remainingResources) throw new InvalidDataException($"The install exceeds {MaxResources} resource entries.");
            resources.Add(new(addon, path, id.ToString("X16", CultureInfo.InvariantCulture)));
        }
        if (!cursor.Empty) throw new InvalidDataException("The RDBC contains trailing data after its declared records.");
        token.ThrowIfCancellationRequested();
        return resources;
    }

    private static bool ValidPath(string path)
    {
        if (path.Length == 0 || path.Contains('\\') || path.Contains(':') || path.Any(char.IsControl)) return false;
        foreach (var range in path.AsSpan().Split('/'))
        {
            ReadOnlySpan<char> part = path.AsSpan(range);
            if (part.IsEmpty || part.SequenceEqual(".") || part.SequenceEqual("..")) return false;
        }
        return true;
    }

    private ref struct Cursor(ReadOnlySpan<byte> data)
    {
        private ReadOnlySpan<byte> rest = data;
        public readonly bool Empty => rest.IsEmpty;
        public ReadOnlySpan<byte> Take(int count)
        {
            if (rest.Length < count) throw new InvalidDataException("Truncated RDBC resource record.");
            var value = rest[..count];
            rest = rest[count..];
            return value;
        }
        public uint UInt32() => BinaryPrimitives.ReadUInt32LittleEndian(Take(4));
        public ulong UInt64() => BinaryPrimitives.ReadUInt64LittleEndian(Take(8));
        public string String()
        {
            uint size = UInt32();
            if (size is 0 or > 4096) throw new InvalidDataException("Invalid RDBC string length.");
            var value = Take((int)size);
            if (value[^1] != 0 || value[..^1].Contains((byte)0)) throw new InvalidDataException("An RDBC string is not NUL terminated or contains an embedded NUL.");
            try { return Utf8.GetString(value[..^1]); }
            catch (DecoderFallbackException error) { throw new InvalidDataException("An RDBC string contains invalid UTF-8.", error); }
        }
    }
}
