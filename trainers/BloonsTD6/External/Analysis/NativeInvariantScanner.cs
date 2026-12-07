using System.Buffers.Binary;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Iced.Intel;

namespace BloonsTD6.External.Analysis;

internal static class NativeInvariantScanner
{
    private static readonly Dictionary<uint, string> Targets = new()
    {
        [0x60B8F0] = "KonFuze.ReadValue", [0x60BAF0] = "KonFuze.Read", [0x60C370] = "KonFuze.get_Value",
        [0x60C0F0] = "KonFuze.Write/set_Value", [0x60BEB0] = "KonFuze.WriteRemoved", [0x60BD10] = "KonFuze.SetHoney",
        [0x60B660] = "KonFuze.GetEncryptOffset", [0x60B610] = "KonFuze.GetCurrentIndex", [0x60B6B0] = "KonFuze.GetNextIndex",
        [0x60B280] = "KonFuze.Add", [0x60C1D0] = "KonFuze.ctor", [0x60C320] = "KonFuze.get_ValueFloat",
        [0x60B690] = "KonFuze.get_ValueInt/GetHashCode", [0x60C340] = "KonFuze.get_ValueLong", [0x60C2F0] = "KonFuze.get_ValueBool",
        [0x2DD5B50] = "SeededRandom.Next", [0x2DD5F70] = "SeededRandom.Range", [0x2DD5FE0] = "SeededRandom.SetSeed"
    };
    private sealed record Site(uint Rva, uint FunctionStart, uint FunctionEnd, string Finding, string Instruction);
    private sealed record Branch(uint Rva, uint Target, string TargetName, uint FunctionStart, uint FunctionEnd, string Kind);
    private sealed record ConstantBytes(uint Rva, string Constant, uint FunctionStart, uint FunctionEnd);
    private sealed record Span(uint Start, uint End);
    private sealed record CriticalBand(string Name, uint StartRva, uint EndRvaExclusive, int Length, string Sha256);

    internal static void Run(byte[] bytes, PEHeaders headers, Dictionary<uint, uint> functions, string outputPath)
    {
        ulong imageBase = headers.PEHeader!.ImageBase;
        var executable = headers.SectionHeaders.Where(section => section.SectionCharacteristics.HasFlag(SectionCharacteristics.MemExecute)).ToArray();
        var spans = functions.OrderBy(pair => pair.Key).Select(pair => new Span(pair.Key, checked(pair.Key + pair.Value))).ToArray();
        Span Owner(uint rva)
        {
            int low = 0, high = spans.Length - 1, preceding = -1;
            while (low <= high)
            {
                int mid = low + (high - low) / 2;
                if (spans[mid].Start <= rva) { preceding = mid; low = mid + 1; }
                else high = mid - 1;
            }
            if (preceding >= 0 && rva < spans[preceding].End) return spans[preceding];
            // Leaf function gaps have no .pdata entry. Return the complete gap,
            // with that coverage source explicit in the report.
            uint start = preceding < 0 ? rva : spans[preceding].End;
            uint end = preceding + 1 < spans.Length ? spans[preceding + 1].Start : rva + 16;
            return new(start, end);
        }
        int Map(uint rva, int count)
        {
            foreach (var section in executable)
                if (rva >= section.VirtualAddress && (ulong)rva + (uint)count <= (ulong)section.VirtualAddress + (uint)section.SizeOfRawData)
                    return checked(section.PointerToRawData + (int)(rva - section.VirtualAddress));
            return -1;
        }

        var branches = new Dictionary<uint, Branch>();
        var sites = new Dictionary<(uint, string), Site>();
        var constantBytes = new List<ConstantBytes>();
        var formatter = new IntelFormatter(); formatter.Options.HexPrefix = "0x"; formatter.Options.HexSuffix = "";
        var output = new ScanOutput();
        long instructions = 0, coveredBytes = 0, invalidInstructions = 0;
        int rangeCount = 0;
        void Record(Instruction instruction, Span owner, string reason)
        {
            output.Text.Clear(); formatter.Format(in instruction, output);
            uint rva = checked((uint)(instruction.IP - imageBase));
            sites.TryAdd((rva, reason), new(rva, owner.Start, owner.End, reason, output.Text.ToString()));
        }
        void Scan(uint start, uint end)
        {
            if (end <= start) return;
            int length = checked((int)(end - start)), offset = Map(start, length);
            if (offset < 0) return;
            coveredBytes += length; rangeCount++;
            var decoder = Iced.Intel.Decoder.Create(64, new ByteArrayCodeReader(bytes, offset, length), imageBase + start);
            var recent = new Queue<Instruction>();
            var owner = new Span(start, end);
            while (decoder.IP < imageBase + end)
            {
                decoder.Decode(out var instruction); instructions++;
                if (instruction.Length == 0) break;
                if (instruction.Code == Code.INVALID) { invalidInstructions++; recent.Clear(); continue; }
                if (instruction.IsIPRelativeMemoryOperand && instruction.IPRelativeMemoryAddress == imageBase + 0x4F3C4C0)
                    Record(instruction, owner, "canonical KonFuze class-slot reference");
                if (instruction.Mnemonic is Mnemonic.Ucomisd or Mnemonic.Comisd && instruction.MemoryBase != Register.None && instruction.MemoryDisplacement64 == 40)
                    Record(instruction, owner, "double comparison with object+40 (candidate honey check)");
                if (instruction.MemoryBase != Register.None && instruction.MemoryDisplacement64 == 99_999)
                    Record(instruction, owner, "encryption offset constant 99999 (address arithmetic)");
                for (int operand = 0; operand < instruction.OpCount; operand++)
                {
                    var kind = instruction.GetOpKind(operand);
                    if (kind is OpKind.Immediate8 or OpKind.Immediate8to16 or OpKind.Immediate8to32 or OpKind.Immediate8to64 or OpKind.Immediate16 or OpKind.Immediate32 or OpKind.Immediate32to64 or OpKind.Immediate64)
                    {
                        ulong immediate = instruction.GetImmediate(operand);
                        if (immediate is 99_999 or 999_999 or 16_807 or 0x8000000100000003)
                            Record(instruction, owner, immediate is 16_807 or 0x8000000100000003 ? "SeededRandom arithmetic constant " + immediate : "encryption range/offset constant " + immediate);
                    }
                }
                if (instruction.Mnemonic is Mnemonic.Mov or Mnemonic.Movsd or Mnemonic.Vmovsd &&
                    instruction.Op0Kind == OpKind.Memory && instruction.MemoryIndex == Register.None &&
                    instruction.MemoryDisplacement64 is 40 or 48)
                {
                    var window = recent.Append(instruction).ToArray();
                    Register baseRegister = instruction.MemoryBase;
                    foreach (var load in window.Where(item => item.Mnemonic is Mnemonic.Mov or Mnemonic.Movsd or Mnemonic.Vmovsd &&
                        item.Op0Kind == OpKind.Register && item.Op1Kind == OpKind.Memory && item.MemoryBase == baseRegister &&
                        item.MemoryIndex == Register.None && item.MemoryDisplacement64 == 40))
                    {
                        bool historyCopy = window.Any(item => item.IP > load.IP && item.Mnemonic is Mnemonic.Mov or Mnemonic.Movsd or Mnemonic.Vmovsd &&
                            item.Op0Kind == OpKind.Memory && item.Op1Kind == OpKind.Register && item.MemoryBase == baseRegister &&
                            item.MemoryIndex == Register.None && item.MemoryDisplacement64 == 48 && item.Op1Register == load.Op0Register);
                        bool newDouble = window.Any(item => item.IP > load.IP && item.Mnemonic is Mnemonic.Movsd or Mnemonic.Vmovsd &&
                            item.Op0Kind == OpKind.Memory && item.MemoryBase == baseRegister && item.MemoryIndex == Register.None && item.MemoryDisplacement64 == 40);
                        if (historyCopy && newDouble) { Record(load, owner, "object+40 old-value copy to+48 with new double store at+40"); break; }
                    }
                }
                recent.Enqueue(instruction); if (recent.Count > 32) recent.Dequeue();
                if (instruction.FlowControl is FlowControl.Return or FlowControl.UnconditionalBranch) recent.Clear();
            }
        }

        // Decode every unwind-covered function and every gap in each executable
        // section. Independent function starts prevent earlier invalid padding
        // from shifting the decoding of a later known function.
        foreach (var section in executable)
        {
            uint cursor = (uint)section.VirtualAddress, sectionEnd = cursor + (uint)section.SizeOfRawData;
            foreach (var span in spans.Where(span => span.Start >= cursor && span.Start < sectionEnd))
            {
                if (cursor < span.Start) Scan(cursor, span.Start);
                Scan(span.Start, Math.Min(span.End, sectionEnd)); cursor = Math.Max(cursor, span.End);
            }
            if (cursor < sectionEnd) Scan(cursor, sectionEnd);
            // Alignment-independent E8/E9 sweep: direct calls/tailcalls cannot be
            // missed solely because a gap contains data or a decoding boundary.
            for (int i = 0; i + 5 <= section.SizeOfRawData; i++)
            {
                int at = section.PointerToRawData + i;
                uint word = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(at));
                if (word is 99_999 or 999_999 or 16_807 || (word == 3 && i + 8 <= section.SizeOfRawData && BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(at)) == 0x8000000100000003))
                {
                    uint constantRva = (uint)section.VirtualAddress + (uint)i;
                    var constantOwner = Owner(constantRva);
                    constantBytes.Add(new(constantRva, word == 3 ? "0x8000000100000003" : word.ToString(), constantOwner.Start, constantOwner.End));
                }
                if (bytes[at] is not (0xE8 or 0xE9)) continue;
                uint rva = (uint)section.VirtualAddress + (uint)i;
                long target = (long)rva + 5 + BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(at + 1));
                if (target < 0 || target > uint.MaxValue || !Targets.TryGetValue((uint)target, out string? name)) continue;
                var owner = Owner(rva);
                branches.TryAdd(rva, new(rva, (uint)target, name, owner.Start, owner.End, bytes[at] == 0xE8 ? "call" : "tail/direct branch"));
            }
        }
        var report = new
        {
            BinarySha256 = Convert.ToHexString(SHA256.HashData(bytes)),
            PdataRecords = spans.Length, DecodedRanges = rangeCount, DecodedBytes = coveredBytes,
            ExecutableRawBytes = executable.Sum(section => (long)section.SizeOfRawData), Instructions = instructions, InvalidInstructions = invalidInstructions,
            Limitations = new[] { "Static heuristic inventory, not a formal proof of all dataflow or object ownership.", "Raw E8/E9 hits are alignment independent and may include data coincidences; candidate callsites require disassembly review.", "Shared generic/indirect dispatch is not a direct branch. Critical callee/return-stack guards must remain.", "Leaf/padding gaps are decoded linearly; all x64 unwind starts are decoded independently." },
            DirectBranches = branches.Values.OrderBy(site => site.Rva).ToArray(),
            RawConstantBytes = constantBytes,
            CandidateSites = sites.Values.OrderBy(site => site.Rva).ThenBy(site => site.Finding).ToArray()
        };
        File.WriteAllText(Path.GetFullPath(outputPath), JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
        WriteCriticalBands(bytes, headers, outputPath);
        Console.WriteLine($"Scanned {spans.Length} unwind records, {coveredBytes}/{report.ExecutableRawBytes} executable raw bytes, {instructions} instructions; {branches.Count} direct branches, {sites.Count} candidate sites. Output {Path.GetFullPath(outputPath)}");
    }

    private static void WriteCriticalBands(byte[] bytes, PEHeaders headers, string scanPath)
    {
        int Map(uint rva, int count)
        {
            foreach (var section in headers.SectionHeaders)
                if (rva >= section.VirtualAddress && (ulong)rva + (uint)count <= (ulong)section.VirtualAddress + (uint)section.SizeOfRawData)
                    return checked(section.PointerToRawData + (int)(rva - section.VirtualAddress));
            throw new InvalidDataException($"Unmapped RVA0x{rva:X}.");
        }
        var requested = new[]
        {
            (Name: "KonFuze complete native method band", Start: 0x60B280u, End: 0x60C6A0u),
            (Name: "SeededRandom complete native method band", Start: 0x2DD5910u, End: 0x2DD61B0u),
            (Name: "RandomExtensions.RandomAdapter_Seeded four inlined routines", Start: 0x2DD11A0u, End: 0x2DD1370u),
            (Name: "Shared currentSeed getter", Start: 0x4C0EA0u, End: 0x4C0EB0u)
        };
        var bands = requested.Select(band =>
        {
            int length = checked((int)(band.End - band.Start));
            return new CriticalBand(band.Name, band.Start, band.End, length,
                Convert.ToHexString(SHA256.HashData(bytes.AsSpan(Map(band.Start, length), length))));
        }).ToArray();
        var relocationDirectory = headers.PEHeader!.BaseRelocationTableDirectory;
        int blockOffset = 0, relocationCount = 0;
        var intersections = new List<object>();
        while (blockOffset < relocationDirectory.Size)
        {
            if (relocationDirectory.Size - blockOffset < 8) throw new InvalidDataException("Truncated relocation header.");
            int at = Map(checked((uint)(relocationDirectory.RelativeVirtualAddress + blockOffset)), 8);
            uint pageRva = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(at));
            uint blockSize = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(at + 4));
            if (blockSize < 8 || (blockSize & 1) != 0 || blockSize > relocationDirectory.Size - blockOffset)
                throw new InvalidDataException("Invalid relocation block.");
            for (int i = 8; i < blockSize; i += 2)
            {
                ushort relocation = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(Map(checked((uint)(relocationDirectory.RelativeVirtualAddress + blockOffset + i)), 2)));
                int type = relocation >> 12;
                if (type == 0) continue;
                relocationCount++;
                uint rva = checked(pageRva + (uint)(relocation & 0xFFF));
                // Eight bytes conservatively covers all AMD64 base relocations.
                foreach (var band in bands.Where(band => rva < band.EndRvaExclusive && (ulong)rva + 8 > band.StartRva))
                    intersections.Add(new { Rva = rva, Type = type, Band = band.Name });
            }
            blockOffset += checked((int)blockSize);
        }
        var evidence = new
        {
            BinarySha256 = Convert.ToHexString(SHA256.HashData(bytes)),
            ImageBase = headers.PEHeader.ImageBase,
            Scope = "Pinned-build static evidence; require unchanged loaded band bytes, every paused RIP and every aligned word on every complete active stack outside these bands, and all existing ownership/snapshot/invariant guards.",
            Bands = bands,
            NonPaddingBaseRelocations = relocationCount,
            RelocationIntersections = intersections,
            Limitations = new[]
            {
                "Observed constant, direct-call, and scalar field-access closure is not a formal proof of arbitrary machine-code dataflow.",
                "No statement about other game builds, runtime-generated or modified code, injected modifications, or unknown reflection/native field writers.",
                "Callers holding completed scalar results may subsequently perform ordinary game updates; this does not promise value persistence.",
                "A match-value write does not invoke setter notifications, callbacks, or gameplay events."
            }
        };
        string path = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(scanPath))!, "konfuze-critical-bands.json");
        File.WriteAllText(path, JsonSerializer.Serialize(evidence, new JsonSerializerOptions { WriteIndented = true }));
        if (intersections.Count != 0) throw new InvalidDataException("Critical code intersects base relocations; raw file-to-memory hash comparison is invalid.");
    }
    private sealed class ScanOutput : FormatterOutput
    {
        internal StringBuilder Text { get; } = new();
        public override void Write(string text, FormatterTextKind kind) => Text.Append(text);
    }
}
