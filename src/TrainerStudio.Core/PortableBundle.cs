using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace TrainerStudio.Core;

/// <summary>A prebuilt application followed by two independently bounded ZIPs and a checked footer.</summary>
public static class PortableBundle
{
    private static readonly byte[] Magic = Encoding.ASCII.GetBytes("TRAINERBUNDLE01!");
    private const int FooterBytes = 112;
    private const long MaximumEntryBytes = 1024L * 1024 * 1024;
    private const long MaximumTotalBytes = 8L * 1024 * 1024 * 1024;
    private sealed record Footer(long StubLength, long RuntimeLength, long ContentLength, byte[] RuntimeHash, byte[] ContentHash)
    {
        public string BuildId => Convert.ToHexString(SHA256.HashData(RuntimeHash.Concat(ContentHash).ToArray())).ToLowerInvariant();
    }
    private sealed record CacheFile(string Path, long Length, long Modified, string Sha256);
    private sealed record CacheRecord(string BuildId, List<CacheFile> Files);

    public static async Task<string> WriteAsync(string stubPath, string runtimeArchive, string contentArchive, string outputPath, CancellationToken cancellation = default)
    {
        await using var stub = File.OpenRead(stubPath);
        await using var runtime = File.OpenRead(runtimeArchive);
        await using var content = File.OpenRead(contentArchive);
        if (stub.Length < 2 || stub.ReadByte() != 'M' || stub.ReadByte() != 'Z') throw new InvalidDataException("The portable launcher template is not a Windows executable.");
        stub.Position = 0;
        if (runtime.Length <= 0 || content.Length <= 0 || runtime.Length + content.Length > MaximumTotalBytes) throw new InvalidDataException("The portable build exceeds its size limit.");
        byte[] runtimeHash = await SHA256.HashDataAsync(runtime, cancellation), contentHash = await SHA256.HashDataAsync(content, cancellation);
        runtime.Position = content.Position = 0;
        var footer = new Footer(stub.Length, runtime.Length, content.Length, runtimeHash, contentHash);
        byte[] bytes = new byte[FooterBytes]; Magic.CopyTo(bytes, 0);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(16), 1);
        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(20), footer.StubLength);
        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(28), footer.RuntimeLength);
        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(36), footer.ContentLength);
        runtimeHash.CopyTo(bytes, 44); contentHash.CopyTo(bytes, 76);
        await using var output = new FileStream(outputPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 128 * 1024, FileOptions.Asynchronous);
        await stub.CopyToAsync(output, cancellation); await runtime.CopyToAsync(output, cancellation); await content.CopyToAsync(output, cancellation);
        await output.WriteAsync(bytes, cancellation); await output.FlushAsync(cancellation);
        return footer.BuildId;
    }

    public static async Task<PortableBundleManifest> ReadManifestAsync(string executable, CancellationToken cancellation = default)
    {
        using var input = File.OpenRead(executable); var footer = ReadFooter(input);
        using var content = new SegmentStream(input, footer.StubLength + footer.RuntimeLength, footer.ContentLength);
        await RequireHashAsync(content, footer.ContentHash, cancellation); content.Position = 0;
        using var archive = new ZipArchive(content, ZipArchiveMode.Read, leaveOpen: true);
        return await ReadManifestAsync(archive, cancellation);
    }

    public static async Task<PortableBundleExtraction> ExtractAsync(string executable, string cacheRoot, CancellationToken cancellation = default)
    {
        using var input = new FileStream(executable, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, FileOptions.Asynchronous);
        var footer = ReadFooter(input);
        cacheRoot = Path.GetFullPath(cacheRoot); EnsureNoLinks(cacheRoot); System.IO.Directory.CreateDirectory(cacheRoot);
        await using var cacheLock = await AcquireLockAsync(SafePath(cacheRoot, footer.BuildId + ".lock"), cancellation);
        using var content = new SegmentStream(input, footer.StubLength + footer.RuntimeLength, footer.ContentLength);
        await RequireHashAsync(content, footer.ContentHash, cancellation); content.Position = 0;
        using var contentZip = new ZipArchive(content, ZipArchiveMode.Read, leaveOpen: true);
        var manifest = await ReadManifestAsync(contentZip, cancellation);
        string location = SafePath(cacheRoot, footer.BuildId + ".location");
        if (File.Exists(location))
        {
            string name = await File.ReadAllTextAsync(location, cancellation);
            if (name.StartsWith(footer.BuildId + "-", StringComparison.Ordinal) && name.Length == footer.BuildId.Length + 33 && name[(footer.BuildId.Length + 1)..].All(Uri.IsHexDigit))
            {
                string existing = SafePath(cacheRoot, name);
                if (await ValidCacheAsync(existing, footer.BuildId, cancellation)) return new(footer.BuildId, manifest.BundleId, existing);
            }
        }
        string finalName = footer.BuildId + "-" + Guid.NewGuid().ToString("N"), final = SafePath(cacheRoot, finalName);
        string staging = SafePath(cacheRoot, ".extract-" + Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(staging);
        try
        {
            using (var runtime = new SegmentStream(input, footer.StubLength, footer.RuntimeLength))
            {
                await RequireHashAsync(runtime, footer.RuntimeHash, cancellation); runtime.Position = 0;
                using var zip = new ZipArchive(runtime, ZipArchiveMode.Read, leaveOpen: true);
                await ExtractArchiveAsync(zip, SafePath(staging, "runtime"), cancellation);
            }
            await ExtractArchiveAsync(contentZip, staging, cancellation);
            foreach (Guid id in manifest.ProjectIds)
            {
                string source = SafePath(staging, "documents/" + id.ToString("D") + ".json");
                if (!File.Exists(source) || new FileInfo(source).Length > 8 * 1024 * 1024) throw new InvalidDataException("A bundled trainer document is missing or too large.");
                var document = JsonNode.Parse(await File.ReadAllTextAsync(source, cancellation)) ?? throw new InvalidDataException("A bundled trainer document is empty.");
                Relocate(document, final);
                var snapshot = document.Deserialize<PublishedTrainerSnapshot>(JsonDefaults.Options) ?? throw new InvalidDataException("Invalid bundled trainer.");
                if (snapshot.Profile.Id != id) throw new InvalidDataException("A bundled trainer has the wrong identity.");
                string destination = SafePath(staging, "data/published/" + id.ToString("D") + "/trainer.json");
                System.IO.Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                await File.WriteAllTextAsync(destination, document.ToJsonString(JsonDefaults.Options), cancellation);
            }
            RequireRuntime(staging);
            var files = new List<CacheFile>();
            foreach (string file in System.IO.Directory.EnumerateFiles(staging, "*", SearchOption.AllDirectories))
            {
                var info = new FileInfo(file);
                await using var stream = File.OpenRead(file);
                files.Add(new(Path.GetRelativePath(staging, file).Replace('\\', '/'), info.Length, info.LastWriteTimeUtc.Ticks, Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellation))));
            }
            await File.WriteAllTextAsync(Path.Combine(staging, ".complete.json"), JsonSerializer.Serialize(new CacheRecord(footer.BuildId, files), JsonDefaults.Options), cancellation);
            System.IO.Directory.Move(staging, final);
            string pointer = location + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try { await File.WriteAllTextAsync(pointer, finalName, cancellation); File.Move(pointer, location, overwrite: true); }
            finally { if (File.Exists(pointer)) File.Delete(pointer); }
            return new(footer.BuildId, manifest.BundleId, final);
        }
        finally
        {
            // Only our newly created, checked staging directory is removed; older running builds remain intact.
            if (System.IO.Directory.Exists(staging)) { EnsureNoLinks(staging); System.IO.Directory.Delete(staging, recursive: true); }
        }
    }

    public static string SafePath(string root, string relative)
    {
        if (!SafeRelativePath(relative)) throw new InvalidDataException("A portable file path is unsafe: " + relative);
        root = Path.GetFullPath(root); string path = Path.GetFullPath(Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar)));
        if (!path.StartsWith(root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("A portable file leaves its folder.");
        EnsureNoLinks(path); return path;
    }
    public static bool SafeRelativePath(string value) => !string.IsNullOrWhiteSpace(value) && value.Length <= 1024 && !value.Contains('\\') &&
        !value.Contains(':') && !value.Any(char.IsControl) && value.Split('/').All(part => part.Length > 0 && part is not ("." or "..") &&
            !part.EndsWith('.') && !part.EndsWith(' ') && part.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 &&
            !new[] { "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9" }.Contains(part.Split('.')[0], StringComparer.OrdinalIgnoreCase));
    private static void EnsureNoLinks(string path)
    {
        for (string? part = Path.GetFullPath(path); part is not null; part = Path.GetDirectoryName(part))
            if ((File.Exists(part) || System.IO.Directory.Exists(part)) && (File.GetAttributes(part) & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("Portable build paths cannot contain filesystem links.");
    }
    private static Footer ReadFooter(Stream input)
    {
        if (input.Length < FooterBytes + 2) throw new InvalidDataException("The portable executable is incomplete.");
        byte[] bytes = new byte[FooterBytes]; input.Position = input.Length - FooterBytes; input.ReadExactly(bytes);
        if (!bytes.AsSpan(0, 16).SequenceEqual(Magic) || BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(16)) != 1 || BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(108)) != 0) throw new InvalidDataException("The portable executable footer is invalid or newer than this player.");
        long stub = BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(20)), runtime = BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(28)), content = BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(36));
        if (stub < 2 || runtime <= 0 || content <= 0 || runtime > MaximumTotalBytes || content > MaximumTotalBytes || stub > input.Length - FooterBytes || runtime > input.Length - FooterBytes - stub || content != input.Length - FooterBytes - stub - runtime) throw new InvalidDataException("The portable executable contains invalid archive boundaries.");
        return new(stub, runtime, content, bytes[44..76], bytes[76..108]);
    }
    private static async Task<PortableBundleManifest> ReadManifestAsync(ZipArchive archive, CancellationToken cancellation)
    {
        var entry = archive.GetEntry("bundle.json") ?? throw new InvalidDataException("The portable build manifest is missing.");
        if (entry.Length > 1024 * 1024) throw new InvalidDataException("The portable build manifest is too large.");
        await using var stream = entry.Open();
        var manifest = await JsonSerializer.DeserializeAsync<PortableBundleManifest>(stream, JsonDefaults.Options, cancellation) ?? throw new InvalidDataException("The portable build manifest is empty.");
        if (manifest.SchemaVersion != 1 || manifest.BundleId == Guid.Empty || manifest.BuiltAt == default || manifest.ProjectIds is null || manifest.ProjectIds.Count is < 1 or > 1024 || manifest.ProjectIds.Contains(Guid.Empty) || manifest.ProjectIds.Distinct().Count() != manifest.ProjectIds.Count) throw new InvalidDataException("The portable build manifest is invalid.");
        return manifest;
    }
    private static async Task ExtractArchiveAsync(ZipArchive archive, string destination, CancellationToken cancellation)
    {
        if (archive.Entries.Count > 20000) throw new InvalidDataException("The portable archive contains too many entries.");
        long total = 0; var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in archive.Entries)
        {
            cancellation.ThrowIfCancellationRequested();
            if (entry.FullName.EndsWith('/')) { SafePath(destination, entry.FullName.TrimEnd('/')); continue; }
            if (!names.Add(entry.FullName) || entry.Length > MaximumEntryBytes || (total += entry.Length) > MaximumTotalBytes || ((entry.ExternalAttributes >> 16) & 0xf000) == 0xa000) throw new InvalidDataException("The portable archive contains duplicate, linked, or oversized files.");
            string file = SafePath(destination, entry.FullName);
            System.IO.Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            await using var input = entry.Open(); await using var output = new FileStream(file, FileMode.CreateNew, FileAccess.Write);
            byte[] buffer = new byte[128 * 1024]; long written = 0; int count;
            while ((count = await input.ReadAsync(buffer, cancellation)) != 0)
            {
                if ((written += count) > entry.Length) throw new InvalidDataException("A portable archive entry expanded beyond its declared length.");
                await output.WriteAsync(buffer.AsMemory(0, count), cancellation);
            }
            if (written != entry.Length) throw new InvalidDataException("A portable archive entry is incomplete.");
        }
    }
    private static async Task RequireHashAsync(Stream stream, byte[] expected, CancellationToken cancellation)
    { if (!CryptographicOperations.FixedTimeEquals(await SHA256.HashDataAsync(stream, cancellation), expected)) throw new InvalidDataException("The portable executable is damaged. Build or copy it again."); }
    private static void Relocate(JsonNode node, string root)
    {
        if (node is JsonObject obj)
            foreach (var pair in obj.ToArray())
            {
                if (pair.Value is JsonValue value && value.TryGetValue<string>(out string? text) && text.StartsWith("bundle:", StringComparison.Ordinal)) obj[pair.Key] = SafePath(root, text[7..]);
                else if (pair.Value is not null) Relocate(pair.Value, root);
            }
        else if (node is JsonArray array) foreach (var item in array) if (item is not null) Relocate(item, root);
    }
    private static void RequireRuntime(string root)
    {
        foreach (string file in new[] { "runtime/Trainer Launcher.exe", "runtime/resources/host/TrainerStudio.LauncherHost.exe" })
            if (!File.Exists(SafePath(root, file))) throw new InvalidDataException("The portable player runtime is incomplete: " + file);
    }
    private static async Task<bool> ValidCacheAsync(string directory, string buildId, CancellationToken cancellation)
    {
        // The private per-user cache is trusted local state. Archive hashes are checked on extraction;
        // warm starts check file stamps and rehash changed files, not a tamper-resistant full-disk audit.
        try
        {
            string complete = SafePath(directory, ".complete.json");
            if (!File.Exists(complete) || new FileInfo(complete).Length > 16 * 1024 * 1024) return false;
            var record = JsonSerializer.Deserialize<CacheRecord>(await File.ReadAllTextAsync(complete, cancellation), JsonDefaults.Options);
            if (record?.BuildId != buildId || record.Files is null || record.Files.Count is < 3 or > 24000) return false;
            foreach (var expected in record.Files)
            {
                string path = SafePath(directory, expected.Path); var actual = new FileInfo(path);
                if (!actual.Exists || actual.Length != expected.Length) return false;
                if (actual.LastWriteTimeUtc.Ticks != expected.Modified)
                {
                    await using var stream = File.OpenRead(path);
                    if (Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellation)) != expected.Sha256) return false;
                }
            }
            RequireRuntime(directory); return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException) { return false; }
    }
    private static async Task<FileStream> AcquireLockAsync(string path, CancellationToken cancellation)
    {
        while (true)
        {
            cancellation.ThrowIfCancellationRequested();
            try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException ex) when ((ex.HResult & 0xffff) is 32 or 33) { await Task.Delay(100, cancellation); }
        }
    }
    private sealed class SegmentStream(Stream source, long start, long length) : Stream
    {
        private long position;
        public override bool CanRead => true; public override bool CanSeek => true; public override bool CanWrite => false;
        public override long Length => length;
        public override long Position { get => position; set { if (value < 0 || value > length) throw new IOException("Archive seek is outside its boundaries."); position = value; } }
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override int Read(Span<byte> buffer) { source.Position = start + position; int count = source.Read(buffer[..(int)Math.Min(buffer.Length, length - position)]); position += count; return count; }
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) { source.Position = start + position; int count = await source.ReadAsync(buffer[..(int)Math.Min(buffer.Length, length - position)], cancellationToken); position += count; return count; }
        public override long Seek(long offset, SeekOrigin origin) { Position = origin switch { SeekOrigin.Begin => offset, SeekOrigin.Current => position + offset, SeekOrigin.End => length + offset, _ => throw new ArgumentOutOfRangeException(nameof(origin)) }; return position; }
        public override void Flush() { } public override void SetLength(long value) => throw new NotSupportedException(); public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
