using System.IO;
using TrainerStudio.Core;

namespace TrainerStudio.LauncherHost;

internal sealed class PortableGameLocations(string stateRoot)
{
    private readonly string directory = Path.Combine(Path.GetFullPath(stateRoot), "game-locations");

    private string StateFile(GameProfile game) => Path.Combine(directory, game.Id.ToString("N") + "-" + game.ExpectedSha256!.ToUpperInvariant() + ".txt");

    public static bool CanLocate(GameProfile game)
    {
        if (!HelperRuntimeValidation.IsHash(game.ExpectedSha256 ?? "")) return false;
        try { GameDiscoveryPaths.Validate(game.GameDiscovery ?? GameDiscoveryPaths.Capture(game)); return true; }
        catch (Exception error) when (error is ArgumentException or InvalidDataException or NotSupportedException) { return false; }
    }

    public async Task SaveAsync(GameProfile game, string selectedPath)
    {
        if (!CanLocate(game))
            throw new InvalidOperationException("This trainer does not support locating its game.");
        if (!MatchesName(game, selectedPath) || !File.Exists(selectedPath))
            throw new InvalidOperationException($"Choose the installed {Path.GetFileName(game.ExecutablePath)} executable.");
        string selected = Path.GetFullPath(selectedPath);
        bool acceptsUpdate = GameInstallationDiscovery.CanRefresh(game);
        if (!(await BuildFingerprint.ComputeAsync(selected)).Equals(game.ExpectedSha256, StringComparison.OrdinalIgnoreCase) && !acceptsUpdate)
            throw new InvalidOperationException("The selected executable does not match this trainer's accepted game build.");
        _ = GameDiscoveryPaths.Relocate(game, selected);
        Directory.CreateDirectory(directory);
        string file = StateFile(game), temporary = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllTextAsync(temporary, selected);
            File.Move(temporary, file, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }

    // Publications and draft files remain on their original paths. Normal launch and
    // attachment verify the current fingerprint again when using the effective profile.
    public PublishedTrainerSnapshot Apply(PublishedTrainerSnapshot snapshot)
    {
        var profile = snapshot.Profile;
        if (!CanLocate(profile)) return snapshot;
        try
        {
            var state = new FileInfo(StateFile(profile));
            if (!state.Exists || state.Length > 4 * 32767) return snapshot;
            string path = File.ReadAllText(state.FullName);
            if (!MatchesName(profile, path) || !File.Exists(path)) return snapshot;
            string selected = Path.GetFullPath(path);
            if (string.Equals(selected, profile.ExecutablePath, StringComparison.OrdinalIgnoreCase)) return snapshot;
            return snapshot with { Profile = GameDiscoveryPaths.Relocate(profile, selected) };
        }
        catch (IOException) { return snapshot; }
        catch (InvalidDataException) { return snapshot; }
        catch (UnauthorizedAccessException) { return snapshot; }
        catch (ArgumentException) { return snapshot; }
        catch (NotSupportedException) { return snapshot; }
    }

    public async Task<PublishedTrainerSnapshot> ApplyAsync(PublishedTrainerSnapshot snapshot, IReadOnlyList<ProcessEntry> processes,
        IEnumerable<string>? installationRoots = null)
    {
        if (!CanLocate(snapshot.Profile)) return snapshot;
        var effective = Apply(snapshot);
        if (processes.Any(process => string.Equals(process.ExecutablePath, effective.Profile.ExecutablePath, StringComparison.OrdinalIgnoreCase))) return effective;
        bool hasExisting = Path.IsPathFullyQualified(effective.Profile.ExecutablePath) && File.Exists(effective.Profile.ExecutablePath);
        string? discovered = await GameInstallationDiscovery.FindAsync(snapshot.Profile, processes.Select(process => process.ExecutablePath), hasExisting ? [] : installationRoots);
        if (discovered is null) return effective;
        // Persist only a verified unambiguous location; publications stay immutable.
        try { await SaveAsync(snapshot.Profile, discovered); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { /* A read-only state folder must not hide other trainers or prevent this attachment. */ }
        return snapshot with { Profile = GameDiscoveryPaths.Relocate(snapshot.Profile, discovered) };
    }

    private static bool MatchesName(GameProfile profile, string? path) =>
        !string.IsNullOrWhiteSpace(path) && !path.Any(char.IsControl) && Path.IsPathFullyQualified(path) &&
        string.Equals(Path.GetFileName(path), Path.GetFileName(profile.ExecutablePath), StringComparison.OrdinalIgnoreCase);
}
