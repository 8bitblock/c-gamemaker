using System.IO;
using System.Text.Json;
using TrainerStudio.Core;

namespace TrainerStudio.App.Services;

public static class PortableBuildSettingsStore
{
    private const int MaximumRememberedOutputs = 256;
    private sealed record Document(int SchemaVersion, PortableBuildRequest Settings, IReadOnlyDictionary<string, Guid>? OutputBundleIds = null);
    public static async Task<PortableBuildRequest> LoadAsync(string dataRoot, CancellationToken cancellation = default)
        => (await ReadDocumentAsync(dataRoot, cancellation))?.Settings ?? new(Guid.NewGuid(), [], "");

    private static async Task<Document?> ReadDocumentAsync(string dataRoot, CancellationToken cancellation)
    {
        string path = PortableBundle.SafePath(Path.GetFullPath(dataRoot), "portable-build.json");
        if (!File.Exists(path)) return null;
        if (new FileInfo(path).Length > 256 * 1024) throw new InvalidDataException("Portable build settings are too large; the original was preserved.");
        try
        {
            var document = JsonSerializer.Deserialize<Document>(await File.ReadAllTextAsync(path, cancellation), JsonDefaults.Options);
            if (document?.SchemaVersion != 1 || document.Settings is null) throw new InvalidDataException("Portable build settings use an unsupported format; the original was preserved.");
            Validate(document.Settings);
            if (document.OutputBundleIds is { } identities)
            {
                if (identities.Count > MaximumRememberedOutputs || identities.Any(pair => pair.Value == Guid.Empty || NormalizeOutput(pair.Key) != pair.Key) ||
                    identities.Keys.Distinct(StringComparer.OrdinalIgnoreCase).Count() != identities.Count)
                    throw new InvalidDataException("Portable output identities are invalid; the original settings were preserved.");
                string? current = NormalizeOutput(document.Settings.OutputPath);
                if (current is not null && identities.TryGetValue(current, out var identity) && identity != document.Settings.BundleId)
                    throw new InvalidDataException("Portable output identity does not match its saved build settings; the original was preserved.");
            }
            return document;
        }
        catch (JsonException error) { throw new InvalidDataException("Portable build settings are damaged; the original was preserved.", error); }
    }
    public static async Task<PortableBuildRequest> SaveAsync(string dataRoot, PortableBuildRequest settings, CancellationToken cancellation = default)
    {
        Validate(settings); dataRoot = Path.GetFullPath(dataRoot);
        string path = PortableBundle.SafePath(dataRoot, "portable-build.json");
        Directory.CreateDirectory(dataRoot);
        await using var fileLock = await LockAsync(path + ".lock", cancellation);
        var previous = await ReadDocumentAsync(dataRoot, cancellation); // Preserve damaged or future settings.
        var identities = previous?.OutputBundleIds?.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase)
            ?? new Dictionary<string, Guid>(StringComparer.OrdinalIgnoreCase);
        // Adopt the legacy current output before assigning an identity to a newly selected path.
        if (previous is not null && NormalizeOutput(previous.Settings.OutputPath) is { } previousPath)
            identities.TryAdd(previousPath, previous.Settings.BundleId);
        if (NormalizeOutput(settings.OutputPath) is { } output)
        {
            if (!identities.TryGetValue(output, out var identity))
            {
                if (identities.Count >= MaximumRememberedOutputs) throw new InvalidDataException("This builder remembers 256 portable output identities. Choose an existing output path.");
                identity = identities.Count == 0 ? settings.BundleId : Guid.NewGuid();
                identities.Add(output, identity);
            }
            settings = settings with { BundleId = identity, OutputPath = output };
        }
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(new Document(1, settings, identities), JsonDefaults.Options);
            if (bytes.Length > 256 * 1024) throw new InvalidDataException("Portable build settings exceed the 256 KB limit. Select fewer files or games.");
            await File.WriteAllBytesAsync(temporary, bytes, cancellation);
            if (File.Exists(path)) File.Replace(temporary, path, path + ".bak"); else File.Move(temporary, path);
            return settings;
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
    private static void Validate(PortableBuildRequest request)
    {
        if (request.BundleId == Guid.Empty || request.ProjectIds is null || request.ProjectIds.Count > 1024 || request.ProjectIds.Contains(Guid.Empty) || request.ProjectIds.Distinct().Count() != request.ProjectIds.Count || request.OutputPath is null || request.OutputPath.Length > 32768) throw new InvalidDataException("Portable build settings contain invalid selections.");
        if (request.SelectedFileIds is not null &&
            (request.SelectedFileIds.Count != request.ProjectIds.Count || request.SelectedFileIds.Any(pair => !request.ProjectIds.Contains(pair.Key) || pair.Value is null ||
                pair.Value.Count > ProjectFileStore.MaximumFiles || pair.Value.Contains(Guid.Empty) || pair.Value.Distinct().Count() != pair.Value.Count)))
            throw new InvalidDataException("Portable build file selections need one distinct file-ID list for every selected game.");
        _ = NormalizeOutput(request.OutputPath);
    }
    private static string? NormalizeOutput(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try
        {
            if (!Path.IsPathFullyQualified(path) || !Path.GetExtension(path).Equals(".exe", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Choose an absolute portable output path ending in .exe.");
            return Path.GetFullPath(path);
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
        { throw new InvalidDataException("The portable output path is invalid.", error); }
    }
    private static async Task<FileStream> LockAsync(string path, CancellationToken cancellation)
    {
        while (true)
        {
            cancellation.ThrowIfCancellationRequested();
            try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException error) when ((error.HResult & 0xffff) is 32 or 33) { await Task.Delay(50, cancellation); }
        }
    }
}
