using System.Security.Cryptography;

namespace Barotrauma.Extended;

// Shared by Setup and the in-game bridge so installation cannot silently accept
// an assembly the runtime will refuse. Add builds only after API revalidation.
internal static class GameCompatibility
{
    internal const string SupportedBuilds = "Barotrauma 1.13.4.0 and 1.13.5.0";
    internal static bool IsSupported(string sha256) =>
        sha256.Equals("BF61BB1B1E0C4B225924AC4CBF023091457ACFB2802E1C32B9E022B5C023A756", StringComparison.OrdinalIgnoreCase) ||
        sha256.Equals("4E6F3B7CCD5F81E12397E1BD489F9E14278E48C6ACA3FD5E4EC481A265D65DD5", StringComparison.OrdinalIgnoreCase);

    internal static string VerifyAssembly(string path)
    {
        using var stream = File.OpenRead(path);
        string hash = Convert.ToHexString(SHA256.HashData(stream));
        if (!IsSupported(hash))
            throw new InvalidOperationException("This trainer supports the verified " + SupportedBuilds + " assemblies only. The installed Barotrauma.dll has changed (SHA-256 " + hash + "); revalidate this build before installing or running the trainer.");
        return hash;
    }
}
