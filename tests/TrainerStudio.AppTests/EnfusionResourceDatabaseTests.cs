using System.Buffers.Binary;
using System.IO;
using System.Text;
using TrainerStudio.Core;
using Xunit;

namespace TrainerStudio.AppTests;

public sealed class EnfusionResourceDatabaseTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("trainer-enfusion-rdb-").FullName;
    private string Executable => Path.Combine(root, "ArmaReforgerSteam.exe");
    public void Dispose() => Directory.Delete(root, true);

    [Fact]
    public void ReadsCanonicalResourceNamesAndKeepsAddonProvenance()
    {
        const string path = "Prefabs/Weapons/Rifles/M16/Rifle_M16A2.et";
        const ulong guid = 0x3E413771E1834D2F;
        Database("data", (5, "", 0), (4, "scripts/unregistered.c", 0), (7, "Prefabs/Weapons", 2),
            (6, path, guid), (22, "Language/localization.st", 0xF123UL), (6, "unknown.et", 0));
        Database("rally", (6, path, guid));
        var catalog = EnfusionResourceDatabase.ReadInstall(Executable);
        Assert.Empty(catalog.Warnings);
        Assert.Equal(3, catalog.Resources.Count);
        var rifle = catalog.Resources[0];
        Assert.Equal("data", rifle.Addon);
        Assert.Equal("Rifle_M16A2", rifle.Name);
        Assert.Equal("Prefabs/Weapons/Rifles/M16", rifle.Category);
        Assert.Equal("3E413771E1834D2F", rifle.Guid);
        Assert.Equal("{3E413771E1834D2F}" + path, rifle.ResourceName);
        Assert.True(rifle.IsItem);
        Assert.False(catalog.Resources[1].IsItem);
        Assert.Equal("000000000000F123", catalog.Resources[1].Guid);
        Assert.Equal("rally", catalog.Resources[2].Addon);
        Assert.Equal(rifle.ResourceName, catalog.Resources[2].ResourceName);
    }

    [Theory]
    [InlineData("prefabs/ITEMS/Medicine/Bandage.et", true)]
    [InlineData("Prefabs/Characters/HEADgear/Helmet.ET", true)]
    [InlineData("Prefabs/Characters/HeadGearExtra/Helmet.et", false)]
    [InlineData("Prefabs/Weapons/Textures/rifle.edds", false)]
    [InlineData("Prefabs/Characters/Factions/Character_US.et", false)]
    public void ClassifiesPrefabPathsWithoutClaimingEveryAssetIsAnItem(string path, bool isItem)
    {
        var entry = Assert.Single(EnfusionResourceDatabase.Read(Database("data", (6, path, 1))));
        Assert.Equal(isItem, entry.IsItem);
    }

    [Theory]
    [InlineData("version")]
    [InlineData("form-size")]
    [InlineData("row-count")]
    [InlineData("tag-count")]
    [InlineData("truncated")]
    [InlineData("trailing")]
    [InlineData("string-length")]
    [InlineData("unterminated")]
    [InlineData("encoding")]
    [InlineData("flags")]
    [InlineData("traversal")]
    public void RejectsAnEntireMalformedAddonAndReturnsValidPeers(string problem)
    {
        Database("data", (6, "Prefabs/Items/Compass.et", 17));
        const string name = "Prefabs/Items/Second.et";
        string broken = Database("other", (6, "first.et", 1), (6, name, 2));
        byte[] bytes = File.ReadAllBytes(broken);
        int path = bytes.AsSpan().IndexOf(Encoding.UTF8.GetBytes(name));
        switch (problem)
        {
            case "version": bytes[12]++; break;
            case "form-size": bytes[7]++; break;
            case "row-count": BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(36), uint.MaxValue); break;
            case "tag-count": BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(24), uint.MaxValue); break;
            case "truncated":
                Array.Resize(ref bytes, bytes.Length - 3);
                BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(4), bytes.Length - 8);
                BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(16), bytes.Length);
                break;
            case "trailing": BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(36), 1); break;
            case "string-length": BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(path - 4), uint.MaxValue); break;
            case "unterminated": bytes[path + name.Length] = 65; break;
            case "encoding": bytes[path] = 255; break;
            case "flags": bytes[path + name.Length + 1] = 17; break;
            case "traversal": "../"u8.CopyTo(bytes.AsSpan(path)); break;
        }
        File.WriteAllBytes(broken, bytes);
        Assert.Throws<InvalidDataException>(() => EnfusionResourceDatabase.Read(broken));
        var result = EnfusionResourceDatabase.ReadInstall(Executable);
        Assert.Equal("Compass", Assert.Single(result.Resources).Name);
        Assert.Contains("other/resourceDatabase.rdb", Assert.Single(result.Warnings));
    }

    [Fact]
    public void ReportsMissingDatabaseAndHonorsCancellation()
    {
        Assert.NotEmpty(EnfusionResourceDatabase.ReadInstall(Executable).Warnings);
        Database("data", (6, "valid.et", 1));
        Directory.CreateDirectory(Path.Combine(root, "addons", "missing"));
        var result = EnfusionResourceDatabase.ReadInstall(Executable);
        Assert.Single(result.Resources);
        Assert.Contains("missing/resourceDatabase.rdb", Assert.Single(result.Warnings));
        Assert.Throws<OperationCanceledException>(() => EnfusionResourceDatabase.ReadInstall(Executable, new CancellationToken(true)));
    }

    private string Database(string addon, params (ushort Flags, string Path, ulong Guid)[] records)
    {
        string directory = Directory.CreateDirectory(Path.Combine(root, "addons", addon)).FullName;
        using var output = new MemoryStream();
        using var writer = new BinaryWriter(output, Encoding.UTF8, true);
        writer.Write("FORM"u8); writer.Write(0); writer.Write("RDBC"u8); writer.Write(7); writer.Write(0L);
        writer.Write(1); writer.Write(4); writer.Write("tag\0"u8);
        writer.Write(records.Length);
        foreach (var row in records)
        {
            byte[] path = Encoding.UTF8.GetBytes(row.Path);
            writer.Write(path.Length + 1); writer.Write(path); writer.Write((byte)0);
            writer.Write(row.Flags); writer.Write(0); writer.Write(row.Guid);
            if ((row.Flags & 2) != 0) writer.Write(0L);
        }
        byte[] data = output.ToArray();
        BinaryPrimitives.WriteInt32BigEndian(data.AsSpan(4), data.Length - 8);
        BinaryPrimitives.WriteInt64LittleEndian(data.AsSpan(16), data.Length);
        string file = Path.Combine(directory, "resourceDatabase.rdb");
        File.WriteAllBytes(file, data);
        return file;
    }
}
