using System.Buffers.Binary;
using System.IO;
using System.Text;
using TrainerStudio.App.Services;
using Xunit;

namespace TrainerStudio.AppTests;

public sealed class GodotProjectDiscoveryTests
{
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void ReadsPackDirectoriesAndKeepsRemapEvidence(int format)
    {
        using var fixture = new NativeBinaryRecoveryTests.NativeFixture();
        string pack = format == 2 ? fixture.Path + ".pck" : Path.ChangeExtension(fixture.Path, ".pck");
        File.WriteAllBytes(pack, Pack(format,
            [("res://levels/雪.tscn", 0), ("actors/Hero.gd.remap", 0), ("actors/Hero.gdc", 1),
             ("sprites/Hero.png.import", 0), (".godot/imported/hash.ctex", 0), (".import/hash.stex", 0)]));

        var catalog = GodotProjectDiscovery.Read(fixture.Path, default)!;
        Assert.Equal("Godot", catalog.Engine);
        Assert.Equal(4, catalog.Entries.Count);
        Assert.Contains(catalog.Entries, item => item.Kind == "Scene" && item.Name == "雪.tscn" && item.Location == "res://levels/雪.tscn");
        Assert.Contains(catalog.Entries, item => item.Kind == "Script" && item.Name == "Hero.gd" && item.Location == "res://actors/Hero.gd.remap");
        Assert.Contains(catalog.Entries, item => item.Kind == "Script" && item.Name == "Hero.gdc");
        Assert.Contains(catalog.Entries, item => item.Kind == "Resource" && item.Name == "Hero.png");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EmbeddedPackWinsOverSidecarIncludingWhenASignatureFollowsThePeSection(bool useSection)
    {
        using var fixture = new NativeBinaryRecoveryTests.NativeFixture();
        File.WriteAllBytes(Path.ChangeExtension(fixture.Path, ".pck"), Pack(1, [("Other.gdc", 0)]));
        byte[] pack = Pack(3, [("Gameplay.tscn", 0)]);
        byte[] footer = new byte[12];
        BinaryPrimitives.WriteUInt64LittleEndian(footer, (ulong)pack.Length);
        "GDPC"u8.CopyTo(footer.AsSpan(8));
        uint start = (uint)fixture.Bytes.Length;
        if (useSection)
        {
            fixture.U16(0x86, 5);
            fixture.Section(4, "pck", 0x5000, 8, start, (uint)(3 + pack.Length + 12), 0x40000000);
            fixture.U32(0x98 + 56, 0x6000);
        }
        fixture.Bytes = [.. fixture.Bytes, 0, 0, 0, .. pack, .. footer, .. (useSection ? new byte[64] : Array.Empty<byte>())];
        fixture.Save();

        var catalog = GodotProjectDiscovery.Read(fixture.Path, default)!;
        Assert.Equal("Gameplay.tscn", Assert.Single(catalog.Entries).Name);
    }

    [Fact]
    public void GroupsShadersAndIncludesWithoutChangingExistingResourceKinds()
    {
        using var fixture = new NativeBinaryRecoveryTests.NativeFixture();
        File.WriteAllBytes(Path.ChangeExtension(fixture.Path, ".pck"), Pack(3,
            [("shaders/outline.gdshader.remap", 0), ("shaders/legacy.shader", 0),
             ("shaders/common.gdshaderinc", 0), ("sprites/player.png.import", 0), ("levels/start.tscn", 0)]));

        var catalog = GodotProjectDiscovery.Read(fixture.Path, default)!;

        Assert.Equal(5, catalog.Entries.Count);
        Assert.Equal("Scene", catalog.Entries[0].Kind);
        Assert.Contains(catalog.Entries, item => item.Kind == "Shader" && item.Name == "outline.gdshader" &&
            item.Location == "res://shaders/outline.gdshader.remap");
        Assert.Contains(catalog.Entries, item => item.Kind == "Shader" && item.Name == "legacy.shader");
        Assert.Contains(catalog.Entries, item => item.Kind == "ShaderInclude" && item.Name == "common.gdshaderinc");
        Assert.Contains(catalog.Entries, item => item.Kind == "Resource" && item.Name == "player.png");
    }

    [Fact]
    public void InvalidPathsBoundsAndRemovedFilesAreExcludedWithoutOpeningAssets()
    {
        using var fixture = new NativeBinaryRecoveryTests.NativeFixture();
        var data = Pack(3, [("../secret.gd", 0), ("C:/elsewhere.gd", 0), ("res://scripts/A.gd", 0),
            ("scripts/A.gd", 2), ("Fighters.gd", 0), ("Gone.gd", 0)]);
        // A real entry with a corrupt address, followed by no other record.
        BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(data.Length - 36), ulong.MaxValue);
        File.WriteAllBytes(Path.ChangeExtension(fixture.Path, ".pck"), data);

        var catalog = GodotProjectDiscovery.Read(fixture.Path, default)!;
        Assert.Equal("Fighters.gd", Assert.Single(catalog.Entries).Name);
        Assert.Contains(catalog.Notes, note => note.Contains("Skipped 3"));
    }

    [Fact]
    public void EncryptedUnknownAndTruncatedPacksLeaveTheGeneralHelperUsable()
    {
        using var fixture = new NativeBinaryRecoveryTests.NativeFixture();
        string path = Path.ChangeExtension(fixture.Path, ".pck");
        var data = Pack(2, [("secret.gd", 0)]);
        data[20] = 1;
        File.WriteAllBytes(path, data);
        var catalog = GodotProjectDiscovery.Read(fixture.Path, default)!;
        Assert.Empty(catalog.Entries);
        Assert.Contains(catalog.Notes, note => note.Contains("encrypted"));

        data[4] = 8;
        File.WriteAllBytes(path, data);
        Assert.Contains(GodotProjectDiscovery.Read(fixture.Path, default)!.Notes, note => note.Contains("unsupported"));
        data = Pack(3, [("invalid.gd", 0)]);
        BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(32), ulong.MaxValue);
        File.WriteAllBytes(path, data);
        Assert.Contains(GodotProjectDiscovery.Read(fixture.Path, default)!.Notes, note => note.Contains("outside the pack"));

        data = Pack(2, [("invalid.gd", 0)]);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(100), uint.MaxValue);
        File.WriteAllBytes(path, data);
        Assert.Contains(GodotProjectDiscovery.Read(fixture.Path, default)!.Notes, note => note.Contains("outside the pack"));
    }

    [Fact]
    public void IgnoresNeighboringPacksAndUnrelatedPackFormatsAndHonorsCancellation()
    {
        using var fixture = new NativeBinaryRecoveryTests.NativeFixture();
        File.WriteAllBytes(Path.Combine(fixture.Directory, "other.pck"), Pack(1, [("Scene.tscn", 0)]));
        File.WriteAllText(Path.ChangeExtension(fixture.Path, ".pck"), "AKPK unrelated archive with a .pck extension");
        Assert.Null(GodotProjectDiscovery.Read(fixture.Path, default));
        Assert.Throws<OperationCanceledException>(() => GodotProjectDiscovery.Read(fixture.Path, new CancellationToken(true)));
    }

    private static byte[] Pack(int format, (string Name, uint Flags)[] files)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
        writer.Write("GDPC"u8);
        writer.Write(format);
        writer.Write(format == 1 ? 3 : 4); writer.Write(5); writer.Write(1);
        if (format >= 2)
        {
            writer.Write(2); // Relative file base.
            writer.Write(format >= 3 ? 104UL : 0UL);
            if (format >= 3) writer.Write(108UL); // V3/V4 store file data before the directory.
        }
        writer.Write(new byte[64]);
        if (format >= 3) writer.Write(new byte[4]);
        writer.Write(files.Length);
        var addresses = new List<long>();
        foreach (var (name, flags) in files)
        {
            var bytes = Encoding.UTF8.GetBytes(name);
            int padding = (4 - bytes.Length % 4) % 4;
            writer.Write(bytes.Length + padding);
            writer.Write(bytes);
            writer.Write(new byte[padding]);
            addresses.Add(stream.Position);
            writer.Write(0UL); writer.Write(1UL); writer.Write(new byte[16]);
            if (format >= 2) writer.Write(flags);
        }
        if (format <= 2)
        {
            ulong dataOffset = (ulong)stream.Position;
            writer.Write((byte)42);
            if (format == 1)
                foreach (long address in addresses) { stream.Position = address; writer.Write(dataOffset); }
            else { stream.Position = 24; writer.Write(dataOffset); }
        }
        return stream.ToArray();
    }
}
