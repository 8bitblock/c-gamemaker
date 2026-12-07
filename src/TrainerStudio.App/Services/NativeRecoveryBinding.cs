using System.IO;
using System.Security.Cryptography;
using TrainerStudio.Core;

namespace TrainerStudio.App.Services;

public sealed record NativeModuleBinding(string Path, string Module, string Sha256);

/// <summary>Offline identity and recipe checks; never resolves a live pointer or reads a process.</summary>
public static class NativeRecoveryBinding
{
    public const int MaximumDirectories = 4096;
    public const int MaximumFiles = 100000;
    public const int MaximumDepth = 12;

    public static async Task<NativeModuleBinding> ResolveAsync(string executablePath, NativeBinarySnapshot binary, CancellationToken cancellation = default)
    {
        if (!Path.IsPathFullyQualified(executablePath) || !File.Exists(executablePath)) throw new InvalidOperationException("Choose the selected game's existing executable before creating a native memory draft.");
        if (!Path.GetFileName(binary.Path).Equals(binary.Module, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("The recovered file name differs from its module identity. Open the actual game module.");
        if (!string.Equals(await HashAsync(binary.Path, cancellation), binary.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The recovered binary changed. Open it again before creating a draft.");
        string root = Path.GetDirectoryName(Path.GetFullPath(executablePath))!;
        var candidates = await Task.Run(() => FindMatches(root, binary.Module, cancellation), cancellation);
        if (candidates.Count != 1) throw new InvalidOperationException(candidates.Count == 0
            ? "This binary is not a module in the selected game's folder. It can be inspected and exported, but cannot create this game's memory draft."
            : "Multiple game files have this module name. A unique module is required before creating a memory draft.");
        string match = candidates[0];
        if (!string.Equals(await HashAsync(match, cancellation), binary.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The selected game's module differs from the recovered binary. Open the current game module again.");
        return new(match, binary.Module, binary.Sha256);
    }

    public static async Task<NativeDataTarget> ValidateRecipeAsync(NativeBinarySnapshot binary, TrainerControl draft, bool helper = false, CancellationToken cancellation = default)
    {
        if (draft.Kind is not (ControlKind.Watch or ControlKind.Button) || !Enum.IsDefined(draft.ValueKind) ||
            string.IsNullOrWhiteSpace(draft.Name) || draft.Name.Any(char.IsControl) || draft.Name.Length > 100)
            throw new ArgumentException("Choose a named Watch or Set-value control with a numeric type.");
        var recipe = draft.Recipe;
        if (recipe.Kind is not (AddressKind.ModuleOffset or AddressKind.PointerChain) || recipe.Module != binary.Module || recipe.Address != 0 || recipe.SessionId is not null ||
            recipe.Offset < 0 || recipe.Offset > uint.MaxValue || recipe.PointerOffsets is null || recipe.PointerOffsets.Count > 32)
            throw new ArgumentException("Use a module-relative data address or a manually supplied module-rooted pointer chain.");
        bool chain = recipe.Kind == AddressKind.PointerChain;
        if (chain && recipe.PointerOffsets.Count == 0 || !chain && recipe.PointerOffsets.Count != 0)
            throw new ArgumentException("Pointer chains need 1–32 offsets; direct module addresses do not take pointer offsets.");
        if (draft.Kind == ControlKind.Button)
            _ = ManagedFieldValidation.NormalizeValue(new ManagedFieldRecipe { ValueKind = draft.ValueKind }, draft.Value);
        int width = chain ? binary.Architecture == NativeArchitecture.X64 ? 8 : 4 : draft.ValueKind switch
        {
            ValueKind.Int8 or ValueKind.UInt8 => 1, ValueKind.Int16 or ValueKind.UInt16 => 2,
            ValueKind.Int32 or ValueKind.UInt32 or ValueKind.Float32 => 4, _ => 8
        };
        return await NativeBinaryRecovery.InspectDataTargetAsync(binary, (uint)recipe.Offset, width,
            requireWritable: !chain && (helper || draft.Kind == ControlKind.Button), cancellation);
    }

    private static List<string> FindMatches(string root, string module, CancellationToken cancellation)
    {
        var matches = new List<string>(); var pending = new Stack<(string Path, int Depth)>(); pending.Push((root, 0));
        int directories = 0, files = 0;
        while (pending.TryPop(out var directory))
        {
            cancellation.ThrowIfCancellationRequested();
            if (++directories > MaximumDirectories || directory.Depth > MaximumDepth) throw new InvalidOperationException("The game-folder inventory exceeds its bounds. Module uniqueness could not be established.");
            if ((File.GetAttributes(directory.Path) & FileAttributes.ReparsePoint) != 0) continue;
            foreach (string path in Directory.EnumerateFileSystemEntries(directory.Path))
            {
                cancellation.ThrowIfCancellationRequested();
                var attributes = File.GetAttributes(path);
                if ((attributes & FileAttributes.ReparsePoint) != 0) continue;
                if ((attributes & FileAttributes.Directory) != 0)
                {
                    if (directory.Depth >= MaximumDepth || directories + pending.Count >= MaximumDirectories)
                        throw new InvalidOperationException("The game-folder inventory exceeds its directory/depth bounds. Module uniqueness could not be established.");
                    pending.Push((path, directory.Depth + 1)); continue;
                }
                if (++files > MaximumFiles) throw new InvalidOperationException("The game-folder inventory exceeds its file limit. Module uniqueness could not be established.");
                if (Path.GetFileName(path).Equals(module, StringComparison.OrdinalIgnoreCase)) matches.Add(Path.GetFullPath(path));
            }
        }
        return matches;
    }

    private static async Task<string> HashAsync(string path, CancellationToken cancellation)
    {
        if (!Path.IsPathFullyQualified(path)) throw new InvalidOperationException("Native module binding requires an absolute binary path.");
        var info = new FileInfo(path);
        if (!info.Exists || (info.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0 || info.Length > NativeBinaryRecovery.MaximumFileBytes)
            throw new InvalidOperationException("Native module binding requires a regular file within the recovery size limit.");
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (file.Length > NativeBinaryRecovery.MaximumFileBytes) throw new InvalidOperationException("The binary exceeds the native recovery size limit.");
        return Convert.ToHexString(await SHA256.HashDataAsync(file, cancellation));
    }
}
