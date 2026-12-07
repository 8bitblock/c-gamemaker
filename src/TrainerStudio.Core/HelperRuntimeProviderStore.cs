using System.Security.Cryptography;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text;
using System.Text.Json;

namespace TrainerStudio.Core;

public sealed record HelperRuntimeProviderFile(string RelativePath, string Sha256, long Size);
public sealed record HelperRuntimeProviderManifest(int SchemaVersion, HelperRuntimeKind Runtime, string BindingId,
    string SnapshotId, DateTime CreatedUtc, IReadOnlyList<HelperRuntimeProviderFile> Files);

/// <summary>Resolves the exact game-side bridge snapshot carried by an editable or published helper.</summary>
public static class HelperRuntimeProviderStore
{
    public const string ManifestSuffix = ".runtime-provider.json";
    public const string ResourceName = "TrainerStudio.HelperRuntime.ProviderSnapshot.json";
    public static IReadOnlyList<string> RequiredFiles(string provider) => provider switch
    {
        "ClrFramework" => ["TrainerStudio.HelperRuntime.ClrFramework.dll", "TrainerStudio.HelperRuntime.dll", "Newtonsoft.Json.dll", "0Harmony.dll"],
        "UnityMono5" or "UnityMono6" or "UnityIl2Cpp" or "Barotrauma" =>
            ["TrainerStudio.HelperRuntime." + provider + ".dll", "TrainerStudio.HelperRuntime.dll", "Newtonsoft.Json.dll"],
        _ => throw new ArgumentException("Invalid runtime provider identity.", nameof(provider))
    };
    public static bool IsProviderAsset(ProjectFile file) => ProjectFileStore.Normalize(file.RelativePath).StartsWith("helpers/", StringComparison.OrdinalIgnoreCase) &&
        ProjectFileStore.Normalize(file.RelativePath).Contains("/runtime-provider/", StringComparison.OrdinalIgnoreCase);

    public static string SnapshotId(HelperRuntimeKind runtime, IReadOnlyList<HelperRuntimeProviderFile> files) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(runtime + "\n" +
        string.Join("\n", files.OrderBy(file => file.RelativePath, StringComparer.Ordinal).Select(file => file.RelativePath + "|" + file.Sha256.ToUpperInvariant() + "|" + file.Size))))).ToLowerInvariant();

    public static IReadOnlyList<ProjectFile>? Resolve(ScriptAssetContext assets, string bindingId, string provider)
    {
        if (!HelperRuntimeValidation.IsHash(bindingId)) throw new ArgumentException("Invalid runtime provider identity.");
        _ = RequiredFiles(provider);
        var candidates = new List<(ProjectFile File, HelperRuntimeProviderManifest Manifest)>();
        foreach (var file in assets.Files.Where(file => IsProviderAsset(file) && file.RelativePath.EndsWith("/" + bindingId + ManifestSuffix, StringComparison.OrdinalIgnoreCase)))
            candidates.Add((file, Read(file)));
        if (candidates.Count == 0) return null;
        // Several immutable helpers can share an unchanged member catalog. Use
        // the newest explicitly generated snapshot, never the app's current DLL.
        var latest = candidates.OrderByDescending(candidate => candidate.Manifest.CreatedUtc).First();
        if (candidates.Any(candidate => candidate.Manifest.CreatedUtc == latest.Manifest.CreatedUtc && candidate.Manifest.SnapshotId != latest.Manifest.SnapshotId))
            throw new InvalidDataException("This helper has ambiguous runtime snapshots. Generate its helper again before setup.");
        return ResolveFiles(assets, latest.File, latest.Manifest, provider);
    }

    private static IReadOnlyList<ProjectFile> ResolveFiles(ScriptAssetContext assets, ProjectFile manifestFile, HelperRuntimeProviderManifest manifest, string provider)
    {
        bool matchesRuntime = manifest.Runtime switch
        {
            HelperRuntimeKind.UnityMono => provider is "UnityMono5" or "UnityMono6",
            HelperRuntimeKind.UnityIl2Cpp => provider == "UnityIl2Cpp",
            HelperRuntimeKind.Barotrauma => provider == "Barotrauma",
            HelperRuntimeKind.ClrFramework => provider == "ClrFramework",
            _ => false
        };
        if (!matchesRuntime) throw new InvalidDataException("The requested runtime bridge does not match this helper's runtime family.");
        string prefix = manifestFile.RelativePath[..(manifestFile.RelativePath.LastIndexOf('/') + 1)];
        var result = new List<ProjectFile>();
        foreach (var expected in manifest.Files.Where(file => file.RelativePath.StartsWith(provider + "/", StringComparison.Ordinal)))
        {
            var file = assets.Files.SingleOrDefault(file => file.RelativePath.Equals(prefix + expected.RelativePath, StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidDataException("A required runtime bridge file is missing: " + expected.RelativePath);
            ProjectFileStore.Verify(file);
            if (file.Size != expected.Size || !file.Sha256.Equals(expected.Sha256, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("A runtime bridge differs from this helper's versioned snapshot.");
            result.Add(file);
        }
        var names = result.Select(file => Path.GetFileName(file.RelativePath)).ToHashSet(StringComparer.Ordinal);
        if (!names.SetEquals(RequiredFiles(provider)))
            throw new InvalidDataException("This helper does not include the required " + provider + " bridge snapshot. Generate its helper again.");
        return result;
    }

    public static IReadOnlyList<string> ValidateSelection(GameProfile profile)
    {
        var errors = new List<string>();
        var selected = ProjectFileStore.CreateContext(profile, selectedOnly: true, strict: true);
        // The DLL itself records the snapshot requirement, so removing the entire
        // snapshot (including its manifest) cannot turn it into a legacy helper.
        foreach (var helper in selected.Files.Where(IsHelperEntry))
            try
            {
                string? expected = EmbeddedSnapshotId(helper);
                if (expected is null) continue;
                string prefix = helper.RelativePath[..(helper.RelativePath.LastIndexOf('/') + 1)] + "runtime-provider/";
                var manifests = selected.Files.Where(file => file.RelativePath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && file.RelativePath.EndsWith(ManifestSuffix, StringComparison.OrdinalIgnoreCase)).ToArray();
                if (manifests.Length != 1 || Read(manifests[0]).SnapshotId != expected)
                    throw new InvalidDataException("Select the matching runtime bridge snapshot required by '" + helper.RelativePath + "' before building or setup.");
            }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or ArgumentException or BadImageFormatException) { errors.Add(error.Message); }
        foreach (var manifestFile in profile.Files.Where(file => IsProviderAsset(file) && file.RelativePath.EndsWith(ManifestSuffix, StringComparison.OrdinalIgnoreCase)))
        {
            // Ignore an unused helper that the author has entirely excluded.
            string helperPrefix = manifestFile.RelativePath[..manifestFile.RelativePath.IndexOf("/runtime-provider/", StringComparison.OrdinalIgnoreCase)];
            if (!selected.Files.Any(file => file.RelativePath.StartsWith(helperPrefix + "/", StringComparison.OrdinalIgnoreCase) && !IsProviderAsset(file) && file.RelativePath.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))) continue;
            try
            {
                var manifest = Read(manifestFile);
                if (!selected.Files.Any(file => file.Id == manifestFile.Id)) throw new InvalidDataException("Select the runtime bridge manifest required by this helper before building.");
                foreach (string provider in manifest.Files.Select(file => file.RelativePath.Split('/')[0]).Distinct(StringComparer.Ordinal)) _ = ResolveFiles(selected, manifestFile, manifest, provider);
            }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or ArgumentException) { errors.Add(error.Message); }
        }
        return errors;
    }

    private static bool IsHelperEntry(ProjectFile file)
    {
        string[] parts = ProjectFileStore.Normalize(file.RelativePath).Split('/');
        return parts.Length == 3 && parts[0].Equals("helpers", StringComparison.OrdinalIgnoreCase) &&
            parts[1].Equals(file.Sha256, StringComparison.OrdinalIgnoreCase) && parts[2].EndsWith(".dll", StringComparison.OrdinalIgnoreCase);
    }

    private static string? EmbeddedSnapshotId(ProjectFile file)
    {
        ProjectFileStore.Verify(file);
        using var stream = File.OpenRead(file.StoredPath); using var pe = new PEReader(stream);
        if (!pe.HasMetadata || pe.PEHeaders.CorHeader is null) return null;
        var metadata = pe.GetMetadataReader();
        foreach (var handle in metadata.ManifestResources)
        {
            var resource = metadata.GetManifestResource(handle);
            if (metadata.GetString(resource.Name) != ResourceName) continue;
            if (!resource.Implementation.IsNil || resource.Offset > int.MaxValue) throw new InvalidDataException("Invalid embedded runtime bridge snapshot.");
            var block = pe.GetSectionData(pe.PEHeaders.CorHeader.ResourcesDirectory.RelativeVirtualAddress);
            int offset = (int)resource.Offset;
            if (offset < 0 || offset > block.Length - 4) throw new InvalidDataException("Invalid embedded runtime bridge snapshot length.");
            var reader = block.GetReader(offset, block.Length - offset);
            int length = reader.ReadInt32();
            if (length is < 1 or > 65536 || length > reader.RemainingBytes) throw new InvalidDataException("Invalid embedded runtime bridge snapshot length.");
            using var document = JsonDocument.Parse(reader.ReadBytes(length));
            if (document.RootElement.ValueKind != JsonValueKind.Object || !document.RootElement.TryGetProperty("snapshotId", out var property) || property.ValueKind != JsonValueKind.String)
                throw new InvalidDataException("Invalid embedded runtime bridge snapshot identity.");
            string? snapshot = property.GetString();
            if (!HelperRuntimeValidation.IsHash(snapshot ?? "")) throw new InvalidDataException("Invalid embedded runtime bridge snapshot identity.");
            return snapshot;
        }
        return null;
    }

    private static HelperRuntimeProviderManifest Read(ProjectFile file)
    {
        ProjectFileStore.Verify(file);
        if (file.Size > 65536) throw new InvalidDataException("A runtime bridge manifest exceeds its limit.");
        var manifest = JsonSerializer.Deserialize<HelperRuntimeProviderManifest>(File.ReadAllText(file.StoredPath), JsonDefaults.Options)
            ?? throw new InvalidDataException("The runtime bridge manifest is empty.");
        if (manifest.SchemaVersion != 1 || !Enum.IsDefined(manifest.Runtime) || !HelperRuntimeValidation.IsHash(manifest.BindingId) ||
            !HelperRuntimeValidation.IsHash(manifest.SnapshotId) || manifest.Files is null || manifest.Files.Count is < 3 or > 6 ||
            manifest.Files.Any(item => item is null || !ProjectFileStore.SafeRelativePath(item.RelativePath) || !HelperRuntimeValidation.IsHash(item.Sha256 ?? "") || item.Size is < 1 or > ProjectFileStore.MaximumFileBytes) ||
            manifest.Files.Select(item => item.RelativePath).Distinct(StringComparer.OrdinalIgnoreCase).Count() != manifest.Files.Count ||
            manifest.SnapshotId != SnapshotId(manifest.Runtime, manifest.Files) || !file.RelativePath.EndsWith("/" + manifest.BindingId + ManifestSuffix, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The runtime bridge manifest is invalid or changed.");
        return manifest;
    }
}
