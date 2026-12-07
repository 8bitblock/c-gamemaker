using System.Security.Cryptography;
using System.Text.Json;

namespace TrainerStudio.Core;

public sealed record NativeGameRuntimeComponent(string RelativePath, string Sha256, long Size);
public sealed record NativeGameRuntimeManifest(int SchemaVersion, IReadOnlyList<NativeGameRuntimeComponent> Files);
public sealed record NativeGameRuntimeConfiguration(int ProtocolVersion, int ProcessId, long ProcessStartTimeUtcTicks,
    string ExecutablePath, string ExecutableSha256, string RuntimeToken, string LogPath);

/// <summary>Finds and verifies the bundled, first-party native game runtime. It never downloads a game SDK.</summary>
public static class NativeGameRuntimeAssets
{
    public const string RuntimeName = "TrainerStudio.NativeGameRuntime.dll";
    public static string FindComponents(string? baseDirectory = null)
    {
        for (var directory = new DirectoryInfo(baseDirectory ?? AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            string packaged = Path.Combine(directory.FullName, "helper-runtime", "attach", "NativeGame");
            if (File.Exists(Path.Combine(packaged, "components.json"))) return packaged;
            if (File.Exists(Path.Combine(directory.FullName, "TrainerStudio.sln")))
            {
                string development = Path.Combine(directory.FullName, ".cache", "native-game-runtime-attach");
                if (File.Exists(Path.Combine(development, "components.json"))) return development;
            }
        }
        throw new FileNotFoundException("This app build does not include Trainer Studio's native game runtime. Update Maker or rebuild the portable trainer.");
    }

    public static NativeGameRuntimeComponent ReadComponent(string root)
    {
        string manifestPath = Path.Combine(root, "components.json");
        RefuseLinks(manifestPath);
        using var file = new FileStream(manifestPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (file.Length is < 1 or > 65536) throw new InvalidDataException("The native runtime component manifest exceeds its limit.");
        var manifest = JsonSerializer.Deserialize<NativeGameRuntimeManifest>(file, JsonDefaults.Options)
            ?? throw new InvalidDataException("The native runtime component manifest is empty.");
        if (manifest.SchemaVersion != 1 || manifest.Files is not { Count: 1 } || manifest.Files[0] is not { RelativePath: RuntimeName })
            throw new InvalidDataException("The native runtime component manifest is incomplete or ambiguous.");
        Verify(Path.Combine(root, RuntimeName), manifest.Files[0]);
        return manifest.Files[0];
    }

    public static void Verify(string path, NativeGameRuntimeComponent expected)
    {
        if (expected is null || expected.RelativePath != RuntimeName || expected.Sha256 is not { Length: 64 } || !expected.Sha256.All(Uri.IsHexDigit) || expected.Size is < 1 or > 64 * 1024 * 1024)
            throw new InvalidDataException("The native runtime component has an invalid identity.");
        RefuseLinks(path);
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (file.Length != expected.Size || !Convert.ToHexString(SHA256.HashData(file)).Equals(expected.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Trainer Studio's native runtime component changed. Restore the bundled runtime before attaching.");
    }

    public static void RefuseLinks(string path)
    {
        for (string? current = Path.GetFullPath(path); current is not null; current = Path.GetDirectoryName(current))
            if ((File.Exists(current) || Directory.Exists(current)) && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Native runtime files cannot traverse filesystem links.");
    }
}
