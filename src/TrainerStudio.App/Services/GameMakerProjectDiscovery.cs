using System.IO;
using System.Text;
using TrainerStudio.Core;

namespace TrainerStudio.App.Services;

internal static class GameMakerProjectDiscovery
{
    // Each of these chunks is a pointer list of records whose first field points to a STRG string.
    private static readonly (string Chunk, string Kind)[] Tables =
    [
        ("OBJT", "Object"), ("ROOM", "Room"), ("SCPT", "Script"), ("SPRT", "Sprite"),
        ("SOND", "Sound"), ("PATH", "Path"), ("FONT", "Font"), ("TMLN", "Timeline"),
        ("BGND", "Background"), ("SHDR", "Shader")
    ];
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private const int MaxRecords = 24_000;
    private readonly record struct Chunk(long Start, long End)
    {
        public bool Contains(long offset, long size) => offset >= Start && size >= 0 && offset <= End - size;
    }

    public static EngineProjectCatalog? Read(string executable, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        string path = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(executable))!, "data.win");
        if (!File.Exists(path)) return null;
        var entries = new List<EngineProjectEntry>();
        var notes = new List<string>();
        bool identified = false;
        try
        {
            using var reader = new BinaryReader(File.OpenRead(path), Encoding.UTF8);
            var stream = reader.BaseStream;
            string Tag() => Encoding.ASCII.GetString(reader.ReadBytes(4));
            if (stream.Length < 16 || Tag() != "FORM") return null;
            long end = 8L + reader.ReadUInt32();
            if (end > stream.Length || Tag() != "GEN8") return null;
            identified = true;
            stream.Position = 8;
            var chunks = new Dictionary<string, Chunk>();
            while (stream.Position < end)
            {
                cancellation.ThrowIfCancellationRequested();
                if (end - stream.Position < 8 || chunks.Count >= 128) throw new InvalidDataException();
                string name = Tag();
                long length = reader.ReadUInt32();
                var chunk = new Chunk(stream.Position, stream.Position + length);
                if (chunk.End > end || !chunks.TryAdd(name, chunk)) throw new InvalidDataException();
                stream.Position = chunk.End;
            }
            if (!chunks.TryGetValue("STRG", out var strings) || !strings.Contains(strings.Start, 4))
                throw new InvalidDataException();
            uint UInt32At(long offset) { stream.Position = offset; return reader.ReadUInt32(); }
            long stringsStart = strings.Start + 4L + 4L * UInt32At(strings.Start);
            if (stringsStart > strings.End) throw new InvalidDataException();
            int remaining = MaxRecords;
            foreach (var (name, kind) in Tables)
            {
                if (!chunks.TryGetValue(name, out var table)) continue;
                if (!table.Contains(table.Start, 4))
                {
                    notes.Add($"Skipped the truncated {name} ({kind}) resource table in data.win.");
                    continue;
                }
                uint count = UInt32At(table.Start);
                long list = table.Start + 4, data = list + 4L * count;
                if (data > table.End)
                {
                    notes.Add($"Skipped the invalid {name} ({kind}) resource table in data.win: its pointer list extends outside the chunk.");
                    continue;
                }
                int limit = (int)Math.Min(count, (uint)remaining);
                bool skipped = false;
                for (int id = 0; id < limit; id++)
                {
                    cancellation.ThrowIfCancellationRequested();
                    long record = UInt32At(list + 4L * id);
                    if (record == 0) continue;
                    if (record < data || !table.Contains(record, 4)) { skipped = true; continue; }
                    long text = UInt32At(record);
                    if (text - 4 < stringsStart || !strings.Contains(text - 4, 4)) { skipped = true; continue; }
                    uint bytes = UInt32At(text - 4);
                    if (bytes is 0 or > 512 || !strings.Contains(text, bytes + 1L)) { skipped = true; continue; }
                    string value;
                    try { value = Utf8.GetString(reader.ReadBytes((int)bytes)); }
                    catch (DecoderFallbackException) { skipped = true; continue; }
                    if (reader.ReadByte() != 0 || value.Any(char.IsControl)) { skipped = true; continue; }
                    entries.Add(new(kind, value, $"data.win/{name}/{id}", id));
                }
                if (skipped) notes.Add($"Skipped invalid or oversized {kind} names in data.win.");
                remaining -= limit;
                if (remaining == 0) { notes.Add($"GameMaker discovery reached the {MaxRecords:N0}-record scan limit."); break; }
            }
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            if (!identified) return null;
            notes.Add("The data.win resource directory is incomplete or unreadable.");
        }
        if (entries.Any(entry => entry.Kind == "Background"))
            notes.Add("Background entries in GameMaker Studio 2 represent tilesets; their IDs belong to the BGND resource table.");
        return new("GameMaker", entries, notes);
    }
}
