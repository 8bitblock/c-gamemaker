using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using TrainerStudio.App.Services;
using Xunit;

namespace TrainerStudio.AppTests;

public sealed class LoveProjectDiscoveryTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void IndexesRenamedRunnersWithSidecarFusedOrSignedGamePackages(bool fused, bool signed)
    {
        using var fixture = new NativeBinaryRecoveryTests.NativeFixture();
        "LOVE.DLL\0"u8.CopyTo(fixture.Bytes.AsSpan(0x750)); // The selected PE imports the LÖVE runtime.
        string executable = Path.Combine(fixture.Directory, "MyGame.exe");
        byte[] zip = Archive("main.lua", "levels/boss.lua", "images/雪.png", "../outside.lua");
        if (signed)
        {
            int beforeCertificate = fixture.Bytes.Length + zip.Length;
            int padding = (8 - beforeCertificate % 8) % 8;
            fixture.U32(fixture.Directories + 4 * 8, (uint)(beforeCertificate + padding));
            fixture.U32(fixture.Directories + 4 * 8 + 4, 48);
            File.WriteAllBytes(executable, [.. fixture.Bytes, .. zip, .. new byte[padding + 48]]);
        }
        else File.WriteAllBytes(executable, fused ? [.. fixture.Bytes, .. zip] : fixture.Bytes);
        File.WriteAllBytes(Path.ChangeExtension(executable, ".love"), fused ? Archive("other.lua", "conf.lua") : zip);

        var catalog = LoveProjectDiscovery.Read(executable, default)!;
        Assert.Equal("LÖVE", catalog.Engine);
        Assert.Equal(3, catalog.Entries.Count);
        Assert.Equal("levels/boss.lua", Assert.Single(catalog.Find("boss", "Script")).Location);
        Assert.Equal("雪.png", Assert.Single(catalog.Find("", "Resource")).Name);
        Assert.Contains(catalog.Notes, note => note.Contains(fused ? "MyGame.exe" : "MyGame.love"));
    }

    [Fact]
    public void AnAdjacentRuntimeAndZipOverlayDoNotQualifyAnUnrelatedExecutable()
    {
        using var fixture = new NativeBinaryRecoveryTests.NativeFixture();
        File.WriteAllBytes(Path.Combine(fixture.Directory, "love.dll"), fixture.Bytes);
        fixture.Bytes = [.. fixture.Bytes, .. Archive("main.lua")];
        fixture.Save();
        Assert.Null(LoveProjectDiscovery.Read(fixture.Path, default));
    }

    [Fact]
    public void RequiresARootEntrypointWithAMatchingLocalHeaderAndValidDirectoryBounds()
    {
        using var fixture = new NativeBinaryRecoveryTests.NativeFixture();
        "love.dll\0"u8.CopyTo(fixture.Bytes.AsSpan(0x750));
        fixture.Save();
        string sidecar = Path.ChangeExtension(fixture.Path, ".love");
        File.WriteAllBytes(sidecar, Archive("scripts/main.lua"));
        File.WriteAllBytes(Path.Combine(fixture.Directory, "AnotherGame.love"), Archive("main.lua"));
        Assert.Null(LoveProjectDiscovery.Read(fixture.Path, default));
        byte[] zip = Archive("main.lua");
        zip[30] = (byte)'x'; // The local name no longer matches the central entry.
        File.WriteAllBytes(sidecar, zip);
        Assert.Null(LoveProjectDiscovery.Read(fixture.Path, default));
        zip = Archive("main.lua");
        int end = zip.AsSpan().LastIndexOf("PK\u0005\u0006"u8);
        BinaryPrimitives.WriteUInt32LittleEndian(zip.AsSpan(end + 12), uint.MaxValue);
        File.WriteAllBytes(sidecar, zip);
        Assert.Null(LoveProjectDiscovery.Read(fixture.Path, default));
        Assert.Throws<OperationCanceledException>(() => LoveProjectDiscovery.Read(fixture.Path, new CancellationToken(true)));
    }

    private static byte[] Archive(params string[] paths)
    {
        using var output = new MemoryStream();
        using (var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            zip.Comment = "Game archive";
            foreach (string path in paths)
            {
                using var entry = zip.CreateEntry(path).Open();
                entry.Write("test"u8);
            }
        }
        return output.ToArray();
    }
}
