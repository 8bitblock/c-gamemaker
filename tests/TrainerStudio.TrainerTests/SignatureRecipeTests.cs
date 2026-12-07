using System.ComponentModel;
using System.Text.Json;
using TrainerStudio.Core;
using TrainerStudio.Memory;
using Xunit;

namespace TrainerStudio.TrainerTests;

public sealed class SignatureRecipeTests
{
    [Theory]
    [InlineData(ValueKind.Int8, 1)]
    [InlineData(ValueKind.Int32, 4)]
    [InlineData(ValueKind.Float64, 8)]
    public void CapturedDataSignaturesFollowChangedModuleBaseAndDataOffset(ValueKind kind, int width)
    {
        var first = new FakeMemory();
        var original = new AddressRecipe { Kind = AddressKind.ModuleOffset, Module = "Game.dll", Offset = 0x300 };
        string before = JsonSerializer.Serialize(original);
        var result = SignatureCreator.Create(first, new(original, kind, first.Id));
        var recipe = Assert.IsType<AddressRecipe>(result.Recipe);
        Assert.Equal(AddressKind.Pattern, recipe.Kind);
        Assert.Equal(first.Id, result.SessionId);
        Assert.Equal(TypedValues.Format(first.Read(first.ModuleBase + 0x300, width), kind), result.Value);
        Assert.Equal(before, JsonSerializer.Serialize(original));
        byte?[] signature = AddressRecipeResolver.ParsePattern(recipe.Pattern);
        Assert.True(signature.Count(value => value.HasValue) >= 16);
        Assert.All(signature.Skip((int)recipe.PatternOffset).Take(width), value => Assert.Null(value));
        Assert.Null(recipe.SessionId); Assert.Equal(0UL, recipe.Address);

        var next = new FakeMemory(moduleBase: 0x600000);
        MoveSignature(first, next, recipe, first.ModuleBase + 0x300, next.ModuleBase + 0x800);
        Array.Fill(next.ModuleBytes, (byte)0x42, 0x800, width);
        Assert.Equal(next.ModuleBase + 0x800, AddressRecipeResolver.Resolve(next, recipe, default));
        Assert.Equal(0, first.Writes); Assert.Equal(0, next.Writes);
    }

    [Theory]
    [InlineData(4)]
    [InlineData(8)]
    public void CapturedPointerSignaturesFollowMovedRootAndObjectWithoutRegeneration(int pointerSize)
    {
        var first = new FakeMemory(pointerSize);
        first.PutPointer(first.ModuleBase + 0x300, first.HeapBase + 0x200);
        var original = new AddressRecipe { Kind = AddressKind.PointerChain, Module = "Game.dll", Offset = 0x300, PointerOffsets = [0x18] };
        var recipe = Assert.IsType<AddressRecipe>(SignatureCreator.Create(first, new(original, ValueKind.Int32, first.Id)).Recipe);
        Assert.Equal(AddressKind.PatternPointerChain, recipe.Kind);
        var moved = SignatureCreator.Create(first, new(original, ValueKind.Int32, first.Id, first.HeapBase + 0x218 + 1));
        Assert.Null(moved.Recipe); Assert.Contains("no longer reaches", moved.Message);
        byte?[] signature = AddressRecipeResolver.ParsePattern(recipe.Pattern);
        Assert.All(signature.Skip((int)recipe.PatternOffset).Take(8), value => Assert.Null(value));
        Assert.Equal(new long[] { 0x18 }, recipe.PointerOffsets);
        var next = new FakeMemory(pointerSize, moduleBase: 0x600000, heapBase: 0xA00000);
        MoveSignature(first, next, recipe, first.ModuleBase + 0x300, next.ModuleBase + 0x900);
        next.PutPointer(next.ModuleBase + 0x900, next.HeapBase + 0x400);
        Assert.Equal(next.HeapBase + 0x418, AddressRecipeResolver.Resolve(next, recipe, default));
        next.PutPointer(next.ModuleBase + 0x900, next.HeapBase + 0x600);
        Assert.Equal(next.HeapBase + 0x618, AddressRecipeResolver.Resolve(next, recipe, default));
        next.PutPointer(next.ModuleBase + 0x900, 0);
        Assert.Contains("null pointer", Assert.Throws<InvalidOperationException>(() => AddressRecipeResolver.Resolve(next, recipe, default)).Message);
    }

    [Theory]
    [InlineData(4, false)]
    [InlineData(8, false)]
    [InlineData(8, true)]
    public void RelativeSignaturesReadSignedDisplacementsBeforeFollowingPointers(int pointerSize, bool negativeDisplacement)
    {
        var memory = new FakeMemory(pointerSize, moduleBase: negativeDisplacement ? 0xA00000UL : 0x400000UL, heapBase: 0x800000);
        const int displacementOffset = 0x310;
        ulong displacementAddress = memory.ModuleBase + displacementOffset;
        ulong root = memory.HeapBase + 0x100;
        memory.PutInt32(displacementAddress, checked((int)((long)root - (long)(displacementAddress + 4))));
        memory.PutPointer(root, memory.HeapBase + 0x600);
        var pattern = Enumerable.Range(0, 32).Select(index => index is >= 16 and < 20 ? "??" : memory.ModuleBytes[0x300 + index].ToString("X2"));
        var recipe = new AddressRecipe { Kind = AddressKind.PatternPointerChain, Module = "Game.dll", Pattern = string.Join(" ", pattern), PatternOffset = 16, PatternRelative32 = true, PointerOffsets = [0x20] };
        Assert.Equal(memory.HeapBase + 0x620, AddressRecipeResolver.Resolve(memory, recipe, default));
        recipe.PointerOffsets.Clear();
        Assert.Equal(root, AddressRecipeResolver.Resolve(memory, recipe, default));
        recipe.Kind = AddressKind.Pattern;
        Assert.Throws<ArgumentException>(() => AddressRecipeResolver.Resolve(memory, recipe, default));
    }

    [Fact]
    public void PatternPointerRecipesCannotSilentlyResolveTheRootWithoutADereference()
    {
        var memory = new FakeMemory();
        string pattern = string.Join(" ", memory.ModuleBytes.Skip(0x300).Take(24).Select(value => value.ToString("X2")));
        var recipe = new AddressRecipe { Kind = AddressKind.PatternPointerChain, Module = "Game.dll", Pattern = pattern, PatternOffset = 0 };
        Assert.Contains("pointer offset or a relative32", Assert.Throws<ArgumentException>(() => AddressRecipeResolver.Resolve(memory, recipe, default)).Message);
        var captured = SignatureCreator.Create(memory, new(recipe, ValueKind.Int32, memory.Id));
        Assert.Null(captured.Recipe);
        Assert.Contains("pointer offset or a relative32", captured.Message);
    }

    [Fact]
    public void SignatureFailureAndAmbiguityNeverFallBackToTheOldOffset()
    {
        var memory = new FakeMemory();
        var recipe = Assert.IsType<AddressRecipe>(SignatureCreator.Create(memory,
            new(new() { Kind = AddressKind.ModuleOffset, Module = "Game.dll", Offset = 0x300 }, ValueKind.Int32, memory.Id)).Recipe);
        int start = 0x300 - (int)recipe.PatternOffset;
        int length = AddressRecipeResolver.ParsePattern(recipe.Pattern).Length;
        Array.Copy(memory.ModuleBytes, start, memory.ModuleBytes, 0x800, length);
        Assert.Contains("multiple locations", Assert.Throws<InvalidOperationException>(() => AddressRecipeResolver.Resolve(memory, recipe, default)).Message);
        Array.Clear(memory.ModuleBytes);
        Assert.Contains("did not match", Assert.Throws<InvalidOperationException>(() => AddressRecipeResolver.Resolve(memory, recipe, default)).Message);
    }

    [Fact]
    public void AReadFailureAfterAMatchCannotBeReportedAsUnique()
    {
        var memory = new FakeMemory(moduleLength: 131072);
        string pattern = string.Join(" ", memory.ModuleBytes.Take(24).Select(value => value.ToString("X2")));
        memory.FailReadAt = memory.ModuleBase + 65536;
        Assert.Contains("scanned completely", Assert.Throws<InvalidOperationException>(() =>
            AddressRecipeResolver.FindUniquePattern(memory, memory.Modules()[0], pattern, default)).Message);
    }

    [Theory]
    [InlineData(0x300, 0)]   // At the first readable byte after the gap.
    [InlineData(0x1fc, 28)]  // Last complete Int32 before the gap.
    [InlineData(0xffc, 28)]  // Last complete Int32 in the module.
    public void CaptureUsesOneSidedEvidenceAtReadableBoundaries(int offset, int maskOffset)
    {
        var memory = new FakeMemory { UnreadableGap = (0x200, 0x300) };
        var original = new AddressRecipe { Kind = AddressKind.ModuleOffset, Module = "Game.dll", Offset = offset };
        var capture = SignatureCreator.Create(memory, new(original, ValueKind.Int32, memory.Id));
        var recipe = Assert.IsType<AddressRecipe>(capture.Recipe);
        Assert.Equal(maskOffset, recipe.PatternOffset);
        Assert.Equal(memory.ModuleBase + (ulong)offset, AddressRecipeResolver.Resolve(memory, recipe, default));

        original.Offset = 0x1fe;
        Assert.Null(SignatureCreator.Create(memory, new(original, ValueKind.Int32, memory.Id)).Recipe);
    }

    [Theory]
    [InlineData(4)]
    [InlineData(8)]
    public void CaptureMasksTheWholePointerAtTheEndOfItsModule(int pointerSize)
    {
        var memory = new FakeMemory(pointerSize);
        int offset = memory.ModuleBytes.Length - pointerSize;
        memory.PutPointer(memory.ModuleBase + (ulong)offset, memory.HeapBase);
        var chain = new AddressRecipe { Kind = AddressKind.PointerChain, Module = "Game.dll", Offset = offset, PointerOffsets = [12] };
        var recipe = Assert.IsType<AddressRecipe>(SignatureCreator.Create(memory, new(chain, ValueKind.Int32, memory.Id)).Recipe);
        var pattern = AddressRecipeResolver.ParsePattern(recipe.Pattern);
        Assert.Equal(pointerSize, pattern.Length - recipe.PatternOffset);
        Assert.All(pattern.Skip((int)recipe.PatternOffset), value => Assert.Null(value));
        Assert.Equal(memory.HeapBase + 12, AddressRecipeResolver.Resolve(memory, recipe, default));
    }

    [Fact]
    public void AGapCannotCreateACompositeMatchOrHideADuplicateOfABoundarySignature()
    {
        var memory = new FakeMemory { UnreadableGap = (0x200, 0x300) };
        var module = memory.Modules()[0];
        byte[] stitched = [.. memory.ModuleBytes[0x1fc..0x200], .. memory.ModuleBytes[0x300..0x304]];
        Assert.Contains("did not match", Assert.Throws<InvalidOperationException>(() =>
            AddressRecipeResolver.FindUniquePattern(memory, module, string.Join(' ', stitched.Select(b => b.ToString("X2"))), default)).Message);
        Array.Copy(memory.ModuleBytes, 0x300, memory.ModuleBytes, 0x800, 128);
        var original = new AddressRecipe { Kind = AddressKind.ModuleOffset, Module = module.Name, Offset = 0x300 };
        var result = SignatureCreator.Create(memory, new(original, ValueKind.Int32, memory.Id));
        Assert.Null(result.Recipe);
        Assert.Contains("more than one location", result.Message);
    }

    [Fact]
    public void ARegionEnumerationFailureAfterAMatchCannotBeReportedAsUnique()
    {
        var memory = new FakeMemory(moduleLength: 131072) { FailEnumeration = true };
        string pattern = string.Join(" ", memory.ModuleBytes.Take(24).Select(value => value.ToString("X2")));
        Assert.Throws<Win32Exception>(() => AddressRecipeResolver.FindUniquePattern(memory, memory.Modules()[0], pattern, default));
        var recipe = new AddressRecipe { Kind = AddressKind.ModuleOffset, Module = "Game.dll", Offset = 0x300 };
        Assert.Null(SignatureCreator.Create(memory, new(recipe, ValueKind.Int32, memory.Id)).Recipe);
    }

    [Fact]
    public void PatternScanHandlesSignaturesAcrossReadChunksAndAdjacentRegions()
    {
        var memory = new FakeMemory(moduleLength: 131072) { SplitRegion = true };
        string pattern = string.Join(" ", memory.ModuleBytes.Skip(65530).Take(24).Select(value => value.ToString("X2")));
        Assert.Equal(memory.ModuleBase + 65530, AddressRecipeResolver.FindUniquePattern(memory, memory.Modules()[0], pattern, default));
    }

    [Fact]
    public void WildcardsAndOverlappingAnchorHitsRemainCorrectAtChunkBoundaries()
    {
        var memory = new FakeMemory(moduleLength: 131072) { SplitRegion = true };
        Array.Clear(memory.ModuleBytes);
        byte[] marker = [0xD7, 1, 0xAA, 0xAA, 0xAA, 0xAA, 0xAA, 2, 0xEF];
        marker.CopyTo(memory.ModuleBytes, 65532);
        const string pattern = "?? D7 ?? AA AA AA AA AA ?? EF ??";
        Assert.Equal(memory.ModuleBase + 65531, AddressRecipeResolver.FindUniquePattern(memory, memory.Modules()[0], pattern, default));
        Assert.Contains("multiple locations", Assert.Throws<InvalidOperationException>(() =>
            AddressRecipeResolver.FindUniquePattern(memory, memory.Modules()[0], "?? AA AA AA AA ??", default)).Message);
    }

    [Fact]
    public void DiscoveryRejectsPaddingHeapOffsetsAndAmbiguousModuleNames()
    {
        var memory = new FakeMemory();
        var recipe = new AddressRecipe { Kind = AddressKind.ModuleOffset, Module = "Game.dll", Offset = 0x300 };
        Array.Fill(memory.ModuleBytes, (byte)0);
        Assert.Null(SignatureCreator.Create(memory, new(recipe, ValueKind.Int32, memory.Id)).Recipe);
        recipe.Offset = checked((long)(memory.HeapBase + 0x200 - memory.ModuleBase));
        Assert.Contains("outside its module", SignatureCreator.Create(memory, new(recipe, ValueKind.Int32, memory.Id)).Message);
        memory.DuplicateModuleName = true;
        recipe.Module = "C:/game/Game.dll"; recipe.Offset = 0x300;
        Assert.Contains("basename is ambiguous", SignatureCreator.Create(memory, new(recipe, ValueKind.Int32, memory.Id)).Message);
    }

    [Fact]
    public void ExistingPatternsAreCheckedAndUnavailablePatternsAreNotReplaced()
    {
        var memory = new FakeMemory();
        var original = new AddressRecipe { Kind = AddressKind.ModuleOffset, Module = "Game.dll", Offset = 0x300 };
        var recipe = Assert.IsType<AddressRecipe>(SignatureCreator.Create(memory, new(original, ValueKind.Int32, memory.Id)).Recipe);
        recipe.Offset = long.MinValue; recipe.PointerOffsets = [999]; // Ignored legacy pattern settings must not disqualify a valid normalized result.
        var verified = SignatureCreator.Create(memory, new(recipe, ValueKind.Int32, memory.Id));
        Assert.NotNull(verified.Recipe); Assert.Equal(recipe.Pattern, verified.Recipe.Pattern);
        Assert.Equal(0, verified.Recipe.Offset); Assert.Empty(verified.Recipe.PointerOffsets);
        Array.Clear(memory.ModuleBytes);
        var failed = SignatureCreator.Create(memory, new(recipe, ValueKind.Int32, memory.Id));
        Assert.Null(failed.Recipe); Assert.Contains("did not match", failed.Message);
    }

    [Fact]
    public void StaleRequestsCancellationUnknownKindsAndOverflowStopResolution()
    {
        var memory = new FakeMemory();
        var recipe = new AddressRecipe { Kind = AddressKind.ModuleOffset, Module = "Game.dll", Offset = 0x300 };
        Assert.Throws<InvalidOperationException>(() => SignatureCreator.Create(memory, new(recipe, ValueKind.Int32, Guid.NewGuid())));
        using var cancellation = new CancellationTokenSource(); cancellation.Cancel();
        Assert.Throws<OperationCanceledException>(() => SignatureCreator.Create(memory, new(recipe, ValueKind.Int32, memory.Id), cancellation.Token));
        recipe.Kind = (AddressKind)999;
        Assert.Throws<ArgumentException>(() => AddressRecipeResolver.Resolve(memory, recipe, default));
        recipe.Kind = AddressKind.ModuleOffset; recipe.Offset = long.MinValue;
        Assert.Throws<OverflowException>(() => AddressRecipeResolver.Resolve(memory, recipe, default));
    }

    private static void MoveSignature(FakeMemory first, FakeMemory next, AddressRecipe recipe, ulong oldTarget, ulong newTarget)
    {
        int length = AddressRecipeResolver.ParsePattern(recipe.Pattern).Length;
        int oldStart = checked((int)(oldTarget - first.ModuleBase - (ulong)recipe.PatternOffset));
        int newStart = checked((int)(newTarget - next.ModuleBase - (ulong)recipe.PatternOffset));
        Array.Clear(next.ModuleBytes);
        Array.Copy(first.ModuleBytes, oldStart, next.ModuleBytes, newStart, length);
    }

    private sealed class FakeMemory : IRecipeMemory
    {
        public Guid Id { get; } = Guid.NewGuid();
        public int PointerSize { get; }
        public ulong ModuleBase { get; }
        public ulong HeapBase { get; }
        public byte[] ModuleBytes { get; }
        public byte[] HeapBytes { get; } = new byte[4096];
        public bool DuplicateModuleName { get; set; }
        public bool SplitRegion { get; set; }
        public bool FailEnumeration { get; set; }
        public (int Start, int End)? UnreadableGap { get; init; }
        public ulong? FailReadAt { get; set; }
        public int Writes => 0; // The production interface deliberately exposes no write operation.

        public FakeMemory(int pointerSize = 8, ulong moduleBase = 0x400000, ulong heapBase = 0x800000, int moduleLength = 4096)
        {
            PointerSize = pointerSize; ModuleBase = moduleBase; HeapBase = heapBase;
            ModuleBytes = new byte[moduleLength]; new Random(291).NextBytes(ModuleBytes);
        }
        public IReadOnlyList<TargetModule> Modules() => DuplicateModuleName
            ? [new("Game.dll", "C:/game/Game.dll", ModuleBase, (uint)ModuleBytes.Length), new("Game.dll", "C:/other/Game.dll", 0xC00000, 4096)]
            : [new("Game.dll", "C:/game/Game.dll", ModuleBase, (uint)ModuleBytes.Length)];
        public IEnumerable<MemoryRegion> Regions(ulong start, ulong end)
        {
            if (UnreadableGap is { } gap)
            {
                yield return new(ModuleBase, (ulong)gap.Start, true);
                yield return new(ModuleBase + (ulong)gap.End, (ulong)(ModuleBytes.Length - gap.End), true);
                yield break;
            }
            if (SplitRegion || FailEnumeration)
            {
                yield return new(ModuleBase, 65536, true);
                if (FailEnumeration) throw new Win32Exception(299, "Incomplete region enumeration.");
                yield return new(ModuleBase + 65536, (ulong)ModuleBytes.Length - 65536, true);
            }
            else yield return new(ModuleBase, (ulong)ModuleBytes.Length, true);
        }
        public byte[] Read(ulong address, int count)
        {
            if (UnreadableGap is { } gap && address < ModuleBase + (ulong)gap.End && address + (ulong)count > ModuleBase + (ulong)gap.Start)
                throw new Win32Exception(299);
            if (FailReadAt is { } failure && address <= failure && failure - address < (ulong)count) throw new Win32Exception(299);
            var (bytes, offset) = Locate(address, count); return bytes.AsSpan(offset, count).ToArray();
        }
        public void PutPointer(ulong address, ulong value)
        {
            var (bytes, offset) = Locate(address, PointerSize);
            (PointerSize == 4 ? BitConverter.GetBytes(checked((uint)value)) : BitConverter.GetBytes(value)).CopyTo(bytes, offset);
        }
        public void PutInt32(ulong address, int value)
        {
            var (bytes, offset) = Locate(address, 4); BitConverter.GetBytes(value).CopyTo(bytes, offset);
        }
        private (byte[] Bytes, int Offset) Locate(ulong address, int count)
        {
            if (address >= ModuleBase && address - ModuleBase <= (ulong)ModuleBytes.Length && (ulong)count <= (ulong)ModuleBytes.Length - (address - ModuleBase))
                return (ModuleBytes, checked((int)(address - ModuleBase)));
            if (address >= HeapBase && address - HeapBase <= (ulong)HeapBytes.Length && (ulong)count <= (ulong)HeapBytes.Length - (address - HeapBase))
                return (HeapBytes, checked((int)(address - HeapBase)));
            throw new Win32Exception(299);
        }
    }
}
