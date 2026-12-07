using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using TrainerStudio.Core;

namespace TrainerStudio.App.Services;

public sealed record HelperRuntimeProviderSnapshot(HelperRuntimeKind Runtime, string SnapshotId,
    IReadOnlyList<(string SourcePath, HelperRuntimeProviderFile File)> Files)
{
    public byte[] Resource => JsonSerializer.SerializeToUtf8Bytes(new { Runtime, SnapshotId, Files = Files.Select(file => file.File) }, JsonDefaults.Options);
}

public static class HelperRuntimeProviderAssets
{
    public static async Task<HelperRuntimeProviderSnapshot> CaptureAsync(HelperRuntimeKind runtime, CancellationToken cancellation = default, string? providersRoot = null)
    {
        var files = new List<(string, HelperRuntimeProviderFile)>();
        foreach (string provider in Providers(runtime))
        {
            string directory = providersRoot is null ? ProviderPath(provider) : Path.Combine(providersRoot, provider);
            foreach (string name in HelperRuntimeProviderStore.RequiredFiles(provider))
            {
                string source = Path.Combine(directory, name);
                await using var stream = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (stream.Length is < 1 or > ProjectFileStore.MaximumFileBytes) throw new InvalidDataException("A runtime bridge file exceeds its limit.");
                files.Add((source, new(provider + "/" + name, Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellation)), stream.Length)));
            }
        }
        return new(runtime, HelperRuntimeProviderStore.SnapshotId(runtime, files.Select(file => file.Item2).ToArray()), files);
    }

    public static async Task StageAsync(string helperDirectory, RuntimeBindingCatalog catalog, HelperRuntimeProviderSnapshot snapshot, CancellationToken cancellation = default)
    {
        if (snapshot.Runtime != catalog.Runtime || snapshot.SnapshotId != HelperRuntimeProviderStore.SnapshotId(snapshot.Runtime, snapshot.Files.Select(file => file.File).ToArray()))
            throw new ArgumentException("The bridge snapshot identity is invalid or targets another runtime.");
        string directory = Path.Combine(Path.GetFullPath(helperDirectory), "runtime-provider");
        string manifestPath = Path.Combine(directory, catalog.BindingId + HelperRuntimeProviderStore.ManifestSuffix);
        // Check the immutable identity before copying any file into an existing build.
        bool existing = File.Exists(manifestPath);
        if (existing)
        {
            var previous = JsonSerializer.Deserialize<HelperRuntimeProviderManifest>(await File.ReadAllTextAsync(manifestPath, cancellation), JsonDefaults.Options);
            if (previous?.SnapshotId != snapshot.SnapshotId || previous.BindingId != catalog.BindingId || previous.SchemaVersion != 1 || previous.Runtime != snapshot.Runtime ||
                previous.Files is null || !previous.Files.OrderBy(file => file.RelativePath, StringComparer.Ordinal).SequenceEqual(snapshot.Files.Select(file => file.File).OrderBy(file => file.RelativePath, StringComparer.Ordinal)))
                throw new IOException("An immutable helper directory has a different runtime bridge snapshot.");
        }
        foreach (var entry in snapshot.Files)
        {
            string target = ProjectFileStore.AssetPath(directory, entry.File.RelativePath); Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            if (File.Exists(target)) { await VerifyAsync(target, entry.File, cancellation); continue; }
            if (existing) throw new IOException("An immutable helper runtime bridge file is missing: " + entry.File.RelativePath);
            string temporary = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                await using (var source = new FileStream(entry.SourcePath, FileMode.Open, FileAccess.Read, FileShare.Read))
                await using (var destination = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None)) await source.CopyToAsync(destination, cancellation);
                await VerifyAsync(temporary, entry.File, cancellation);
                cancellation.ThrowIfCancellationRequested(); File.Move(temporary, target);
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }
        // An unchanged helper directory keeps its existing snapshot identity/date.
        if (existing) return;
        string manifestTemporary = manifestPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllTextAsync(manifestTemporary, JsonSerializer.Serialize(new HelperRuntimeProviderManifest(1, catalog.Runtime, catalog.BindingId,
                snapshot.SnapshotId, DateTime.UtcNow, snapshot.Files.Select(file => file.File).ToArray()), JsonDefaults.Options), cancellation);
            cancellation.ThrowIfCancellationRequested(); File.Move(manifestTemporary, manifestPath);
        }
        finally { if (File.Exists(manifestTemporary)) File.Delete(manifestTemporary); }
    }

    private static async Task VerifyAsync(string path, HelperRuntimeProviderFile expected, CancellationToken cancellation)
    {
        await using var check = File.OpenRead(path);
        if (check.Length != expected.Size || !Convert.ToHexString(await SHA256.HashDataAsync(check, cancellation)).Equals(expected.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new IOException("An immutable helper runtime bridge changed. Restore it or generate into a fresh helper cache: " + expected.RelativePath);
    }

    public static IReadOnlyList<string> SourceFiles(HelperRuntimeKind runtime) => Providers(runtime).SelectMany(provider =>
        HelperRuntimeProviderStore.RequiredFiles(provider).Select(name => Path.Combine(ProviderPath(provider), name))).ToArray();
    private static IReadOnlyList<string> Providers(HelperRuntimeKind runtime) => runtime switch
    // Unity Mono helpers run on the attached runtime the worker ships, so they carry no loader plugin snapshot.
    { HelperRuntimeKind.UnityMono => [], HelperRuntimeKind.UnityIl2Cpp => ["UnityIl2Cpp"], HelperRuntimeKind.Barotrauma => ["Barotrauma"], HelperRuntimeKind.ClrFramework => ["ClrFramework"], _ => throw new ArgumentOutOfRangeException(nameof(runtime)) };
    private static string ProviderPath(string provider)
    {
        string packaged = Path.Combine(AppContext.BaseDirectory, "helper-runtime", "providers", provider);
        if (Directory.Exists(packaged)) return packaged;
        string framework = provider == "ClrFramework" ? "net48" : provider == "UnityIl2Cpp" ? "net6.0" : "net8.0";
        foreach (string root in WorkerLocator.CandidateRoots())
            foreach (string configuration in new[] { "Release", "Debug" })
            {
                string directory = Path.Combine(root, "trainers", "HelperRuntime", provider, "bin", configuration, framework);
                if (File.Exists(Path.Combine(directory, "TrainerStudio.HelperRuntime." + provider + ".dll"))) return directory;
            }
        throw new FileNotFoundException("The required runtime bridge is missing from this app build. Restore the complete package or build its pinned runtime providers.");
    }
}
