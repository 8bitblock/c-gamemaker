using System.IO;
using System.Text;
using TrainerStudio.App.Services;
using Xunit;

namespace TrainerStudio.AppTests;

public sealed class GameMakerProjectDiscoveryTests
{
    [Fact]
    public void IndexesBackgroundsAndShadersWithTheirOriginalKindScopedIds()
    {
        using var fixture = new NativeBinaryRecoveryTests.NativeFixture();
        File.WriteAllBytes(Path.Combine(fixture.Directory, "data.win"), Archive(
            new("OBJT", ["shared_name"]),
            new("BGND", [null, "tiles_雪"]),
            new("SHDR", ["shared_name", null, "sh_outline"])));

        var catalog = GameMakerProjectDiscovery.Read(fixture.Path, default)!;

        Assert.Equal(4, catalog.Entries.Count);
        Assert.Contains(catalog.Entries, item => item.Kind == "Background" && item.Name == "tiles_雪" &&
            item.Id == 1 && item.Location == "data.win/BGND/1");
        Assert.Contains(catalog.Entries, item => item.Kind == "Shader" && item.Name == "sh_outline" &&
            item.Id == 2 && item.Location == "data.win/SHDR/2");
        Assert.Equal(2, catalog.Find("shared_name").Count);
        Assert.Contains(catalog.Notes, note => note.Contains("tilesets"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MalformedObjectTableDoesNotHideRoomsOrShaders(bool truncated)
    {
        using var fixture = new NativeBinaryRecoveryTests.NativeFixture();
        File.WriteAllBytes(Path.Combine(fixture.Directory, "data.win"), Archive(
            new("OBJT", Raw: truncated ? [0] : [255, 255, 255, 255]),
            new("ROOM", ["rm_start"]),
            new("SHDR", ["sh_outline"])));

        var catalog = GameMakerProjectDiscovery.Read(fixture.Path, default)!;

        Assert.Equal(2, catalog.Entries.Count);
        Assert.Contains(catalog.Entries, item => item.Kind == "Room" && item.Name == "rm_start" && item.Id == 0);
        Assert.Contains(catalog.Entries, item => item.Kind == "Shader" && item.Name == "sh_outline" && item.Id == 0);
        Assert.Contains(catalog.Notes, note => note.Contains("OBJT (Object)"));
    }

    private sealed record Table(string Chunk, string?[]? Names = null, byte[]? Raw = null);

    private static byte[] Archive(params Table[] tables)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
        void Patch(long position, uint value)
        {
            long current = stream.Position;
            stream.Position = position;
            writer.Write(value);
            stream.Position = current;
        }

        writer.Write("FORM"u8); writer.Write(0);
        writer.Write("GEN8"u8); writer.Write(4); writer.Write(17);
        var strings = new List<(long Pointer, string Name)>();
        foreach (var table in tables)
        {
            writer.Write(Encoding.ASCII.GetBytes(table.Chunk));
            long length = stream.Position;
            writer.Write(0);
            long start = stream.Position;
            if (table.Raw is { } raw) writer.Write(raw);
            else
            {
                var names = table.Names!;
                writer.Write(names.Length);
                long pointers = stream.Position;
                writer.Write(new byte[4 * names.Length]);
                for (int id = 0; id < names.Length; id++)
                {
                    if (names[id] is not { } name) continue;
                    Patch(pointers + 4 * id, (uint)stream.Position);
                    strings.Add((stream.Position, name));
                    writer.Write(0);
                }
            }
            Patch(length, (uint)(stream.Position - start));
        }

        writer.Write("STRG"u8);
        long stringLength = stream.Position;
        writer.Write(0);
        long stringStart = stream.Position;
        writer.Write(strings.Count);
        long stringPointers = stream.Position;
        writer.Write(new byte[4 * strings.Count]);
        for (int id = 0; id < strings.Count; id++)
        {
            var (pointer, name) = strings[id];
            Patch(stringPointers + 4 * id, (uint)stream.Position);
            Patch(pointer, (uint)stream.Position + 4);
            byte[] bytes = Encoding.UTF8.GetBytes(name);
            writer.Write(bytes.Length); writer.Write(bytes); writer.Write((byte)0);
        }
        Patch(stringLength, (uint)(stream.Position - stringStart));
        Patch(4, (uint)stream.Length - 8);
        return stream.ToArray();
    }
}
