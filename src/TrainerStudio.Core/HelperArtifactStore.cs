using System.Security.Cryptography;

namespace TrainerStudio.Core;

public sealed record RegisteredHelperArtifact(string ArtifactId, string Reference, string DllPath, IReadOnlyList<ProjectFile> Files);

/// <summary>Stores generated helpers as ordinary, hashed project assets with portable script references.</summary>
public static class HelperArtifactStore
{
    public const string ReferencePrefix = "trainer-helper:";

    public static bool IsReference(string reference) => reference.StartsWith(ReferencePrefix, StringComparison.OrdinalIgnoreCase);

    public static bool TryParseReference(string reference, out string artifactId)
    {
        artifactId = "";
        if (!IsReference(reference)) return false;
        string hash = reference[ReferencePrefix.Length..];
        if (hash.Length != 64 || !hash.All(Uri.IsHexDigit)) return false;
        artifactId = hash.ToLowerInvariant();
        return true;
    }

    public static string ReferenceFor(ProjectFile file)
    {
        ProjectFileStore.Validate([file]);
        if (!Path.GetExtension(file.RelativePath).Equals(".dll", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("A helper reference must identify a DLL.");
        return ReferencePrefix + file.Sha256.ToLowerInvariant();
    }

    /// <summary>
    /// Imports one generated directory and merges it only after every file is verified.
    /// The caller persists its profile copy using the normal project save transaction.
    /// </summary>
    public static async Task<RegisteredHelperArtifact> RegisterAsync(GameProfile profile, string buildDirectory,
        string dllPath, string dataRoot, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ProjectFileStore.Validate(profile.Files);
        if (profile.Id == Guid.Empty) throw new ArgumentException("A project identity is required.");
        string directory = Path.GetFullPath(buildDirectory), entryPoint = Path.GetFullPath(dllPath);
        string dllRelative = Path.GetRelativePath(directory, entryPoint).Replace('\\', '/');
        if (!ProjectFileStore.SafeRelativePath(dllRelative) || !Path.GetExtension(entryPoint).Equals(".dll", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("The helper DLL must be inside its generated directory.");
        if (!Directory.Exists(directory) || !File.Exists(entryPoint)) throw new FileNotFoundException("The generated helper is missing.", entryPoint);
        var paths = ListGeneratedFiles(directory, token);

        string artifactId;
        await using (var stream = new FileStream(entryPoint, FileMode.Open, FileAccess.Read, FileShare.Read))
            artifactId = Convert.ToHexString(await SHA256.HashDataAsync(stream, token)).ToLowerInvariant();
        var merged = profile.Files.ToList();
        var registered = new List<ProjectFile>();
        var created = new List<ProjectFile>();
        try
        {
            foreach (string path in paths)
            {
                token.ThrowIfCancellationRequested();
                string relative = "helpers/" + artifactId + "/" + Path.GetRelativePath(directory, path).Replace('\\', '/');
                if (!ProjectFileStore.SafeRelativePath(relative)) throw new InvalidDataException("A generated helper filename is invalid.");
                string extension = Path.GetExtension(path);
                // XML documentation travels with the DLL; its source and reports remain authoring assets.
                bool builderOnly = !extension.Equals(".dll", StringComparison.OrdinalIgnoreCase) && !extension.Equals(".xml", StringComparison.OrdinalIgnoreCase) &&
                    !path.EndsWith(".runtime.json", StringComparison.OrdinalIgnoreCase) &&
                    !path.EndsWith(HelperRuntimeProviderStore.ManifestSuffix, StringComparison.OrdinalIgnoreCase);
                var previous = merged.SingleOrDefault(file => file.RelativePath.Equals(relative, StringComparison.OrdinalIgnoreCase));
                string hash;
                await using (var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    CheckFileSize(source.Length, relative);
                    hash = Convert.ToHexString(await SHA256.HashDataAsync(source, token));
                }
                ProjectFile imported;
                var matching = previous is not null && previous.Sha256.Equals(hash, StringComparison.OrdinalIgnoreCase) ? previous : null;
                if (matching is not null && IsIntact(matching))
                {
                    imported = matching with { IncludeInNextBuild = matching.IncludeInNextBuild && !builderOnly, BuilderOnly = builderOnly };
                }
                else
                {
                    imported = await ProjectFileStore.ImportAsync(path, dataRoot, profile.Id, relative, builderOnly, token);
                    created.Add(imported);
                    if (!imported.Sha256.Equals(hash, StringComparison.OrdinalIgnoreCase)) throw new IOException("A generated helper file changed during import. Generate it again.");
                    // The generated path may already be an alias of a legacy import.
                    // Portable references use content identity and need no machine-specific alias.
                    imported.ReferenceAliases = [];
                    if (matching is not null)
                    {
                        // Replace a missing or damaged copy without modifying the old file or changing build selections.
                        imported.Id = matching.Id;
                        imported.IncludeInNextBuild = matching.IncludeInNextBuild && !builderOnly;
                        imported.ReferenceAliases = matching.ReferenceAliases.ToList();
                        if (imported.ReferenceAliases.Count < 32 && !imported.ReferenceAliases.Contains(matching.StoredPath, StringComparer.OrdinalIgnoreCase))
                            imported.ReferenceAliases.Add(matching.StoredPath);
                    }
                }
                if (previous is null) merged.Add(imported); else merged[merged.IndexOf(previous)] = imported;
                registered.Add(imported);
            }
            ProjectFileStore.Validate(merged);
            var dll = registered.Single(file => file.RelativePath.Equals("helpers/" + artifactId + "/" + dllRelative, StringComparison.OrdinalIgnoreCase));
            if (!dll.Sha256.Equals(artifactId, StringComparison.OrdinalIgnoreCase)) throw new IOException("The generated helper changed during import. Generate it again.");
            token.ThrowIfCancellationRequested();
            profile.Files = merged;
            return new(artifactId, ReferencePrefix + artifactId, dll.StoredPath, registered);
        }
        catch
        {
            // These are the exact new files returned by our imports, never an existing asset or directory.
            foreach (var file in created)
                try { File.Delete(file.StoredPath); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            throw;
        }
    }

    /// <summary>Checks each entry before descending so registration and cache checks never follow directory links.</summary>
    public static IReadOnlyList<string> ListGeneratedFiles(string directory, CancellationToken token)
    {
        var files = new List<string>();
        var pending = new Stack<DirectoryInfo>();
        pending.Push(new DirectoryInfo(directory));
        var options = new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false };
        long bytes = 0;
        while (pending.TryPop(out var folder))
        {
            token.ThrowIfCancellationRequested();
            RejectLink(folder);
            foreach (var entry in folder.EnumerateFileSystemInfos("*", options))
            {
                token.ThrowIfCancellationRequested();
                RejectLink(entry);
                if (entry is DirectoryInfo child) { pending.Push(child); continue; }
                if (files.Count >= ProjectFileStore.MaximumFiles) throw new InvalidDataException("The generated helper contains more than 512 files.");
                long size = ((FileInfo)entry).Length;
                CheckFileSize(size, Path.GetRelativePath(directory, entry.FullName));
                bytes += size;
                if (bytes > ProjectFileStore.MaximumTotalBytes) throw new InvalidDataException("Generated helper files exceed the project's 512 MB limit.");
                files.Add(entry.FullName);
            }
        }
        files.Sort(StringComparer.OrdinalIgnoreCase);
        return files;

        static void RejectLink(FileSystemInfo entry)
        {
            if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Generated helper files must not contain filesystem links.");
        }
    }

    private static void CheckFileSize(long size, string name)
    {
        if (size > ProjectFileStore.MaximumGeneratedFileBytes)
            throw new InvalidDataException($"Generated helper file '{name}' is {size / (1024d * 1024):N1} MiB and exceeds the {ProjectFileStore.MaximumGeneratedFileBytes / (1024 * 1024)} MiB generated-file limit.");
    }

    private static bool IsIntact(ProjectFile file)
    {
        try { ProjectFileStore.Verify(file); return true; }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException or InvalidDataException) { return false; }
    }
}
