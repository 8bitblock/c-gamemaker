using System.Globalization;
using System.Security.Cryptography;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Scripting;
using Microsoft.CodeAnalysis.Scripting;
using TrainerStudio.Core;

namespace BloonsTD6.External;

internal static class ProtectedScriptSelfTests
{
    internal static async Task<int> RunAsync()
    {
        string path = FindSource(); string source = await File.ReadAllTextAsync(path); int checks = 0;
        var scripts = new Dictionary<string, Script<object>>(StringComparer.Ordinal);
        foreach (string operation in new[] { "inspect", "add-cash", "set-cash", "set-lives" })
        {
            string argument = operation == "inspect" ? "0" : "Inputs.Get<int>(\"" + InputKey(operation) + "\")";
            var script = CSharpScript.Create("new ProtectedBtdMatch(Api).Run(\"" + operation + "\", " + argument + ");\n" + source,
                ScriptOptions.Default.AddReferences(typeof(ProtectedScriptFixture).Assembly, typeof(ITrainerScriptApi).Assembly)
                    .AddImports("System", "System.Threading", "System.Threading.Tasks", "TrainerStudio.Core"), typeof(ProtectedScriptFixture));
            var errors = script.Compile().Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).ToArray();
            Check(errors.Length == 0, "Exact helper compiles for " + operation + ": " + string.Join("; ", errors.Select(error => error.ToString())));
            scripts.Add(operation, script);
        }

        using (var fixture = new ProtectedScriptFixture())
        {
            Check(fixture.ClassStringAddresses.Count >= 20 && fixture.ClassStringAddresses.All(address => (address & 7) != 0),
                "every default type-name and namespace string occupies an unaligned packed byte address");
            Check(fixture.ObjectAllocations.All(address => (address & 7) == 0), "class, array, RNG and object allocations remain eight-byte aligned");
            var before = fixture.Snapshot(); await Run(fixture, "inspect");
            Check(fixture.Observations.Select(item => item.Key + "=" + item.Value).SequenceEqual(new[] { "cash=1155.25", "lives=200", "shield=25", "max-lives=200" }), "exact helper reads all four protected values");
            Check(fixture.Logs.Any(log => log.Contains("player key 7", StringComparison.Ordinal)), "dictionary lookup finds key 7 in the nonzero live slot");
            Check(fixture.CompareCalls == 0 && fixture.WriteCalls == 0 && fixture.Unchanged(before), "inspection never requests a transaction or changes any byte");
            Check(fixture.ResolvedRvas.SequenceEqual(new uint[] { 0x4F24670, 0x4F761A8, 0x4F1CFC0, 0x4F3C4C0, 0x4FDF530 }), "all five canonical GameAssembly class roots are resolved");
            Check(fixture.ReadCalls > 0 && fixture.GenericReadCalls == 0, "helper uses the bounded byte API against the byte-addressed fixture");
        }
        using (var fixture = new ProtectedScriptFixture())
        {
            // Captured InGame metadata had name address mod8=5 and namespace mod8=4.
            // These are byte-string addresses, not aligned managed-object pointers.
            fixture.SetTypeNameWithRemainders(fixture.InGameClass, "InGame", "Assets.Scripts.Unity.UI_New.InGame", 5, 4);
            Check((BitConverter.ToUInt64(fixture.Peek(fixture.InGameClass + 16, 8)) & 7) == 5 &&
                (BitConverter.ToUInt64(fixture.Peek(fixture.InGameClass + 24, 8)) & 7) == 4, "regression uses the captured unaligned name/namespace residues");
            var before = fixture.Snapshot(); await Run(fixture, "inspect");
            Check(fixture.Observations.Count == 4 && fixture.CompareCalls == 0 && fixture.Unchanged(before),
                "valid packed IL2CPP strings pass inspection without relaxing object-pointer checks");
        }
        using (var fixture = new ProtectedScriptFixture())
        {
            fixture.RebuildDictionary(1, 3, 0, -1);
            fixture.ReplaceProtectedValue(0, 22029); fixture.ReplaceProtectedValue(1, 100); fixture.ReplaceProtectedValue(2, 5000);
            await Run(fixture, "inspect");
            Check(fixture.Logs.Any(log => log.Contains("player key -1", StringComparison.Ordinal)) &&
                fixture.Observations.Any(item => item.Key == "cash" && item.Value == "22029") &&
                fixture.Observations.Any(item => item.Key == "max-lives" && item.Value == "5000"),
                "the observed single-player key -1 resolves through its positive masked hash and bucket");
            await Run(fixture, "add-cash", 25);
            Check(fixture.ReadDouble(fixture.Values[0].Address + 40) == 22054 && fixture.AppliedTransactions == 1,
                "key -1 supports a guarded cash action with the captured live-read-only value shape");
        }
        await Mutation("add-cash", 25, 1180.25, 0, 360);
        await Mutation("set-cash", 1024, 1024, 0, 360);
        await Mutation("set-cash", 0, 0, 0, 360);
        await Mutation("set-cash", 1000000, 1000000, 0, 360);
        await Mutation("set-lives", 150, 150, 1, 361);
        await Mutation("set-lives", 200, 200, 1, 361);

        using (var fixture = new ProtectedScriptFixture())
        {
            await Run(fixture, "inspect"); ulong oldEntries = fixture.Entries; byte[] oldBytes = fixture.Peek(oldEntries, 32 + fixture.DictionaryCapacity * 24);
            fixture.RebuildDictionary(7, 16, 6, 19); var before = fixture.Snapshot(); await Run(fixture, "add-cash", 1);
            Check(fixture.LastRequest!.Ranges.Any(range => range.Address == fixture.Entries) && fixture.LastRequest.Ranges.All(range => range.Address != oldEntries), "each activation captures a grown/reordered dictionary afresh");
            Check(fixture.Peek(oldEntries, oldBytes.Length).SequenceEqual(oldBytes) && fixture.ReadDouble(fixture.Values[0].Address + 40) == 1156.25, "recapture does not modify the retired entries array");
            Check(fixture.OnlyPatched(before), "grown dictionary mutation changes only planned bytes");
        }

        foreach (var scenario in new (string Name, Action<ProtectedScriptFixture> Change, string Message)[]
        {
            ("missing live manager", f => f.SetEntryHash(f.LiveSlot, -1), "missing or ambiguous"),
            ("duplicate live manager", f => f.SetEntry(0, 8, f.Manager), "missing or ambiguous"),
            ("unexpected comparer", f => f.Put(f.Dictionary + 48, f.Manager), "default key comparer"),
            ("invalid dictionary hash", f => f.SetEntryHash(f.LiveSlot, 12), "key/hash contract"),
            ("dictionary below capacity", f => f.Put(f.Entries + 24, 1UL), "capacity"),
            ("dictionary exceeds initialized slot bound", f => f.Put(f.Dictionary + 32, 65), "64 initialized"),
            ("unreachable cash bucket", f => f.Put(f.Buckets + 32 + 7 * 4, 0), "not reachable"),
            ("wrong cash bucket head", f => f.Put(f.Buckets + 32 + 7 * 4, 1), "not reachable"),
            ("bucket capacity mismatch", f => f.Put(f.Buckets + 24, 7UL), "bucket capacity"),
            ("unexpected collision next", f => f.Put(f.Entries + 32 + (ulong)f.LiveSlot * 24 + 4, 0), "collision chain"),
            ("inactive cash manager", f => f.Put(f.Manager + 25, (byte)0), "not the active player"),
            ("cooperative match", f => f.Put(f.InGame + 224, f.Manager), "single-player"),
            ("multiple local contexts", f => f.Put(f.Contexts + 24, 2), "one local player"),
            ("spectator", f => f.Put(f.Bridge + 56, (byte)1), "Spectator"),
            ("wrong root type", f => f.SetTypeName(f.InGameClass, "WrongInGame", "Assets.Scripts.Unity.UI_New.InGame"), "Unexpected object type"),
            ("unaligned object root", f => f.Put(ProtectedScriptFixture.ModuleBase + 0x4F24670, f.InGameClass + 1), "invalid pointer"),
            ("null class name string", f => f.Put(f.InGameClass + 16, 0UL), "type-name string"),
            ("noncanonical namespace string", f => f.Put(f.InGameClass + 24, 0x0000800000000000UL), "type-name string"),
            ("same-named different wrapper class", f => f.ReplaceWithSameNamedClass(f.Values[0].Address), "different runtime class"),
            ("same-named different index RNG class", f => f.ReplaceWithSameNamedClass(f.Values[0].Random), "different runtime class"),
            ("same-named different encryption RNG class", f => f.ReplaceWithSameNamedClass(f.Values[0].Encryption), "different runtime class"),
            ("invalid index seed", f => f.Put(f.Values[0].Random + 16, 0L), "seed"),
            ("upper invalid index seed", f => f.Put(f.Values[0].Random + 16, 2147483647L), "seed"),
            ("invalid encryption seed", f => f.Put(f.Values[0].Address + 32, 0L), "seed"),
            ("unexpected encryption state", f => f.Put(f.Values[0].Encryption + 16, 1L), "mid-update"),
            ("invalid decoy", f => f.Put(f.Values[0].Buffer + 32 + (ulong)((f.Values[0].Index + 1) % 10) * 8, 0d), "decoy sequence"),
            ("encoded/honey disagreement", f => f.Put(f.Values[0].Buffer + 32 + (ulong)f.Values[0].Index * 8, 0d), "snapshot is inconsistent"),
            ("nonfinite pot", f => f.Put(f.Values[0].Address + 48, double.NaN), "snapshot is inconsistent"),
            ("flagged protected values", f => f.Put(f.KonFuzeStatics + 8, (byte)1), "already flagged"),
            ("wrong buffer length", f => f.Put(f.Values[0].Buffer + 24, 9UL), "ten-element"),
            ("overlapping random generators", f => f.Put(f.Values[0].Address + 24, f.Values[0].Random), "references overlap"),
            ("random generator inside wrapper", f => f.Put(f.Values[0].Address + 16, f.Values[0].Address + 8), "references overlap"),
            ("buffer inside wrapper", f => f.Put(f.Values[0].Address + 56, f.Values[0].Address + 8), "references overlap"),
            ("invalid change flag", f => f.Put(f.Simulation + 360, (byte)2), "change flag")
        })
        {
            using var fixture = new ProtectedScriptFixture(); scenario.Change(fixture); var before = fixture.Snapshot();
            await Fails(fixture, "add-cash", 25, scenario.Message);
            Check(fixture.CompareCalls == 0 && fixture.WriteCalls == 0 && fixture.Unchanged(before), scenario.Name + " fails before any transaction");
        }

        for (int first = 0; first < 4; first++)
        for (int second = first + 1; second < 4; second++)
        {
            using (var fixture = new ProtectedScriptFixture())
            {
                fixture.Put(fixture.ValueLinks[second], fixture.Values[first].Address); var before = fixture.Snapshot();
                await Fails(fixture, "set-cash", 100, "share storage");
                Check(fixture.CompareCalls == 0 && fixture.Unchanged(before), $"wrapper alias {first}/{second} cannot mutate a read-only match value");
            }
            using (var fixture = new ProtectedScriptFixture())
            {
                // Make both wrappers individually consistent while sharing the first buffer.
                fixture.PutBytes(fixture.Values[second].Address + 16, fixture.Peek(fixture.Values[first].Address + 16, 48));
                var before = fixture.Snapshot(); await Fails(fixture, "set-cash", 100, "share storage");
                Check(fixture.CompareCalls == 0 && fixture.Unchanged(before), $"buffer alias {first}/{second} is rejected even with valid encodings");
            }
        }

        foreach (var scenario in new[] { ("add-cash", -1), ("add-cash", 100001), ("set-cash", -1), ("set-cash", 1000001), ("set-lives", 0), ("set-lives", 201), ("set-lives", 10001) })
        {
            using var fixture = new ProtectedScriptFixture(); var before = fixture.Snapshot(); await Fails(fixture, scenario.Item1, scenario.Item2, "bounds", "Lives must be");
            Check(fixture.CompareCalls == 0 && fixture.Unchanged(before), scenario + " is rejected before applying bytes");
        }
        using (var fixture = new ProtectedScriptFixture())
        {
            fixture.ReplaceProtectedValue(0, 999999.25); var before = fixture.Snapshot(); await Fails(fixture, "add-cash", 1, "supported bounds");
            Check(fixture.CompareCalls == 0 && fixture.Unchanged(before), "cash total is bounded after addition while retaining its fraction");
        }

        foreach (var scenario in new (string Name, Action<ProtectedScriptFixture> Change)[]
        {
            ("dictionary changes after capture", f => f.RebuildDictionary(7, 16, 6, 19)),
            ("cash changes after capture", f => f.Put(f.Values[0].Address + 40, 1156.25)),
            ("maximum changes after capture", f => f.Put(f.Values[2].Address + 40, 199d)),
            ("root changes after capture", f => f.Put(ProtectedScriptFixture.ModuleBase + 0x4F24670, f.SimulationClass))
        })
        {
            using var fixture = new ProtectedScriptFixture(); Dictionary<ulong, byte>? afterConcurrentChange = null;
            fixture.BeforeCompare = () => { scenario.Change(fixture); afterConcurrentChange = fixture.Snapshot(); };
            await Fails(fixture, "add-cash", 25, "Expected bytes changed");
            Check(fixture.CompareCalls == 1 && fixture.AppliedTransactions == 0 && fixture.WriteCalls == 0 && fixture.Unchanged(afterConcurrentChange!), scenario.Name + " rejects the entire transaction without partial writes or retry");
        }
        foreach (var outcome in new[] { MemoryCompareWriteOutcome.NotApplied, MemoryCompareWriteOutcome.RolledBack, MemoryCompareWriteOutcome.Uncertain })
        {
            using var fixture = new ProtectedScriptFixture { ForcedOutcome = outcome }; var before = fixture.Snapshot();
            await Fails(fixture, "set-cash", 100, "Synthetic " + outcome);
            Check(fixture.CompareCalls == 1 && fixture.AppliedTransactions == 0 && fixture.Unchanged(before) && fixture.Observations.Count == 0, outcome + " does not report success or retry");
        }
        using (var fixture = new ProtectedScriptFixture { CodeQuiescenceBlocked = true })
        {
            var before = fixture.Snapshot(); await Fails(fixture, "set-lives", 100, "quiescence blocked");
            Check(fixture.CompareCalls == 1 && fixture.Unchanged(before) && fixture.Observations.Count == 0, "busy protected game code returns NotApplied without changing bytes");
        }
        using (var fixture = new ProtectedScriptFixture { RejectReadOnlyTarget = true })
        {
            var before = fixture.Snapshot(); await Fails(fixture, "set-lives", 100, "read-only target");
            Check(fixture.CompareCalls == 1 && fixture.Unchanged(before), "read-only target rejection leaves all planned locations untouched");
        }
        using (var fixture = new ProtectedScriptFixture())
        {
            fixture.CancellationSource.Cancel(); var before = fixture.Snapshot(); await Cancelled(fixture, "add-cash");
            Check(fixture.ReadCalls == 0 && fixture.CompareCalls == 0 && fixture.Unchanged(before), "pre-cancelled action performs no reads or writes");
        }
        using (var fixture = new ProtectedScriptFixture { CancelAfterReads = 10 })
        {
            var before = fixture.Snapshot(); await Cancelled(fixture, "add-cash");
            Check(fixture.ReadCalls == 10 && fixture.CompareCalls == 0 && fixture.Unchanged(before), "cancellation during capture prevents transaction submission");
        }
        using (var fixture = new ProtectedScriptFixture())
        {
            fixture.BeforeCompare = fixture.CancellationSource.Cancel; var before = fixture.Snapshot(); await Cancelled(fixture, "add-cash");
            Check(fixture.CompareCalls == 1 && fixture.AppliedTransactions == 0 && fixture.Unchanged(before), "cancellation before application leaves every target byte unchanged");
        }

        Console.WriteLine($"PASS: {checks} exact ProtectedMatch.csx synthetic assertions; source SHA-256 {Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(source)))}. No game process was opened.");
        return checks;

        void Check(bool condition, string description) { if (!condition) throw new InvalidOperationException(description); checks++; }
        async Task Run(ProtectedScriptFixture fixture, string operation, int input = 0)
        {
            fixture.Inputs = new(new Dictionary<string, string> { [InputKey(operation)] = input.ToString(CultureInfo.InvariantCulture) });
            await scripts[operation].RunAsync(fixture);
        }
        async Task Fails(ProtectedScriptFixture fixture, string operation, int input, params string[] fragments)
        {
            try { await Run(fixture, operation, input); }
            catch (InvalidOperationException error) when (fragments.Any(fragment => error.Message.Contains(fragment, StringComparison.Ordinal))) { checks++; return; }
            throw new InvalidOperationException("Expected rejection for " + operation + ": " + string.Join(" or ", fragments));
        }
        async Task Cancelled(ProtectedScriptFixture fixture, string operation)
        {
            try { await Run(fixture, operation, 25); }
            catch (OperationCanceledException) { checks++; return; }
            throw new InvalidOperationException("Expected cancellation before mutation.");
        }
        async Task Mutation(string operation, int input, double target, int selectedIndex, uint flagOffset)
        {
            using var fixture = new ProtectedScriptFixture(); var selected = fixture.Values[selectedIndex]; var before = fixture.Snapshot();
            await Run(fixture, operation, input); var request = fixture.LastRequest!;
            Check(fixture.CompareCalls == 1 && fixture.AppliedTransactions == 1 && fixture.WriteCalls == 0, operation + " applies exactly one guarded transaction");
            Check(fixture.ReadDouble(selected.Address + 40) == target && fixture.ReadDouble(selected.Address + 48) == selected.Current &&
                fixture.ReadDouble(selected.Buffer + 32 + (ulong)selected.Index * 8) == target + selected.Offset && fixture.Peek(fixture.Simulation + flagOffset, 1)[0] == 1,
                operation + " updates encoded slot, honey, previous-value pot, and its notification flag exactly");
            var writes = request.Ranges.Where(range => range.Replacement is not null).ToArray();
            Check(writes.Length == 4 && writes.Select(range => range.Address).ToHashSet().SetEquals(new[] { selected.Buffer + 32 + (ulong)selected.Index * 8, selected.Address + 40, selected.Address + 48, fixture.Simulation + flagOffset }),
                operation + " has no shield or maximum replacement ranges");
            Check(fixture.OnlyPatched(before), operation + " changes no bytes outside its four patches");
            Check(request.Ranges.Count <= MemoryCompareValidation.MaximumRanges && request.Ranges.Sum(range => range.Expected.Length) <= MemoryCompareValidation.MaximumBytes,
                operation + " fits the actual broker range and byte limits");
            Check(request.Ranges.Count(range => range.Address == fixture.KonFuzeStatics + 8) == 4 &&
                request.Ranges.Where(range => range.Address == fixture.KonFuzeStatics + 8).All(range => range.Expected.SequenceEqual(new byte[] { 0 }) && range.Replacement is null),
                operation + " retains consistent duplicate read-only protected-state guards");
            Check(request.ForbiddenCodeRanges!.SequenceEqual(new[] {
                new MemoryCodeRange("GameAssembly.dll", 0x60B280, 0x1420, "4FA7CF196330CF066841DC77363F3D983F968B2E289EBE1F1AD7A5C7ABDAB87B"),
                new MemoryCodeRange("GameAssembly.dll", 0x2DD5910, 0x8A0, "32F595A9F08EAFA0EBB7E5A757DB6C106AC0F30FE7AD1F13249767FE0B049273"),
                new MemoryCodeRange("GameAssembly.dll", 0x2DD11A0, 0x1D0, "B4FEE7A11FEAAB6EB6788946D7ED988CFDC49FC4747C3B3FC75967CA4482D045"),
                new MemoryCodeRange("GameAssembly.dll", 0x4C0EA0, 0x10, "EE44119519540C38594F6C065972E87925839BA2D45C60EC0E74638580EDD4B0") }),
                operation + " protects recovered methods and inline RNG forms with exact loaded-code hashes");
            Check(fixture.Observations.Count == 1 && fixture.Observations[0].Value == target.ToString("R", CultureInfo.InvariantCulture), operation + " reports the broker-verified result without a second write");
        }
    }

    private static string InputKey(string operation) => operation switch { "add-cash" => "amount", "set-cash" => "cash", "set-lives" => "lives", _ => "unused" };
    internal static string FindSource()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            string candidate = Path.Combine(directory.FullName, "Scripts", "ProtectedMatch.csx");
            if (File.Exists(candidate)) return candidate;
        }
        throw new FileNotFoundException("The exact repository Scripts/ProtectedMatch.csx source is required for these tests.");
    }
}

public sealed record SyntheticProtectedValue(ulong Address, ulong Random, ulong Encryption, ulong Buffer, double Current, int Index, int Offset);

/// <summary>A sparse byte map and a whole-request compare mock; no operating-system process APIs.</summary>
public sealed class ProtectedScriptFixture : ITrainerScriptApi, IDisposable
{
    public const ulong ModuleBase = 0x180000000;
    private readonly Dictionary<ulong, byte> memory = [];
    private ulong allocation = 0x10000000;
    private const ulong StringArena = 0x20000000;
    private ulong stringAllocation = StringArena + 1;
    private readonly ulong konFuzeClass, randomClass, doubleArrayClass, integerArrayClass, entryClass;
    public ITrainerScriptApi Api => this;
    public ScriptInputs Inputs { get; set; } = new();
    public CancellationTokenSource CancellationSource { get; } = new();
    public CancellationToken Cancellation => CancellationSource.Token;
    public ulong InGameClass { get; }
    public ulong SimulationClass { get; }
    public ulong InGame { get; }
    public ulong Bridge { get; }
    public ulong Simulation { get; }
    public ulong Contexts { get; }
    public ulong Dictionary { get; }
    public ulong Entries { get; private set; }
    public ulong Buckets { get; private set; }
    public int DictionaryCapacity { get; private set; }
    public int LiveSlot { get; private set; }
    public ulong Manager { get; }
    public ulong KonFuzeStatics { get; }
    public SyntheticProtectedValue[] Values { get; }
    public ulong[] ValueLinks { get; }
    public List<uint> ResolvedRvas { get; } = [];
    public List<ulong> ClassStringAddresses { get; } = [];
    public List<ulong> ObjectAllocations { get; } = [];
    public List<string> Logs { get; } = [];
    public List<(string Key, string Label, string Value)> Observations { get; } = [];
    public MemoryCompareWriteRequest? LastRequest { get; private set; }
    public int ReadCalls { get; private set; }
    public int GenericReadCalls { get; private set; }
    public int CompareCalls { get; private set; }
    public int AppliedTransactions { get; private set; }
    public int WriteCalls { get; private set; }
    public int CancelAfterReads { get; set; }
    public bool CodeQuiescenceBlocked { get; set; }
    public bool RejectReadOnlyTarget { get; set; }
    public MemoryCompareWriteOutcome? ForcedOutcome { get; set; }
    public Action? BeforeCompare { get; set; }

    public ProtectedScriptFixture()
    {
        Map(StringArena, 16 * 1024);
        InGameClass = Class("InGame", "Assets.Scripts.Unity.UI_New.InGame");
        ulong bridgeClass = Class("UnityToSimulation", "Assets.Scripts.Unity.Bridge");
        SimulationClass = Class("Simulation", "Assets.Scripts.Simulation");
        konFuzeClass = Class("KonFuze", "Assets.Scripts.Utils"); randomClass = Class("SeededRandom", "NinjaKiwi.Common");
        doubleArrayClass = Class("Double[]", "System"); integerArrayClass = Class("Int32[]", "System"); entryClass = Class("Entry[]", "");
        KonFuzeStatics = Allocate(16); Put(konFuzeClass + 184, KonFuzeStatics);
        InGame = Allocate(256); Bridge = Allocate(80); Simulation = Allocate(736); Contexts = Allocate(40);
        Dictionary = Allocate(64); Manager = Allocate(40);
        Put(InGame, InGameClass); Put(Bridge, bridgeClass); Put(Simulation, SimulationClass);
        Put(Contexts, Class("List`1", "System.Collections.Generic")); Put(Contexts + 24, 1);
        Put(Dictionary, Class("Dictionary`2", "System.Collections.Generic")); Put(Manager, Class("CashManager", "")); Put(Manager + 25, (byte)1);
        ulong inGameStatics = Allocate(16); Put(InGameClass + 184, inGameStatics); Put(inGameStatics, InGame);
        Put(InGame + 112, Contexts); Put(InGame + 192, Bridge); Put(Bridge + 40, Simulation); Put(Simulation + 600, Dictionary);
        foreach (var root in new[] { (0x4F24670u, InGameClass), (0x4F761A8u, bridgeClass), (0x4F1CFC0u, SimulationClass), (0x4F3C4C0u, konFuzeClass), (0x4FDF530u, randomClass) })
        {
            Map(ModuleBase + root.Item1, 8); Put(ModuleBase + root.Item1, root.Item2);
        }
        Values = [Protected(1155.25, 10101, 123457), Protected(200, 20202, 234568), Protected(200, 30303, 345679), Protected(25, 40404, 456780)];
        ValueLinks = [Manager + 16, Simulation + 656, Simulation + 408, Simulation + 624];
        for (int i = 0; i < Values.Length; i++) Put(ValueLinks[i], Values[i].Address);
        RebuildDictionary(4, 8, 2, 7);
    }
    public void RebuildDictionary(int count, int capacity, int liveSlot, int key)
    {
        Entries = Allocate(32 + capacity * 24); DictionaryCapacity = capacity; LiveSlot = liveSlot;
        Buckets = Allocate(32 + capacity * 4); Put(Buckets, integerArrayClass); Put(Buckets + 24, (ulong)capacity);
        Put(Buckets + 32 + (ulong)((key & int.MaxValue) % capacity) * 4, liveSlot + 1); Put(Dictionary + 16, Buckets);
        Put(Entries, entryClass); Put(Entries + 24, (ulong)capacity);
        Put(Dictionary + 24, Entries); Put(Dictionary + 32, count); Put(Dictionary + 40, count - 1);
        for (int index = 0; index < count; index++) SetEntryHash(index, -1);
        SetEntry(liveSlot, key, Manager);
    }
    public void SetEntry(int slot, int key, ulong manager)
    {
        ulong address = Entries + 32 + (ulong)slot * 24;
        Put(address, key & int.MaxValue); Put(address + 4, -1); Put(address + 8, key); Put(address + 16, manager);
    }
    public void SetEntryHash(int slot, int value) => Put(Entries + 32 + (ulong)slot * 24, value);
    public void ReplaceProtectedValue(int index, double current)
    {
        var value = Values[index]; Put(value.Address + 40, current); Put(value.Buffer + 32 + (ulong)value.Index * 8, current + value.Offset);
    }
    private SyntheticProtectedValue Protected(double current, long seed, long indexSeed)
    {
        ulong wrapper = Allocate(64), random = Allocate(24), encryption = Allocate(24), buffer = Allocate(112);
        Put(wrapper, konFuzeClass); Put(random, randomClass); Put(encryption, randomClass); Put(buffer, doubleArrayClass);
        Put(wrapper + 16, random); Put(wrapper + 24, encryption); Put(wrapper + 32, seed); Put(wrapper + 40, current); Put(wrapper + 48, current - 1); Put(wrapper + 56, buffer);
        Put(random + 16, indexSeed); Put(buffer + 24, 10UL);
        int index = (int)(indexSeed % 10); long next = Next(seed); int offset = Offset(next);
        Put(buffer + 32 + (ulong)index * 8, current + offset);
        for (int slot = 0; slot < 10; slot++) if (slot != index) { next = Next(next); Put(buffer + 32 + (ulong)slot * 8, (double)Offset(next)); }
        Put(encryption + 16, next); return new(wrapper, random, encryption, buffer, current, index, offset);
    }
    private static long Next(long seed) => seed * 16807 % 2147483647;
    private static int Offset(long seed) => (int)(seed % 999999) + 99999;
    private ulong Class(string name, string space) { ulong klass = Allocate(256); SetTypeName(klass, name, space); return klass; }
    public void SetTypeName(ulong klass, string name, string space) { Put(klass + 16, CString(name)); Put(klass + 24, CString(space)); }
    public void SetTypeNameWithRemainders(ulong klass, string name, string space, int nameRemainder, int namespaceRemainder)
    { Put(klass + 16, CString(name, nameRemainder)); Put(klass + 24, CString(space, namespaceRemainder)); }
    public void ReplaceWithSameNamedClass(ulong instance)
    {
        ulong original = BitConverter.ToUInt64(Peek(instance, 8)), duplicate = Allocate(256);
        PutBytes(duplicate, Peek(original, 256)); Put(instance, duplicate);
    }
    private ulong CString(string text, int? remainder = null)
    {
        if (remainder is { } required)
        {
            if (required is < 1 or > 7) throw new ArgumentOutOfRangeException(nameof(remainder));
            while ((stringAllocation & 7) != (ulong)required) stringAllocation++;
        }
        else if ((stringAllocation & 7) == 0) stringAllocation++;
        byte[] bytes = System.Text.Encoding.ASCII.GetBytes(text + "\0"); ulong address = stringAllocation;
        stringAllocation += (ulong)bytes.Length;
        if (stringAllocation + 8 > StringArena + 16 * 1024) throw new InvalidOperationException("Synthetic string arena exhausted.");
        PutBytes(address, bytes); ClassStringAddresses.Add(address); return address;
    }
    private ulong Allocate(int count) { ulong address = allocation; allocation += (ulong)((count + 7) / 8 * 8) + 32; Map(address, count); ObjectAllocations.Add(address); return address; }
    private void Map(ulong address, int count) { for (int i = 0; i < count; i++) if (!memory.TryAdd(address + (ulong)i, 0)) throw new InvalidOperationException("Synthetic allocation overlap."); }
    public void Put<T>(ulong address, T value) where T : struct
    {
        byte[] bytes = value switch
        {
            byte number => [number], int number => BitConverter.GetBytes(number), uint number => BitConverter.GetBytes(number),
            long number => BitConverter.GetBytes(number), ulong number => BitConverter.GetBytes(number), double number => BitConverter.GetBytes(number),
            _ => throw new ArgumentException("Unsupported synthetic scalar.")
        };
        PutBytes(address, bytes);
    }
    public void PutBytes(ulong address, byte[] bytes)
    {
        for (int i = 0; i < bytes.Length; i++)
        {
            if (!memory.ContainsKey(address + (ulong)i)) throw new InvalidOperationException("Unmapped synthetic write at 0x" + (address + (ulong)i).ToString("X"));
            memory[address + (ulong)i] = bytes[i];
        }
    }
    public byte[] Peek(ulong address, int count)
    {
        var result = new byte[count];
        for (int i = 0; i < count; i++)
            if (!memory.TryGetValue(address + (ulong)i, out result[i])) throw new InvalidOperationException("Unmapped synthetic read at 0x" + (address + (ulong)i).ToString("X"));
        return result;
    }
    public double ReadDouble(ulong address) => BitConverter.ToDouble(Peek(address, 8));
    public Dictionary<ulong, byte> Snapshot() => new(memory);
    public bool Unchanged(Dictionary<ulong, byte> before) => memory.Count == before.Count && memory.All(pair => before.TryGetValue(pair.Key, out byte value) && value == pair.Value);
    public bool OnlyPatched(Dictionary<ulong, byte> before) => memory.Count == before.Count && memory.Where(pair => before[pair.Key] != pair.Value)
        .All(pair => LastRequest!.Ranges.Any(range => range.Replacement is not null && pair.Key >= range.Address && pair.Key < range.Address + (ulong)range.Replacement.Length));
    public ulong Resolve(AddressRecipe recipe)
    {
        Cancellation.ThrowIfCancellationRequested();
        if (recipe.Kind != AddressKind.ModuleOffset || recipe.Module != "GameAssembly.dll" || recipe.Offset < 0 || recipe.Offset > uint.MaxValue || recipe.SessionId is not null)
            throw new InvalidOperationException("The helper requested an unexpected module recipe.");
        ResolvedRvas.Add((uint)recipe.Offset); return ModuleBase + (uint)recipe.Offset;
    }
    public T Read<T>(ulong address) where T : struct { GenericReadCalls++; throw new InvalidOperationException("The exact helper should use bounded ReadBytes."); }
    public void Write<T>(ulong address, T value) where T : struct { WriteCalls++; throw new InvalidOperationException("Unguarded writes are forbidden by the synthetic test."); }
    public byte[] ReadBytes(ulong address, int count)
    {
        Cancellation.ThrowIfCancellationRequested(); if (count is < 1 or > 2048) throw new InvalidOperationException("Unexpected helper read size.");
        ReadCalls++; byte[] bytes = Peek(address, count);
        if (CancelAfterReads != 0 && ReadCalls >= CancelAfterReads) CancellationSource.Cancel();
        return bytes;
    }
    public MemoryCompareWriteResult CompareWrite(MemoryCompareWriteRequest request)
    {
        Cancellation.ThrowIfCancellationRequested(); CompareCalls++; MemoryCompareValidation.Validate(request);
        LastRequest = request with { Ranges = request.Ranges.Select(range => range with { Expected = range.Expected.ToArray(), Replacement = range.Replacement?.ToArray() }).ToArray(), ForbiddenCodeRanges = request.ForbiddenCodeRanges?.ToArray() };
        BeforeCompare?.Invoke(); Cancellation.ThrowIfCancellationRequested();
        if (CodeQuiescenceBlocked) return Result(MemoryCompareWriteOutcome.NotApplied, "Synthetic quiescence blocked.");
        if (RejectReadOnlyTarget) return Result(MemoryCompareWriteOutcome.NotApplied, "Synthetic read-only target.");
        if (ForcedOutcome is { } forced) return Result(forced, "Synthetic " + forced + ".");
        if (request.Ranges.Any(range => !Peek(range.Address, range.Expected.Length).SequenceEqual(range.Expected)))
            return Result(MemoryCompareWriteOutcome.NotApplied, "Expected bytes changed.");
        // The test mock checks every range before any replacement, as required by the contract.
        foreach (var range in request.Ranges) if (range.Replacement is { } replacement) PutBytes(range.Address, replacement);
        AppliedTransactions++; return Result(MemoryCompareWriteOutcome.Applied, "Synthetic guarded transaction applied.");
    }
    private static MemoryCompareWriteResult Result(MemoryCompareWriteOutcome outcome, string message) => new(outcome, message, new Guid("11111111-2222-3333-4444-555555555555"));
    public void Log(object? value) => Logs.Add(Convert.ToString(value, CultureInfo.InvariantCulture) ?? "");
    public void ReportState(string key, string label, string value, string? subject = null) => Observations.Add((key, label, value));
    public Task Delay(int milliseconds) => throw new InvalidOperationException("The exact helper must not delay or retry.");
    public void Dispose() => CancellationSource.Dispose();
}
