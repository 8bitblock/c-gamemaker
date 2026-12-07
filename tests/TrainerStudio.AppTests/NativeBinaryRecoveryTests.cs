using System.Buffers.Binary;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using TrainerStudio.App.Services;
using Xunit;

namespace TrainerStudio.AppTests;

public sealed class NativeBinaryRecoveryTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LoadsRealPeTablesStringsAndArchitectureWithoutExecutingAnything(bool x64)
    {
        using var fixture = new NativeFixture(x64);
        var binary = await NativeBinaryRecovery.LoadAsync(fixture.Path);
        Assert.Equal(Path.GetFullPath(fixture.Path), binary.Path);
        Assert.Equal(Path.GetFileName(fixture.Path), binary.Module);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(fixture.Bytes)), binary.Sha256);
        Assert.Equal(x64 ? NativeArchitecture.X64 : NativeArchitecture.X86, binary.Architecture);
        Assert.Equal(x64 ? 0x140000000UL : 0x400000UL, binary.ImageBase);
        Assert.Equal(0x5000u, binary.ImageSize);
        Assert.Equal(0x1000u, binary.EntryPointRva);
        Assert.Equal(4, binary.Sections.Count);
        Assert.True(binary.Sections.Single(section => section.Name == ".data").Writable);
        Assert.True(binary.Sections.Single(section => section.Name == ".text").Executable);
        Assert.Contains(binary.Imports, import => import.Module == "KERNEL32.dll" && import.Name == "GetTickCount" && import.IatRva == 0x3000);
        Assert.Contains(binary.Imports, import => import.Name == "#7");
        Assert.Contains(binary.Exports, export => export.Name == "DataValue" && export.Rva == 0x3008 && export.Forwarder is null);
        Assert.Contains(binary.Exports, export => export.Name == "Forwarded" && export.Forwarder == "Other.Real");
        var function = Assert.Single(binary.Functions, function => function.Name == "GetValue");
        Assert.Equal(0x1000u, function.Rva);
        Assert.Equal(x64 ? 7u : 0u, function.Size);
        Assert.DoesNotContain(binary.Functions, function => function.Name is "DataValue" or "Forwarded");
        if (x64) Assert.Contains(binary.Functions, function => function.Rva == 0x1020 && function.Size == 6 && function.Source == "x64 exception table");
        else Assert.Contains(binary.Warnings, warning => warning.Contains("x86 function discovery", StringComparison.Ordinal));
        Assert.Contains(binary.Strings, value => value.Text == "PlayerCash" && value.Rva == 0x2280 && value.Encoding == "ASCII");
        Assert.Contains(binary.Strings, value => value.Text == "Lives" && value.Rva == 0x22A0 && value.Encoding == "UTF-16LE");
        Assert.All(binary.Strings, value => Assert.InRange(value.Text.Length, 4, 256));
        Assert.Equal(binary.Sha256, (await NativeBinaryRecovery.LoadAsync(fixture.Path)).Sha256);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExportAliasesRemainSearchableWhileSharingOneFunction(bool x64)
    {
        using var fixture = new NativeFixture(x64);
        // Two public names for ordinal 1, and an ordinal-only export for the same code.
        fixture.U16(0x652, 0);
        fixture.U32(0x634, 0x1000);
        fixture.Save();
        var binary = await NativeBinaryRecovery.LoadAsync(fixture.Path);
        Assert.Contains(binary.Exports, item => item.Name == "GetValue" && item.Ordinal == 1 && item.Rva == 0x1000);
        Assert.Contains(binary.Exports, item => item.Name == "DataValue" && item.Ordinal == 1 && item.Rva == 0x1000);
        Assert.Contains(binary.Exports, item => item.Name == "#2" && item.Ordinal == 2 && item.Rva == 0x1000);
        var function = Assert.Single(binary.Functions, item => item.Rva == 0x1000);
        Assert.Equal("GetValue", function.Name);
        Assert.Equal(x64 ? "export; x64 exception table" : "export; length unknown", function.Source);
    }

    [Fact]
    public async Task TypeNameDiscoverySurvivesOrdinaryStringLimitAndExcludesCodeAndEmbeddedFragments()
    {
        using var fixture = new NativeFixture();
        const int raw = 0xE00, rva = 0x5000, size = 0x20000;
        fixture.Bytes = [.. fixture.Bytes, .. new byte[size]];
        fixture.U16(0x86, 5);
        fixture.U32(0x98 + 56, rva + size);
        fixture.Section(4, ".extra", rva, size, raw, size, 0x40000040);
        for (int i = 0; i < NativeBinaryRecovery.MaximumStrings; i++)
            "item\0"u8.CopyTo(fixture.Bytes.AsSpan(raw + i * 5));
        const int late = 110000;
        ".?AVLatePlayer@@\0.?AVLatePlayer@@\0prefix.?AVFragment@@\0.?AVUnterminated\0"u8.CopyTo(fixture.Bytes.AsSpan(raw + late));
        ".?AVInCode@@\0"u8.CopyTo(fixture.Bytes.AsSpan(0x450));
        fixture.Save();
        var binary = await NativeBinaryRecovery.LoadAsync(fixture.Path);
        Assert.Equal(NativeBinaryRecovery.MaximumStrings, binary.Strings.Count);
        Assert.DoesNotContain(binary.Strings, value => value.Text == ".?AVLatePlayer@@");
        Assert.Equal(new NativeString(rva + late, ".?AVLatePlayer@@", "ASCII"), Assert.Single(binary.TypeNames!));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DisassemblesActualInstructionBytesAtPreferredBaseWithModuleRvas(bool x64)
    {
        using var fixture = new NativeFixture(x64);
        var binary = await NativeBinaryRecovery.LoadAsync(fixture.Path);
        var document = await NativeBinaryRecovery.DisassembleAsync(binary, 0x1000, x64 ? 7 : 6);
        Assert.Equal(binary.Sha256, document.Sha256);
        Assert.Equal(binary.Path, document.BinaryPath);
        Assert.Equal(0x1000u, document.StartRva);
        Assert.Contains("RVA 00001000", document.Text);
        Assert.Contains("mov eax", document.Text);
        Assert.Contains("ret", document.Text);
        Assert.Contains(x64 ? "0x140003008" : "0x403008", document.Text);
        Assert.Contains("operand RVA 0x00003008 (.data)", document.Text);
        Assert.Contains("not recovered C#", document.Text);
        Assert.Empty(document.Warnings);
    }

    [Fact]
    public async Task DisassemblyAnnotatesMappedBranchesAndSkipsDynamicOrSegmentRelativeOperands()
    {
        using var fixture = new NativeFixture();
        byte[] code = [0xE8, 0x1B, 0, 0, 0, 0x8B, 0x00, 0x65, 0x8B, 0x05, 0xF5, 0x1F, 0, 0];
        code.CopyTo(fixture.Bytes, 0x400);
        fixture.Save();
        var binary = await NativeBinaryRecovery.LoadAsync(fixture.Path);
        var document = await NativeBinaryRecovery.DisassembleAsync(binary, 0x1000, code.Length);
        Assert.Contains("branch RVA 0x00001020 (.text)", document.Text);
        Assert.DoesNotContain("operand RVA", document.Text);
    }

    [Fact]
    public async Task DataInspectionRevalidatesRealSectionsAndEntireScalarSpan()
    {
        using var fixture = new NativeFixture();
        var binary = await NativeBinaryRecovery.LoadAsync(fixture.Path);
        var data = await NativeBinaryRecovery.InspectDataTargetAsync(binary, 0x3008, 4, requireWritable: true);
        Assert.Equal(".data", data.Section);
        Assert.True(data.CanWrite); Assert.True(data.IsFileBacked);
        Assert.Equal("2A000000", data.BytesHex);
        Assert.Equal(binary.Sha256, data.Sha256);
        var bss = await NativeBinaryRecovery.InspectDataTargetAsync(binary, 0x3200, 8, requireWritable: true);
        Assert.False(bss.IsFileBacked); Assert.Empty(bss.BytesHex);
        var readOnly = await NativeBinaryRecovery.InspectDataTargetAsync(binary, 0x2280, 4);
        Assert.False(readOnly.CanWrite);
        await Assert.ThrowsAsync<InvalidOperationException>(() => NativeBinaryRecovery.InspectDataTargetAsync(binary, 0x2280, 4, requireWritable: true));
        await Assert.ThrowsAsync<InvalidOperationException>(() => NativeBinaryRecovery.InspectDataTargetAsync(binary, 0x1000, 4));
        await Assert.ThrowsAsync<InvalidOperationException>(() => NativeBinaryRecovery.InspectDataTargetAsync(binary, 0x33FF, 4));
        await Assert.ThrowsAsync<InvalidOperationException>(() => NativeBinaryRecovery.InspectDataTargetAsync(binary, 0x200, 4));
        await Assert.ThrowsAsync<InvalidOperationException>(() => NativeBinaryRecovery.InspectDataTargetAsync(binary, uint.MaxValue, 8));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => NativeBinaryRecovery.InspectDataTargetAsync(binary, 0x3008, 3));
        var forged = binary with { Sections = binary.Sections.Select(section => section with { Writable = true, Executable = false }).ToArray() };
        await Assert.ThrowsAsync<InvalidOperationException>(() => NativeBinaryRecovery.InspectDataTargetAsync(forged, 0x1000, 4, requireWritable: true));
        await Assert.ThrowsAsync<InvalidOperationException>(() => NativeBinaryRecovery.InspectDataTargetAsync(forged, 0x2280, 4, requireWritable: true));
    }

    [Fact]
    public async Task ChangedBinaryAndForgedIdentityInvalidateDisassemblyAndHelperSeeds()
    {
        using var fixture = new NativeFixture();
        var binary = await NativeBinaryRecovery.LoadAsync(fixture.Path);
        await Assert.ThrowsAsync<InvalidOperationException>(() => NativeBinaryRecovery.DisassembleAsync(binary with { Architecture = NativeArchitecture.X86 }, 0x1000));
        await Assert.ThrowsAsync<InvalidOperationException>(() => NativeBinaryRecovery.DisassembleAsync(binary with { ImageBase = 0x400000 }, 0x1000));
        await Assert.ThrowsAsync<InvalidOperationException>(() => NativeBinaryRecovery.InspectDataTargetAsync(binary with { Module = "other.dll" }, 0x3008, 4));
        fixture.Bytes[0xA08] = 99; fixture.Save();
        await Assert.ThrowsAsync<InvalidOperationException>(() => NativeBinaryRecovery.DisassembleAsync(binary, 0x1000));
        await Assert.ThrowsAsync<InvalidOperationException>(() => NativeBinaryRecovery.InspectDataTargetAsync(binary, 0x3008, 4));
        var current = await NativeBinaryRecovery.LoadAsync(fixture.Path);
        Assert.NotEqual(binary.Sha256, current.Sha256);
        Assert.Equal("63000000", (await NativeBinaryRecovery.InspectDataTargetAsync(current, 0x3008, 4)).BytesHex);
    }

    [Fact]
    public async Task MalformedTablesYieldBoundedPartialResultsAndSpecificWarnings()
    {
        using var fixture = new NativeFixture();
        fixture.U32(0x600 + 20, uint.MaxValue);
        fixture.U32(fixture.Directories + 8 + 4, 20); // Missing import descriptor terminator.
        fixture.U32(0xC00 + 4, uint.MaxValue); // Invalid function range.
        fixture.Save();
        var binary = await NativeBinaryRecovery.LoadAsync(fixture.Path);
        Assert.Empty(binary.Exports);
        Assert.Contains(binary.Warnings, warning => warning.Contains("export table exceeds", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(binary.Warnings, warning => warning.Contains("import descriptors", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(binary.Warnings, warning => warning.Contains("exception entries", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(binary.Functions, function => function.Size == uint.MaxValue);
        Assert.Contains(binary.Functions, function => function.Rva == 0x1020);
    }

    [Fact]
    public async Task TruncatedInvalidUnsupportedAndOverlappingImagesAreRejected()
    {
        using var fixture = new NativeFixture();
        await File.WriteAllBytesAsync(fixture.Path, []);
        await Assert.ThrowsAsync<InvalidDataException>(() => NativeBinaryRecovery.LoadAsync(fixture.Path));
        await File.WriteAllBytesAsync(fixture.Path, "not a PE"u8.ToArray());
        await Assert.ThrowsAsync<InvalidDataException>(() => NativeBinaryRecovery.LoadAsync(fixture.Path));
        fixture.Save();
        fixture.U16(0x84, 0xAA64); fixture.Save();
        await Assert.ThrowsAsync<NotSupportedException>(() => NativeBinaryRecovery.LoadAsync(fixture.Path));
        fixture.U16(0x84, 0x8664);
        fixture.U32(fixture.Sections + 2 * 40 + 12, 0x2000); fixture.Save();
        Assert.Contains("Overlapping", (await Assert.ThrowsAsync<InvalidDataException>(() => NativeBinaryRecovery.LoadAsync(fixture.Path))).Message);
        fixture.U32(fixture.Sections + 2 * 40 + 12, 0x3000);
        fixture.U32(fixture.Sections + 16, 0x100000); fixture.Save();
        await Assert.ThrowsAsync<InvalidDataException>(() => NativeBinaryRecovery.LoadAsync(fixture.Path));
    }

    [Fact]
    public async Task DisassemblyClampsSectionsRejectsDataAndMarksUnalignedOrInvalidWindows()
    {
        using var fixture = new NativeFixture();
        fixture.U32(fixture.Sections + 8, 0x400); // Include an executable virtual tail without file bytes.
        fixture.Bytes[0x5FF] = 0x0F; fixture.Save(); // Incomplete two-byte opcode at end of code section.
        var binary = await NativeBinaryRecovery.LoadAsync(fixture.Path);
        await Assert.ThrowsAsync<InvalidOperationException>(() => NativeBinaryRecovery.DisassembleAsync(binary, 0x3008));
        await Assert.ThrowsAsync<InvalidDataException>(() => NativeBinaryRecovery.DisassembleAsync(binary, 0x1200));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => NativeBinaryRecovery.DisassembleAsync(binary, 0x1000, 65537));
        var document = await NativeBinaryRecovery.DisassembleAsync(binary, 0x11FF, 512);
        Assert.Contains(document.Warnings, warning => warning.Contains("section boundary", StringComparison.Ordinal));
        Assert.Contains(document.Warnings, warning => warning.Contains("not a discovered function", StringComparison.Ordinal));
        Assert.Contains(document.Warnings, warning => warning.Contains("invalid or incomplete", StringComparison.Ordinal));
    }

    [Fact]
    public async Task InstructionCountAndFileSizeLimitsAreEnforced()
    {
        using var fixture = new NativeFixture();
        byte[] large = new byte[0x12400]; fixture.Bytes.AsSpan(0, 0x400).CopyTo(large);
        fixture.Bytes = large;
        fixture.U16(0x86, 1);
        fixture.U32(0x98 + 56, 0x14000);
        fixture.Bytes.AsSpan(fixture.Directories, 16 * 8).Clear();
        fixture.U32(fixture.Sections + 8, 0x12000); fixture.U32(fixture.Sections + 16, 0x12000);
        fixture.Bytes.AsSpan(0x400).Fill(0x90); fixture.Save();
        var binary = await NativeBinaryRecovery.LoadAsync(fixture.Path);
        var document = await NativeBinaryRecovery.DisassembleAsync(binary, 0x1000, NativeBinaryRecovery.MaximumDisassemblyBytes);
        Assert.Equal(NativeBinaryRecovery.MaximumInstructions, document.Text.Split('\n').Count(line => line.StartsWith("RVA ", StringComparison.Ordinal)));
        Assert.Contains(document.Warnings, warning => warning.Contains("instruction limit", StringComparison.Ordinal));
        using (var file = File.Create(fixture.Path)) file.SetLength(NativeBinaryRecovery.MaximumFileBytes + 1);
        await Assert.ThrowsAsync<InvalidDataException>(() => NativeBinaryRecovery.LoadAsync(fixture.Path));
    }

    [Fact]
    public async Task PackedSectionUsesItsVirtualExtentForAddressesAndStrings()
    {
        using var fixture = new NativeFixture();
        fixture.Bytes = [.. fixture.Bytes, .. new byte[0x6000]];
        fixture.U16(0x86, 5);
        fixture.U32(0x98 + 56, 0x6000);
        fixture.Section(4, "pck", 0x5000, 8, 0xE00, 0x6000, 0x40000040);
        "PACK\0"u8.CopyTo(fixture.Bytes.AsSpan(0xE00));
        "RawPackPayload\0.?AVRawPackType@@\0ZHitman5\0ZEntityRef\0.?AVZTypeRegistry@@\0"u8.CopyTo(fixture.Bytes.AsSpan(0xE10));
        fixture.Save();

        var identity = NativeGameDetection.Detect(fixture.Path);
        Assert.Equal(NativeGameKind.Native, identity.Kind);
        var snapshot = await NativeBinaryRecovery.LoadForHelperAsync(fixture.Path, identity.Sha256, default);
        Assert.Equal(8u, snapshot.Sections.Single(section => section.Name == "pck").VirtualSize);
        Assert.Contains(snapshot.Strings, item => item.Text == "PACK" && item.Rva == 0x5000);
        Assert.DoesNotContain(snapshot.Strings, item => item.Rva >= 0x5008);
        Assert.DoesNotContain(snapshot.TypeNames!, item => item.Rva >= 0x5008);
        await Assert.ThrowsAsync<InvalidOperationException>(() => NativeBinaryRecovery.InspectDataTargetAsync(snapshot, 0x5010, 4));
    }

    [Fact]
    public async Task LargeHelperFindsDistantPeTablesAndDetectsChangesInTheOverlay()
    {
        using var fixture = new NativeFixture();
        // Place the actual import/export/string section beyond the standalone inspector's file limit.
        uint sectionOffset = checked((uint)NativeBinaryRecovery.MaximumFileBytes + 4096);
        fixture.U32(fixture.Sections + 40 + 20, sectionOffset);
        fixture.Save();
        using (var file = File.OpenWrite(fixture.Path))
        {
            file.Position = sectionOffset;
            file.Write(fixture.Bytes.AsSpan(0x600, 0x400));
            file.WriteByte(0x10);
        }
        var identity = NativeGameDetection.Detect(fixture.Path);
        var snapshot = await NativeBinaryRecovery.LoadForHelperAsync(fixture.Path, identity.Sha256, default);
        Assert.Equal(identity.Sha256, snapshot.Sha256);
        Assert.Contains(snapshot.Exports, item => item.Name == "DataValue" && item.Rva == 0x3008);
        Assert.Contains(snapshot.Imports, item => item.Name == "GetTickCount");
        Assert.Contains(snapshot.Strings, item => item.Text == "PlayerCash" && item.Rva == 0x2280);
        Assert.Contains(snapshot.Functions, item => item.Rva == 0x1020 && item.Size == 6);
        await Assert.ThrowsAsync<InvalidDataException>(() => NativeBinaryRecovery.LoadAsync(fixture.Path));

        using (var file = File.OpenWrite(fixture.Path))
        {
            file.Seek(-1, SeekOrigin.End);
            file.WriteByte(0x20);
        }
        await Assert.ThrowsAsync<IOException>(() => NativeBinaryRecovery.LoadForHelperAsync(fixture.Path, identity.Sha256, default));
    }

    [Fact]
    public async Task CanceledRequestsDoNotPerformInspectionAndLaterCallsStillWork()
    {
        using var fixture = new NativeFixture();
        using var cancellation = new CancellationTokenSource(); cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => NativeBinaryRecovery.LoadAsync(fixture.Path, cancellation.Token));
        var binary = await NativeBinaryRecovery.LoadAsync(fixture.Path);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => NativeBinaryRecovery.DisassembleAsync(binary, 0x1000, 7, cancellation.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => NativeBinaryRecovery.InspectDataTargetAsync(binary, 0x3008, 4, false, cancellation.Token));
        Assert.Contains("mov eax", (await NativeBinaryRecovery.DisassembleAsync(binary, 0x1000, 7)).Text);
    }

    internal sealed class NativeFixture : IDisposable
    {
        public string Directory { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "TrainerStudio.NativeRecoveryTests." + Guid.NewGuid().ToString("N"));
        public string Path => System.IO.Path.Combine(Directory, "Example.dll");
        public byte[] Bytes { get; set; } = new byte[0xE00];
        public int Directories { get; }
        public int Sections { get; }
        public NativeFixture(bool x64 = true)
        {
            System.IO.Directory.CreateDirectory(Directory);
            U16(0, 0x5A4D); U32(0x3C, 0x80); U32(0x80, 0x4550);
            U16(0x84, x64 ? (ushort)0x8664 : (ushort)0x14C); U16(0x86, 4);
            U16(0x94, x64 ? (ushort)0xF0 : (ushort)0xE0); U16(0x96, 0x22);
            int optional = 0x98;
            U16(optional, x64 ? (ushort)0x20B : (ushort)0x10B);
            U32(optional + 4, 0x200); U32(optional + 8, 0x800); U32(optional + 16, 0x1000); U32(optional + 20, 0x1000);
            if (x64) U64(optional + 24, 0x140000000); else { U32(optional + 24, 0x3000); U32(optional + 28, 0x400000); }
            U32(optional + 32, 0x1000); U32(optional + 36, 0x200); U16(optional + 40, 6); U16(optional + 48, 6);
            U32(optional + 56, 0x5000); U32(optional + 60, 0x400); U16(optional + 68, 3);
            U32(optional + (x64 ? 108 : 92), 16);
            Directories = optional + (x64 ? 112 : 96);
            U32(Directories, 0x2000); U32(Directories + 4, 0x100);
            U32(Directories + 8, 0x2100); U32(Directories + 12, 40);
            if (x64) { U32(Directories + 24, 0x4000); U32(Directories + 28, 24); }
            Sections = optional + (x64 ? 0xF0 : 0xE0);
            Section(0, ".text", 0x1000, 0x200, 0x400, 0x200, 0x60000020);
            Section(1, ".rdata", 0x2000, 0x400, 0x600, 0x400, 0x40000040);
            Section(2, ".data", 0x3000, 0x400, 0xA00, 0x200, 0xC0000040);
            Section(3, ".pdata", 0x4000, 0x200, 0xC00, 0x200, 0x40000040);
            (x64 ? new byte[] { 0x8B, 0x05, 0x02, 0x20, 0, 0, 0xC3 } : new byte[] { 0xA1, 0x08, 0x30, 0x40, 0, 0xC3 }).CopyTo(Bytes, 0x400);
            new byte[] { 0x55, 0x48, 0x89, 0xE5, 0x5D, 0xC3 }.CopyTo(Bytes, 0x420);
            U32(0x600 + 16, 1); U32(0x600 + 20, 3); U32(0x600 + 24, 3);
            U32(0x600 + 28, 0x2030); U32(0x600 + 32, 0x2040); U32(0x600 + 36, 0x2050);
            U32(0x630, 0x1000); U32(0x634, 0x3008); U32(0x638, 0x2090);
            U32(0x640, 0x2060); U32(0x644, 0x2070); U32(0x648, 0x2080);
            U16(0x650, 0); U16(0x652, 1); U16(0x654, 2);
            Ascii(0x660, "GetValue"); Ascii(0x670, "DataValue"); Ascii(0x680, "Forwarded"); Ascii(0x690, "Other.Real");
            U32(0x700, 0x2180); U32(0x70C, 0x2150); U32(0x710, 0x3000); Ascii(0x750, "KERNEL32.dll");
            if (x64) { U64(0x780, 0x21C0); U64(0x788, 0x8000000000000007); }
            else { U32(0x780, 0x21C0); U32(0x784, 0x80000007); }
            Ascii(0x7C2, "GetTickCount");
            Ascii(0x880, "PlayerCash"); Encoding.Unicode.GetBytes("Lives\0").CopyTo(Bytes, 0x8A0);
            Bytes[0x8E0] = 1; U32(0xA08, 42);
            U32(0xC00, 0x1000); U32(0xC04, 0x1007); U32(0xC08, 0x22E0);
            U32(0xC0C, 0x1020); U32(0xC10, 0x1026); U32(0xC14, 0x22E0);
            Save();
        }
        internal void Section(int index, string name, uint rva, uint virtualSize, uint rawOffset, uint rawSize, uint flags)
        {
            int offset = Sections + index * 40; Encoding.ASCII.GetBytes(name).CopyTo(Bytes, offset);
            U32(offset + 8, virtualSize); U32(offset + 12, rva); U32(offset + 16, rawSize); U32(offset + 20, rawOffset); U32(offset + 36, flags);
        }
        public void U16(int offset, ushort value) => BinaryPrimitives.WriteUInt16LittleEndian(Bytes.AsSpan(offset), value);
        public void U32(int offset, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(Bytes.AsSpan(offset), value);
        private void U64(int offset, ulong value) => BinaryPrimitives.WriteUInt64LittleEndian(Bytes.AsSpan(offset), value);
        private void Ascii(int offset, string value) => Encoding.ASCII.GetBytes(value + "\0").CopyTo(Bytes, offset);
        public void Save() => File.WriteAllBytes(Path, Bytes);
        public void Dispose()
        {
            string target = System.IO.Path.GetFullPath(Directory);
            if (!target.StartsWith(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "TrainerStudio.NativeRecoveryTests."), StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Unexpected test cleanup path.");
            System.IO.Directory.Delete(target, recursive: true);
        }
    }
}
