using System.Buffers.Binary;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace TrainerStudio.App.Services;

/// <summary>
/// Reads filename directories from Unreal PAK and IoStore containers. Only directory metadata is read:
/// asset payloads are never decompressed, decrypted or executed.
/// </summary>
internal static class UnrealContainers
{
    internal const int MaximumIndexBytes = 32 * 1024 * 1024;
    internal const int MaximumPathBytes = 4_096;
    private const int MaximumTableEntries = 1_000_000;
    private const uint PakMagic = 0x5a6f12e1;
    private const int FlatDirectoryMagic = 0x50464451; // "QDFP": PAK v13+ sorted directory.
    private const int IoStoreHeaderSize = 144;
    private const int NewestIoStoreVersion = 10;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly UnicodeEncoding Utf16 = new(false, false, true);

    internal sealed record PakFooter(int Version, long Offset, long Size, byte[] Hash, long Start, bool Encrypted, bool Frozen, bool ByteCompression);
    internal sealed record IoStoreToc(int Version, uint Chunks, bool Encrypted, bool Indexed, long DirectoryOffset, uint DirectorySize, string? Unsupported);
    /// <summary>Paths are normalized virtual paths; Invalid counts names that escaped their mount.</summary>
    internal sealed record Listing(IReadOnlyList<string> Paths, int Invalid);

    // ---------------------------------------------------------------- PAK

    /// <summary>Recognizes the PAK trailer for versions 7–15 (UE 4.20 through UE 5.x and UE 6 previews).</summary>
    internal static PakFooter? ReadPakFooter(FileStream file)
    {
        int length = (int)Math.Min(file.Length, 262);
        if (length < 61) return null;
        byte[] tail = new byte[length]; file.Position = file.Length - length; file.ReadExactly(tail);
        // Trailer sizes: v7 = 61; v8 = 189 (four compression names) or 221; v9 = 222 (frozen flag);
        // v10–13 = 221; v14 = 225 (chunk index); v15 = 262 (encryption method and index IVs).
        foreach (int size in new[] { 221, 189, 61, 222, 225, 262 })
        {
            if (size > length) continue;
            var bytes = tail.AsSpan(length - size);
            if (BinaryPrimitives.ReadUInt32LittleEndian(bytes[17..]) != PakMagic) continue;
            int version = BinaryPrimitives.ReadInt32LittleEndian(bytes[21..]);
            int expected = version switch { 7 => 61, 8 => size == 189 ? 189 : 221, 9 => 222, >= 10 and <= 13 => 221, 14 => 225, 15 => 262, _ => -1 };
            if (expected != size || bytes[16] > 1) continue;
            long offset = BinaryPrimitives.ReadInt64LittleEndian(bytes[25..]), indexSize = BinaryPrimitives.ReadInt64LittleEndian(bytes[33..]);
            long start = file.Length - size;
            if (offset < 0 || indexSize < 0 || offset > start || indexSize > start - offset) continue;
            return new(version, offset, indexSize, bytes.Slice(41, 20).ToArray(), start, bytes[16] != 0,
                version == 9 && bytes[61] != 0, version == 8 && size == 189);
        }
        return null;
    }

    internal static Listing ReadPakPaths(FileStream file, PakFooter footer, ref int budget, CancellationToken cancellation)
    {
        if (footer.Encrypted) throw new NotSupportedException("encrypted PAK index; filenames were not read.");
        if (footer.Frozen) throw new NotSupportedException($"PAK v{footer.Version} frozen directory layout is not supported; filenames were not guessed.");
        using var primary = new MemoryStream(ReadVerified(file, footer.Offset, footer.Size, footer.Hash, footer.Start, ref budget, cancellation), false);
        using var reader = new BinaryReader(primary, Utf8, leaveOpen: true);
        string mount = ReadMountPoint(reader);
        int count = ReadCount(reader, MaximumTableEntries);
        var paths = new List<string>();
        int invalid = 0;
        void Add(string suffix)
        {
            if (NormalizeVirtualPath(suffix) is null || NormalizeVirtualPath(mount + suffix) is not { } path) { invalid++; return; }
            paths.Add(path);
        }
        if (footer.Version < 10)
        {
            for (int i = 0; i < count; i++)
            {
                cancellation.ThrowIfCancellationRequested();
                string path = ReadString(reader);
                if (!SkipPakEntry(reader, footer)) Add(path);
            }
            if (primary.Position != primary.Length) throw new InvalidDataException("The PAK directory has unexpected trailing data.");
            return new(paths, invalid);
        }
        Skip(reader, 8); // Path-hash seed. This reader uses the full directory, never hashed names.
        if (ReadBool(reader)) Skip(reader, 36);
        if (!ReadBool(reader)) throw new InvalidDataException("This PAK omits its full filename directory; hashed names cannot be recovered.");
        long directoryOffset = reader.ReadInt64(), directorySize = reader.ReadInt64();
        byte[] directoryHash = ReadBytes(reader, 20);
        int encodedLength = ReadCount(reader, MaximumIndexBytes);
        Skip(reader, encodedLength);
        int unencodedCount = ReadCount(reader, MaximumTableEntries);
        var deletedEntries = new bool[unencodedCount];
        for (int i = 0; i < unencodedCount; i++) { cancellation.ThrowIfCancellationRequested(); deletedEntries[i] = SkipPakEntry(reader, footer); }
        if (primary.Position != primary.Length) throw new InvalidDataException("The primary PAK directory has unexpected trailing data.");
        if (directoryOffset < 0 || directorySize < 0 || directoryOffset > footer.Start || directorySize > footer.Start - directoryOffset)
            throw new InvalidDataException("The filename directory extends outside its PAK file.");
        if (directoryOffset < footer.Offset + footer.Size && directoryOffset + directorySize > footer.Offset)
            throw new InvalidDataException("The PAK filename directory overlaps its primary index.");
        byte[] directoryBytes = ReadVerified(file, directoryOffset, directorySize, directoryHash, footer.Start, ref budget, cancellation);
        // An entry location is a byte offset into the encoded entry table, -(n + 1) for unencoded entry n, or int.MinValue for none.
        bool Listed(int location)
        {
            if (location == int.MinValue) return false;
            if (location >= 0 && location > encodedLength - 4 || location < 0 && -(long)location - 1 >= unencodedCount)
                throw new InvalidDataException("A PAK filename points outside the entry table.");
            return location >= 0 || !deletedEntries[-location - 1];
        }
        if (footer.Version >= 13 && directoryBytes.Length >= 4 && BinaryPrimitives.ReadInt32LittleEndian(directoryBytes) == FlatDirectoryMagic)
        {
            ReadFlatDirectory(directoryBytes, count, Listed, Add, cancellation);
            return new(paths, invalid);
        }
        using var directory = new MemoryStream(directoryBytes, false);
        using var names = new BinaryReader(directory, Utf8, leaveOpen: true);
        int directories = ReadCount(names, MaximumTableEntries), visited = 0;
        for (int i = 0; i < directories; i++)
        {
            cancellation.ThrowIfCancellationRequested();
            string folder = DirectoryName(ReadString(names));
            int files = ReadCount(names, MaximumTableEntries);
            if (files > count - visited) throw new InvalidDataException("The PAK filename directory exceeds its declared entry count.");
            visited += files;
            for (int j = 0; j < files; j++)
            {
                cancellation.ThrowIfCancellationRequested();
                // PAK v12 (Utf8PakDirectory) stores file names as unterminated UTF-8; directory names keep their terminator.
                string name = FileName(ReadString(names, unterminatedUtf8: footer.Version >= 12));
                if (Listed(names.ReadInt32())) Add(folder + name);
            }
        }
        if (directory.Position != directory.Length) throw new InvalidDataException("The PAK filename directory has unexpected trailing data.");
        return new(paths, invalid);
    }

    /// <summary>PAK v13+ stores the full directory as front-coded directory names plus one UTF-8 file-name blob.</summary>
    private static void ReadFlatDirectory(byte[] data, int count, Func<int, bool> listed, Action<string> add, CancellationToken cancellation)
    {
        int Int(int offset) => offset >= 0 && offset <= data.Length - 4 ? BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(offset))
            : throw new EndOfStreamException("The flat PAK directory is truncated.");
        int directories = Int(4), files = Int(8), restart = Int(12), directoryBytes = Int(16), fileBytes = Int(20), hashes = Int(24);
        if (directories is < 0 or > MaximumTableEntries || files < 0 || files > count || restart <= 0 || directoryBytes < 0 || fileBytes < 0 ||
            hashes is < 0 or > MaximumTableEntries)
            throw new InvalidDataException("The flat PAK directory header is malformed.");
        long anchors = (directories + (long)restart - 1) / restart;
        long position = 32 + hashes * 12L + (anchors + 1) * 4; // Sorted path hashes, their locations and directory anchors.
        long directoryStarts = position, nameOffsets = directoryStarts + (directories + 1L) * 4, locations = nameOffsets + (files + 1L) * 4;
        long directoryBlob = locations + files * 4L, fileBlob = directoryBlob + directoryBytes, end = fileBlob + fileBytes;
        if (end != data.Length) throw new InvalidDataException(end > data.Length ? "The flat PAK directory is truncated." : "The flat PAK directory has unexpected trailing data.");
        var names = data.AsSpan((int)directoryBlob, directoryBytes);
        var fileNames = data.AsSpan((int)fileBlob, fileBytes);
        byte[] current = new byte[MaximumPathBytes];
        int currentLength = 0, cursor = 0, previousFiles = 0;
        for (int i = 0; i < directories; i++)
        {
            cancellation.ThrowIfCancellationRequested();
            if (cursor > names.Length - 8) throw new EndOfStreamException("A flat PAK directory name is truncated.");
            int shared = BinaryPrimitives.ReadInt32LittleEndian(names[cursor..]), suffix = BinaryPrimitives.ReadInt32LittleEndian(names[(cursor + 4)..]);
            cursor += 8;
            if (shared < 0 || shared > currentLength || suffix < 0 || suffix > names.Length - cursor || shared + suffix > MaximumPathBytes)
                throw new InvalidDataException("A flat PAK directory name is malformed.");
            names.Slice(cursor, suffix).CopyTo(current.AsSpan(shared));
            cursor += suffix; currentLength = shared + suffix;
            string folder = DirectoryName(Text(current.AsSpan(0, currentLength)));
            int first = Int((int)(directoryStarts + i * 4L)), last = Int((int)(directoryStarts + (i + 1L) * 4));
            if (first != previousFiles || last < first || last > files) throw new InvalidDataException("The flat PAK directory file ranges are malformed.");
            previousFiles = last;
            for (int file = first; file < last; file++)
            {
                int start = Int((int)(nameOffsets + file * 4L)), stop = Int((int)(nameOffsets + (file + 1L) * 4));
                if (start < 0 || stop < start || stop > fileNames.Length) throw new InvalidDataException("A flat PAK file name is outside its blob.");
                string name = FileName(Text(fileNames[start..stop]));
                if (listed(Int((int)(locations + file * 4L)))) add(folder + name);
            }
        }
        if (cursor != names.Length || previousFiles != files) throw new InvalidDataException("The flat PAK directory does not cover its declared files.");
    }

    private static bool SkipPakEntry(BinaryReader reader, PakFooter footer)
    {
        long offset = reader.ReadInt64(), size = reader.ReadInt64(), unpacked = reader.ReadInt64();
        uint compression = footer.ByteCompression ? reader.ReadByte() : reader.ReadUInt32();
        Skip(reader, 20);
        if (compression != 0)
        {
            int blocks = ReadCount(reader, 65_536);
            Skip(reader, checked(blocks * 16));
        }
        byte flags = reader.ReadByte(); Skip(reader, 4);
        if ((flags & ~3) != 0 || offset < 0 || size < 0 || unpacked < 0 || offset > footer.Start || size > footer.Start - offset)
            throw new InvalidDataException("A PAK entry has invalid flags or file boundaries.");
        return (flags & 2) != 0;
    }

    // ---------------------------------------------------------------- IoStore

    /// <summary>Validates an IoStore TOC header and locates its directory index. Returns null for files that are not TOCs.</summary>
    internal static IoStoreToc? ReadIoStoreToc(FileStream file)
    {
        if (file.Length < IoStoreHeaderSize) return null;
        byte[] header = new byte[IoStoreHeaderSize];
        file.Position = 0; file.ReadExactly(header);
        uint U32(int offset) => BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(offset));
        int version = header[16];
        uint size = U32(20), chunks = U32(24);
        byte flags = header[80];
        if (!header.AsSpan(0, 16).SequenceEqual("-==--==--==--==-"u8) || version < 1 || size < IoStoreHeaderSize || size > file.Length ||
            chunks > 10_000_000 || size + 22L * chunks > file.Length || (flags & ~31) != 0) return null;
        bool encrypted = (flags & 2) != 0, indexed = (flags & 8) != 0;
        IoStoreToc Unsupported(string reason) => new(version, chunks, encrypted, indexed, -1, 0, reason);
        if (version > NewestIoStoreVersion) return Unsupported($"IoStore v{version} is newer than the supported layouts (v1–v{NewestIoStoreVersion})");
        if (size != IoStoreHeaderSize) return Unsupported($"its {size}-byte TOC header is not the standard {IoStoreHeaderSize}-byte layout");
        uint blocks = U32(28), blockEntrySize = U32(32), methods = U32(36), methodLength = U32(40), directorySize = U32(48);
        uint seeds = version >= 4 ? U32(84) : 0, overflow = version >= 5 ? U32(96) : 0, ivs = version >= 10 ? U32(104) : 0;
        if (blocks > 0 && blockEntrySize != 12 || methods > 256 || methodLength > 256 || seeds > chunks || overflow > chunks || ivs > blocks + 1L)
            return Unsupported("its TOC table sizes are not a recognized layout");
        if (version < 2 || !indexed || directorySize == 0) return new(version, chunks, encrypted, indexed, -1, 0, null);
        // Header, chunk IDs (12), offset/lengths (10), perfect-hash seeds and overflow indices (4 each),
        // compression blocks (12), AES-CTR IVs (12), compression method names, then optional signatures.
        long position = IoStoreHeaderSize + 22L * chunks + 4L * seeds + 4L * overflow + 12L * blocks + 12L * ivs + (long)methods * methodLength;
        if ((flags & 4) != 0)
        {
            if (position > file.Length - 4) return null;
            Span<byte> hash = stackalloc byte[4];
            file.Position = position; file.ReadExactly(hash);
            int hashSize = BinaryPrimitives.ReadInt32LittleEndian(hash);
            if (hashSize is < 0 or > 4096) return Unsupported("its signature table is not a recognized layout");
            position += 4 + 2L * hashSize + 20L * blocks;
        }
        if (position > file.Length || directorySize > file.Length - position) return null;
        return new(version, chunks, encrypted, indexed, position, directorySize, null);
    }

    /// <summary>
    /// Reads the TOC filename tree: a mount point, directory nodes (name, first child, next sibling, first file),
    /// file nodes (name, next file, chunk) and a shared string table. TOC directories carry no checksum, so the
    /// tree is bounds-, cycle- and name-checked instead.
    /// </summary>
    internal static Listing ReadIoStorePaths(FileStream file, IoStoreToc toc, ref int budget, CancellationToken cancellation)
    {
        if (toc.Unsupported is { } reason) throw new NotSupportedException(reason + "; filenames were not guessed.");
        if (toc.Encrypted) throw new NotSupportedException("encrypted IoStore directory; filenames were not read.");
        if (toc.DirectoryOffset < 0) return new([], 0);
        if (toc.DirectorySize > MaximumIndexBytes || toc.DirectorySize > budget)
            throw new InvalidDataException("The index exceeds the 32 MiB per-index or 64 MiB total inspection budget.");
        budget -= (int)toc.DirectorySize;
        cancellation.ThrowIfCancellationRequested();
        byte[] bytes = new byte[toc.DirectorySize]; file.Position = toc.DirectoryOffset; file.ReadExactly(bytes);
        using var stream = new MemoryStream(bytes, false);
        using var reader = new BinaryReader(stream, Utf8, leaveOpen: true);
        string mount = ReadMountPoint(reader);
        int directoryCount = ReadCount(reader, MaximumTableEntries);
        if (directoryCount == 0) throw new InvalidDataException("The IoStore directory has no root.");
        var directories = new (uint Name, uint Child, uint Sibling, uint File)[directoryCount];
        if (directoryCount * 16L > stream.Length - stream.Position) throw new EndOfStreamException("The IoStore directory table is truncated.");
        for (int i = 0; i < directoryCount; i++) directories[i] = (reader.ReadUInt32(), reader.ReadUInt32(), reader.ReadUInt32(), reader.ReadUInt32());
        int fileCount = ReadCount(reader, MaximumTableEntries);
        if (fileCount * 12L > stream.Length - stream.Position) throw new EndOfStreamException("The IoStore file table is truncated.");
        var files = new (uint Name, uint Next, uint Chunk)[fileCount];
        for (int i = 0; i < fileCount; i++) files[i] = (reader.ReadUInt32(), reader.ReadUInt32(), reader.ReadUInt32());
        int stringCount = ReadCount(reader, MaximumTableEntries);
        var strings = new string[stringCount];
        for (int i = 0; i < stringCount; i++) { cancellation.ThrowIfCancellationRequested(); strings[i] = ReadString(reader); }
        if (stream.Position != stream.Length) throw new InvalidDataException("The IoStore directory has unexpected trailing data.");

        const uint None = uint.MaxValue;
        string Name(uint index) => index < (uint)stringCount ? strings[index] : throw new InvalidDataException("An IoStore name points outside its string table.");
        var paths = new List<string>();
        int invalid = 0;
        var seenDirectories = new bool[directoryCount];
        var seenFiles = new bool[fileCount];
        var pending = new Stack<(uint Index, string Path)>();
        pending.Push((0, ""));
        while (pending.TryPop(out var current))
        {
            cancellation.ThrowIfCancellationRequested();
            if (current.Index >= (uint)directoryCount || seenDirectories[current.Index])
                throw new InvalidDataException("The IoStore directory tree points outside itself or repeats a node.");
            seenDirectories[current.Index] = true;
            var entry = directories[current.Index];
            if (entry.Name == None && current.Index != 0) throw new InvalidDataException("A nested IoStore directory has no name.");
            string folder = entry.Name == None ? current.Path : current.Path + FileName(Name(entry.Name)) + "/";
            if (entry.Sibling != None) pending.Push((entry.Sibling, current.Path));
            if (entry.Child != None) pending.Push((entry.Child, folder));
            for (uint index = entry.File; index != None; index = files[index].Next)
            {
                if (index >= (uint)fileCount || seenFiles[index]) throw new InvalidDataException("An IoStore file list points outside itself or repeats a file.");
                seenFiles[index] = true;
                if (files[index].Chunk >= toc.Chunks) throw new InvalidDataException("An IoStore file points outside the container's chunk table.");
                string relative = folder + FileName(Name(files[index].Name));
                if (NormalizeVirtualPath(relative) is null || NormalizeVirtualPath(mount + relative) is not { } path) { invalid++; continue; }
                paths.Add(path);
            }
        }
        return new(paths, invalid);
    }

    // ---------------------------------------------------------------- Shared helpers

    internal static string? NormalizeVirtualPath(string value)
    {
        string normalized = value.Replace('\\', '/');
        if (normalized.Length is 0 or > MaximumPathBytes || normalized.Contains(':') || normalized.Any(char.IsControl) ||
            normalized.StartsWith('/') || normalized.Split('/').Any(part => part is "" or "." or "..")) return null;
        return normalized;
    }

    private static string DirectoryName(string folder)
    {
        if (folder.StartsWith('/')) folder = folder[1..];
        if (folder.Length != 0 && !folder.EndsWith('/')) throw new InvalidDataException("A PAK directory name has no trailing separator.");
        return folder;
    }

    private static string FileName(string name) => name.Contains('/') || name.Contains('\\')
        ? throw new InvalidDataException("A container file name contains a directory separator.") : name;

    private static string Text(ReadOnlySpan<byte> bytes)
    {
        string text = Utf8.GetString(bytes);
        return text.Any(char.IsControl) ? throw new InvalidDataException("A container name contains control characters.") : text;
    }

    private static string ReadMountPoint(BinaryReader reader)
    {
        string mount = ReadString(reader).Replace('\\', '/');
        // Packaged roots are relative to Engine/Binaries. Only the mount can contain that leading prefix;
        // individual directory entries must remain inside their declared mount.
        int parents = 0;
        while (mount.StartsWith("../", StringComparison.Ordinal) && ++parents <= 16) mount = mount[3..];
        if (mount is "" or "/") return ""; // "/" mounts at the content root, as the engine does.
        if (!mount.EndsWith('/') || NormalizeVirtualPath(mount[..^1]) is null)
            throw new InvalidDataException("The container mount point is not a supported relative content path.");
        return mount;
    }

    private static byte[] ReadVerified(FileStream file, long offset, long size, byte[] hash, long limit, ref int budget, CancellationToken cancellation)
    {
        if (size is < 4 or > MaximumIndexBytes || size > budget) throw new InvalidDataException("The index exceeds the 32 MiB per-index or 64 MiB total inspection budget.");
        if (offset < 0 || offset > limit || size > limit - offset) throw new InvalidDataException("The index extends outside its PAK file.");
        budget -= (int)size;
        cancellation.ThrowIfCancellationRequested();
        byte[] bytes = new byte[(int)size]; file.Position = offset; file.ReadExactly(bytes);
        if (!SHA1.HashData(bytes).AsSpan().SequenceEqual(hash)) throw new InvalidDataException("The index SHA-1 does not match its trailer.");
        cancellation.ThrowIfCancellationRequested();
        return bytes;
    }

    private static int ReadCount(BinaryReader reader, int maximum)
    {
        int value = reader.ReadInt32();
        if (value < 0 || value > maximum) throw new InvalidDataException($"A container table count ({value:N0}) exceeds the supported limit ({maximum:N0}).");
        return value;
    }

    private static bool ReadBool(BinaryReader reader) => reader.ReadInt32() switch
    {
        0 => false, 1 => true, _ => throw new InvalidDataException("A PAK Boolean field is malformed.")
    };

    /// <summary>
    /// Reads an FString: positive lengths are ASCII/UTF-8 bytes, negative lengths UTF-16, both normally including a terminator.
    /// <paramref name="unterminatedUtf8"/> accepts PAK v12 file names, whose positive length is the UTF-8 byte count.
    /// </summary>
    private static string ReadString(BinaryReader reader, bool unterminatedUtf8 = false)
    {
        int count = reader.ReadInt32();
        if (count == 0) return "";
        bool wide = count < 0;
        if (count == int.MinValue || Math.Abs(count) > MaximumPathBytes) throw new InvalidDataException("A container string exceeds the path limit.");
        int length = Math.Abs(count), bytes = checked(length * (wide ? 2 : 1));
        var value = ReadBytes(reader, bytes);
        bool terminated = value[^1] == 0 && (!wide || value[^2] == 0);
        if (!terminated && (wide || !unterminatedUtf8)) throw new InvalidDataException("A container string is not terminated.");
        int text = terminated ? bytes - (wide ? 2 : 1) : bytes;
        string result = wide ? Utf16.GetString(value.AsSpan(0, text)) : Utf8.GetString(value.AsSpan(0, text));
        if (result.Any(char.IsControl)) throw new InvalidDataException("A container string contains control characters.");
        return result;
    }

    private static byte[] ReadBytes(BinaryReader reader, int count)
    {
        if (count < 0 || count > reader.BaseStream.Length - reader.BaseStream.Position) throw new EndOfStreamException("A container table is truncated.");
        return reader.ReadBytes(count);
    }

    private static void Skip(BinaryReader reader, int count)
    {
        if (count < 0 || count > reader.BaseStream.Length - reader.BaseStream.Position) throw new EndOfStreamException("A container table is truncated.");
        reader.BaseStream.Position += count;
    }
}
