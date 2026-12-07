using System.IO;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using TrainerStudio.Core;

namespace TrainerStudio.App.Services;

public sealed record ApexNativeType(string Name, uint DiagnosticStringRva);
public sealed record ApexNativeCatalog(string ExecutablePath, string Module, string Sha256, uint ImageSize,
    IReadOnlyList<ApexNativeType> TypeNames, IReadOnlyList<string> Notes);

/// <summary>Static qualification for the native theHunter provider. Never loads game code into this process.</summary>
public static partial class ApexNativeDiscovery
{
    public static Task<ApexNativeCatalog> DiscoverAsync(string executablePath, CancellationToken cancellation = default) => Task.Run(async () =>
    {
        if (RustDiscoveryClient.Enabled) return await RustDiscoveryClient.RunAsync<ApexNativeCatalog>("native.apex", executablePath, cancellation: cancellation);
        ArgumentException.ThrowIfNullOrWhiteSpace(executablePath);
        string path = Path.GetFullPath(executablePath);
        if (!Path.GetFileName(path).Equals(ApexNativeBuild.Module, StringComparison.OrdinalIgnoreCase))
            throw new NotSupportedException("Select the installed theHunterCotW_F.exe to create its native helper.");
        cancellation.ThrowIfCancellationRequested();
        await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            bufferSize: 64 * 1024, options: FileOptions.Asynchronous | FileOptions.SequentialScan);
        long length = input.Length;
        if (length is < 256 or > NativeBinaryRecovery.MaximumFileBytes)
            throw new InvalidDataException("The theHunter executable is outside the supported native image size.");
        byte[] bytes = new byte[checked((int)length)];
        await input.ReadExactlyAsync(bytes.AsMemory(), cancellation);
        string hash = Convert.ToHexString(SHA256.HashData(bytes));
        if (!hash.Equals(ApexNativeBuild.Sha256, StringComparison.Ordinal))
            throw new NotSupportedException("This theHunter build has not been qualified for automatic native fields. " +
                "The supported Steam build is " + ApexNativeBuild.SteamBuild + ". Use verified custom memory recipes until the new executable layout is qualified; accepting an update cannot reuse old offsets.");
        using var pe = new PEReader(new MemoryStream(bytes, writable: false));
        var header = pe.PEHeaders.PEHeader ?? throw new InvalidDataException("A native PE image is required.");
        if (pe.PEHeaders.CoffHeader.Machine != Machine.Amd64 || pe.PEHeaders.CorHeader is not null ||
            header.Magic != PEMagic.PE32Plus || header.SizeOfImage != ApexNativeBuild.ImageSize)
            throw new InvalidDataException("The theHunter provider requires the qualified native x64 image.");
        foreach (var anchor in ApexNativeBuild.CodeAnchors.Concat(ApexNativeBuild.WriteCodeAnchors))
        {
            cancellation.ThrowIfCancellationRequested();
            byte[] expected = Convert.FromHexString(anchor.BytesHex);
            if (!pe.GetSectionData((int)anchor.Rva).GetContent(0, expected.Length).AsSpan().SequenceEqual(expected))
                throw new InvalidDataException("The theHunter native mapping's instruction evidence does not match: " + anchor.Evidence);
        }
        var names = new List<ApexNativeType>();
        foreach (var section in pe.PEHeaders.SectionHeaders.Where(section =>
            (section.SectionCharacteristics & SectionCharacteristics.MemRead) != 0 &&
            (section.SectionCharacteristics & SectionCharacteristics.MemExecute) == 0 && section.SizeOfRawData > 0))
        {
            cancellation.ThrowIfCancellationRequested();
            string text = Encoding.Latin1.GetString(bytes, section.PointerToRawData, section.SizeOfRawData);
            foreach (Match match in TypeDiagnostic().Matches(text))
            {
                cancellation.ThrowIfCancellationRequested();
                if (names.Count >= 4096) throw new InvalidDataException("The native type-name catalog exceeds its qualification limit.");
                names.Add(new(match.Groups[1].Value, checked((uint)section.VirtualAddress + (uint)match.Index)));
            }
        }
        return new ApexNativeCatalog(path, Path.GetFileName(path), hash, (uint)header.SizeOfImage,
            names.DistinctBy(type => type.Name).OrderBy(type => type.Name, StringComparer.Ordinal).ToArray(),
            ["Nine read-only local-player values are mapped from this executable's resolver, HUD, getters and vtables.",
             "Native mappings are qualified by static instruction evidence and owned-memory tests; this installed game's live acceptance remains pending.",
             "Custom RTTI diagnostic names are included as evidence only. They do not expose arbitrary game methods or establish additional field layouts.",
             "Player values are read through the memory broker with no injected runtime. Enter a reserve before reading; scene transitions can make the player unavailable.",
             "Position values are the character location used by the HUD's positional wind query; coordinate units and origin have not been qualified.",
             "HealTo and RestoreHealth use Trainer Studio's owned native runtime and the qualified CCharacter setter during the local character's update. Only healing a living player within current engine bounds is supported; damage, revival, maximum-health changes, position writes, money and progression are excluded.",
             "Healing changes one qualified shared vtable slot for the process lifetime, preserves the original update, and needs enabled writes. No external SDK, mod loader or game-file changes are needed."]);
    }, cancellation);

    [GeneratedRegex(@"const class CRttiTypeId &__cdecl Rtti_GetTypeId<class ([A-Za-z_][A-Za-z0-9_:]{0,200})>\(const char \*\)", RegexOptions.CultureInvariant)]
    private static partial Regex TypeDiagnostic();
}
