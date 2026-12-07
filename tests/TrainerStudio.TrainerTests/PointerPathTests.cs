using System.Diagnostics;
using TrainerStudio.Core;
using TrainerStudio.Memory;
using Xunit;

namespace TrainerStudio.TrainerTests;

public sealed class PointerPathTests
{
    [Theory]
    [InlineData(4)]
    [InlineData(8)]
    public async Task DiscoversModuleRootedChainsWithCorrectDereferenceOrder(int pointerSize)
    {
        var memory = Chain(pointerSize);
        await using var searcher = new PointerPathSearcher();
        var started = await searcher.StartAsync(memory, new(memory.HeapBase + 0x410, memory.Id));
        var result = await Finished(searcher);
        Assert.Equal("completed", result.State); Assert.Null(result.Error);
        Assert.Equal(started.SearchId, result.SearchId); Assert.Equal(memory.Id, result.SessionId);
        var candidate = Assert.Single(result.Candidates);
        Assert.Equal(AddressKind.PointerChain, candidate.Recipe.Kind);
        Assert.Equal("Game.exe", candidate.Recipe.Module); Assert.Equal(0x80, candidate.Recipe.Offset);
        Assert.Equal(new long[] { 0x20, 0x10 }, candidate.Recipe.PointerOffsets);
        Assert.Equal(2, candidate.Dereferences);
        Assert.Equal(memory.HeapBase + 0x410, memory.Resolve(candidate.Recipe, () => { }));
        Assert.True(memory.ModuleReadCount > 0); // The root region is deliberately read-only.
    }

    [Fact]
    public async Task HeapAddressIsNeverConvertedToAConvenientModuleOffset()
    {
        var memory = new FakeMemory();
        await using var searcher = new PointerPathSearcher();
        await searcher.StartAsync(memory, new(memory.HeapBase + 0x410, memory.Id));
        var result = await Finished(searcher);
        Assert.Empty(result.Candidates); Assert.False(result.Truncated);
        await searcher.StartAsync(memory, new(memory.ModuleBase + 0x100, memory.Id));
        result = await Finished(searcher);
        Assert.Equal(AddressKind.ModuleOffset, Assert.Single(result.Candidates).Recipe.Kind);
        Assert.Equal(0x100, result.Candidates[0].Recipe.Offset);
    }

    [Fact]
    public async Task DepthAndOffsetLimitsAreAppliedToDiscovery()
    {
        var memory = Chain(8);
        await using var searcher = new PointerPathSearcher();
        await searcher.StartAsync(memory, new(memory.HeapBase + 0x410, memory.Id, MaximumDepth: 1));
        Assert.Empty((await Finished(searcher)).Candidates);
        await searcher.StartAsync(memory, new(memory.HeapBase + 0x410, memory.Id, MaximumOffset: 15));
        Assert.Empty((await Finished(searcher)).Candidates);
        await searcher.StartAsync(memory, new(memory.HeapBase + 0x410, memory.Id, MaximumDepth: 2, MaximumOffset: 32));
        Assert.Single((await Finished(searcher)).Candidates);
    }

    [Fact]
    public async Task UnreachableX86IntegersCannotCrowdRealPointerPathsOutOfTheIndex()
    {
        var memory = new FakeMemory(4);
        // Over two million plausible 32-bit addresses appear before the actual inner pointer.
        Array.Fill(memory.AddRegion(0x1000000, 8 * 1024 * 1024), (byte)0x55);
        const ulong inner = 0x2000000;
        memory.AddRegion(inner, 4096);
        memory.PutPointer(memory.ModuleBase + 0x80, inner - 0x20);
        memory.PutPointer(inner, memory.HeapBase + 0x400);
        await using var searcher = new PointerPathSearcher();
        await searcher.StartAsync(memory, new(memory.HeapBase + 0x410, memory.Id, MaximumOffset: 32));
        var result = await Finished(searcher);
        Assert.False(result.Truncated);
        Assert.Equal(2, result.IndexedPointers);
        Assert.Equal(new long[] { 0x20, 0x10 }, Assert.Single(result.Candidates).Recipe.PointerOffsets);
    }

    [Theory]
    [InlineData(4)]
    [InlineData(8)]
    public async Task UnalignedRangeStartsPreservePointerSlotsAcrossInteriorReads(int width)
    {
        var memory = new FakeMemory(width);
        memory.AddRegion(0xA00001, 65536 + 128);
        memory.PutPointer(memory.ModuleBase + 0x80, 0xA10000);
        memory.PutPointer(0xA10000, memory.HeapBase + 0x400);
        await using var searcher = new PointerPathSearcher();
        await searcher.StartAsync(memory, new(memory.HeapBase + 0x410, memory.Id, MaximumOffset: 16));
        Assert.Equal(new long[] { 0, 0x10 }, Assert.Single((await Finished(searcher)).Candidates).Recipe.PointerOffsets);
    }

    [Fact]
    public async Task RestrictedSearchCanStillReachATargetOutsideTheIndexedRange()
    {
        var memory = new FakeMemory();
        memory.PutPointer(memory.ModuleBase + 0x80, memory.HeapBase + 0x400);
        await using var searcher = new PointerPathSearcher();
        await searcher.StartAsync(memory, new(memory.HeapBase + 0x410, memory.Id, MaximumDepth: 1, MaximumOffset: 16,
            StartAddress: memory.ModuleBase, EndAddress: memory.ModuleBase + 4096));
        Assert.Equal(new long[] { 0x10 }, Assert.Single((await Finished(searcher)).Candidates).Recipe.PointerOffsets);
    }

    [Fact]
    public async Task NullAndCyclicLinksDoNotProduceRecipesOrRunForever()
    {
        var memory = new FakeMemory();
        memory.PutPointer(memory.ModuleBase + 0x80, 0);
        memory.PutPointer(memory.HeapBase + 0x410, memory.HeapBase + 0x400);
        await using var searcher = new PointerPathSearcher();
        await searcher.StartAsync(memory, new(memory.HeapBase + 0x410, memory.Id, MaximumDepth: 4));
        var result = await Finished(searcher);
        Assert.Empty(result.Candidates); Assert.Equal("completed", result.State);
    }

    [Fact]
    public async Task RescanFollowsRelocatedObjectsAndRejectsTheWrongNewTarget()
    {
        var first = Chain(8);
        await using var searcher = new PointerPathSearcher();
        await searcher.StartAsync(first, new(first.HeapBase + 0x410, first.Id));
        var old = await Finished(searcher);
        var recipe = Assert.Single(old.Candidates).Recipe;
        var second = Chain(8, 0x400000, 0x900000);
        var started = await searcher.RescanAsync(second, new(second.HeapBase + 0x410, second.Id, [recipe]));
        var rescanned = await Finished(searcher);
        Assert.Equal(second.Id, rescanned.SessionId); Assert.NotEqual(old.SearchId, started.SearchId);
        Assert.Equal(second.HeapBase + 0x410, Assert.Single(rescanned.Candidates).ResolvedAddress);
        await searcher.RescanAsync(second, new(second.HeapBase + 0x420, second.Id, [recipe]));
        Assert.Empty((await Finished(searcher)).Candidates);
    }

    [Fact]
    public async Task RescanRejectsAbsoluteRecipesAndRootsOutsideTheModule()
    {
        var memory = Chain(8);
        await using var searcher = new PointerPathSearcher();
        await Assert.ThrowsAsync<ArgumentException>(() => searcher.RescanAsync(memory,
            new(memory.HeapBase + 0x410, memory.Id, [new() { Kind = AddressKind.Absolute, Address = memory.HeapBase + 0x410 }])));
        await searcher.RescanAsync(memory, new(memory.HeapBase + 0x410, memory.Id,
            [new() { Kind = AddressKind.ModuleOffset, Module = "Game.exe", Offset = checked((long)(memory.HeapBase + 0x410 - memory.ModuleBase)) }]));
        Assert.Empty((await Finished(searcher)).Candidates);
    }

    [Fact]
    public async Task ByteAndResultCapsAreExplicit()
    {
        var memory = Chain(8);
        await using var searcher = new PointerPathSearcher();
        await searcher.StartAsync(memory, new(memory.HeapBase + 0x410, memory.Id, MaximumBytes: 4096));
        var limited = await Finished(searcher);
        Assert.True(limited.Truncated); Assert.Equal(4096, limited.BytesScanned); Assert.Empty(limited.Candidates);
        memory.PutPointer(memory.ModuleBase + 0x88, memory.HeapBase + 0x410);
        memory.PutPointer(memory.ModuleBase + 0x90, memory.HeapBase + 0x410);
        await searcher.StartAsync(memory, new(memory.HeapBase + 0x410, memory.Id, MaximumResults: 1));
        limited = await Finished(searcher);
        Assert.True(limited.Truncated); Assert.Single(limited.Candidates); Assert.Equal(1, limited.Total);
    }

    [Fact]
    public async Task UnreadableRangesAreReportedWithoutDiscardingValidCandidates()
    {
        var memory = new FakeMemory();
        memory.PutPointer(memory.ModuleBase + 0x80, memory.HeapBase + 0x410);
        memory.AddRegion(0xA00000, 8192, unreadable: true);
        await using var searcher = new PointerPathSearcher();
        await searcher.StartAsync(memory, new(memory.HeapBase + 0x410, memory.Id));
        var result = await Finished(searcher);
        Assert.Equal(8192, result.UnreadableBytes); Assert.Single(result.Candidates);
    }

    [Fact]
    public async Task CancelAndResetCannotLeaveOldResultsInTheNextSearch()
    {
        var memory = Chain(8);
        memory.DelayEachReadMs = 20;
        memory.AddRegion(0xA00000, 512 * 1024);
        await using var searcher = new PointerPathSearcher();
        var first = await searcher.StartAsync(memory, new(memory.HeapBase + 0x410, memory.Id));
        await searcher.CancelAsync().WaitAsync(TimeSpan.FromSeconds(3));
        Assert.False(searcher.GetResults().Running);
        memory.DelayEachReadMs = 0;
        var second = await searcher.StartAsync(memory, new(memory.ModuleBase + 0x100, memory.Id));
        var result = await Finished(searcher);
        Assert.Equal(second.SearchId, result.SearchId); Assert.NotEqual(first.SearchId, result.SearchId);
        Assert.Throws<InvalidOperationException>(() => searcher.GetResults(new(first.SearchId)));
        await searcher.ResetAsync();
        Assert.Equal("idle", searcher.GetResults().State); Assert.Null(searcher.GetResults().SessionId);
        Assert.Empty(searcher.GetResults().Candidates);
    }

    [Fact]
    public async Task TimeBudgetProducesAnExplicitIncompleteResult()
    {
        var memory = Chain(8);
        memory.DelayEachReadMs = 150;
        memory.AddRegion(0xA00000, 1024 * 1024);
        await using var searcher = new PointerPathSearcher();
        await searcher.StartAsync(memory, new(memory.HeapBase + 0x410, memory.Id, TimeoutSeconds: 1));
        var result = await Finished(searcher);
        Assert.Equal("completed", result.State); Assert.True(result.Truncated);
        Assert.Contains("Time limit", result.Error);
    }

    [Fact]
    public async Task LateCancellationForAnOldWindowCannotStopItsReplacementSearch()
    {
        var memory = Chain(8);
        memory.DelayEachReadMs = 20;
        memory.AddRegion(0xA00000, 1024 * 1024);
        await using var searcher = new PointerPathSearcher();
        var first = await searcher.StartAsync(memory, new(memory.HeapBase + 0x410, memory.Id));
        var replacement = await searcher.StartAsync(memory, new(memory.HeapBase + 0x410, memory.Id));
        Assert.False(await searcher.CancelAsync(new(first.SearchId, memory.Id)));
        Assert.Equal(replacement.SearchId, searcher.GetResults().SearchId);
        Assert.True(searcher.GetResults().Running);
        Assert.False(await searcher.CancelAsync(new(replacement.SearchId, Guid.NewGuid())));
        Assert.True(searcher.GetResults().Running);
        Assert.True(await searcher.CancelAsync(new(replacement.SearchId, memory.Id)));
        Assert.False(searcher.GetResults().Running);
        Assert.Equal("cancelled", searcher.GetResults().State);
    }

    [Fact]
    public async Task MutatingReturnedRecipesCannotCorruptStoredSearchResults()
    {
        var memory = Chain(8);
        await using var searcher = new PointerPathSearcher();
        await searcher.StartAsync(memory, new(memory.HeapBase + 0x410, memory.Id));
        var result = await Finished(searcher);
        result.Candidates[0].Recipe.PointerOffsets.Clear(); result.Candidates[0].Recipe.Module = "corrupted";
        Assert.Equal("Game.exe", searcher.GetResults().Candidates[0].Recipe.Module);
        Assert.Equal(2, searcher.GetResults().Candidates[0].Recipe.PointerOffsets.Count);
    }

    [Fact]
    public async Task RequestsRejectStaleSessionsAndUnreasonableLimits()
    {
        var memory = Chain(8);
        await using var searcher = new PointerPathSearcher();
        await Assert.ThrowsAsync<InvalidOperationException>(() => searcher.StartAsync(memory, new(memory.HeapBase, Guid.NewGuid())));
        await Assert.ThrowsAsync<ArgumentException>(() => searcher.StartAsync(memory, new(memory.HeapBase, memory.Id, MaximumDepth: 5)));
        await Assert.ThrowsAsync<ArgumentException>(() => searcher.StartAsync(memory, new(memory.HeapBase, memory.Id, MaximumOffset: 4097)));
        await Assert.ThrowsAsync<ArgumentException>(() => searcher.StartAsync(memory, new(memory.HeapBase, memory.Id, MaximumBytes: 1024)));
        await Assert.ThrowsAsync<ArgumentException>(() => searcher.StartAsync(memory, new(memory.HeapBase, memory.Id, MaximumResults: 501)));
        await Assert.ThrowsAsync<ArgumentException>(() => searcher.StartAsync(memory, new(memory.HeapBase, memory.Id, TimeoutSeconds: 0)));
    }

    [Fact]
    public async Task ActualWorkerDiscoversReadOnlyModuleCandidateAndClearsItOnDetach()
    {
        await using var fixture = await Fixture.StartAsync();
        await using var worker = new RpcClient(TrainerIntegrationTests.FindBuilt("src", "TrainerStudio.TrainerWorker", ".exe"));
        var status = await worker.InvokeAsync<MemoryStatus>("memory.attach", new AttachRequest(fixture.Info.ProcessId));
        var modules = await worker.InvokeAsync<MemoryModules>("memory.modules");
        var module = modules.Items[0]; ulong target = module.Address + 128;
        var before = await worker.InvokeAsync<MemoryValue>("memory.read", new MemoryReadRequest(target, ValueKind.Int32, status.SessionId));
        var started = await worker.InvokeAsync<PointerSearchStarted>("memory.pointerSearch",
            new PointerSearchRequest(target, status.SessionId!.Value, MaximumBytes: 4096));
        PointerSearchSnapshot result;
        var watch = Stopwatch.StartNew();
        do
        {
            await Task.Delay(30);
            result = await worker.InvokeAsync<PointerSearchSnapshot>("memory.pointerResults", new PointerSearchResultsRequest(started.SearchId));
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10));
        } while (result.Running);
        Assert.Contains(result.Candidates, x => x.Recipe.Kind == AddressKind.ModuleOffset && x.ResolvedAddress == target);
        var after = await worker.InvokeAsync<MemoryValue>("memory.read", new MemoryReadRequest(target, ValueKind.Int32, status.SessionId));
        Assert.Equal(before.Value, after.Value);
        await worker.InvokeAsync<OperationResult>("memory.detach");
        Assert.Null((await worker.InvokeAsync<PointerSearchSnapshot>("memory.pointerStatus")).SearchId);
    }

    private static FakeMemory Chain(int pointerSize, ulong moduleBase = 0x100000, ulong heapBase = 0x200000)
    {
        var memory = new FakeMemory(pointerSize, moduleBase, heapBase);
        memory.AddRegion(heapBase + 0x3000, 4096);
        memory.PutPointer(moduleBase + 0x80, heapBase + 0x3100);
        memory.PutPointer(heapBase + 0x3120, heapBase + 0x400);
        return memory;
    }
    private static async Task<PointerSearchSnapshot> Finished(PointerPathSearcher searcher)
    {
        var watch = Stopwatch.StartNew();
        while (searcher.GetResults().Running)
        {
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), "Pointer search did not finish.");
            await Task.Delay(10);
        }
        return searcher.GetResults(new(Count: 500));
    }

    private sealed class FakeMemory : IPointerSearchMemory
    {
        private readonly List<(ulong Address, byte[] Bytes, bool Unreadable)> regions = [];
        public Guid Id { get; } = Guid.NewGuid();
        public int PointerSize { get; }
        public ulong ModuleBase { get; }
        public ulong HeapBase { get; }
        public int ModuleReadCount { get; private set; }
        public int DelayEachReadMs { get; set; }
        public FakeMemory(int pointerSize = 8, ulong moduleBase = 0x100000, ulong heapBase = 0x200000)
        {
            PointerSize = pointerSize; ModuleBase = moduleBase; HeapBase = heapBase;
            // Deliberately list the heap first to prove module roots get priority.
            AddRegion(heapBase, 4096); AddRegion(moduleBase, 4096);
        }
        public byte[] AddRegion(ulong address, int size, bool unreadable = false)
        {
            var bytes = new byte[size];
            regions.Add((address, bytes, unreadable));
            return bytes;
        }
        public void PutPointer(ulong address, ulong value)
        {
            var region = regions.Single(x => address >= x.Address && address - x.Address < (ulong)x.Bytes.Length);
            var bytes = PointerSize == 4 ? BitConverter.GetBytes(checked((uint)value)) : BitConverter.GetBytes(value);
            bytes.CopyTo(region.Bytes, checked((int)(address - region.Address)));
        }
        public bool TryRead(ulong address, int count, out byte[] data)
        {
            if (DelayEachReadMs > 0) Thread.Sleep(DelayEachReadMs);
            foreach (var region in regions)
            {
                if (address < region.Address || address - region.Address >= (ulong)region.Bytes.Length || count > region.Bytes.Length - (long)(address - region.Address)) continue;
                if (region.Unreadable) break;
                if (region.Address == ModuleBase) ModuleReadCount++;
                data = region.Bytes.AsSpan((int)(address - region.Address), count).ToArray(); return true;
            }
            data = []; return false;
        }
        public IEnumerable<MemoryRegion> Regions(ulong start, ulong end) => regions
            .Where(x => x.Address >= start && (end == 0 || x.Address < end))
            .Select(x => new MemoryRegion(x.Address, (ulong)x.Bytes.Length, x.Address != ModuleBase));
        public IReadOnlyList<TargetModule> Modules() => [new("Game.exe", "C:/Game.exe", ModuleBase, 4096)];
        public ulong Resolve(AddressRecipe recipe, Action check)
        {
            check(); var module = Modules().Single(x => x.Name == recipe.Module || x.Path == recipe.Module);
            ulong address = MemorySession.AddOffset(module.Address, recipe.Offset);
            if (recipe.Kind == AddressKind.PointerChain)
                foreach (long offset in recipe.PointerOffsets)
                {
                    check();
                    if (!TryRead(address, PointerSize, out var value)) throw new IOException("Unmapped pointer.");
                    ulong pointer = PointerSize == 4 ? BitConverter.ToUInt32(value) : BitConverter.ToUInt64(value);
                    address = MemorySession.AddOffset(pointer, offset);
                }
            if (!TryRead(address, 1, out _)) throw new IOException("Unmapped result.");
            return address;
        }
    }
}
