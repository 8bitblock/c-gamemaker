using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Reflection.PortableExecutable;
using System.Text;
using TrainerStudio.Core;

namespace TrainerStudio.App.Services;

/// <summary>Indexes the Lua project in a LÖVE runner's fused ZIP or same-stem .love package.</summary>
internal static class LoveProjectDiscovery
{
    private const int MaximumDirectoryBytes = 8 * 1024 * 1024;
    private const int MaximumCatalogEntries = 16_384;
    private sealed record DirectoryInfo(long Start, int Size, int Count, long ArchiveStart);
    private static readonly UTF8Encoding Utf8 = new(false, true);

    public static EngineProjectCatalog? Read(string executable, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        string selected = Path.GetFullPath(executable), sidecar = Path.ChangeExtension(selected, ".love");
        using var file = File.OpenRead(selected);
        try
        {
            using var pe = new PEReader(file, PEStreamOptions.LeaveOpen, (int)Math.Min(file.Length, int.MaxValue));
            var headers = pe.PEHeaders;
            if (headers.PEHeader is not { } header) return null;
            var directory = FindDirectory(file, file.Length);
            // A Windows signature can follow the fused game and its alignment padding.
            var certificate = header.CertificateTableDirectory;
            long certStart = (uint)certificate.RelativeVirtualAddress;
            if (directory is null && certStart > 0 && certificate.Size > 0 && certStart <= file.Length - certificate.Size)
                directory = FindDirectory(file, certStart);
            if (directory is null && !File.Exists(sidecar)) return null;
            if (!ImportsLove(file, headers) &&
                !string.Equals(FileVersionInfo.GetVersionInfo(selected).ProductName, "LÖVE", StringComparison.OrdinalIgnoreCase))
                return null;

            if (directory is not null && ReadEntries(file, directory, cancellation) is { } fused) return fused;
            if (!File.Exists(sidecar)) return null;
            using var package = File.OpenRead(sidecar);
            return FindDirectory(package, package.Length) is { } external ? ReadEntries(package, external, cancellation) : null;
        }
        catch (Exception error) when (error is BadImageFormatException or IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }

    private static bool ImportsLove(FileStream file, PEHeaders headers)
    {
        var imports = headers.PEHeader!.ImportTableDirectory;
        if (imports.Size < 20 || !headers.TryGetDirectoryOffset(imports, out int table) || table < 0) return false;
        Span<byte> descriptor = stackalloc byte[20];
        Span<byte> name = stackalloc byte[9];
        int count = Math.Min(1024, imports.Size / descriptor.Length);
        for (int index = 0; index < count; index++)
        {
            file.Position = (long)table + index * descriptor.Length;
            if (file.Position > file.Length - descriptor.Length) break;
            file.ReadExactly(descriptor);
            int nameRva = BinaryPrimitives.ReadInt32LittleEndian(descriptor[12..]);
            if (nameRva == 0) break;
            if (nameRva < 0 || !headers.TryGetDirectoryOffset(new(nameRva, name.Length), out int offset) ||
                offset < 0 || offset > file.Length - name.Length) continue;
            file.Position = offset;
            file.ReadExactly(name);
            if (name[8] == 0 && Ascii.EqualsIgnoreCase(name[..8], "love.dll"u8)) return true;
        }
        return false;
    }

    private static DirectoryInfo? FindDirectory(FileStream file, long end)
    {
        const int endRecordSize = 22;
        if (end < endRecordSize) return null;
        byte[] tail = new byte[(int)Math.Min(end, endRecordSize + ushort.MaxValue + 7)];
        file.Position = end - tail.Length;
        file.ReadExactly(tail);
        var search = tail.AsSpan();
        int index;
        while ((index = search.LastIndexOf("PK\u0005\u0006"u8)) >= 0)
        {
            var record = tail.AsSpan(index);
            search = search[..index];
            if (record.Length < endRecordSize) continue;
            int commentEnd = endRecordSize + BinaryPrimitives.ReadUInt16LittleEndian(record[20..]);
            if (commentEnd > record.Length || record.Length - commentEnd > 7 || record[commentEnd..].ContainsAnyExcept((byte)0))
                continue;
            int count = BinaryPrimitives.ReadUInt16LittleEndian(record[10..]);
            uint size = BinaryPrimitives.ReadUInt32LittleEndian(record[12..]);
            long directoryStart = end - record.Length - size;
            // ZIP offsets can start at the appended archive or at the beginning of the executable.
            long archiveStart = directoryStart - BinaryPrimitives.ReadUInt32LittleEndian(record[16..]);
            if (archiveStart < 0 || size > MaximumDirectoryBytes || count * 46L > size ||
                count == ushort.MaxValue || count != BinaryPrimitives.ReadUInt16LittleEndian(record[8..]) ||
                BinaryPrimitives.ReadUInt32LittleEndian(record[4..]) != 0)
                continue;
            return new(directoryStart, (int)size, count, archiveStart);
        }
        return null;
    }

    private static EngineProjectCatalog? ReadEntries(FileStream file, DirectoryInfo directory, CancellationToken cancellation)
    {
        file.Position = directory.Start;
        byte[] bytes = new byte[directory.Size];
        file.ReadExactly(bytes);
        var paths = new HashSet<string>(StringComparer.Ordinal);
        var remaining = bytes.AsSpan();
        bool entryPoint = false;
        for (int index = 0; index < directory.Count; index++)
        {
            cancellation.ThrowIfCancellationRequested();
            if (remaining.Length < 46 || !remaining.StartsWith("PK\u0001\u0002"u8)) return null;
            int nameLength = BinaryPrimitives.ReadUInt16LittleEndian(remaining[28..]);
            int recordSize = 46 + nameLength + BinaryPrimitives.ReadUInt16LittleEndian(remaining[30..]) +
                BinaryPrimitives.ReadUInt16LittleEndian(remaining[32..]);
            if (recordSize > remaining.Length) return null;
            long localHeader = directory.ArchiveStart + BinaryPrimitives.ReadUInt32LittleEndian(remaining[42..]);
            uint compressedSize = BinaryPrimitives.ReadUInt32LittleEndian(remaining[20..]);
            var name = remaining.Slice(46, nameLength);
            remaining = remaining[recordSize..];
            if (nameLength is 0 or > 4096 || localHeader > directory.Start - 30 - nameLength - compressedSize) continue;
            if (name[^1] == (byte)'/') continue;
            string path;
            try { path = Utf8.GetString(name).Replace('\\', '/'); }
            catch (DecoderFallbackException) { continue; }
            if (path.Contains(':') || path.Any(char.IsControl) || path.Split('/').Any(part => part is "" or "." or "..")) continue;
            if (!entryPoint && path is ("main.lua" or "conf.lua") && MatchesLocalName(file, localHeader, name)) entryPoint = true;
            paths.Add(path);
        }
        if (!entryPoint) return null;
        var notes = new List<string> { $"LÖVE project archive in {Path.GetFileName(file.Name)}. Resource paths are relative to the game's source directory." };
        if (paths.Count > MaximumCatalogEntries) notes.Add($"The catalog retained {MaximumCatalogEntries:N0} entries, prioritizing Lua scripts.");
        var entries = paths.Select(path => new EngineProjectEntry(
                Path.GetExtension(path).ToLowerInvariant() is ".lua" or ".luac" ? "Script" : "Resource",
                path[(path.LastIndexOf('/') + 1)..], path))
            .OrderBy(entry => entry.Kind == "Script" ? 0 : 1).ThenBy(entry => entry.Location, StringComparer.Ordinal)
            .Take(MaximumCatalogEntries).ToArray();
        return new("LÖVE", entries, notes);
    }

    private static bool MatchesLocalName(FileStream file, long offset, ReadOnlySpan<byte> name)
    {
        file.Position = offset;
        Span<byte> header = stackalloc byte[30];
        file.ReadExactly(header);
        if (!header.StartsWith("PK\u0003\u0004"u8) || BinaryPrimitives.ReadUInt16LittleEndian(header[26..]) != name.Length) return false;
        Span<byte> actual = stackalloc byte[name.Length]; // Only the two root entry-point names are checked.
        file.ReadExactly(actual);
        return actual.SequenceEqual(name);
    }
}
