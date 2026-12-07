using System.Security.Cryptography;
using System.Text;

namespace TrainerStudio.Core;

public sealed record DebugSourceFile(string Path, string Text, bool Verified)
{
    public const int MaximumBytes = 4 * 1024 * 1024;

    public static async Task<DebugSourceFile> ReadAsync(string path, string? expectedChecksum = null)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 8192,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        long length = file.Length;
        if (length > MaximumBytes) throw new InvalidDataException("The source file is larger than 4 MiB.");
        var bytes = new byte[(int)length];
        await file.ReadExactlyAsync(bytes).ConfigureAwait(false);
        // Decode the exact snapshot we hash, including a BOM in the checksum.
        byte[]? digest = expectedChecksum?.Length switch
        {
            32 => MD5.HashData(bytes),
            40 => SHA1.HashData(bytes),
            64 => SHA256.HashData(bytes),
            _ => null
        };
        bool verified = digest != null && string.Equals(Convert.ToHexString(digest), expectedChecksum, StringComparison.OrdinalIgnoreCase);
        using var reader = new StreamReader(new MemoryStream(bytes, writable: false), Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return new(path, reader.ReadToEnd(), verified);
    }
}
