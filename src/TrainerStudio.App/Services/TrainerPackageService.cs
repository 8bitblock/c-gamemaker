using System.IO;
using System.IO.Compression;
using System.Text.Json;
using System.Security.Cryptography;
using TrainerStudio.Core;

namespace TrainerStudio.App.Services;

public sealed class TrainerPackageService(ProfileStore store)
{
    private const int MaximumProjectBytes = 8 * 1024 * 1024;
    private const int MaximumIconBytes = 4 * 1024 * 1024;
    private const long MaximumArchiveBytes = 656L * 1024 * 1024;
    private const long MaximumArchiveBytesWithHistory = MaximumArchiveBytes + ProjectFileStore.MaximumProjectBytesWithHelperHistory - ProjectFileStore.MaximumTotalBytes;
    private static readonly string[] IconExtensions = [".png", ".jpg", ".jpeg", ".ico", ".bmp", ".gif", ".webp"];
    private sealed record PackageDocument(int SchemaVersion, GameProfile? Profile);

    public async Task ExportAsync(GameProfile profile, string archivePath)
    {
        var exported = Clone(profile);
        Validate(exported);
        byte[]? icon = null;
        string? iconEntry = null;
        if (!string.IsNullOrWhiteSpace(exported.IconPath))
        {
            string extension = IconExtension(exported.IconPath);
            icon = await ReadFileAsync(exported.IconPath, MaximumIconBytes);
            ValidateIcon(icon, extension);
            iconEntry = "icon" + extension;
        }
        exported.IconPath = iconEntry ?? "";
        var projectFiles = new List<(string Entry, string Source, ProjectFile Asset)>();
        foreach (var asset in exported.Files)
        {
            if (!Path.IsPathFullyQualified(asset.StoredPath)) throw new InvalidDataException("A project file must have an owned local path.");
            string entry = "files/" + asset.Id.ToString("N") + "/" + ProjectFileStore.Normalize(asset.RelativePath);
            projectFiles.Add((entry, asset.StoredPath, asset));
            asset.ReferenceAliases = asset.ReferenceAliases.Append(asset.StoredPath).Distinct(StringComparer.OrdinalIgnoreCase).TakeLast(32).ToList();
            asset.StoredPath = entry;
        }
        var adapterFiles = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        long adapterBytes = 0;
        foreach (var adapter in exported.Adapters)
        {
            if (adapter.Assets.Count == 0) { adapter.AssetRoot = ""; continue; }
            AdapterAssetStore.Verify(adapter);
            string prefix = "adapters/" + adapter.Id.ToString("N");
            foreach (var asset in adapter.Assets)
            {
                byte[] bytes = await ReadFileAsync(AdapterAssetStore.AssetPath(adapter.AssetRoot, asset.RelativePath), (int)AdapterAssetStore.MaximumAssetBytes);
                adapterBytes += bytes.Length;
                if (adapterBytes > AdapterAssetStore.MaximumTotalBytes) throw new InvalidDataException("Packaged adapter assets exceed 128 MB.");
                adapterFiles.Add(prefix + "/" + asset.RelativePath, bytes);
            }
            adapter.AssetRoot = prefix;
        }
        foreach (var control in exported.Controls) control.Recipe.SessionId = null;
        foreach (var helper in exported.Helpers) foreach (var field in helper.Fields) field.Recipe.SessionId = null;
        foreach (var recipe in exported.PointerCandidates) recipe.SessionId = null;
        byte[] project = JsonSerializer.SerializeToUtf8Bytes(new PackageDocument(AuthoringValidation.RequiredSchema(exported), exported), new JsonSerializerOptions(JsonDefaults.Options) { WriteIndented = true });
        if (project.Length > MaximumProjectBytes) throw new InvalidDataException("Trainer projects in a package must be no larger than 8 MB.");

        string destination = Path.GetFullPath(archivePath);
        string directory = Path.GetDirectoryName(destination)!;
        Directory.CreateDirectory(directory);
        string temporary = Path.Combine(directory, ".trainer-export." + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var archive = ZipFile.Open(temporary, ZipArchiveMode.Create))
            {
                await WriteEntryAsync(archive, "project.json", project);
                if (icon is not null) await WriteEntryAsync(archive, iconEntry!, icon);
                foreach (var file in adapterFiles) await WriteEntryAsync(archive, file.Key, file.Value);
                foreach (var file in projectFiles)
                {
                    await using var input = new FileStream(file.Source, FileMode.Open, FileAccess.Read, FileShare.Read);
                    if (input.Length != file.Asset.Size) throw new InvalidDataException($"Project file '{file.Asset.RelativePath}' has changed size.");
                    await using var output = archive.CreateEntry(file.Entry, CompressionLevel.Optimal).Open();
                    await CopyVerifiedAsync(input, output, file.Asset);
                }
            }
            CheckArchiveSize(new FileInfo(temporary).Length, exported.Files);
            if (File.Exists(destination)) File.Replace(temporary, destination, null);
            else File.Move(temporary, destination);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    public async Task<GameProfile> ImportAsync(string archivePath, string executablePath)
    {
        if (!Path.IsPathFullyQualified(executablePath) || !File.Exists(executablePath))
            throw new FileNotFoundException("Choose the game's executable on this computer before importing its project.", executablePath);
        await using var file = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (file.Length > MaximumArchiveBytesWithHistory) throw new InvalidDataException("The trainer package exceeds the maximum archive size.");
        using var archive = new ZipArchive(file, ZipArchiveMode.Read, leaveOpen: true);
        if (archive.Entries.Count is < 1 or > 3074) throw new InvalidDataException("A trainer package contains too many files.");
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in archive.Entries)
        {
            bool known = entry.FullName == "project.json" || IconExtensions.Any(extension => entry.FullName == "icon" + extension) ||
                entry.FullName.StartsWith("adapters/", StringComparison.Ordinal) && AdapterValidation.SafeRelativePath(entry.FullName) ||
                entry.FullName.StartsWith("files/", StringComparison.Ordinal) && ProjectFileStore.SafeRelativePath(entry.FullName);
            bool symbolicLink = ((entry.ExternalAttributes >> 16) & 0xf000) == 0xa000;
            if (!known || !names.Add(entry.FullName) || symbolicLink)
                throw new InvalidDataException("The package contains an unexpected, duplicate, or unsafe entry. Its original file was preserved.");
        }
        var projectEntry = archive.GetEntry("project.json") ?? throw new InvalidDataException("The package does not contain project.json.");
        byte[] projectBytes = await ReadEntryAsync(projectEntry, MaximumProjectBytes);
        PackageDocument document;
        try { document = JsonSerializer.Deserialize<PackageDocument>(projectBytes, JsonDefaults.Options) ?? throw new InvalidDataException("The trainer package has no project document."); }
        catch (JsonException ex) { throw new InvalidDataException("The trainer package project is damaged.", ex); }
        if (document.SchemaVersion is not (1 or 2 or 3) || document.Profile is null) throw new InvalidDataException("This trainer package uses an unsupported or invalid schema.");
        var imported = document.Profile;
        byte[]? icon = null;
        string? extensionToCopy = null;
        if (!string.IsNullOrEmpty(imported.IconPath))
        {
            if (!IconExtensions.Any(extension => imported.IconPath == "icon" + extension)) throw new InvalidDataException("The package icon must be a named image inside its archive.");
            var entry = archive.GetEntry(imported.IconPath) ?? throw new InvalidDataException("The trainer package icon is missing.");
            extensionToCopy = IconExtension(imported.IconPath);
            icon = await ReadEntryAsync(entry, MaximumIconBytes);
            ValidateIcon(icon, extensionToCopy);
        }
        var adapterFiles = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        var requiredEntries = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "project.json" };
        if (icon is not null) requiredEntries.Add(imported.IconPath);
        ProjectFileStore.Validate(imported.Files);
        CheckArchiveSize(file.Length, imported.Files);
        var projectFiles = new Dictionary<Guid, ZipArchiveEntry>();
        foreach (var asset in imported.Files)
        {
            string expected = "files/" + asset.Id.ToString("N") + "/" + ProjectFileStore.Normalize(asset.RelativePath);
            if (asset.StoredPath != expected || !requiredEntries.Add(expected)) throw new InvalidDataException("Packaged project files need distinct manifest-owned paths.");
            var entry = archive.GetEntry(expected) ?? throw new InvalidDataException($"Project file '{asset.RelativePath}' is missing from the package.");
            if (entry.Length != asset.Size) throw new InvalidDataException("A packaged project file has the wrong size.");
            projectFiles.Add(asset.Id, entry);
        }
        if (imported.Adapters is null || imported.Adapters.Count > 16) throw new InvalidDataException("Invalid packaged adapter list.");
        long adapterBytes = 0;
        foreach (var adapter in imported.Adapters)
        {
            try { AdapterValidation.Validate(adapter); }
            catch (Exception ex) when (ex is ArgumentException or FormatException or OverflowException) { throw new InvalidDataException("Invalid adapter manifest.", ex); }
            string prefix = "adapters/" + adapter.Id.ToString("N");
            if (adapter.AssetRoot != (adapter.Assets.Count == 0 ? "" : prefix)) throw new InvalidDataException("Packaged adapter paths must name their manifest's folder.");
            if (adapter.Assets.Count > 0 && !adapter.BuiltSourceSha256.Equals(AdapterValidation.SourceHash(adapter), StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Packaged adapter source and build do not match.");
            foreach (var asset in adapter.Assets)
            {
                string entryName = prefix + "/" + asset.RelativePath;
                if (!requiredEntries.Add(entryName)) throw new InvalidDataException("Duplicate adapter asset reference.");
                var entry = archive.GetEntry(entryName) ?? throw new InvalidDataException("A required adapter asset is missing.");
                adapterBytes += entry.Length;
                if (adapterBytes > AdapterAssetStore.MaximumTotalBytes) throw new InvalidDataException("Packaged adapter assets exceed 128 MB.");
                byte[] bytes = await ReadEntryAsync(entry, (int)AdapterAssetStore.MaximumAssetBytes);
                if (!Convert.ToHexString(SHA256.HashData(bytes)).Equals(asset.Sha256, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("A packaged adapter asset failed its hash check.");
                adapterFiles.Add(entryName, bytes);
            }
        }
        if (requiredEntries.Count != archive.Entries.Count) throw new InvalidDataException("The trainer package contains an unreferenced file.");

        // A declared project launcher will resolve inside the imported asset catalog.
        // External executable paths, arguments and working directories are local settings.
        imported.ExecutablePath = Path.GetFullPath(executablePath);
        if (!AdapterLaunch.IsProjectFile(imported.LaunchExecutablePath)) imported.LaunchExecutablePath = imported.ExecutablePath;
        imported.LaunchArguments = "";
        imported.WorkingDirectory = Path.GetDirectoryName(imported.ExecutablePath)!;
        imported.SourceRoot = "";
        imported.MonoEndpoint = "127.0.0.1:10000";
        imported.ExpectedSha256 = null;
        imported.IconPath = "";
        Validate(imported);
        Reidentify(imported);
        string assetDestination = Path.Combine(store.Root, "adapters", "import-" + Guid.NewGuid().ToString("N"));
        string fileDestination = Path.Combine(store.Root, "project-files", imported.Id.ToString("N"), "import-" + Guid.NewGuid().ToString("N"));
        try
        {
        foreach (var asset in imported.Files)
        {
            string destination = ProjectFileStore.AssetPath(fileDestination, asset.RelativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            await using (var input = projectFiles[asset.Id].Open())
            await using (var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                await CopyVerifiedAsync(input, output, asset);
            asset.StoredPath = destination;
            ProjectFileStore.Verify(asset);
        }
        foreach (var adapter in imported.Adapters)
        {
            string prefix = "adapters/" + adapter.Id.ToString("N");
            adapter.LaunchEnabled = false;
            if (adapter.Assets.Count == 0) continue;
            adapter.AssetRoot = Path.Combine(assetDestination, adapter.Id.ToString("N"));
            foreach (var asset in adapter.Assets)
            {
                string destination = AdapterAssetStore.AssetPath(adapter.AssetRoot, asset.RelativePath);
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                await File.WriteAllBytesAsync(destination, adapterFiles[prefix + "/" + asset.RelativePath]);
            }
            AdapterAssetStore.Verify(adapter);
        }
        foreach (var control in imported.Controls)
            if (Path.IsPathFullyQualified(control.Recipe.Module)) control.Recipe.Module = Path.GetFileName(control.Recipe.Module);
        // Managed module/type identities are already portable and validated; never
        // rewrite their names or the hashed manifests that describe script source.
        foreach (var recipe in imported.Helpers.SelectMany(helper => helper.Fields).Where(field => field.Managed is null).Select(field => field.Recipe).Concat(imported.PointerCandidates))
            if (Path.IsPathFullyQualified(recipe.Module)) recipe.Module = Path.GetFileName(recipe.Module);
        if (icon is not null) imported.IconPath = await SaveIconAsync(imported.Id, extensionToCopy!, icon);
        return imported;
        }
        catch
        {
            if (Directory.Exists(fileDestination))
            {
                try { Directory.Delete(fileDestination, recursive: true); }
                catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException) { }
            }
            // These files belong only to this failed import; existing projects
            // and their immutable adapter builds must remain untouched.
            string parent = Path.GetFullPath(Path.Combine(store.Root, "adapters"));
            string owned = Path.GetFullPath(assetDestination);
            if (string.Equals(Path.GetDirectoryName(owned), parent, StringComparison.OrdinalIgnoreCase) &&
                Path.GetFileName(owned).StartsWith("import-", StringComparison.Ordinal) &&
                Guid.TryParseExact(Path.GetFileName(owned)[7..], "N", out _) && Directory.Exists(owned))
            {
                try { Directory.Delete(owned, recursive: true); }
                catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException) { }
            }
            throw;
        }
    }

    public async Task<GameProfile> DuplicateAsync(GameProfile profile)
    {
        var duplicate = Clone(profile);
        Validate(duplicate);
        Reidentify(duplicate);
        duplicate.DisplayName = profile.DisplayName + " (copy)";
        duplicate.Files = await ProjectFileStore.CopyAsync(profile.Files, Path.Combine(store.Root, "project-files", duplicate.Id.ToString("N"), Guid.NewGuid().ToString("N")));
        duplicate.IconPath = "";
        if (!string.IsNullOrWhiteSpace(profile.IconPath))
        {
            string extension = IconExtension(profile.IconPath);
            byte[] icon = await ReadFileAsync(profile.IconPath, MaximumIconBytes);
            ValidateIcon(icon, extension);
            duplicate.IconPath = await SaveIconAsync(duplicate.Id, extension, icon);
        }
        return duplicate;
    }

    private static GameProfile Clone(GameProfile profile) => JsonSerializer.Deserialize<GameProfile>(JsonSerializer.SerializeToUtf8Bytes(profile, JsonDefaults.Options), JsonDefaults.Options)!;
    private static void Validate(GameProfile profile)
    {
        ProfileStore.Validate(new() { Profiles = [profile] });
        if (profile.Controls.Count > 1000 || profile.Controls.Any(control => control.Script is null || control.DisableScript is null || control.Value is null || control.Hotkey is null || control.Recipe.Module is null || control.Recipe.Pattern is null || control.Script.Length > 1_000_000 || control.DisableScript.Length > 1_000_000 || control.Recipe.PointerOffsets.Count > 32))
            throw new InvalidDataException("The package exceeds the supported control, script, or pointer-chain limits.");
    }
    private static void Reidentify(GameProfile profile)
    {
        profile.Id = Guid.NewGuid();
        foreach (var control in profile.Controls)
        {
            control.Id = Guid.NewGuid();
            control.Recipe.SessionId = null;
            if (control.Recipe.Kind == AddressKind.Absolute) control.Recipe.Address = 0;
            // UpdateCompatibility is an immutable snapshot of embedded helper
            // source/fields. Its IDs, recipes and hashes must survive sharing;
            // rewriting them would invalidate source verification. Eligible
            // snapshots already use portable module basenames.
        }
        foreach (var helper in profile.Helpers)
        {
            bool automatic = profile.AutomaticHelperId == helper.Id;
            helper.Id = Guid.NewGuid();
            if (automatic) profile.AutomaticHelperId = helper.Id;
            foreach (var field in helper.Fields) { field.Id = Guid.NewGuid(); field.Recipe.SessionId = null; }
        }
        foreach (var recipe in profile.PointerCandidates) recipe.SessionId = null;
    }
    private async Task<string> SaveIconAsync(Guid id, string extension, byte[] bytes)
    {
        string directory = Path.Combine(store.Root, "icons");
        Directory.CreateDirectory(directory);
        string destination = Path.Combine(directory, id.ToString("D") + extension);
        bool created = false;
        try
        {
            await using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            created = true;
            await output.WriteAsync(bytes);
        }
        catch { if (created && File.Exists(destination)) File.Delete(destination); throw; }
        return destination;
    }
    private static string IconExtension(string path)
    {
        string extension = Path.GetExtension(path).ToLowerInvariant();
        if (!IconExtensions.Contains(extension)) throw new InvalidDataException("Choose a PNG, JPEG, ICO, BMP, GIF, or WebP icon for the package.");
        return extension;
    }
    private static void ValidateIcon(byte[] bytes, string extension)
    {
        bool valid = extension switch
        {
            ".png" => bytes.AsSpan().StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }),
            ".jpg" or ".jpeg" => bytes.AsSpan().StartsWith(new byte[] { 255, 216, 255 }),
            ".ico" => bytes.AsSpan().StartsWith(new byte[] { 0, 0, 1, 0 }),
            ".bmp" => bytes.AsSpan().StartsWith("BM"u8),
            ".gif" => bytes.AsSpan().StartsWith("GIF87a"u8) || bytes.AsSpan().StartsWith("GIF89a"u8),
            ".webp" => bytes.Length >= 12 && bytes.AsSpan().StartsWith("RIFF"u8) && bytes.AsSpan(8).StartsWith("WEBP"u8),
            _ => false
        };
        if (!valid) throw new InvalidDataException("The package icon does not match its declared image format.");
    }
    private static async Task<byte[]> ReadFileAsync(string path, int maximum)
    {
        await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (input.Length > maximum) throw new InvalidDataException("The trainer icon exceeds the 4 MB limit.");
        return await ReadBoundedAsync(input, maximum);
    }

    private static void CheckArchiveSize(long length, IReadOnlyList<ProjectFile> validatedFiles)
    {
        long historyExcess = Math.Max(0, validatedFiles.Sum(asset => asset.Size) - ProjectFileStore.MaximumTotalBytes);
        if (length > MaximumArchiveBytes + historyExcess)
            throw new InvalidDataException("The trainer archive exceeds its size limit for the declared project files.");
    }

    // Hash the bytes actually written, bounding expanded data even when a ZIP entry lies about its length.
    private static async Task CopyVerifiedAsync(Stream input, Stream output, ProjectFile asset)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = new byte[65536];
        long length = 0;
        int count;
        while ((count = await input.ReadAsync(buffer)) > 0)
        {
            length += count;
            if (length > asset.Size) throw new InvalidDataException($"Project file '{asset.RelativePath}' exceeds its declared size.");
            hash.AppendData(buffer, 0, count);
            await output.WriteAsync(buffer.AsMemory(0, count));
        }
        if (length != asset.Size || !Convert.ToHexString(hash.GetHashAndReset()).Equals(asset.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Project file '{asset.RelativePath}' failed its size or hash check.");
    }
    private static async Task<byte[]> ReadEntryAsync(ZipArchiveEntry entry, int maximum)
    {
        if (entry.Length > maximum) throw new InvalidDataException($"Package entry '{entry.FullName}' exceeds its size limit.");
        await using var stream = entry.Open();
        return await ReadBoundedAsync(stream, maximum);
    }
    private static async Task<byte[]> ReadBoundedAsync(Stream input, int maximum)
    {
        using var result = new MemoryStream();
        byte[] buffer = new byte[65536];
        int count;
        while ((count = await input.ReadAsync(buffer)) > 0)
        {
            if (result.Length + count > maximum) throw new InvalidDataException("A package file exceeds its size limit.");
            await result.WriteAsync(buffer.AsMemory(0, count));
        }
        return result.ToArray();
    }
    private static async Task WriteEntryAsync(ZipArchive archive, string name, byte[] bytes)
    {
        await using var stream = archive.CreateEntry(name, CompressionLevel.Optimal).Open();
        await stream.WriteAsync(bytes);
    }
}
