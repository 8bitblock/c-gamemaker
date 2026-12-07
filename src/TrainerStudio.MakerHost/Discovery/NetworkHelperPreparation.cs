using System.IO;
using TrainerStudio.App.Services;
using TrainerStudio.Core;
using TrainerStudio.Scripting;

namespace TrainerStudio.MakerHost;

public sealed partial class MakerRuntime
{
    private readonly SemaphoreSlim networkPreparationGate = new(1, 1);
    private sealed record NetworkInputCheck(string Stamp, bool Changed);
    private NetworkInputCheck? checkedNetworkInputs;
    private int networkRefreshId;

    private static bool HasNetworkHelper(GameProfile profile) => profile.Files.Any(dll =>
        dll.RelativePath.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) && profile.Files.Any(file =>
            ProjectFileStore.Normalize(file.RelativePath).Equals($"helpers/{dll.Sha256}/members.json", StringComparison.OrdinalIgnoreCase)));

    private async Task<GameProfile?> PrepareNetworkHelperAsync(GameProfile profile, string code, bool upgradeLegacy = false)
    {
        if (ScriptAssetResolvers.ActiveHelperReferences(code).Length != 0) return null;
        string runtime = OneClickHelperService.DetectRuntime(profile.ExecutablePath);
        if (runtime is not ("UnityMono" or "UnityIl2Cpp"))
        {
            if (runtime != "Clr" || !Path.GetFileName(profile.ExecutablePath).Equals("Terraria.exe", StringComparison.OrdinalIgnoreCase)) return null;
            try { HelperRuntimeLaunch.VerifyClrFrameworkTarget(profile.ExecutablePath); }
            catch (InvalidOperationException) { return null; }
        }
        await networkPreparationGate.WaitAsync();
        try
        {
            var current = await ProjectAsync(profile.Id);
            if (!current.ExecutablePath.Equals(profile.ExecutablePath, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("The project executable changed. Refresh Network methods.");
            if (HasNetworkHelper(current))
            {
                if (!current.Files.Any(f => f.IncludeInNextBuild && !f.BuilderOnly &&
                    f.RelativePath.StartsWith("helpers/", StringComparison.OrdinalIgnoreCase) &&
                    f.RelativePath.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))) return null;
                var previous = await OneClickHelperService.GetCurrentAsync(current.Id, store.Root);
                bool changed = previous != null && await GameInputsChangedAsync(current, previous);
                if (!changed && (!upgradeLegacy || previous?.ReadableNames == true)) return HasNetworkHelper(profile) ? null : current;
            }
            var generated = await PrepareHelperAsync(new MakerHelperRequest(profile.Id, Guid.NewGuid(), ReadableNames: true), assetsOnly: true);
            return generated.Profile ?? throw new InvalidOperationException("Network binding generation was cancelled.");
        }
        finally { networkPreparationGate.Release(); }
    }

    // A game update can add an overload, or keep a signature while changing the runtime module hash.
    // Compare the generator's game inputs once per file revision. Existing script pins still select their original helper.
    private async Task<bool> GameInputsChangedAsync(GameProfile profile, GameHelperManifest helper)
    {
        string gameDirectory = Path.GetDirectoryName(Path.GetFullPath(profile.ExecutablePath))! + Path.DirectorySeparatorChar;
        bool InGame(HelperInputFile input) => Path.GetFullPath(input.Path).StartsWith(gameDirectory, StringComparison.OrdinalIgnoreCase);
        var before = helper.Inputs.Where(InGame).ToArray();
        var files = before.Select(input => input.Path).Concat(ManagedGameDiscovery.InputFiles(profile.ExecutablePath))
            .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase);
        string stamp = Volatile.Read(ref networkRefreshId) + "\n" + helper.InputHash + "\n" + string.Join("\n", files.Select(FileStamp));
        var cached = Volatile.Read(ref checkedNetworkInputs);
        if (cached?.Stamp == stamp) return cached.Changed;
        var inputs = await OneClickHelperService.FingerprintInputsAsync(profile.ExecutablePath);
        var check = new NetworkInputCheck(stamp, !before.SequenceEqual(inputs.Where(InGame)));
        Volatile.Write(ref checkedNetworkInputs, check);
        return check.Changed;
    }
}
