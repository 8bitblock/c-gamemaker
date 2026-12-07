using System.IO;
using System.Security.Cryptography;

namespace TrainerStudio.App.Services;

/// <summary>Maps a recovered type to an identical module from the selected game's catalog.</summary>
public static class RecoveryHelperBinding
{
    public static async Task<ManagedCatalogAssembly> ResolveAsync(RecoveryAssembly assembly, RecoveryType type,
        ManagedGameCatalog gameCatalog, CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(assembly); ArgumentNullException.ThrowIfNull(type); ArgumentNullException.ThrowIfNull(gameCatalog);
        if (!assembly.Types.Any(candidate => candidate.MetadataToken == type.MetadataToken && candidate.FullName == type.FullName))
            throw new InvalidOperationException("The selected type does not belong to the recovered assembly. Select it again.");
        if (!Path.GetFileName(assembly.Path).Equals(assembly.Module, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The recovered file name does not match its module identity. Open the actual game module.");
        if (!string.Equals(await HashAsync(assembly.Path, cancellation), assembly.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The recovered assembly changed. Open it again before creating a helper.");
        var matches = gameCatalog.Assemblies.Where(candidate => candidate.Module.Equals(assembly.Module, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (matches.Length != 1)
            throw new InvalidOperationException(matches.Length == 0
                ? "This assembly is not a module in the selected game's discovered catalog. Its recovered code can be viewed or exported, but cannot create this game's live helper."
                : "This game has multiple modules with that name. A unique game module is required before creating a helper.");
        var match = matches[0];
        if (!Path.GetFileName(match.Path).Equals(match.Module, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(await HashAsync(match.Path, cancellation), assembly.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The selected game's module differs from the recovered assembly. Recover the current game module before creating a helper.");
        return match;
    }

    private static async Task<string> HashAsync(string path, CancellationToken cancellation)
    {
        if (!Path.IsPathFullyQualified(path)) throw new InvalidOperationException("Recovery binding requires an absolute assembly path.");
        var information = new FileInfo(path);
        if (!information.Exists || (information.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0 || information.Length > ManagedAssemblyRecovery.MaximumFileBytes)
            throw new InvalidOperationException("Recovery binding requires a regular local assembly file no larger than 256 MB.");
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (file.Length > ManagedAssemblyRecovery.MaximumFileBytes) throw new InvalidOperationException("The assembly exceeds the 256 MB recovery limit.");
        return Convert.ToHexString(await SHA256.HashDataAsync(file, cancellation));
    }
}
