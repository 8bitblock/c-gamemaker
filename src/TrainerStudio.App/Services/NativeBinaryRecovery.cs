using System.IO;
using System.IO.MemoryMappedFiles;
using System.Reflection.PortableExecutable;
using System.Text;
using Iced.Intel;

namespace TrainerStudio.App.Services;

public enum NativeArchitecture { X86, X64 }
public sealed record NativeSection(string Name, uint Rva, uint VirtualSize, uint RawOffset, uint RawSize, bool Readable, bool Writable, bool Executable);
public sealed record NativeImport(string Module, string Name, uint IatRva);
public sealed record NativeExport(string Name, uint Ordinal, uint Rva, string? Forwarder);
public sealed record NativeSymbolTables(IReadOnlyList<NativeExport> Exports, IReadOnlyList<NativeImport> Imports, IReadOnlyList<string> Warnings);
public sealed record NativeFunction(string Name, uint Rva, uint Size, string Source);
public sealed record NativeString(uint Rva, string Text, string Encoding);
public sealed record NativeBinarySnapshot(string Path, string Module, string Sha256, NativeArchitecture Architecture,
    ulong ImageBase, uint ImageSize, uint EntryPointRva, IReadOnlyList<NativeSection> Sections,
    IReadOnlyList<NativeImport> Imports, IReadOnlyList<NativeExport> Exports, IReadOnlyList<NativeFunction> Functions,
    IReadOnlyList<NativeString> Strings, IReadOnlyList<string> Warnings)
{
    public IReadOnlyList<NativeString>? TypeNames { get; init; }
}
public sealed record NativeDisassembly(string Text, string BinaryPath, string Module, string Sha256, uint StartRva, IReadOnlyList<string> Warnings);
public sealed record NativeDataTarget(string Module, string Sha256, uint Rva, int Size, string Section, bool CanWrite, bool IsFileBacked, string BytesHex);

/// <summary>Static PE inspection and disassembly; never loads a target module or accesses a process.</summary>
public static class NativeBinaryRecovery
{
    public const long MaximumFileBytes = 256L * 1024 * 1024;
    public const int MaximumFunctions = 250_000;
    public const int MaximumStrings = 20_000;
    public const int MaximumDisassemblyBytes = 65_536;
    public const int MaximumInstructions = 4_096;
    private const int MaximumTableEntries = 100_000;
    private const int MaximumStringCharacters = 256;
    private const int MaximumStringScanBytes = 64 * 1024 * 1024;
    private static readonly SemaphoreSlim Gate = new(1);

    public static Task<NativeSymbolTables> ReadSymbolTablesAsync(string path, CancellationToken cancellation = default) => RunAsync(token =>
    {
        using var image = ReadImage(path, token);
        List<string> warnings = [];
        return new NativeSymbolTables(ReadExports(image, warnings, token), ReadImports(image, warnings, token), warnings);
    }, cancellation);

    public static Task<NativeBinarySnapshot> LoadAsync(string path, CancellationToken cancellation = default) =>
        LoadSnapshotAsync(path, null, cancellation);

    internal static Task<NativeBinarySnapshot> LoadForHelperAsync(string path, string expectedHash, CancellationToken cancellation)
    {
        ArgumentException.ThrowIfNullOrEmpty(expectedHash);
        return LoadSnapshotAsync(path, expectedHash, cancellation);
    }

    private static Task<NativeBinarySnapshot> LoadSnapshotAsync(string path, string? expectedHash, CancellationToken cancellation) => RunAsync(token =>
    {
        if (RustDiscoveryClient.Enabled)
        {
            var snapshot = RustDiscoveryClient.Run<NativeBinarySnapshot>("native.load", path, cancellation: token);
            NativeGameHelperPreparation.CheckBuild(expectedHash, snapshot.Sha256);
            return snapshot;
        }
        using var image = ReadImage(path, token, forHelper: expectedHash is not null);
        NativeGameHelperPreparation.CheckBuild(expectedHash, image.Sha256);
        var warnings = new List<string> { "Native assembly is machine code, not recovered C# or verified original source. Function names and boundaries are limited to available PE metadata." };
        if (image.HasMetadata) warnings.Add("This PE also contains CLR metadata. Use managed recovery for its C# and IL methods.");
        var imports = ReadImports(image, warnings, token);
        var exports = ReadExports(image, warnings, token);
        var functions = ReadFunctions(image, exports, warnings, token);
        var strings = ReadStrings(image, warnings, token);
        var typeNames = ReadTypeNames(image, warnings, token);
        return new NativeBinarySnapshot(image.Path, System.IO.Path.GetFileName(image.Path), image.Sha256, image.Architecture,
            image.Header.ImageBase, (uint)image.Header.SizeOfImage, (uint)image.Header.AddressOfEntryPoint,
            image.Sections, imports, exports, functions, strings, warnings.ToArray()) { TypeNames = typeNames };
    }, cancellation, timeLimit: expectedHash is null);

    public static Task<NativeDisassembly> DisassembleAsync(NativeBinarySnapshot binary, uint rva, int byteCount = 512,
        CancellationToken cancellation = default) => RunAsync(token =>
    {
        if (RustDiscoveryClient.Enabled) return RustDiscoveryClient.Run<NativeDisassembly>("native.disassemble", binary.Path, new { binary, rva, byteCount }, token);
        if (byteCount is < 1 or > MaximumDisassemblyBytes) throw new ArgumentOutOfRangeException(nameof(byteCount), $"Select between 1 and {MaximumDisassemblyBytes:N0} bytes.");
        using var image = VerifyImage(binary, token);
        var section = image.SectionAt(rva, 1);
        if (section is null || !section.Executable) throw new InvalidOperationException("Disassembly requires an RVA inside an executable PE section.");
        long offset = image.Map(rva, 1);
        ulong available = (ulong)section.Rva + Math.Min(section.RawSize, MappedSize(section)) - rva;
        int length = (int)Math.Min((ulong)byteCount, available);
        var warnings = new List<string>();
        if (length < byteCount) warnings.Add("The selected window ends at the file-backed section boundary.");
        if (!binary.Functions.Any(function => function.Rva == rva)) warnings.Add("This RVA is not a discovered function start. Instruction alignment and function boundaries are unverified.");
        var bytes = image.ReadBytes(offset, length);
        var decoder = Iced.Intel.Decoder.Create(image.Architecture == NativeArchitecture.X64 ? 64 : 32,
            new ByteArrayCodeReader(bytes), checked(image.Header.ImageBase + rva));
        var formatter = new IntelFormatter();
        formatter.Options.HexPrefix = "0x";
        formatter.Options.HexSuffix = "";
        var text = new StringBuilder();
        text.AppendLine("; Native x86/x64 assembly from file bytes; not recovered C# or verified original source.");
        text.AppendLine($"; Module: {OneLine(System.IO.Path.GetFileName(image.Path))}; SHA-256: {image.Sha256}");
        text.AppendLine($"; Architecture: {image.Architecture}; preferred image base: 0x{image.Header.ImageBase:X}; start RVA: 0x{rva:X8}");
        var output = new InstructionOutput();
        int consumed = 0, count = 0;
        while (consumed < length && count < MaximumInstructions)
        {
            token.ThrowIfCancellationRequested();
            decoder.Decode(out var instruction);
            if (instruction.Length == 0) break;
            int instructionBytes = Math.Min(instruction.Length, length - consumed);
            output.Text.Clear(); formatter.Format(in instruction, output);
            text.Append($"RVA {rva + (uint)consumed:X8}  ");
            text.Append(Convert.ToHexString(bytes.AsSpan(consumed, instructionBytes)).PadRight(30));
            text.Append("  ").Append(output.Text);
            AppendTargetRva(text, image, in instruction);
            text.AppendLine();
            consumed += instructionBytes; count++;
            if (instruction.Code == Code.INVALID)
            {
                warnings.Add("Decoding stopped at an invalid or incomplete instruction. The selected bytes may be data, an instruction fragment, or unsupported code.");
                break;
            }
        }
        if (count == MaximumInstructions && consumed < length) warnings.Add($"Disassembly stopped at the {MaximumInstructions:N0} instruction limit.");
        foreach (string warning in warnings) text.AppendLine("; Warning: " + warning);
        return new NativeDisassembly(text.ToString(), image.Path, System.IO.Path.GetFileName(image.Path), image.Sha256, rva, warnings.ToArray());
    }, cancellation);

    private static void AppendTargetRva(StringBuilder text, Image image, in Instruction instruction)
    {
        for (int i = 0; i < instruction.OpCount; i++)
        {
            ulong address;
            string kind;
            switch (instruction.GetOpKind(i))
            {
                case OpKind.NearBranch16 or OpKind.NearBranch32 or OpKind.NearBranch64:
                    address = instruction.NearBranchTarget;
                    kind = "branch";
                    break;
                case OpKind.Memory when instruction.MemorySegment is not (Register.FS or Register.GS):
                    if (instruction.IsIPRelativeMemoryOperand) address = instruction.IPRelativeMemoryAddress;
                    else if (instruction.MemoryBase == Register.None && instruction.MemoryIndex == Register.None)
                        address = instruction.MemoryDisplacement64;
                    else continue;
                    kind = "operand";
                    break;
                default:
                    continue;
            }
            ulong imageBase = image.Header.ImageBase;
            if (address < imageBase || address - imageBase >= (uint)image.Header.SizeOfImage) continue;
            uint rva = (uint)(address - imageBase);
            if (image.SectionAt(rva, 1) is { } section)
                text.Append($"  ; {kind} RVA 0x{rva:X8} ({OneLine(section.Name)})");
        }
    }

    public static Task<NativeDataTarget> InspectDataTargetAsync(NativeBinarySnapshot binary, uint rva, int size,
        bool requireWritable = false, CancellationToken cancellation = default) => RunAsync(token =>
    {
        if (RustDiscoveryClient.Enabled) return RustDiscoveryClient.Run<NativeDataTarget>("native.data", binary.Path, new { binary, rva, size, requireWritable }, token);
        if (size is not (1 or 2 or 4 or 8)) throw new ArgumentOutOfRangeException(nameof(size), "A scalar target must be 1, 2, 4, or 8 bytes.");
        using var image = VerifyImage(binary, token);
        var section = image.SectionAt(rva, (uint)size);
        if (section is null || !section.Readable || section.Executable)
            throw new InvalidOperationException("A value target must fit completely inside a readable, non-executable PE data section. Code RVAs and field offsets are not value addresses.");
        if (requireWritable && !section.Writable) throw new InvalidOperationException("The selected PE data section is read-only. Choose a writable data target or create a read-only watch.");
        bool backed = image.TryMap(rva, (uint)size, out long offset);
        string bytes = backed ? Convert.ToHexString(image.ReadBytes(offset, size)) : "";
        return new NativeDataTarget(System.IO.Path.GetFileName(image.Path), image.Sha256, rva, size, section.Name, section.Writable, backed, bytes);
    }, cancellation);

    private static async Task<T> RunAsync<T>(Func<CancellationToken, T> work, CancellationToken cancellation, bool timeLimit = true)
    {
        cancellation.ThrowIfCancellationRequested();
        var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        if (timeLimit) timeout.CancelAfter(TimeSpan.FromSeconds(30));
        var operation = Task.Run(async () =>
        {
            await Gate.WaitAsync(timeout.Token).ConfigureAwait(false);
            try { return work(timeout.Token); }
            finally { Gate.Release(); }
        });
        try { return await operation.WaitAsync(timeout.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested) { throw new TimeoutException("Native inspection exceeded its 30 second limit. Select a smaller file or window."); }
        catch (BadImageFormatException ex) { throw new InvalidDataException("The file is not a readable Windows PE image.", ex); }
        finally
        {
            if (operation.IsCompleted) timeout.Dispose();
            else _ = operation.ContinueWith(task => { _ = task.Exception; timeout.Dispose(); }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }

    private static Image VerifyImage(NativeBinarySnapshot binary, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(binary);
        if (binary.Sha256 is null || binary.Sha256.Length != 64 || !binary.Sha256.All(Uri.IsHexDigit))
            throw new ArgumentException("The selected binary has no valid SHA-256 identity.", nameof(binary));
        var image = ReadImage(binary.Path, token);
        if (!string.Equals(image.Sha256, binary.Sha256, StringComparison.OrdinalIgnoreCase) || image.Architecture != binary.Architecture ||
            image.Header.ImageBase != binary.ImageBase || image.Header.SizeOfImage != binary.ImageSize ||
            !System.IO.Path.GetFileName(image.Path).Equals(binary.Module, StringComparison.OrdinalIgnoreCase))
        {
            image.Dispose(); throw new InvalidOperationException("The native binary changed or its identity no longer matches. Open it again before inspecting or creating a helper.");
        }
        return image;
    }

    private static Image ReadImage(string path, CancellationToken token, bool forHelper = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        string fullPath = System.IO.Path.GetFullPath(path);
        string extension = System.IO.Path.GetExtension(fullPath);
        if (!extension.Equals(".dll", StringComparison.OrdinalIgnoreCase) && !extension.Equals(".exe", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Choose a Windows .exe or .dll PE file.", nameof(path));
        token.ThrowIfCancellationRequested();
        var file = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.SequentialScan);
        try
        {
            if (file.Length == 0 || (!forHelper && file.Length > MaximumFileBytes))
                throw new InvalidDataException(forHelper ? "Native executables must be non-empty." : "Native files must be non-empty and no larger than 256 MB.");
            return new Image(fullPath, file, token);
        }
        catch { file.Dispose(); throw; }
    }

    private static IReadOnlyList<NativeExport> ReadExports(Image image, List<string> warnings, CancellationToken token)
    {
        var result = new List<NativeExport>();
        var directory = image.Header.ExportTableDirectory;
        if (directory.RelativeVirtualAddress == 0 || directory.Size == 0) return result;
        try
        {
            if (directory.RelativeVirtualAddress < 0 || directory.Size < 0) throw new InvalidDataException("The export directory has invalid bounds.");
            if (directory.Size < 40) throw new InvalidDataException("The export directory is truncated.");
            long start = image.Map((uint)directory.RelativeVirtualAddress, 40);
            uint ordinalBase = image.U32(start + 16), count = image.U32(start + 20), names = image.U32(start + 24);
            uint addresses = image.U32(start + 28), nameAddresses = image.U32(start + 32), ordinals = image.U32(start + 36);
            if (count > MaximumTableEntries || names > MaximumTableEntries) throw new InvalidDataException("The export table exceeds the 100,000 entry limit.");
            var labels = new Dictionary<uint, List<string>>();
            for (uint i = 0; i < names; i++)
            {
                token.ThrowIfCancellationRequested();
                uint ordinalIndex = image.U16(image.Map(Add(ordinals, i * 2), 2));
                if (ordinalIndex >= count) throw new InvalidDataException("An export name has an invalid ordinal.");
                uint stringRva = image.U32(image.Map(Add(nameAddresses, i * 4), 4));
                if (!labels.TryGetValue(ordinalIndex, out var slotNames)) labels.Add(ordinalIndex, slotNames = []);
                slotNames.Add(image.StringAt(stringRva));
            }
            for (uint i = 0; i < count; i++)
            {
                token.ThrowIfCancellationRequested();
                uint address = image.U32(image.Map(Add(addresses, i * 4), 4));
                if (address == 0) continue;
                uint ordinal = Add(ordinalBase, i);
                bool forwarded = address >= (uint)directory.RelativeVirtualAddress && (ulong)address < (ulong)(uint)directory.RelativeVirtualAddress + (uint)directory.Size;
                if (!forwarded && image.SectionAt(address, 1) is null) throw new InvalidDataException("An export RVA is outside the image sections.");
                string? forwarder = forwarded ? image.StringAt(address) : null;
                foreach (string name in labels.GetValueOrDefault(i) ?? ["#" + ordinal])
                {
                    if (result.Count == MaximumTableEntries) throw new InvalidDataException("The export list reached the 100,000 entry limit.");
                    result.Add(new(name, ordinal, address, forwarder));
                }
            }
        }
        catch (InvalidDataException ex) { Warn(warnings, "Exports are incomplete: " + ex.Message); }
        return result.ToArray();
    }

    private static IReadOnlyList<NativeImport> ReadImports(Image image, List<string> warnings, CancellationToken token)
    {
        var result = new List<NativeImport>();
        var directory = image.Header.ImportTableDirectory;
        if (image.Header.DelayImportTableDirectory.Size > 0) Warn(warnings, "Delay-loaded imports are not included in the standard import list.");
        if (directory.RelativeVirtualAddress == 0 || directory.Size == 0) return result;
        try
        {
            if (directory.RelativeVirtualAddress < 0 || directory.Size < 0) throw new InvalidDataException("The import directory has invalid bounds.");
            bool terminated = false;
            for (uint entry = 0; entry + 20 <= (uint)directory.Size && entry / 20 < 4096; entry += 20)
            {
                token.ThrowIfCancellationRequested();
                long descriptor = image.Map(Add((uint)directory.RelativeVirtualAddress, entry), 20);
                uint original = image.U32(descriptor), nameRva = image.U32(descriptor + 12), first = image.U32(descriptor + 16);
                if (original == 0 && nameRva == 0 && first == 0) { terminated = true; break; }
                if (nameRva == 0 || first == 0) throw new InvalidDataException("An import descriptor is incomplete.");
                string module = image.StringAt(nameRva);
                uint thunk = original == 0 ? first : original;
                uint width = image.Architecture == NativeArchitecture.X64 ? 8u : 4u;
                bool thunkTerminated = false;
                for (uint index = 0; index < MaximumTableEntries; index++)
                {
                    token.ThrowIfCancellationRequested();
                    long position = image.Map(Add(thunk, index * width), width);
                    ulong value = width == 8 ? image.U64(position) : image.U32(position);
                    if (value == 0) { thunkTerminated = true; break; }
                    ulong ordinalFlag = width == 8 ? 0x8000000000000000UL : 0x80000000UL;
                    string name;
                    if ((value & ordinalFlag) != 0) name = "#" + (value & 0xFFFF);
                    else
                    {
                        if (value > uint.MaxValue) throw new InvalidDataException("An import name RVA is invalid or its table is already bound.");
                        name = image.StringAt(Add((uint)value, 2));
                    }
                    uint iat = Add(first, index * width);
                    if (image.SectionAt(iat, width) is null) throw new InvalidDataException("An import address slot is outside the image.");
                    result.Add(new(module, name, iat));
                    if (result.Count == MaximumTableEntries) throw new InvalidDataException("The import table reached the 100,000 entry limit.");
                }
                if (!thunkTerminated) throw new InvalidDataException("An import thunk table was not terminated within the entry limit.");
            }
            if (!terminated) throw new InvalidDataException("The import descriptors were not terminated within their bounds.");
        }
        catch (InvalidDataException ex) { Warn(warnings, "Imports are incomplete: " + ex.Message); }
        return result.ToArray();
    }

    private static IReadOnlyList<NativeFunction> ReadFunctions(Image image, IReadOnlyList<NativeExport> exports, List<string> warnings, CancellationToken token)
    {
        var functions = new Dictionary<uint, NativeFunction>();
        var directory = image.Header.ExceptionTableDirectory;
        if (image.Architecture == NativeArchitecture.X64 && directory.RelativeVirtualAddress != 0 && directory.Size != 0)
        {
            try
            {
                if (directory.RelativeVirtualAddress < 0 || directory.Size < 0) throw new InvalidDataException("The exception directory has invalid bounds.");
                if (directory.Size % 12 != 0) Warn(warnings, "The x64 exception directory has an incomplete trailing runtime-function entry.");
                int entries = Math.Min(directory.Size / 12, MaximumFunctions);
                if (directory.Size / 12 > MaximumFunctions) Warn(warnings, "Function discovery reached its 250,000 entry limit.");
                for (int index = 0; index < entries; index++)
                {
                    token.ThrowIfCancellationRequested();
                    long offset = image.Map(Add((uint)directory.RelativeVirtualAddress, (uint)index * 12), 12);
                    uint begin = image.U32(offset), end = image.U32(offset + 4), unwind = image.U32(offset + 8);
                    if (begin == 0 && end == 0 && unwind == 0) continue;
                    var section = end > begin ? image.SectionAt(begin, end - begin) : null;
                    if (section is null || !section.Executable || !image.TryMap(begin, end - begin, out _) || !image.TryMap(unwind, 4, out _))
                    { Warn(warnings, "Some x64 exception entries have invalid code or unwind ranges and were skipped."); continue; }
                    functions.TryAdd(begin, new("sub_" + begin.ToString("X8"), begin, end - begin, "x64 exception table"));
                }
            }
            catch (InvalidDataException ex) { Warn(warnings, "Function discovery is incomplete: " + ex.Message); }
        }
        foreach (var export in exports)
        {
            token.ThrowIfCancellationRequested();
            if (export.Forwarder is not null || image.SectionAt(export.Rva, 1) is not { Executable: true }) continue;
            if (functions.TryGetValue(export.Rva, out var known))
            {
                // The export list retains aliases. Show one name and one source per code address.
                if (known.Source == "x64 exception table")
                    functions[export.Rva] = known with { Name = export.Name, Source = "export; x64 exception table" };
                else if (known.Name.StartsWith('#') && !export.Name.StartsWith('#'))
                    functions[export.Rva] = known with { Name = export.Name };
            }
            else if (functions.Count < MaximumFunctions) functions.Add(export.Rva, new(export.Name, export.Rva, 0, "export; length unknown"));
        }
        uint entryPoint = (uint)image.Header.AddressOfEntryPoint;
        if (entryPoint != 0 && image.SectionAt(entryPoint, 1) is { Executable: true } && !functions.ContainsKey(entryPoint) && functions.Count < MaximumFunctions)
            functions.Add(entryPoint, new("entry_point", entryPoint, 0, "PE entry point; length unknown"));
        if (image.Architecture == NativeArchitecture.X86) Warn(warnings, "x86 function discovery lists exports and the entry point; other function boundaries require symbols or additional analysis.");
        if (functions.Count == 0) Warn(warnings, "No function entries were found. Executable section RVAs can still be inspected, with unverified instruction alignment.");
        return functions.Values.OrderBy(function => function.Rva).ToArray();
    }

    private static IReadOnlyList<NativeString> ReadStrings(Image image, List<string> warnings, CancellationToken token)
    {
        var result = new List<NativeString>();
        int scanned = 0;
        foreach (var section in image.Sections.Where(section => section.Readable && !section.Executable && section.RawSize > 0))
        {
            if (scanned >= MaximumStringScanBytes || result.Count >= MaximumStrings) break;
            int size = (int)Math.Min(FileBackedSize(section), (uint)(MaximumStringScanBytes - scanned));
            scanned += size;
            ReadOnlySpan<byte> data = image.ReadBytes(section.RawOffset, size);
            int nextCancellation = 0;
            for (int i = 0; i < size && result.Count < MaximumStrings;)
            {
                if (i >= nextCancellation) { token.ThrowIfCancellationRequested(); nextCancellation = i + 4096; }
                int end = i;
                while (end < size && Printable(data[end])) end++;
                int length = end - i;
                if (length >= 4 && length <= MaximumStringCharacters && end < size && data[end] == 0)
                    result.Add(new(section.Rva + (uint)i, Encoding.ASCII.GetString(data.Slice(i, length)), "ASCII"));
                i = Math.Max(i + 1, end + 1);
            }
            nextCancellation = 0;
            for (int i = 0; i + 1 < size && result.Count < MaximumStrings;)
            {
                if (i >= nextCancellation) { token.ThrowIfCancellationRequested(); nextCancellation = i + 4096; }
                int end = i;
                while (end + 1 < size && Printable(data[end]) && data[end + 1] == 0) end += 2;
                int length = (end - i) / 2;
                if (length >= 4 && length <= MaximumStringCharacters && end + 1 < size && data[end] == 0 && data[end + 1] == 0)
                    result.Add(new(section.Rva + (uint)i, Encoding.Unicode.GetString(data.Slice(i, length * 2)), "UTF-16LE"));
                i = Math.Max(i + 1, end);
            }
        }
        if (result.Count >= MaximumStrings) Warn(warnings, "String results reached the 20,000 item limit.");
        if (scanned >= MaximumStringScanBytes) Warn(warnings, "String scanning stopped after 64 MB of readable, non-executable section data.");
        Warn(warnings, "Strings include null-terminated printable ASCII and Latin UTF-16LE sequences of 4–256 characters; encoded, longer, and other Unicode strings are not listed.");
        return result.OrderBy(value => value.Rva).ThenBy(value => value.Encoding, StringComparer.Ordinal).ToArray();
    }

    // MSVC type descriptors often live in .data, after the ordinary literal budget is exhausted.
    private static IReadOnlyList<NativeString> ReadTypeNames(Image image, List<string> warnings, CancellationToken token)
    {
        const int limit = 4096;
        var result = new List<NativeString>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        int remaining = MaximumStringScanBytes;
        foreach (var section in image.Sections.Where(section => section.Readable && !section.Executable && section.RawSize > 0))
        {
            token.ThrowIfCancellationRequested();
            uint available = FileBackedSize(section);
            if (available > remaining) Warn(warnings, "Native type-name scanning reached the 64 MiB data limit.");
            if (remaining == 0) break;
            int size = (int)Math.Min(available, (uint)remaining);
            remaining -= size;
            ReadOnlySpan<byte> data = image.ReadBytes(section.RawOffset, size);
            int offset = 0;
            int index;
            while ((index = data[offset..].IndexOf(".?A"u8)) >= 0)
            {
                token.ThrowIfCancellationRequested();
                int start = offset + index;
                offset = start + 3;
                if (start > 0 && data[start - 1] != 0) continue;
                var candidate = data[start..];
                int end = candidate[..Math.Min(candidate.Length, MaximumStringCharacters + 1)].IndexOf((byte)0);
                if (end < 7 || !(candidate.StartsWith(".?AV"u8) || candidate.StartsWith(".?AU"u8) || candidate.StartsWith(".?AW4"u8))) continue;
                var name = candidate[..end];
                if (!name.EndsWith("@@"u8) || name.ContainsAnyExceptInRange((byte)33, (byte)126)) continue;
                string text = Encoding.ASCII.GetString(name);
                if (!seen.Add(text)) continue;
                result.Add(new(section.Rva + (uint)start, text, "ASCII"));
                if (result.Count == limit)
                {
                    Warn(warnings, "Native type-name results reached the 4,096 distinct-name limit.");
                    return result;
                }
            }
        }
        return result;
    }

    private static bool Printable(byte value) => value is >= 32 and <= 126;
    // Raw alignment padding and embedded resource tails do not create additional game RVAs.
    private static uint MappedSize(NativeSection section) => section.VirtualSize == 0 ? section.RawSize : section.VirtualSize;
    private static uint FileBackedSize(NativeSection section) => Math.Min(section.RawSize, MappedSize(section));
    private static uint Add(uint left, uint right) => (ulong)left + right <= uint.MaxValue ? left + right : throw new InvalidDataException("A PE RVA overflowed its address range.");
    private static string OneLine(string value) => value.Replace('\r', ' ').Replace('\n', ' ');
    private static void Warn(List<string> warnings, string value) { if (warnings.Count < 32 && !warnings.Contains(value)) warnings.Add(value); }
    private sealed class InstructionOutput : FormatterOutput
    {
        public StringBuilder Text { get; } = new();
        public override void Write(string text, FormatterTextKind kind) => Text.Append(text);
    }

    private sealed class Image : IDisposable
    {
        private readonly FileStream file;
        private readonly MemoryMappedViewAccessor view;
        private readonly long fileLength;
        public string Path { get; }
        public string Sha256 { get; }
        public bool HasMetadata { get; }
        public PEHeader Header { get; }
        public NativeArchitecture Architecture { get; }
        public IReadOnlyList<NativeSection> Sections { get; }
        public Image(string path, FileStream file, CancellationToken cancellation)
        {
            Path = path;
            this.file = file;
            fileLength = file.Length;
            long inspectionEnd;
            using (var reader = new PEReader(file, PEStreamOptions.LeaveOpen, (int)Math.Min(fileLength, int.MaxValue)))
            {
                var headers = reader.PEHeaders;
                HasMetadata = reader.HasMetadata;
                Header = headers.PEHeader ?? throw new InvalidDataException("A PE optional header is required.");
                Architecture = headers.CoffHeader.Machine switch
                {
                    Machine.Amd64 when Header.Magic == PEMagic.PE32Plus => NativeArchitecture.X64,
                    Machine.I386 when Header.Magic == PEMagic.PE32 => NativeArchitecture.X86,
                    _ => throw new NotSupportedException("Native recovery currently supports Windows x86 and x64 PE images only.")
                };
                if (Header.SizeOfImage <= 0 || Header.SizeOfHeaders <= 0 || Header.SizeOfHeaders > fileLength ||
                    Header.SizeOfHeaders > Header.SizeOfImage || Header.AddressOfEntryPoint < 0 || Header.AddressOfEntryPoint >= Header.SizeOfImage ||
                    Header.ImageBase > ulong.MaxValue - (uint)Header.SizeOfImage)
                    throw new InvalidDataException("The PE image header has invalid bounds.");
                if (headers.SectionHeaders.Length is < 1 or > 96) throw new InvalidDataException("PE images must contain 1–96 sections.");
                inspectionEnd = Header.SizeOfHeaders;
                var sections = new List<NativeSection>();
                foreach (var section in headers.SectionHeaders)
                {
                    if (section.VirtualAddress < 0 || section.VirtualSize < 0)
                        throw new InvalidDataException("A PE section has invalid bounds.");
                    var item = new NativeSection(section.Name, (uint)section.VirtualAddress, (uint)section.VirtualSize,
                        (uint)section.PointerToRawData, (uint)section.SizeOfRawData,
                        section.SectionCharacteristics.HasFlag(SectionCharacteristics.MemRead), section.SectionCharacteristics.HasFlag(SectionCharacteristics.MemWrite), section.SectionCharacteristics.HasFlag(SectionCharacteristics.MemExecute));
                    uint span = MappedSize(item);
                    if ((ulong)item.Rva + span > (uint)Header.SizeOfImage || (span > 0 && item.Rva < Header.SizeOfHeaders) ||
                        (item.RawSize > 0 && ((ulong)item.RawOffset + item.RawSize > (ulong)fileLength || item.RawOffset < Header.SizeOfHeaders)))
                        throw new InvalidDataException("A PE section extends beyond the image or file, or overlaps its headers.");
                    foreach (var existing in sections)
                        if (Overlaps(item.Rva, span, existing.Rva, MappedSize(existing)) || Overlaps(item.RawOffset, item.RawSize, existing.RawOffset, existing.RawSize))
                            throw new InvalidDataException("Overlapping PE sections cannot be inspected unambiguously.");
                    sections.Add(item);
                    if (item.RawSize > 0) inspectionEnd = Math.Max(inspectionEnd, (long)item.RawOffset + FileBackedSize(item));
                }
                Sections = sections.ToArray();
            }
            Sha256 = NativeGameDetection.HashFile(file, cancellation);
            // The read-only view pages in requested table data without allocating a file-sized buffer.
            // A trailing pack still contributes to SHA-256 even when it lies beyond this view.
            using var mapping = MemoryMappedFile.CreateFromFile(file, null, 0, MemoryMappedFileAccess.Read, HandleInheritability.None, leaveOpen: true);
            view = mapping.CreateViewAccessor(0, inspectionEnd, MemoryMappedFileAccess.Read);
        }
        public NativeSection? SectionAt(uint rva, uint size)
        {
            ulong end = (ulong)rva + size;
            if (size == 0 || end > (uint)Header.SizeOfImage) return null;
            // Sections were validated as disjoint when the image was opened.
            for (int i = 0; i < Sections.Count; i++)
            {
                var section = Sections[i];
                if (rva >= section.Rva && end <= (ulong)section.Rva + MappedSize(section)) return section;
            }
            return null;
        }
        public bool TryMap(uint rva, uint size, out long offset)
        {
            offset = 0;
            if (size == 0) return false;
            if ((ulong)rva + size <= (uint)Header.SizeOfHeaders) { offset = rva; return true; }
            var section = SectionAt(rva, size);
            if (section is null || (ulong)rva - section.Rva + size > section.RawSize) return false;
            ulong raw = (ulong)section.RawOffset + rva - section.Rva;
            if (raw + size > (ulong)fileLength) return false;
            offset = (long)raw; return true;
        }
        public long Map(uint rva, uint size) => TryMap(rva, size, out long offset) ? offset : throw new InvalidDataException($"RVA 0x{rva:X8} is outside file-backed PE data.");
        public ushort U16(long offset) => view.ReadUInt16(offset);
        public uint U32(long offset) => view.ReadUInt32(offset);
        public ulong U64(long offset) => view.ReadUInt64(offset);
        public byte[] ReadBytes(long offset, int count)
        {
            if (count == 0) return [];
            var bytes = new byte[count];
            if (view.ReadArray(offset, bytes, 0, count) != count) throw new InvalidDataException("The PE data range is truncated.");
            return bytes;
        }
        public string StringAt(uint rva)
        {
            long start = Map(rva, 1);
            int length = 0;
            while (length < 4096)
            {
                long current = Map(Add(rva, (uint)length), 1);
                if (current != start + length) throw new InvalidDataException("A PE string crosses an unmapped section boundary.");
                if (view.ReadByte(current) == 0) return Encoding.UTF8.GetString(ReadBytes(start, length));
                length++;
            }
            throw new InvalidDataException("A PE string was not terminated within 4,096 bytes.");
        }
        private static bool Overlaps(uint first, uint firstSize, uint second, uint secondSize) => firstSize > 0 && secondSize > 0 && first < (ulong)second + secondSize && second < (ulong)first + firstSize;
        public void Dispose()
        {
            view.Dispose();
            file.Dispose();
        }
    }
}
