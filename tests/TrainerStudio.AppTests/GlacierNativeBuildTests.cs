using TrainerStudio.Core;
using Xunit;

namespace TrainerStudio.AppTests;

public sealed class GlacierNativeBuildTests
{
    [Theory]
    [InlineData(GlacierNativeBuild.Sha256)]
    [InlineData(GlacierNativeBuild.UpdatedSha256)]
    public void BothExplicitlyQualifiedImagesUseTheGlacierProvider(string hash)
    {
        Assert.True(GlacierNativeBuild.IsQualifiedSha256(hash));
        Assert.True(GlacierNativeBuild.IsQualifiedSha256(hash.ToLowerInvariant()));
        GlacierNativeBuild.Validate("hitman3.EXE", hash.ToLowerInvariant());
        Assert.Equal(NativeGameRuntimeKind.Glacier, NativeGameRuntimeBuild.Validate("hitman3.EXE", hash.ToLowerInvariant()));
        Assert.Throws<NotSupportedException>(() => NativeGameRuntimeBuild.Validate(ApexNativeBuild.Module, hash));
        Assert.Throws<NotSupportedException>(() => GlacierNativeBuild.Validate("renamed.exe", hash));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("0A337C7979A48B1C2D2E4CF7E80A63BF634C527B6BD301DFE46DB8BB7F977B53")]
    [InlineData(ApexNativeBuild.Sha256)]
    public void QualificationRejectsUnknownOrOtherGameHashes(string? hash)
    {
        Assert.False(GlacierNativeBuild.IsQualifiedSha256(hash));
        Assert.Throws<NotSupportedException>(() => GlacierNativeBuild.Validate(GlacierNativeBuild.Module, hash!));
        Assert.Throws<NotSupportedException>(() => NativeGameRuntimeBuild.Validate(GlacierNativeBuild.Module, hash!));
    }
}
