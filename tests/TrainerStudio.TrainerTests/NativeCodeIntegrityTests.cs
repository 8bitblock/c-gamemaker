using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using TrainerStudio.Core;
using TrainerStudio.Memory;
using TrainerStudio.TrainerWorker;
using Xunit;

namespace TrainerStudio.TrainerTests;

public sealed class NativeCodeIntegrityTests
{
    private const ulong Base = 0x100000;
    private const uint Rva = 0x2000;
    [Fact]
    public void HashesEveryLoadedByteInBoundedChunksAndAcceptsEquivalentHexCase()
    {
        byte[] bytes = Enumerable.Range(0, NativeCodeIntegrity.MaximumChunkBytes * 2 + 17).Select(value => (byte)(value * 13)).ToArray();
        var reads = new List<(ulong Address, int Count)>();
        var range = new MemoryCodeRange("fixture.dll", Rva, (uint)bytes.Length, Hash(bytes).ToLowerInvariant());
        var reason = NativeCodeIntegrity.BlockReason([range], () => [Module(bytes.Length)], (address, count) =>
        {
            reads.Add((address, count)); return bytes.AsSpan(checked((int)(address - Base - Rva)), count).ToArray();
        }, CancellationToken.None);
        Assert.Null(reason); Assert.Equal(3, reads.Count);
        Assert.Equal(new[] { 65536, 65536, 17 }, reads.Select(read => read.Count));
        Assert.Equal(Base + Rva + 131072, reads[2].Address);
    }
    [Fact]
    public void RejectsChangedUnreadableAndShortLoadedRanges()
    {
        byte[] original = [1, 2, 3, 4]; var range = new MemoryCodeRange("fixture.dll", Rva, 4, Hash(original));
        string? Verify(Func<ulong, int, byte[]> read) => NativeCodeIntegrity.BlockReason([range], () => [Module(4)], read, CancellationToken.None);
        Assert.Contains("Loaded code bytes changed", Verify((_, _) => [1, 2, 3, 5]));
        Assert.Contains("could not be verified", Verify((_, _) => throw new IOException("Unmapped fixture page.")));
        Assert.Contains("could not be read completely", Verify((_, _) => [1, 2, 3]));
    }
    [Fact]
    public void MissingAmbiguousAndOutOfModuleRangesAreRefusedBeforeReading()
    {
        var range = new MemoryCodeRange("fixture.dll", Rva, 4, Hash([1, 2, 3, 4]));
        foreach (IReadOnlyList<TargetModule> modules in new IReadOnlyList<TargetModule>[] { [], [Module(4), Module(4)], [Module(3)] })
        {
            int reads = 0;
            var reason = NativeCodeIntegrity.BlockReason([range], () => modules, (_, _) => { reads++; return []; }, CancellationToken.None);
            Assert.Contains("absent, ambiguous, or outside", reason); Assert.Equal(0, reads);
        }
    }
    [Fact]
    public void DeadlineAndCancellationInterruptHashingBeforeAnotherChunk()
    {
        byte[] bytes = new byte[65537];
        var range = new MemoryCodeRange("fixture.dll", Rva, (uint)bytes.Length, Hash(bytes));
        int reads = 0;
        var reason = NativeCodeIntegrity.BlockReason([range], () => [Module(bytes.Length)], (_, count) => { reads++; return new byte[count]; },
            CancellationToken.None, () => reads == 0);
        Assert.Contains("time budget", reason); Assert.Equal(1, reads);
        using var cancellation = new CancellationTokenSource(); reads = 0;
        Assert.ThrowsAny<OperationCanceledException>(() => NativeCodeIntegrity.BlockReason([range], () => [Module(bytes.Length)], (_, count) =>
        { reads++; cancellation.Cancel(); return new byte[count]; }, cancellation.Token));
        Assert.Equal(1, reads);
    }
    [Fact]
    public void LegacyCodeRangesRemainByteForByteCompatibleAndDoNotReadCode()
    {
        var range = new MemoryCodeRange("fixture.dll", 4096, 32);
        string json = JsonSerializer.Serialize(range, JsonDefaults.Options);
        Assert.Equal("{\"module\":\"fixture.dll\",\"rva\":4096,\"length\":32}", json);
        Assert.Null(JsonSerializer.Deserialize<MemoryCodeRange>(json, JsonDefaults.Options)!.ExpectedSha256);
        Assert.Null(NativeCodeIntegrity.BlockReason([range], () => throw new Exception("Legacy guards must not enumerate modules here."),
            (_, _) => throw new Exception("Legacy guards must not read code here."), CancellationToken.None));
        var hashed = range with { ExpectedSha256 = Hash([1]) };
        Assert.Equal(hashed, JsonSerializer.Deserialize<MemoryCodeRange>(JsonSerializer.Serialize(hashed, JsonDefaults.Options), JsonDefaults.Options));
    }
    [Fact]
    public void ValidatesExactHexAndTotalHashBudgetWithoutRestrictingLegacyGuardLengths()
    {
        string hash = new('A', 64);
        MemoryCompareValidation.ValidateCodeRanges([new("fixture.dll", 0, 1024 * 1024, hash)]);
        MemoryCompareValidation.ValidateCodeRanges([new("fixture.dll", 0, uint.MaxValue)]);
        foreach (string invalid in new[] { "", "A", new string('G', 64), new string('Ａ', 64), " " + hash, hash + " " })
            Assert.Throws<ArgumentException>(() => MemoryCompareValidation.ValidateCodeRanges([new("fixture.dll", 0, 1, invalid)]));
        Assert.Throws<ArgumentException>(() => MemoryCompareValidation.ValidateCodeRanges([new("fixture.dll", 0, 1024 * 1024 + 1, hash)]));
        Assert.Throws<ArgumentException>(() => MemoryCompareValidation.ValidateCodeRanges([new("fixture.dll", 0, 1024 * 1024, hash), new("fixture.dll", 1024 * 1024, 1, hash)]));
    }
    [Fact]
    public async Task OwnedFixtureRejectsMismatchedCodeBeforeWritingAndCommitsMatchingOrLegacyGuards()
    {
        await using var fixture = await Fixture.StartAsync();
        await using var worker = new RpcClient(TrainerIntegrationTests.FindBuilt("src", "TrainerStudio.TrainerWorker", ".exe"));
        var session = await worker.InvokeAsync<MemoryStatus>("memory.attach", new AttachRequest(fixture.Info.ProcessId));
        var modules = await worker.InvokeAsync<MemoryModules>("memory.modules");
        var module = Assert.Single(modules.Items, module => module.Name.Equals("ntdll.dll", StringComparison.OrdinalIgnoreCase));
        nint local = NativeLibrary.Load("ntdll.dll");
        try
        {
            // This local export lookup only supplies an RVA; the actual hash comes from the owned fixture's loaded bytes.
            uint rva = checked((uint)((ulong)NativeLibrary.GetExport(local, "RtlGetNtGlobalFlags") - (ulong)local));
            byte[] code = await worker.InvokeAsync<byte[]>("memory.readBytes", new MemoryReadBytesRequest(module.Address + rva, 8, session.SessionId));
            string expected = Hash(code), wrong = (expected[0] == '0' ? "1" : "0") + expected[1..];
            var range = new MemoryCodeRange(module.Name, rva, 8, wrong);
            var request = new MemoryCompareWriteRequest([new(fixture.Info.ValueAddress, BitConverter.GetBytes(100), BitConverter.GetBytes(123))], session.SessionId, [range]);
            var refused = await worker.InvokeAsync<MemoryCompareWriteResult>("memory.compareWrite", request);
            Assert.Equal(MemoryCompareWriteOutcome.NotApplied, refused.Outcome); Assert.Contains("Loaded code bytes changed", refused.Message);
            Assert.Equal("100", await fixture.CommandAsync("read"));
            var committed = await worker.InvokeAsync<MemoryCompareWriteResult>("memory.compareWrite", request with { ForbiddenCodeRanges = [range with { ExpectedSha256 = expected }] });
            Assert.True(committed.Applied, committed.Message); Assert.Equal("123", await fixture.CommandAsync("read"));
            var oldStyle = request with { Ranges = [new(fixture.Info.ValueAddress, BitConverter.GetBytes(123), BitConverter.GetBytes(321))],
                ForbiddenCodeRanges = [range with { ExpectedSha256 = null }] };
            var legacy = await worker.InvokeAsync<MemoryCompareWriteResult>("memory.compareWrite", oldStyle);
            Assert.True(legacy.Applied, legacy.Message); Assert.Equal("321", await fixture.CommandAsync("read"));
            await Assert.ThrowsAsync<InvalidOperationException>(() => worker.InvokeAsync<MemoryCompareWriteResult>("memory.compareWrite", request with { SessionId = Guid.NewGuid() }));
            Assert.Equal("321", await fixture.CommandAsync("read"));
        }
        finally { NativeLibrary.Free(local); }
    }
    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
    private static TargetModule Module(int length) => new("fixture.dll", @"C:\fixture.dll", Base, checked(Rva + (uint)length));
}
