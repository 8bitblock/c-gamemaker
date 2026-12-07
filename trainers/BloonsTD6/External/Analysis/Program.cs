using System.Buffers.Binary;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Iced.Intel;
using BloonsTD6.External.Analysis;

// Offline file-only analysis utility. Never launches or attaches to the target.
if (args is ["--self-test"]) { Console.WriteLine(KonFuzeInvariant.RunSelfTests()); return; }
if (args.Length < 3) throw new ArgumentException("Use <GameAssembly.dll> <recovered-type.json or 0xRVA> <output.txt> [maximum bytes].");
byte[] bytes = File.ReadAllBytes(Path.GetFullPath(args[0]));
string hash = Convert.ToHexString(SHA256.HashData(bytes));
if (hash != "CAF18ADDE5B26658F65A8D040413624886FF90BB15C789A29DED4736F6E6689C") throw new InvalidDataException("This analysis utility is pinned to the already inspected GameAssembly build.");
using var stream = new MemoryStream(bytes, false);
using var pe = new PEReader(stream);
var header = pe.PEHeaders.PEHeader!;
int Map(uint rva, int length)
{
    foreach (var section in pe.PEHeaders.SectionHeaders)
        if (rva >= section.VirtualAddress && (ulong)rva + (uint)length <= (ulong)section.VirtualAddress + (uint)section.SizeOfRawData)
            return checked(section.PointerToRawData + (int)(rva - section.VirtualAddress));
    throw new InvalidDataException($"RVA0x{rva:X} is not file backed.");
}
var functions = new Dictionary<uint, uint>();
var exceptionTable = header.ExceptionTableDirectory;
for (int i = 0; i + 12 <= exceptionTable.Size; i += 12)
{
    int at = Map((uint)exceptionTable.RelativeVirtualAddress + (uint)i, 12);
    uint first = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(at)), end = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(at + 4));
    if (end > first) functions.TryAdd(first, end - first);
}
if (args[1] == "--scan-critical")
{
    NativeInvariantScanner.Run(bytes, pe.PEHeaders, functions, args[2]);
    return;
}
var entries = new List<(string Name, uint Rva)>();
if (args[1].StartsWith("owner:0x", StringComparison.OrdinalIgnoreCase))
{
    uint selected = Convert.ToUInt32(args[1][8..], 16);
    var owner = functions.Where(pair => pair.Key <= selected && (ulong)pair.Key + pair.Value > selected).OrderByDescending(pair => pair.Key).FirstOrDefault();
    if (owner.Value == 0) throw new InvalidDataException("Selected RVA has no enclosing unwind record.");
    entries.Add(($"unwind owner of RVA0x{selected:X}", owner.Key));
}
else if (args[1].StartsWith("0x", StringComparison.OrdinalIgnoreCase)) entries.Add(("selected", Convert.ToUInt32(args[1][2..], 16)));
else
{
    using var document = JsonDocument.Parse(File.ReadAllBytes(args[1]));
    foreach (var method in document.RootElement.GetProperty("type").GetProperty("methods").EnumerateArray())
        if (method.GetProperty("rva").ValueKind == JsonValueKind.Number)
            entries.Add((method.GetProperty("signature").GetString()!, checked((uint)method.GetProperty("rva").GetUInt64())));
}
var names = entries.GroupBy(e => e.Rva).ToDictionary(e => e.Key, e => string.Join(" / ", e.Select(x => x.Name)));
var ranges = new List<object>();
var text = new StringBuilder().AppendLine("; File: " + Path.GetFullPath(args[0])).AppendLine("; SHA256: " + hash).AppendLine("; Offline file bytes, no target code executed.");
var formatter = new IntelFormatter(); formatter.Options.HexPrefix = "0x"; formatter.Options.HexSuffix = "";
foreach (var entry in entries)
{
    uint inferredEnd = entries.Select(e => e.Rva).Concat(functions.Keys).Where(rva => rva > entry.Rva).DefaultIfEmpty(entry.Rva + 1024).Min();
    int length = checked((int)functions.GetValueOrDefault(entry.Rva, Math.Min(1024, inferredEnd - entry.Rva)));
    ranges.Add(new { entry.Name, StartRva = entry.Rva, EndRvaExclusive = entry.Rva + (uint)length, Source = functions.ContainsKey(entry.Rva) ? "x64 exception table" : "next known method/unwind entry (leaf bound)" });
    if (args.Length >= 4) length = Math.Min(length, int.Parse(args[3]));
    int offset = Map(entry.Rva, length);
    text.AppendLine().AppendLine($"FUNCTION 0x{entry.Rva:X}: {entry.Name} ({length} bytes)");
    var decoder = Iced.Intel.Decoder.Create(64, new ByteArrayCodeReader(bytes, offset, length), header.ImageBase + entry.Rva);
    var output = new InstructionText(); int consumed = 0;
    while (consumed < length)
    {
        decoder.Decode(out var instruction); if (instruction.Length == 0) break;
        output.Text.Clear(); formatter.Format(in instruction, output);
        text.Append($"{entry.Rva + consumed:X8} {Convert.ToHexString(bytes.AsSpan(offset + consumed, instruction.Length)).PadRight(30)} {output.Text}");
        if (instruction.Op0Kind is OpKind.NearBranch64 or OpKind.NearBranch32)
        {
            ulong branch = instruction.NearBranchTarget;
            if (branch >= header.ImageBase && branch - header.ImageBase <= uint.MaxValue)
            {
                uint rva = (uint)(branch - header.ImageBase);
                text.Append($" ; RVA0x{rva:X}"); if (names.TryGetValue(rva, out string? name)) text.Append(" " + name);
            }
        }
        if (instruction.IsIPRelativeMemoryOperand && instruction.IPRelativeMemoryAddress >= header.ImageBase)
        {
            ulong rva64 = instruction.IPRelativeMemoryAddress - header.ImageBase;
            if (rva64 <= uint.MaxValue)
            {
                text.Append($" ; memoryRVA0x{rva64:X}");
                try
                {
                    int address = Map((uint)rva64, 8); ulong data = BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(address));
                    text.Append($" data64=0x{data:X16} double={BitConverter.Int64BitsToDouble((long)data):R}");
                }
                catch (InvalidDataException) { text.Append(" (not file backed)"); }
            }
        }
        text.AppendLine(); consumed += instruction.Length;
        if (instruction.Code == Code.INVALID) break;
    }
}
File.WriteAllText(Path.GetFullPath(args[2]), text.ToString());
File.WriteAllText(Path.ChangeExtension(Path.GetFullPath(args[2]), ".ranges.json"), JsonSerializer.Serialize(ranges, new JsonSerializerOptions { WriteIndented = true }));
Console.WriteLine($"Wrote {entries.Count} function(s), {text.Length} characters, SHA256 {hash}.");
internal sealed class InstructionText : FormatterOutput
{
    public StringBuilder Text { get; } = new();
    public override void Write(string text, FormatterTextKind kind) => Text.Append(text);
}
