namespace TrainerStudio.Core;

/// <summary>Installation hints contain no machine-specific paths. A hint never accepts a game build.</summary>
public sealed record GameDiscoveryIdentity
{
    public string ExecutableName { get; init; } = "";
    public string InstallDirectoryName { get; init; } = "";
    public string ExecutableRelativePath { get; init; } = "";
    public string LaunchRelativePath { get; init; } = "";
    public string WorkingDirectoryRelativePath { get; init; } = "";
}

public static class GameDiscoveryPaths
{
    public static GameDiscoveryIdentity Capture(GameProfile profile)
    {
        if (!Path.IsPathFullyQualified(profile.ExecutablePath))
        {
            Validate(profile.GameDiscovery);
            return profile.GameDiscovery!;
        }
        string executable = Path.GetFullPath(profile.ExecutablePath);
        string directory = Path.GetDirectoryName(executable)!;
        string root = directory;
        // Steam games frequently keep the real process in bin/x64 or retail. Preserve
        // that layout instead of looking only for an executable at the install root.
        for (var ancestor = new DirectoryInfo(directory); ancestor.Parent is not null; ancestor = ancestor.Parent)
            if (ancestor.Parent.Name.Equals("common", StringComparison.OrdinalIgnoreCase) &&
                ancestor.Parent.Parent?.Name.Equals("steamapps", StringComparison.OrdinalIgnoreCase) == true)
            { root = ancestor.FullName; break; }
        if (root == directory)
        {
            // Non-Steam games also use nested binaries. An explicitly configured
            // ancestor working directory or launcher directory identifies their root.
            var declared = new[] { profile.WorkingDirectory,
                Path.IsPathFullyQualified(profile.LaunchExecutablePath) ? Path.GetDirectoryName(profile.LaunchExecutablePath) : null };
            var ancestors = new List<string>();
            for (var ancestor = new DirectoryInfo(directory); ancestor.Parent is not null && ancestors.Count < 6; ancestor = ancestor.Parent)
                ancestors.Add(ancestor.FullName);
            foreach (string? path in declared)
            {
                if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)) continue;
                string full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar);
                if (ancestors.Contains(full, StringComparer.OrdinalIgnoreCase) && full.Length < root.Length) root = full;
            }
        }
        string Relative(string value, bool workingDirectory = false)
        {
            if (string.IsNullOrWhiteSpace(value)) return "";
            if (!Path.IsPathFullyQualified(value)) throw new InvalidDataException("Game launch and working-directory paths must be inside the game installation before exporting.");
            string relative = Path.GetRelativePath(root, Path.GetFullPath(value)).Replace('\\', '/');
            if (workingDirectory && relative == ".") return ".";
            if (!ProjectFileStore.SafeRelativePath(relative))
                throw new InvalidDataException("A shared trainer cannot use an external absolute launcher or working directory. Select a launcher inside the game installation or a bundled project-file launcher.");
            return relative;
        }
        var identity = new GameDiscoveryIdentity
        {
            ExecutableName = Path.GetFileName(executable), InstallDirectoryName = Path.GetFileName(root) is { Length: > 0 } folder ? folder : Path.GetFileNameWithoutExtension(executable),
            ExecutableRelativePath = Relative(executable),
            LaunchRelativePath = AdapterLaunch.IsProjectFile(profile.LaunchExecutablePath) ? "" : Relative(profile.LaunchExecutablePath),
            WorkingDirectoryRelativePath = Relative(profile.WorkingDirectory, workingDirectory: true)
        };
        Validate(identity);
        return identity;
    }

    public static void Validate(GameDiscoveryIdentity? identity)
    {
        if (identity is null || !FileName(identity.ExecutableName) || !identity.ExecutableName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
            !FileName(identity.InstallDirectoryName) || !Relative(identity.ExecutableRelativePath) ||
            !Path.GetFileName(identity.ExecutableRelativePath).Equals(identity.ExecutableName, StringComparison.OrdinalIgnoreCase) ||
            identity.LaunchRelativePath is null || identity.LaunchRelativePath.Length != 0 && !Relative(identity.LaunchRelativePath) ||
            identity.WorkingDirectoryRelativePath is null || identity.WorkingDirectoryRelativePath is not ("" or ".") && !Relative(identity.WorkingDirectoryRelativePath))
            throw new InvalidDataException("The game's portable discovery identity is malformed.");
        static bool FileName(string? value) => value is { Length: > 0 and <= 255 } && ProjectFileStore.SafeRelativePath(value) && !value.Contains('/') && !value.Contains('\\');
        static bool Relative(string? value) => value is { Length: > 0 and <= 1024 } && ProjectFileStore.SafeRelativePath(value);
    }

    public static bool IsPortable(GameProfile profile)
    {
        if (profile.GameDiscovery is null) return false;
        Validate(profile.GameDiscovery);
        return profile.ExecutablePath.Equals(profile.GameDiscovery.ExecutableName, StringComparison.OrdinalIgnoreCase);
    }

    public static GameProfile ForExport(GameProfile profile)
    {
        var identity = Capture(profile);
        return profile with { GameDiscovery = identity, ExecutablePath = identity.ExecutableName,
            LaunchExecutablePath = AdapterLaunch.IsProjectFile(profile.LaunchExecutablePath) ? profile.LaunchExecutablePath : "",
            WorkingDirectory = "", SourceRoot = "" };
    }

    public static GameProfile Relocate(GameProfile profile, string selectedPath)
    {
        var identity = profile.GameDiscovery ?? Capture(profile);
        Validate(identity);
        if (!Path.IsPathFullyQualified(selectedPath) || !Path.GetFileName(selectedPath).Equals(identity.ExecutableName, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Choose the game's matching executable name.");
        string selected = Path.GetFullPath(selectedPath), root = Path.GetDirectoryName(selected)!;
        string suffix = identity.ExecutableRelativePath.Replace('/', Path.DirectorySeparatorChar);
        bool matchingLayout = selected.EndsWith(Path.DirectorySeparatorChar + suffix, StringComparison.OrdinalIgnoreCase);
        if (matchingLayout)
            foreach (var _ in suffix.Split(Path.DirectorySeparatorChar).Skip(1)) root = Path.GetDirectoryName(root)!;
        string Resolve(string relative) => Path.GetFullPath(Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar)));
        string launcher = profile.LaunchExecutablePath;
        if (!AdapterLaunch.IsProjectFile(launcher))
        {
            if (identity.LaunchRelativePath.Length == 0 || identity.LaunchRelativePath.Equals(identity.ExecutableRelativePath, StringComparison.OrdinalIgnoreCase)) launcher = selected;
            else if (matchingLayout) launcher = Resolve(identity.LaunchRelativePath);
            else throw new InvalidDataException("This game's directory layout changed. Update its launch settings in Maker.");
        }
        string working = identity.WorkingDirectoryRelativePath.Length == 0 ? Path.GetDirectoryName(selected)! :
            identity.WorkingDirectoryRelativePath == "." ? root : Resolve(identity.WorkingDirectoryRelativePath);
        return profile with { GameDiscovery = identity, ExecutablePath = selected, LaunchExecutablePath = launcher, WorkingDirectory = working };
    }
}
