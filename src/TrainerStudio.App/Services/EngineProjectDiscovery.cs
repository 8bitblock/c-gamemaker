using TrainerStudio.Core;

namespace TrainerStudio.App.Services;

internal static class EngineProjectDiscovery
{
    internal static EngineProjectCatalog? Read(string executable, CancellationToken cancellation)
        => Read(new GameProfile { ExecutablePath = executable }, cancellation);

    internal static EngineProjectCatalog? Read(GameProfile profile, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        // A saved Source project selection belongs to this executable only after the
        // Source reader has verified its engine module. Unrelated -game switches
        // must not hide another engine's project or choose its default sidecar.
        if (SourceProjectDiscovery.HasExplicitSelection(profile) &&
            SourceProjectDiscovery.Read(profile, cancellation) is { } selectedSource)
            return selectedSource;
        return GodotProjectDiscovery.Read(profile, cancellation)
            ?? GameMakerProjectDiscovery.Read(profile.ExecutablePath, cancellation)
            ?? LoveProjectDiscovery.Read(profile.ExecutablePath, cancellation)
            ?? RpgMakerProjectDiscovery.Read(profile.ExecutablePath, cancellation)
            ?? RgssProjectDiscovery.Read(profile.ExecutablePath, cancellation)
            ?? RenPyProjectDiscovery.Read(profile.ExecutablePath, cancellation)
            ?? SourceProjectDiscovery.Read(profile, cancellation)
            ?? UnrealProjectDiscovery.Read(profile.ExecutablePath, cancellation)
            ?? UnityProjectDiscovery.Read(profile.ExecutablePath, cancellation)
            ?? BethesdaProjectDiscovery.Read(profile.ExecutablePath, cancellation)
            ?? CryEngineProjectDiscovery.Read(profile.ExecutablePath, cancellation)
            ?? DefoldProjectDiscovery.Read(profile.ExecutablePath, cancellation);
    }
}
