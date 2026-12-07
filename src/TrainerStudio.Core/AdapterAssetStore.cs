using System.Diagnostics;
using System.Security.Cryptography;

namespace TrainerStudio.Core;

public static class AdapterAssetStore
{
    public const long MaximumAssetBytes = 32 * 1024 * 1024;
    public const long MaximumTotalBytes = 128 * 1024 * 1024;
    public static void Verify(AdapterDefinition adapter)
    {
        AdapterValidation.Validate(adapter);
        if (adapter.Assets.Count == 0 || adapter.EntryPoint.Length == 0 || !Path.IsPathFullyQualified(adapter.AssetRoot)) throw new InvalidOperationException("Build this adapter before launching or publishing it.");
        if (!adapter.BuiltSourceSha256.Equals(AdapterValidation.SourceHash(adapter), StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Adapter source or commands changed. Build it again before use.");
        long total = 0;
        foreach (var asset in adapter.Assets)
        {
            string path = AssetPath(adapter.AssetRoot, asset.RelativePath);
            var info = new FileInfo(path);
            if (!info.Exists || info.Length > MaximumAssetBytes || (total += info.Length) > MaximumTotalBytes) throw new InvalidDataException("An adapter asset is missing or exceeds its size limit.");
            using var stream = File.OpenRead(path);
            if (!Convert.ToHexString(SHA256.HashData(stream)).Equals(asset.Sha256, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("An adapter asset changed after building: " + asset.RelativePath);
        }
    }
    public static string EntryPath(AdapterDefinition adapter) { Verify(adapter); return AssetPath(adapter.AssetRoot, adapter.EntryPoint); }
    public static void VerifyTargetModules(AdapterDefinition adapter, string executablePath)
    {
        foreach (var module in adapter.RequiredModules)
        {
            string path = AssetPath(Path.GetDirectoryName(Path.GetFullPath(executablePath))!, module.RelativePath);
            if (!File.Exists(path)) throw new InvalidOperationException("A required adapter game module is missing: " + module.RelativePath);
            using var stream = File.OpenRead(path);
            if (!Convert.ToHexString(SHA256.HashData(stream)).Equals(module.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("A game module changed. Review and rebuild this adapter: " + module.RelativePath);
        }
    }
    public static string AssetPath(string root, string relative)
    {
        if (!Path.IsPathFullyQualified(root) || !AdapterValidation.SafeRelativePath(relative)) throw new InvalidDataException("Adapter assets need a local root and safe relative paths.");
        string absoluteRoot = Path.GetFullPath(root), path = Path.GetFullPath(Path.Combine(absoluteRoot, relative.Replace('/', Path.DirectorySeparatorChar)));
        if (!path.StartsWith(absoluteRoot.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Adapter asset path leaves its folder.");
        for (string? part = path; part is not null && part.Length >= absoluteRoot.Length; part = Path.GetDirectoryName(part))
            if ((File.Exists(part) || Directory.Exists(part)) && (File.GetAttributes(part) & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("Adapter asset paths cannot contain filesystem links.");
        return path;
    }
    public static async Task<AdapterDefinition> CopyAsync(AdapterDefinition adapter, string destinationRoot, CancellationToken cancellation = default)
    {
        Verify(adapter);
        string directory = Path.Combine(Path.GetFullPath(destinationRoot), adapter.Id.ToString("N"), adapter.BuiltSourceSha256.ToLowerInvariant() + "-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(directory);
        foreach (var asset in adapter.Assets)
        {
            string destination = AssetPath(directory, asset.RelativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            await using var input = new FileStream(AssetPath(adapter.AssetRoot, asset.RelativePath), FileMode.Open, FileAccess.Read, FileShare.Read);
            await using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write);
            await input.CopyToAsync(output, cancellation);
        }
        var copied = adapter with { AssetRoot = directory }; Verify(copied); return copied;
    }
}

public static class AdapterLaunch
{
    private const string ProjectFilePrefix = "project-file:";

    public static bool IsProjectFile(string? path) => path?.StartsWith(ProjectFilePrefix, StringComparison.OrdinalIgnoreCase) == true;

    // Match the declared runtime name only. An import alias or absolute authoring path
    // must never redirect this executable when a project moves to another library.
    public static ProjectFile? FindProjectLauncher(GameProfile profile)
    {
        if (!IsProjectFile(profile.LaunchExecutablePath)) return null;
        string name = ProjectFileStore.Normalize(profile.LaunchExecutablePath[ProjectFilePrefix.Length..]);
        if (!ProjectFileStore.SafeRelativePath(name) || !name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("A project-file launcher must name an .exe inside the project's files.");
        var file = profile.Files.SingleOrDefault(item => ProjectFileStore.Normalize(item.RelativePath).Equals(name, StringComparison.OrdinalIgnoreCase));
        if (file is null || file.BuilderOnly || !file.IncludeInNextBuild)
            throw new InvalidDataException($"Include the launch executable '{name}' as a runtime project file.");
        if (profile.Adapters.Any(adapter => adapter.LaunchEnabled))
            throw new InvalidDataException("A project-file launcher and a game launch adapter cannot be enabled together.");
        return file;
    }

    public static async Task<ProcessStartInfo> CreateStartInfoAsync(GameProfile profile)
    {
        if (IsProjectFile(profile.LaunchExecutablePath))
            return await Task.Run(() => CreateStartInfo(profile));
        if (profile.Adapters.Any(adapter => adapter.LaunchEnabled) &&
            !string.Equals(await BuildFingerprint.ComputeAsync(profile.ExecutablePath), profile.ExpectedSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The game build changed. Review and rebuild its adapter before launching.");
        return CreateStartInfo(profile);
    }
    public static ProcessStartInfo CreateStartInfo(GameProfile profile)
    {
        if (FindProjectLauncher(profile) is { } launcher)
        {
            string game = profile.ExecutablePath;
            if (!Path.IsPathFullyQualified(game) || !File.Exists(game))
                throw new FileNotFoundException("The saved game executable no longer exists.", game);
            if (profile.ExpectedSha256 is not { Length: 64 } accepted || !BuildFingerprint.Compute(game).Equals(accepted, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Accept the current game build in Maker before using its project-file launcher.");
            ProjectFileStore.Verify(launcher);
            // A fully qualified Windows executable filename cannot contain a quote or end
            // in a slash. Preserve the author's existing Windows command-line argument syntax.
            string args = "\"" + Path.GetFullPath(game) + "\"" +
                (string.IsNullOrEmpty(profile.LaunchArguments) ? "" : " " + profile.LaunchArguments);
            return new ProcessStartInfo(launcher.StoredPath, args)
            {
                UseShellExecute = false,
                WorkingDirectory = string.IsNullOrWhiteSpace(profile.WorkingDirectory) ? Path.GetDirectoryName(game)! : profile.WorkingDirectory
            };
        }
        string executable = string.IsNullOrWhiteSpace(profile.LaunchExecutablePath) ? profile.ExecutablePath : profile.LaunchExecutablePath;
        if (!Path.IsPathFullyQualified(executable) || !File.Exists(executable)) throw new FileNotFoundException($"The saved launcher executable no longer exists: {executable}. Update its launch settings in Trainer Maker.", executable);
        var enabled = profile.Adapters.Where(adapter => adapter.LaunchEnabled).ToArray();
        if (enabled.Length > 1) throw new InvalidOperationException("Choose one adapter for this project's launch.");
        var start = new ProcessStartInfo(executable, profile.LaunchArguments ?? "") { UseShellExecute = enabled.Length == 0,
            WorkingDirectory = string.IsNullOrWhiteSpace(profile.WorkingDirectory) ? Path.GetDirectoryName(executable)! : profile.WorkingDirectory };
        if (enabled.Length == 0) { HelperRuntimeLaunch.Apply(start, profile.ExecutablePath); return start; }
        var adapter = enabled[0];
        string entry = AdapterAssetStore.EntryPath(adapter);
        VerifyTarget(adapter, profile.ExecutablePath);
        if (!string.Equals(Path.GetFullPath(executable), Path.GetFullPath(profile.ExecutablePath), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Launch with adapter needs the actual game executable. External launchers need their own adapter integration.");
        if (profile.ExpectedSha256 is null || !profile.ExpectedSha256.Equals(adapter.ExpectedTargetSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Build and bind the adapter to the accepted game build before launching.");
        if (adapter.Runtime == AdapterRuntime.CoreClr)
        {
            if (entry.Contains(Path.PathSeparator)) throw new InvalidOperationException("The adapter path contains a startup-hook separator.");
            string? inherited = start.Environment.TryGetValue("DOTNET_STARTUP_HOOKS", out var hooks) ? hooks : null;
            start.Environment["DOTNET_STARTUP_HOOKS"] = string.IsNullOrWhiteSpace(inherited) ? entry : inherited + Path.PathSeparator + entry;
        }
        else start.Environment["TRAINERSTUDIO_ADAPTER_PATH"] = entry;
        start.Environment["TRAINERSTUDIO_ADAPTER_ID"] = adapter.Id.ToString("D");
        start.Environment["TRAINERSTUDIO_ADAPTER_FINGERPRINT"] = adapter.ExpectedTargetSha256;
        HelperRuntimeLaunch.Apply(start, profile.ExecutablePath);
        return start;
    }
    private static void VerifyTarget(AdapterDefinition adapter, string path) => AdapterAssetStore.VerifyTargetModules(adapter, path);
}
