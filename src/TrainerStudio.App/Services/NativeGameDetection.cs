using System.Buffers;
using System.IO;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text;
using TrainerStudio.Core;

namespace TrainerStudio.App.Services;

public enum NativeGameKind { Managed, Native, HitmanGlacier, TheHunterApex, ArmaReforgerEnfusion }

/// <summary>Static identity evidence only. A reviewed hash does not verify live object layouts or game access.</summary>
public sealed record NativeGameIdentity(NativeGameKind Kind, string ExecutablePath, string Sha256,
    NativeArchitecture Architecture, bool VerifiedBuild, IReadOnlyList<string> Evidence);

/// <summary>
/// Identifies supported native game families from PE content without loading a module or accessing a process.
/// Native .NET apphosts require the caller's separate runtimeconfig/managed-assembly check.
/// </summary>
public static class NativeGameDetection
{
    public const int MaximumIdentityScanBytes = 64 * 1024 * 1024;
    private const int ReadBufferBytes = 1024 * 1024;
    private const string HunterReviewedSha256 = "33C8306E52C5541A5B87E4AF576F4149F3DA0C23B36775372EC6C41ADBAB73CA";

    private sealed record Marker(string Text, byte[] Bytes, string? EngineHint = null);
    private static readonly Marker[] Markers =
    [
        CreateMarker("ZHitman5"),
        CreateMarker("ZEntityRef"),
        CreateMarker(".?AVZTypeRegistry@@"),
        CreateMarker("theHunterCotW"),
        CreateMarker("const class CRttiTypeId &__cdecl Rtti_GetTypeId<class CPlayer>(const char *)"),
        CreateMarker("const class CRttiTypeId &__cdecl Rtti_GetTypeId<class CAnimalGroup>(const char *)"),
        CreateMarker("EnfusionBasedGame"),
        CreateMarker("Enfusion.timestamps.v1"),
        CreateMarker(".?AVEnforceScriptContext@enf@@"),
        // Broad engine evidence markers (informational only; do not override NativeGameKind)
        CreateMarker("/Script/CoreUObject", "Unreal Engine"),
        CreateMarker("UnityPlayer", "Unity"),
        CreateMarker("CrySystem", "CryEngine / O3DE"),
        CreateMarker("TESObjectREFR", "Creation Engine"),
        CreateMarker("via.Application", "RE Engine"),
        CreateMarker("Frostbite", "Frostbite"),
        CreateMarker("idTech", "id Tech"),
        CreateMarker("Godot Engine", "Godot")
    ];

    public static NativeGameIdentity Detect(string executablePath, CancellationToken cancellation = default)
    {
        if (RustDiscoveryClient.Enabled) return RustDiscoveryClient.Run<NativeGameIdentity>("native.identity", executablePath, cancellation: cancellation);
        ArgumentException.ThrowIfNullOrWhiteSpace(executablePath);
        cancellation.ThrowIfCancellationRequested();
        string path = Path.GetFullPath(executablePath);
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            ReadBufferBytes, FileOptions.SequentialScan);
        if (stream.Length == 0) throw new InvalidDataException("Game identity inspection requires a non-empty Windows PE file.");
        try
        {
            // PEReader takes a signed 32-bit length. Appended game assets can extend far past the PE headers.
            PEHeaders headers;
            bool managed;
            using (var pe = new PEReader(stream, PEStreamOptions.LeaveOpen, (int)Math.Min(stream.Length, int.MaxValue)))
            {
                headers = pe.PEHeaders;
                managed = pe.HasMetadata;
            }
            if (headers.PEHeader is null)
                throw new InvalidDataException("The selected file is not a Windows PE executable.");
            var architecture = headers.CoffHeader.Machine switch
            {
                Machine.Amd64 => NativeArchitecture.X64,
                Machine.I386 => NativeArchitecture.X86,
                _ => throw new NotSupportedException("Native game helpers currently support Windows x86 and x64 PE files.")
            };
            string hash = HashFile(stream, cancellation);
            if (managed)
                return new(NativeGameKind.Managed, path, hash, architecture, false, ["The PE contains CLR metadata."]);

            var evidence = new List<string>();
            var found = FindMarkers(stream, headers, cancellation, out bool truncated);
            for (int index = 0; index < 9; index++)
                if (found[index] is long offset)
                    evidence.Add($"{Markers[index].Text} at file offset 0x{offset:X} in readable, non-executable PE data.");

            bool hitman = found[0].HasValue && found[1].HasValue && found[2].HasValue;
            bool hunter = found[3].HasValue && found[4].HasValue && found[5].HasValue;
            bool enfusion = found[6].HasValue && found[7].HasValue && found[8].HasValue;
            int familyCount = (hitman ? 1 : 0) + (hunter ? 1 : 0) + (enfusion ? 1 : 0);
            var kind = architecture == NativeArchitecture.X64 && familyCount == 1
                ? hitman ? NativeGameKind.HitmanGlacier : hunter ? NativeGameKind.TheHunterApex : NativeGameKind.ArmaReforgerEnfusion
                : NativeGameKind.Native;
            if (kind == NativeGameKind.Native)
            {
                for (int index = 9; index < Markers.Length; index++)
                    if (found[index] is long hintOffset)
                        evidence.Add($"Detected {Markers[index].EngineHint} marker ({Markers[index].Text}) at file offset 0x{hintOffset:X}.");
            }
            if (truncated) evidence.Add("Identity marker scanning reached the 64 MiB non-executable data limit; detection is partial.");
            if (familyCount > 1) evidence.Add("Conflicting game-family markers were found; no engine-specific helper was selected.");
            else if (kind == NativeGameKind.Native)
                evidence.Add(architecture == NativeArchitecture.X86 && familyCount != 0
                    ? "Engine-specific helpers require an x64 target; this file is x86."
                    : "No supported game-family marker combination matched the scanned PE data.");
            bool reviewed = kind switch
            {
                NativeGameKind.HitmanGlacier => GlacierNativeBuild.IsQualifiedSha256(hash),
                NativeGameKind.TheHunterApex => hash == HunterReviewedSha256,
                NativeGameKind.ArmaReforgerEnfusion => EnfusionNativeBuild.IsQualifiedSha256(hash),
                _ => false
            };
            if (reviewed) evidence.Add("SHA-256 matches a statically qualified executable. Live access is not established by static identity.");
            return new(kind, path, hash, architecture, reviewed, evidence);
        }
        catch (BadImageFormatException error)
        {
            throw new InvalidDataException("The selected file is not a readable Windows PE image.", error);
        }
    }

    private static Marker CreateMarker(string value, string? engineHint = null) => new(value, Encoding.ASCII.GetBytes("\0" + value + "\0"), engineHint);

    internal static string HashFile(FileStream stream, CancellationToken cancellation)
    {
        stream.Position = 0;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = ArrayPool<byte>.Shared.Rent(ReadBufferBytes);
        try
        {
            int count;
            while ((count = stream.Read(buffer, 0, ReadBufferBytes)) != 0)
            {
                cancellation.ThrowIfCancellationRequested();
                hash.AppendData(buffer, 0, count);
            }
            return Convert.ToHexString(hash.GetHashAndReset());
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    private static long?[] FindMarkers(FileStream stream, PEHeaders headers, CancellationToken cancellation, out bool truncated)
    {
        var found = new long?[Markers.Length];
        int remaining = Markers.Length;
        int overlap = Markers.Max(marker => marker.Bytes.Length) - 1;
        var buffer = ArrayPool<byte>.Shared.Rent(ReadBufferBytes + overlap);
        long remainingBudget = MaximumIdentityScanBytes;
        truncated = false;
        try
        {
            foreach (var section in headers.SectionHeaders)
            {
                cancellation.ThrowIfCancellationRequested();
                if (remaining == 0 || remainingBudget == 0) break;
                if (!section.SectionCharacteristics.HasFlag(SectionCharacteristics.MemRead) ||
                    section.SectionCharacteristics.HasFlag(SectionCharacteristics.MemExecute) || section.SizeOfRawData == 0) continue;
                long raw = (uint)section.PointerToRawData, rawSize = (uint)section.SizeOfRawData;
                if (section.VirtualSize < 0 || raw + rawSize > stream.Length)
                    throw new InvalidDataException("A PE data section extends outside the selected file.");
                long length = section.VirtualSize == 0 ? rawSize : Math.Min(rawSize, section.VirtualSize);
                if (length > remainingBudget) truncated = true;
                length = Math.Min(length, remainingBudget);
                remainingBudget -= length;
                stream.Position = raw;
                int carry = 0;
                long consumed = 0;
                while (consumed < length && remaining > 0)
                {
                    cancellation.ThrowIfCancellationRequested();
                    int count = (int)Math.Min(ReadBufferBytes, length - consumed);
                    stream.ReadExactly(buffer.AsSpan(carry, count));
                    var bytes = buffer.AsSpan(0, carry + count);
                    for (int index = 0; index < Markers.Length; index++)
                    {
                        if (found[index] is null && bytes.IndexOf(Markers[index].Bytes) is int position && position >= 0)
                        {
                            found[index] = raw + consumed - carry + position + 1;
                            remaining--;
                        }
                    }
                    consumed += count;
                    carry = Math.Min(overlap, bytes.Length);
                    bytes[^carry..].CopyTo(buffer);
                }
            }
            return found;
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }
}
