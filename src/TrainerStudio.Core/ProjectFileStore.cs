using System.Security.Cryptography;

namespace TrainerStudio.Core;

public sealed record ProjectFile
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string RelativePath { get; set; } = "";
    public string StoredPath { get; set; } = "";
    public string Sha256 { get; set; } = "";
    public long Size { get; set; }
    public bool IncludeInNextBuild { get; set; } = true;
    public bool BuilderOnly { get; set; }
    public List<string> ReferenceAliases { get; set; } = [];
}

public sealed record ScriptAssetContext(IReadOnlyList<ProjectFile> Files, bool Strict = false);

public static class ProjectFileStore
{
    public const int MaximumFiles = 512;
    public const long MaximumFileBytes = 128L * 1024 * 1024;
    public const long MaximumGeneratedFileBytes = 512L * 1024 * 1024;
    public const long MaximumTotalBytes = 512L * 1024 * 1024;
    public const long MaximumProjectBytesWithHelperHistory = 1024L * 1024 * 1024;

    /// <summary>Large generated SDKs have their own file allowance; all assets still share the project budgets.</summary>
    public static long FileSizeLimit(string relativePath)
    {
        if (!SafeRelativePath(relativePath)) return MaximumFileBytes;
        var parts = Normalize(relativePath).Split('/', 3);
        return parts.Length == 3 && parts[0].Equals("helpers", StringComparison.OrdinalIgnoreCase) &&
            parts[1].Length == 64 && parts[1].All(Uri.IsHexDigit)
            ? MaximumGeneratedFileBytes : MaximumFileBytes;
    }

    public static async Task<ProjectFile> ImportAsync(string source, string root, Guid profileId, string? relativePath = null, bool builderOnly = false, CancellationToken token = default)
    {
        string original = Path.GetFullPath(source), name = Normalize(relativePath ?? Path.GetFileName(source));
        if (!SafeRelativePath(name)) throw new ArgumentException("Choose a file name inside the project files folder.");
        var info = new FileInfo(original);
        if (!info.Exists) throw new FileNotFoundException("The project file no longer exists.", original);
        long maximum = FileSizeLimit(name);
        if (info.Length > maximum) throw new InvalidDataException($"Project file '{name}' exceeds its {maximum / (1024 * 1024)} MiB limit.");
        var file = new ProjectFile { RelativePath = name, BuilderOnly = builderOnly, IncludeInNextBuild = !builderOnly };
        string destination = AssetPath(Path.Combine(Path.GetFullPath(root), "project-files", profileId.ToString("N"), file.Id.ToString("N")), name);
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        try
        {
            await using (var input = new FileStream(original, FileMode.Open, FileAccess.Read, FileShare.Read))
            await using (var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                byte[] buffer = new byte[65536];
                long copied = 0;
                int count;
                while ((count = await input.ReadAsync(buffer, token)) > 0)
                {
                    copied += count;
                    if (copied > maximum) throw new InvalidDataException($"Project file '{name}' exceeds its {maximum / (1024 * 1024)} MiB limit.");
                    await output.WriteAsync(buffer.AsMemory(0, count), token);
                }
            }
            file.StoredPath = destination; file.Size = new FileInfo(destination).Length;
            if (file.Size > maximum) throw new InvalidDataException($"Project file '{name}' exceeds its {maximum / (1024 * 1024)} MiB limit.");
            await using var saved = File.OpenRead(destination);
            file.Sha256 = Convert.ToHexString(await SHA256.HashDataAsync(saved, token));
            file.ReferenceAliases = [original]; return file;
        }
        catch { if (File.Exists(destination)) File.Delete(destination); throw; }
    }

    public static void Validate(IReadOnlyList<ProjectFile> files)
    {
        if (files is null || files.Count > MaximumFiles) throw new InvalidDataException("Use at most 512 project files.");
        var ids = new HashSet<Guid>(); var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var aliases = new Dictionary<string, Guid>(StringComparer.OrdinalIgnoreCase); long total = 0;
        foreach (var file in files)
        {
            if (file is null || file.Id == Guid.Empty || !ids.Add(file.Id) || !SafeRelativePath(file.RelativePath) || !names.Add(Normalize(file.RelativePath)) ||
                string.IsNullOrWhiteSpace(file.StoredPath) || file.StoredPath.Length > 4096 || file.StoredPath.Any(char.IsControl) ||
                !Path.IsPathFullyQualified(file.StoredPath) && !SafeRelativePath(file.StoredPath) ||
                file.Sha256 is null || file.Sha256.Length != 64 || !file.Sha256.All(Uri.IsHexDigit) || file.Size < 0 || file.Size > FileSizeLimit(file.RelativePath) ||
                file.ReferenceAliases is null || file.ReferenceAliases.Count > 32)
                throw new InvalidDataException("Project files need distinct identities, relative names, bounded sizes and SHA-256 hashes.");
            total += file.Size;
            if (total > MaximumProjectBytesWithHelperHistory) throw new InvalidDataException("Project files including generated helper history must not exceed 1 GiB.");
            foreach (string alias in file.ReferenceAliases.Append(file.RelativePath).Append(file.StoredPath))
            {
                if (string.IsNullOrWhiteSpace(alias) || alias.Length > 4096 || alias.Any(char.IsControl)) throw new InvalidDataException("A project file reference is invalid.");
                string key = Normalize(alias);
                if (aliases.TryGetValue(key, out Guid existing) && existing != file.Id) throw new InvalidDataException($"Project file reference '{alias}' is ambiguous.");
                aliases[key] = file.Id;
            }
        }
        if (total <= MaximumTotalBytes) return;
        // Normal files and everything selectable for a published trainer share the original budget.
        // Recognize editor companions only beside the exact content-addressed DLL that owns them.
        var groups = files.Select(file => (File: file, Parts: Normalize(file.RelativePath).Split('/', 3)))
            .Where(item => item.Parts.Length == 3 && item.Parts[0].Equals("helpers", StringComparison.OrdinalIgnoreCase) &&
                item.Parts[1].Length == 64 && item.Parts[1].All(Uri.IsHexDigit))
            .GroupBy(item => item.Parts[1], StringComparer.OrdinalIgnoreCase);
        foreach (var group in groups)
        {
            if (group.Sum(item => item.File.Size) > MaximumTotalBytes)
                throw new InvalidDataException("A single generated helper cannot exceed 512 MiB.");
            var anchors = group.Where(item => !item.File.BuilderOnly && !item.Parts[2].Contains('/') &&
                item.Parts[2].EndsWith(".dll", StringComparison.OrdinalIgnoreCase) &&
                item.File.Sha256.Equals(group.Key, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
            if (anchors.Length != 1) continue;
            string stem = Path.GetFileNameWithoutExtension(anchors[0].Parts[2]);
            var companions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                { "members.json", "Example.csx", "README.txt", stem + ".cs", stem + ".pdb", stem + ".il" };
            total -= group.Where(item => item.File.BuilderOnly && !item.File.IncludeInNextBuild && companions.Contains(item.Parts[2]))
                .Sum(item => item.File.Size);
        }
        if (total > MaximumTotalBytes)
            throw new InvalidDataException("Project files other than generated helper authoring companions must not exceed 512 MiB in total.");
    }

    public static void Verify(ProjectFile file)
    {
        Validate([file]);
        if (!Path.IsPathFullyQualified(file.StoredPath)) throw new InvalidDataException("A project file must have an owned local path.");
        using var stream = new FileStream(file.StoredPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length != file.Size || !Convert.ToHexString(SHA256.HashData(stream)).Equals(file.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Project file '{file.RelativePath}' changed. Import the updated file before building.");
    }
    public static void Verify(IEnumerable<ProjectFile> files) { foreach (var file in files) Verify(file); }
    public static Task<List<ProjectFile>> CopySelectedAsync(GameProfile profile, string destination, CancellationToken token = default) => CopyAsync(profile.Files.Where(file => file.IncludeInNextBuild && !file.BuilderOnly), destination, token);
    public static async Task<List<ProjectFile>> CopyAsync(IEnumerable<ProjectFile> files, string destination, CancellationToken token = default)
    {
        var input = files.ToList(); Validate(input); var copied = new List<ProjectFile>();
        foreach (var file in input)
        {
            token.ThrowIfCancellationRequested(); Verify(file);
            string path = AssetPath(destination, file.RelativePath); Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await using (var source = new FileStream(file.StoredPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            await using (var target = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None)) await source.CopyToAsync(target, token);
            var copy = file with { StoredPath = path, ReferenceAliases = file.ReferenceAliases.Append(file.StoredPath).Distinct(StringComparer.OrdinalIgnoreCase).TakeLast(32).ToList() };
            Verify(copy); copied.Add(copy);
        }
        return copied;
    }
    public static ScriptAssetContext CreateContext(GameProfile profile, bool selectedOnly = false, bool strict = false) => new(profile.Files.Where(file => !selectedOnly || file.IncludeInNextBuild && !file.BuilderOnly).ToArray(), strict);
    public static ProjectFile? Find(ScriptAssetContext? context, string reference, string? baseFilePath = null)
    {
        if (context is null) return null;
        if (HelperArtifactStore.IsReference(reference))
        {
            if (!HelperArtifactStore.TryParseReference(reference, out string artifactId)) return null;
            // The hash is the reference identity; aliases and absolute filenames cannot redirect it.
            // Prefer the registered helper so its documentation and sibling dependencies travel with it.
            string helperFolder = "helpers/" + artifactId + "/";
            return context.Files.Where(file => file.Sha256.Equals(artifactId, StringComparison.OrdinalIgnoreCase) &&
                Path.GetExtension(file.RelativePath).Equals(".dll", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(file => Normalize(file.RelativePath).StartsWith(helperFolder, StringComparison.OrdinalIgnoreCase))
                .ThenBy(file => file.RelativePath, StringComparer.OrdinalIgnoreCase).FirstOrDefault();
        }
        // A loaded script resolves relative directives from its own project folder first.
        // Looking up the catalog-root alias first can silently select unrelated source
        // or an older helper DLL with the same name after the catalog is relocated.
        if (!Path.IsPathFullyQualified(reference) && baseFilePath is not null)
        {
            var parent = context.Files.FirstOrDefault(file => file.StoredPath.Equals(baseFilePath, StringComparison.OrdinalIgnoreCase));
            if (parent is not null)
            {
                var parts = new List<string>();
                foreach (string part in Normalize(Path.Combine(Path.GetDirectoryName(parent.RelativePath) ?? "", reference)).Split('/'))
                {
                    if (part is "" or ".") continue;
                    if (part == "..") { if (parts.Count == 0) return null; parts.RemoveAt(parts.Count - 1); }
                    else parts.Add(part);
                }
                string relative = string.Join('/', parts);
                var sibling = context.Files.FirstOrDefault(file => Normalize(file.RelativePath).Equals(relative, StringComparison.OrdinalIgnoreCase));
                if (sibling is not null) return sibling;
            }
        }
        string key = Normalize(reference);
        var exact = context.Files.Where(file => Normalize(file.RelativePath).Equals(key, StringComparison.OrdinalIgnoreCase) || Normalize(file.StoredPath).Equals(key, StringComparison.OrdinalIgnoreCase) || file.ReferenceAliases.Any(alias => Normalize(alias).Equals(key, StringComparison.OrdinalIgnoreCase))).ToArray();
        if (exact.Length == 1) return exact[0];
        if (exact.Length > 1) throw new InvalidDataException($"Project file reference '{reference}' is ambiguous.");
        return null;
    }
    public static string ResolveAssetPath(ScriptAssetContext? context, string relativePath)
    {
        if (!SafeRelativePath(relativePath)) throw new ArgumentException("AssetPath needs a relative project file name.");
        var file = Find(context, relativePath) ?? throw new FileNotFoundException($"Project file '{relativePath}' is not included.");
        Verify(file); return file.StoredPath;
    }
    public static string AssetPath(string root, string relativePath)
    {
        if (!SafeRelativePath(relativePath)) throw new InvalidDataException("Project file paths must stay inside their folder.");
        string directory = Path.GetFullPath(root), result = Path.GetFullPath(Path.Combine(root, relativePath.Replace('/', Path.DirectorySeparatorChar)));
        if (!result.StartsWith(directory.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Project file paths must stay inside their folder.");
        return result;
    }
    public static bool SafeRelativePath(string? value) => !string.IsNullOrWhiteSpace(value) && value.Length <= 512 && !Path.IsPathRooted(value) && !value.Any(char.IsControl) && !value.Contains(':') && Normalize(value).Split('/').All(part => part.Length > 0 && part is not ("." or "..") && part.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 && !part.EndsWith('.') && !part.EndsWith(' ') && !ReservedName(part));
    private static bool ReservedName(string value)
    {
        string name = value.Split('.')[0].ToUpperInvariant();
        return name is "CON" or "PRN" or "AUX" or "NUL" || name.Length == 4 && (name.StartsWith("COM", StringComparison.Ordinal) || name.StartsWith("LPT", StringComparison.Ordinal)) && name[3] is >= '1' and <= '9';
    }
    public static string Normalize(string value) => value.Replace('\\', '/');
}
