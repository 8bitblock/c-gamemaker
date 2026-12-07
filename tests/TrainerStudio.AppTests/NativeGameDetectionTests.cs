using System.IO;
using System.Security.Cryptography;
using System.Text;
using TrainerStudio.App.Services;
using Xunit;

namespace TrainerStudio.AppTests;

public sealed class NativeGameDetectionTests
{
    private const string HitmanMarkers = "\0ZHitman5\0ZEntityRef\0.?AVZTypeRegistry@@\0";
    private const string HunterMarkers = "\0theHunterCotW\0const class CRttiTypeId &__cdecl Rtti_GetTypeId<class CPlayer>(const char *)\0const class CRttiTypeId &__cdecl Rtti_GetTypeId<class CAnimalGroup>(const char *)\0";
    private const string EnfusionMarkers = "\0EnfusionBasedGame\0Enfusion.timestamps.v1\0.?AVEnforceScriptContext@enf@@\0";

    [Theory]
    [InlineData(HitmanMarkers, NativeGameKind.HitmanGlacier)]
    [InlineData(HunterMarkers, NativeGameKind.TheHunterApex)]
    [InlineData(EnfusionMarkers, NativeGameKind.ArmaReforgerEnfusion)]
    public void ContentIdentifiesRenamedNativeGamesWithoutClaimingReviewedBuild(string markers, NativeGameKind kind)
    {
        using var fixture = new NativeBinaryRecoveryTests.NativeFixture();
        Encoding.ASCII.GetBytes(markers).CopyTo(fixture.Bytes, 0x900);
        var identity = NativeGameDetection.Detect(Save(fixture, "renamed.exe"));
        Assert.Equal(kind, identity.Kind);
        Assert.Equal(NativeArchitecture.X64, identity.Architecture);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(fixture.Bytes)), identity.Sha256);
        Assert.False(identity.VerifiedBuild);
        Assert.Equal(3, identity.Evidence.Count);
    }

    [Theory]
    [InlineData("HITMAN3.exe")]
    [InlineData("theHunterCotW_F.exe")]
    [InlineData("ArmaReforgerSteam.exe")]
    public void FamiliarFilenameDoesNotTurnAnUnrelatedPeIntoASupportedGame(string name)
    {
        using var fixture = new NativeBinaryRecoveryTests.NativeFixture();
        var identity = NativeGameDetection.Detect(Save(fixture, name));
        Assert.Equal(NativeGameKind.Native, identity.Kind);
        Assert.False(identity.VerifiedBuild);
    }

    [Fact]
    public void MarkerFragmentsCodeAndOverlayDoNotSupplyEngineIdentity()
    {
        using var fixture = new NativeBinaryRecoveryTests.NativeFixture();
        Encoding.ASCII.GetBytes("\0FakeZHitman5\0ZEntityRef\0.?AVZTypeRegistry@@\0").CopyTo(fixture.Bytes, 0x900);
        Encoding.ASCII.GetBytes(HitmanMarkers).CopyTo(fixture.Bytes, 0x480);
        fixture.Bytes = [.. fixture.Bytes, .. Encoding.ASCII.GetBytes(HitmanMarkers)];
        Assert.Equal(NativeGameKind.Native, NativeGameDetection.Detect(Save(fixture)).Kind);
    }

    [Theory]
    [InlineData(HitmanMarkers + HunterMarkers)]
    [InlineData(HitmanMarkers + EnfusionMarkers)]
    [InlineData(HunterMarkers + EnfusionMarkers)]
    public void ConflictingEngineMarkersRemainGenericNative(string markers)
    {
        using var fixture = new NativeBinaryRecoveryTests.NativeFixture();
        Encoding.ASCII.GetBytes(markers).CopyTo(fixture.Bytes, 0x900);
        var identity = NativeGameDetection.Detect(Save(fixture));
        Assert.Equal(NativeGameKind.Native, identity.Kind);
        Assert.Contains(identity.Evidence, evidence => evidence.Contains("Conflicting"));
    }

    [Fact]
    public void X86MarkersDoNotSelectX64EngineBindings()
    {
        using var fixture = new NativeBinaryRecoveryTests.NativeFixture(x64: false);
        Encoding.ASCII.GetBytes(HitmanMarkers).CopyTo(fixture.Bytes, 0x900);
        var identity = NativeGameDetection.Detect(Save(fixture));
        Assert.Equal(NativeGameKind.Native, identity.Kind);
        Assert.Equal(NativeArchitecture.X86, identity.Architecture);
    }

    [Fact]
    public void DetectionFindsLateMarkersAcrossReadBoundaryWithoutTheRecoveryStringCap()
    {
        using var fixture = new NativeBinaryRecoveryTests.NativeFixture();
        const int sectionOffset = 0x1000, sectionLength = 0x100200;
        fixture.Bytes = [.. fixture.Bytes, .. new byte[sectionOffset + sectionLength - fixture.Bytes.Length]];
        int header = fixture.Sections + 40;
        fixture.U32(header + 8, sectionLength);
        fixture.U32(header + 12, 0x5000);
        fixture.U32(header + 16, sectionLength);
        fixture.U32(header + 20, sectionOffset);
        fixture.U32(0x98 + 56, 0x106000);
        for (int index = 0; index < 25000; index++) Encoding.ASCII.GetBytes("unrelated\0").CopyTo(fixture.Bytes, sectionOffset + index * 10);
        Encoding.ASCII.GetBytes(HitmanMarkers).CopyTo(fixture.Bytes, sectionOffset + 0x100000 - 5);
        var identity = NativeGameDetection.Detect(Save(fixture));
        Assert.Equal(NativeGameKind.HitmanGlacier, identity.Kind);
    }

    [Fact]
    public void ManagedAssemblyIsRecognizedFromMetadata()
    {
        var identity = NativeGameDetection.Detect(typeof(NativeGameDetection).Assembly.Location);
        Assert.Equal(NativeGameKind.Managed, identity.Kind);
        Assert.False(identity.VerifiedBuild);
    }

    [Fact]
    public void CancellationAndInvalidSectionBoundsAreReported()
    {
        using var fixture = new NativeBinaryRecoveryTests.NativeFixture();
        string path = Save(fixture);
        Assert.Throws<OperationCanceledException>(() => NativeGameDetection.Detect(path, new CancellationToken(canceled: true)));
        fixture.U32(fixture.Sections + 40 + 20, uint.MaxValue);
        Assert.Throws<InvalidDataException>(() => NativeGameDetection.Detect(Save(fixture)));
    }

    private static string Save(NativeBinaryRecoveryTests.NativeFixture fixture, string name = "native.exe")
    {
        string path = Path.Combine(fixture.Directory, name);
        File.WriteAllBytes(path, fixture.Bytes);
        return path;
    }
}
