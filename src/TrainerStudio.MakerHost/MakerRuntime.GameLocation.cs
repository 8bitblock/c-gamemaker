using System.IO;
using TrainerStudio.App.Services;
using TrainerStudio.Core;

namespace TrainerStudio.MakerHost;

public sealed partial class MakerRuntime
{
    private async Task<GameProfile> ResolveProjectGameAsync(Guid id, IReadOnlyList<ProcessEntry>? processes = null)
    {
        var profile = await ProjectAsync(id);
        if (Path.IsPathFullyQualified(profile.ExecutablePath) && File.Exists(profile.ExecutablePath)) return profile;
        processes ??= await Task.Run(ProcessCatalog.Read);
        string? located = await GameInstallationDiscovery.FindAsync(profile, processes.Select(process => process.ExecutablePath));
        if (located is null) return profile;
        var relocated = GameDiscoveryPaths.Relocate(profile, located);
        return await EditProjectAsync(id, current =>
        {
            if (!string.Equals(current.ExecutablePath, profile.ExecutablePath, StringComparison.OrdinalIgnoreCase) || current.ExpectedSha256 != profile.ExpectedSha256)
                throw new InvalidOperationException("The project's game settings changed during discovery. Refresh and try again.");
            current.ExecutablePath = relocated.ExecutablePath;
            current.LaunchExecutablePath = relocated.LaunchExecutablePath;
            current.WorkingDirectory = relocated.WorkingDirectory;
            current.GameDiscovery = relocated.GameDiscovery;
        });
    }
}
