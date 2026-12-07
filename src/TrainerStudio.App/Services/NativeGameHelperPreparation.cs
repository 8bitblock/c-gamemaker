using System.IO;
using System.Security.Cryptography;
using TrainerStudio.Core;

namespace TrainerStudio.App.Services;

/// <summary>Routes qualified engines and general native binaries through immutable helper generation.</summary>
public static class NativeGameHelperPreparation
{
    public static bool IsNativeRuntime(string runtime) => runtime is "HitmanGlacier" or "TheHunterApex" or "ArmaReforgerEnfusion" or "Native";

    public static Task<GameHelperPlan> PlanAsync(GameProfile profile, string runtime, CancellationToken cancellation = default) =>
        PlanAsync(profile, runtime, cancellation, null);

    internal static async Task<GameHelperPlan> PlanAsync(GameProfile profile, string runtime, CancellationToken cancellation, string? expectedHash)
    {
        ArgumentNullException.ThrowIfNull(profile);
        cancellation.ThrowIfCancellationRequested();
        if (runtime == "Native")
            return await GeneralNativeHelperGenerator.PlanAsync(profile, cancellation, expectedHash);
        if (runtime == "ArmaReforgerEnfusion")
        {
            var catalog = await EnfusionNativeDiscovery.DiscoverAsync(profile.ExecutablePath, cancellation);
            CheckBuild(expectedHash, catalog.Sha256);
            return EnfusionNativeHelperGenerator.Plan(catalog, profile.DisplayName);
        }
        if (runtime == "TheHunterApex")
        {
            var catalog = await ApexNativeDiscovery.DiscoverAsync(profile.ExecutablePath, cancellation);
            CheckBuild(expectedHash, catalog.Sha256);
            return ApexNativeHelperGenerator.Plan(catalog, profile.DisplayName);
        }
        if (runtime == "HitmanGlacier")
        {
            if (expectedHash is not null) return GlacierHelperGenerator.Plan(profile.ExecutablePath, profile.DisplayName, expectedHash);
            await using var file = new FileStream(profile.ExecutablePath, FileMode.Open, FileAccess.Read, FileShare.Read,
                65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
            string hash = Convert.ToHexString(await SHA256.HashDataAsync(file, cancellation));
            return GlacierHelperGenerator.Plan(profile.ExecutablePath, profile.DisplayName, hash);
        }
        throw new NotSupportedException("The selected runtime is not a native helper route: " + runtime);
    }

    internal static void CheckBuild(string? expectedHash, string actualHash)
    {
        if (expectedHash is not null && !expectedHash.Equals(actualHash, StringComparison.OrdinalIgnoreCase))
            throw new IOException("The native executable changed during helper discovery. Create its helper again.");
    }
}
