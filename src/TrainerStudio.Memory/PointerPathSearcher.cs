using System.Diagnostics;
using System.Runtime.CompilerServices;
using TrainerStudio.Core;

[assembly: InternalsVisibleTo("TrainerStudio.TrainerTests")]

namespace TrainerStudio.Memory;

/// <summary>Bounded, read-only pointer indexing and reverse path discovery.</summary>
public sealed class PointerPathSearcher : IAsyncDisposable
{
    private const int MaximumIndexEntries = 2_000_000;
    private const int MaximumPathNodes = 50_000;
    private readonly SemaphoreSlim operations = new(1, 1);
    private readonly object gate = new();
    private CancellationTokenSource? cancellation;
    private Task? work;
    private PointerSearchSnapshot snapshot = Empty();
    private static PointerSearchSnapshot Empty() => new(null, null, 0, "idle", false, 0, 0, 0, false, 0, []);
    public event Action<PointerSearchSnapshot>? Progress;

    public Task<PointerSearchStarted> StartAsync(MemorySession session, PointerSearchRequest request) => StartAsync(new SessionMemory(session), request);
    public Task<PointerSearchStarted> RescanAsync(MemorySession session, PointerRescanRequest request) => RescanAsync(new SessionMemory(session), request);

    internal async Task<PointerSearchStarted> StartAsync(IPointerSearchMemory memory, PointerSearchRequest request)
    {
        Validate(memory, request.TargetAddress, request.SessionId);
        if (request.MaximumDepth is < 1 or > 4) throw new ArgumentException("Pointer depth must be between 1 and 4.");
        if (request.MaximumOffset is < 0 or > 4096) throw new ArgumentException("Pointer offset must be between 0 and 4096 bytes.");
        if (request.MaximumBytes is < 4096 or > 512L * 1024 * 1024) throw new ArgumentException("Search budget must be between 4 KiB and 512 MiB.");
        if (request.MaximumResults is < 1 or > 500) throw new ArgumentException("Result limit must be between 1 and 500.");
        if (request.TimeoutSeconds is < 1 or > 60) throw new ArgumentException("Search duration must be between 1 and 60 seconds.");
        if (request.EndAddress != 0 && request.EndAddress <= request.StartAddress) throw new ArgumentException("The end address must follow the start address.");
        await operations.WaitAsync();
        try
        {
            await StopCurrentAsync();
            Validate(memory, request.TargetAddress, request.SessionId);
            var source = cancellation = new CancellationTokenSource();
            var started = Begin(memory.Id, request.TargetAddress, "indexing");
            work = Task.Run(() => Search(memory, request, started.SearchId, source.Token));
            return started;
        }
        finally { operations.Release(); }
    }

    internal async Task<PointerSearchStarted> RescanAsync(IPointerSearchMemory memory, PointerRescanRequest request)
    {
        Validate(memory, request.TargetAddress, request.SessionId);
        if (request.Recipes is null || request.Recipes.Count is < 1 or > 500) throw new ArgumentException("Supply between 1 and 500 saved candidates to rescan.");
        if (request.TimeoutSeconds is < 1 or > 60) throw new ArgumentException("Rescan duration must be between 1 and 60 seconds.");
        // Capture a detached copy before the job starts. Callers may edit their list.
        var recipes = request.Recipes.Select(CloneCandidateRecipe).ToArray();
        await operations.WaitAsync();
        try
        {
            await StopCurrentAsync();
            Validate(memory, request.TargetAddress, request.SessionId);
            var source = cancellation = new CancellationTokenSource();
            var started = Begin(memory.Id, request.TargetAddress, "rescan");
            work = Task.Run(() => Rescan(memory, request.TargetAddress, recipes, request.TimeoutSeconds, started.SearchId, source.Token));
            return started;
        }
        finally { operations.Release(); }
    }

    private static AddressRecipe CloneCandidateRecipe(AddressRecipe recipe)
    {
        if (recipe is null || recipe.Kind is not (AddressKind.ModuleOffset or AddressKind.PointerChain) ||
            string.IsNullOrWhiteSpace(recipe.Module) || recipe.Module.Length > 4096 || recipe.Offset < 0 ||
            recipe.PointerOffsets is null || recipe.PointerOffsets.Count > 4 ||
            recipe.Kind == AddressKind.PointerChain && recipe.PointerOffsets.Count == 0 ||
            recipe.PointerOffsets.Any(x => x is < 0 or > 4096))
            throw new ArgumentException("Rescan accepts module-rooted candidates with up to four nonnegative pointer offsets of at most 4096 bytes.");
        return recipe with { PointerOffsets = [.. recipe.PointerOffsets], SessionId = null };
    }

    private static void Validate(IPointerSearchMemory memory, ulong address, Guid sessionId)
    {
        if (sessionId == Guid.Empty || sessionId != memory.Id) throw new InvalidOperationException("This address belongs to a different process session. Select a value from the current scan.");
        if (memory.PointerSize is not (4 or 8)) throw new NotSupportedException("Only x86 and x64 pointer sizes are supported.");
        ulong maximum = memory.PointerSize == 4 ? 0x1_0000_0000UL : 0x0000_8000_0000_0000UL;
        if (address == 0 || address >= maximum || !memory.TryRead(address, 1, out _)) throw new ArgumentException("The selected target address is not readable in this process.");
    }

    private PointerSearchStarted Begin(Guid sessionId, ulong target, string state)
    {
        var id = Guid.NewGuid();
        lock (gate) snapshot = new(id, sessionId, target, state, true, 0, 0, 0, false, 0, []);
        return new(id, sessionId);
    }

    public PointerSearchSnapshot GetResults(PointerSearchResultsRequest? request = null)
    {
        request ??= new();
        if (request.Offset < 0 || request.Count is < 1 or > 500) throw new ArgumentException("Use a nonnegative offset and a result count between 1 and 500.");
        lock (gate)
        {
            if (request.SearchId is { } expected && expected != snapshot.SearchId) throw new InvalidOperationException("This pointer search has been replaced. Refresh its status.");
            return snapshot with { Candidates = snapshot.Candidates.Skip(request.Offset).Take(request.Count)
                .Select(x => x with { Recipe = x.Recipe with { PointerOffsets = [.. x.Recipe.PointerOffsets] } }).ToArray() };
        }
    }

    private void Search(IPointerSearchMemory memory, PointerSearchRequest request, Guid id, CancellationToken token)
    {
        var found = new List<PointerPathCandidate>();
        var index = new List<PointerEntry>();
        long scanned = 0, unreadable = 0;
        bool limited = false;
        var watch = Stopwatch.StartNew();
        var update = Stopwatch.StartNew();
        void Check()
        {
            token.ThrowIfCancellationRequested();
            if (watch.Elapsed >= TimeSpan.FromSeconds(request.TimeoutSeconds)) throw new SearchLimitException("Time limit reached; search is incomplete.");
        }
        try
        {
            var modules = memory.Modules().OrderBy(x => x.Address).ToArray();
            var regions = new List<MemoryRegion>();
            foreach (var region in memory.Regions(request.StartAddress, request.EndAddress))
            {
                Check();
                if (regions.Count == 100_000) { limited = true; break; }
                regions.Add(region);
            }
            AddDirectCandidate(memory, modules, request.TargetAddress, found, Check);
            if (found.Count >= request.MaximumResults) { limited = true; Publish(id, found, scanned, index.Count, limited, unreadable, "completed"); return; }

            var reachable = ReachablePointerValues(regions, request);
            ulong maxAddress = memory.PointerSize == 4 ? 0x1_0000_0000UL : 0x0000_8000_0000_0000UL;
            // Read loaded modules first, then all remaining readable regions. Splitting
            // excludes module bytes from the second pass and preserves the total budget.
            foreach (var region in OrderedRegions(regions, modules, Check))
            {
                ulong end = checked(region.Address + region.Size);
                for (ulong cursor = region.Address; cursor < end;)
                {
                    Check();
                    long remaining = request.MaximumBytes - scanned;
                    if (remaining <= 0) { limited = true; break; }
                    // End interior reads on a pointer boundary even when a user range starts unaligned.
                    int count = (int)Math.Min(Math.Min(64 * 1024UL - cursor % (ulong)memory.PointerSize, end - cursor), (ulong)remaining);
                    if (!memory.TryRead(cursor, count, out var data))
                    {
                        count = (int)Math.Min((ulong)count, 4096UL - cursor % 4096UL);
                        if (!memory.TryRead(cursor, count, out data)) { scanned += count; unreadable += count; cursor += (ulong)count; continue; }
                    }
                    int first = (int)(((ulong)memory.PointerSize - cursor % (ulong)memory.PointerSize) % (ulong)memory.PointerSize);
                    for (int offset = first; offset + memory.PointerSize <= data.Length; offset += memory.PointerSize)
                    {
                        if ((offset & 4095) == 0) Check();
                        ulong value = memory.PointerSize == 4 ? BitConverter.ToUInt32(data, offset) : BitConverter.ToUInt64(data, offset);
                        if (value < 0x10000 || value >= maxAddress || !CouldReach(reachable, value)) continue;
                        index.Add(new(cursor + (ulong)offset, value));
                        if (index.Count == MaximumIndexEntries) { limited = true; break; }
                    }
                    scanned += count; cursor += (ulong)count;
                    if (update.ElapsedMilliseconds >= 200) { Publish(id, found, scanned, index.Count, limited, unreadable, "indexing"); update.Restart(); }
                    if (index.Count == MaximumIndexEntries) break;
                }
                if (scanned >= request.MaximumBytes || index.Count == MaximumIndexEntries) { limited = true; break; }
            }

            Check();
            // Sort only the bounded index. Check cancellation/time regularly in the
            // comparer as sorting can otherwise delay Cancel on a dense process.
            int comparisons = 0;
            index.Sort((a, b) => { if ((++comparisons & 8191) == 0) Check(); return a.Value.CompareTo(b.Value); });
            var pending = new Queue<PathNode>();
            pending.Enqueue(new(request.TargetAddress, [], [request.TargetAddress]));
            int enqueued = 1;
            var identities = new HashSet<string>(found.Select(x => Identity(x.Recipe)), StringComparer.OrdinalIgnoreCase);
            while (pending.TryDequeue(out var path))
            {
                Check();
                ulong minimum = path.Target >= (ulong)request.MaximumOffset ? path.Target - (ulong)request.MaximumOffset : 0;
                int first = LowerBound(index, minimum);
                for (int i = first; i < index.Count && index[i].Value <= path.Target; i++)
                {
                    Check();
                    var pointer = index[i];
                    if (path.Visited.Contains(pointer.Location)) continue;
                    long offset = checked((long)(path.Target - pointer.Value));
                    long[] offsets = [offset, .. path.Offsets];
                    var module = ContainingModule(modules, pointer.Location);
                    if (module is not null)
                    {
                        var recipe = new AddressRecipe { Kind = AddressKind.PointerChain, Module = ModuleKey(modules, module),
                            Offset = checked((long)(pointer.Location - module.Address)), PointerOffsets = [.. offsets] };
                        if (identities.Add(Identity(recipe)) && ResolvesTo(memory, modules, recipe, request.TargetAddress, Check))
                            found.Add(Candidate(recipe, request.TargetAddress));
                        if (found.Count >= request.MaximumResults) { limited = true; break; }
                    }
                    else if (offsets.Length < request.MaximumDepth)
                    {
                        if (enqueued >= MaximumPathNodes) { limited = true; continue; }
                        pending.Enqueue(new(pointer.Location, offsets, [.. path.Visited, pointer.Location])); enqueued++;
                    }
                }
                if (found.Count >= request.MaximumResults) break;
                if (update.ElapsedMilliseconds >= 200) { Publish(id, found, scanned, index.Count, limited, unreadable, "searching"); update.Restart(); }
            }
            Publish(id, found, scanned, index.Count, limited, unreadable, "completed");
        }
        catch (Exception ex) when (IsCancellation(ex)) { Publish(id, found, scanned, index.Count, limited, unreadable, "cancelled"); }
        catch (Exception ex) when (FindLimit(ex) is not null) { Publish(id, found, scanned, index.Count, true, unreadable, "completed", FindLimit(ex)!.Message); }
        catch (Exception ex) { Publish(id, found, scanned, index.Count, limited, unreadable, "failed", ex.GetBaseException().Message); }
    }

    private void Rescan(IPointerSearchMemory memory, ulong target, IReadOnlyList<AddressRecipe> recipes, int seconds, Guid id, CancellationToken token)
    {
        var found = new List<PointerPathCandidate>(); var watch = Stopwatch.StartNew();
        void Check() { token.ThrowIfCancellationRequested(); if (watch.Elapsed >= TimeSpan.FromSeconds(seconds)) throw new SearchLimitException("Time limit reached; rescan is incomplete."); }
        try
        {
            var modules = memory.Modules().OrderBy(x => x.Address).ToArray();
            var identities = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var recipe in recipes)
            {
                Check();
                if (identities.Add(Identity(recipe)) && ResolvesTo(memory, modules, recipe, target, Check)) found.Add(Candidate(recipe, target));
            }
            Publish(id, found, 0, 0, false, 0, "completed");
        }
        catch (OperationCanceledException) { Publish(id, found, 0, 0, false, 0, "cancelled"); }
        catch (SearchLimitException ex) { Publish(id, found, 0, 0, true, 0, "completed", ex.Message); }
        catch (Exception ex) { Publish(id, found, 0, 0, false, 0, "failed", ex.GetBaseException().Message); }
    }

    private static void AddDirectCandidate(IPointerSearchMemory memory, TargetModule[] modules, ulong target, List<PointerPathCandidate> found, Action check)
    {
        var module = ContainingModule(modules, target);
        if (module is null) return;
        var recipe = new AddressRecipe { Kind = AddressKind.ModuleOffset, Module = ModuleKey(modules, module), Offset = checked((long)(target - module.Address)) };
        if (ResolvesTo(memory, modules, recipe, target, check)) found.Add(Candidate(recipe, target));
    }
    private static bool ResolvesTo(IPointerSearchMemory memory, TargetModule[] modules, AddressRecipe recipe, ulong target, Action check)
    {
        check();
        var matches = modules.Where(x => string.Equals(x.Name, recipe.Module, StringComparison.OrdinalIgnoreCase) || string.Equals(x.Path, recipe.Module, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (matches.Length != 1 || recipe.Offset < 0 || (ulong)recipe.Offset >= matches[0].Size) return false;
        try { return memory.Resolve(recipe, check) == target; }
        catch (Exception ex) when (ex is not OperationCanceledException && ex is not SearchLimitException) { return false; }
    }
    private static PointerPathCandidate Candidate(AddressRecipe recipe, ulong target) => new(recipe, target, recipe.PointerOffsets.Count,
        $"{recipe.Module}+0x{recipe.Offset:X}" + (recipe.Kind == AddressKind.PointerChain ? " → " + string.Join(" → ", recipe.PointerOffsets.Select(x => $"[pointer]+0x{x:X}")) : " (module value)"));
    private static string Identity(AddressRecipe recipe) => $"{recipe.Kind}|{recipe.Module}|{recipe.Offset}|{string.Join(',', recipe.PointerOffsets)}";
    private static TargetModule? ContainingModule(TargetModule[] modules, ulong address) => modules.FirstOrDefault(x => address >= x.Address && address - x.Address < x.Size);
    private static string ModuleKey(TargetModule[] modules, TargetModule module) => modules.Count(x => string.Equals(x.Name, module.Name, StringComparison.OrdinalIgnoreCase)) == 1 ? module.Name : module.Path;
    private static int LowerBound(List<PointerEntry> entries, ulong value)
    {
        int lo = 0, hi = entries.Count;
        while (lo < hi) { int mid = lo + (hi - lo) / 2; if (entries[mid].Value < value) lo = mid + 1; else hi = mid; }
        return lo;
    }
    private readonly record struct AddressRange(ulong Start, ulong End);

    // A reverse edge must reach the final target or another slot we could have
    // indexed. Keep the explicit target even if it lies outside a user's scan range.
    private static AddressRange[] ReachablePointerValues(List<MemoryRegion> regions, PointerSearchRequest request)
    {
        ulong offset = (ulong)request.MaximumOffset;
        ulong Minimum(ulong address) => address >= offset ? address - offset : 0;
        var ranges = new List<AddressRange> { new(Minimum(request.TargetAddress), request.TargetAddress + 1) };
        if (request.MaximumDepth == 1) return [ranges[0]];
        foreach (var region in regions)
            ranges.Add(new(Minimum(region.Address), checked(region.Address + region.Size)));
        ranges.Sort((a, b) => a.Start.CompareTo(b.Start));
        var merged = new List<AddressRange>();
        foreach (var range in ranges)
        {
            if (merged.Count == 0 || range.Start > merged[^1].End) merged.Add(range);
            else if (range.End > merged[^1].End) merged[^1] = new(merged[^1].Start, range.End);
        }
        return [.. merged];
    }

    private static bool CouldReach(AddressRange[] ranges, ulong value)
    {
        int low = 0, high = ranges.Length - 1;
        while (low <= high)
        {
            int mid = low + (high - low) / 2;
            if (value < ranges[mid].Start) high = mid - 1;
            else if (value >= ranges[mid].End) low = mid + 1;
            else return true;
        }
        return false;
    }
    private static IEnumerable<MemoryRegion> OrderedRegions(IReadOnlyList<MemoryRegion> regions, IReadOnlyList<TargetModule> modules, Action check)
    {
        var moduleParts = new List<MemoryRegion>(); var otherParts = new List<MemoryRegion>();
        foreach (var region in regions)
        {
            check();
            ulong cursor = region.Address, end = checked(region.Address + region.Size);
            int visited = 0;
            foreach (var module in modules)
            {
                if ((visited++ & 255) == 0) check();
                ulong moduleEnd = checked(module.Address + module.Size);
                if (moduleEnd <= cursor || module.Address >= end) continue;
                if (cursor < module.Address) otherParts.Add(new(cursor, module.Address - cursor, region.Writable));
                ulong start = Math.Max(cursor, module.Address), stop = Math.Min(end, moduleEnd);
                moduleParts.Add(new(start, stop - start, region.Writable)); cursor = stop;
            }
            if (cursor < end) otherParts.Add(new(cursor, end - cursor, region.Writable));
        }
        return moduleParts.Concat(otherParts);
    }
    private void Publish(Guid id, IReadOnlyList<PointerPathCandidate> found, long scanned, int indexed, bool truncated, long unreadable, string state, string? error = null)
    {
        PointerSearchSnapshot current;
        lock (gate)
        {
            if (snapshot.SearchId != id) return;
            current = snapshot = snapshot with { State = state, Running = state is "indexing" or "searching" or "rescan", BytesScanned = scanned,
                IndexedPointers = indexed, Total = found.Count, Truncated = truncated, UnreadableBytes = unreadable, Candidates = found.ToArray(), Error = error };
        }
        try { Progress?.Invoke(current with { Candidates = [] }); } catch { /* A progress subscriber cannot strand the job. */ }
    }
    public async Task<bool> CancelAsync(PointerSearchCancelRequest? request = null)
    {
        await operations.WaitAsync();
        try
        {
            bool wasRunning;
            lock (gate)
            {
                // Compare while holding the same operation gate used by Start and
                // Rescan. A late window-close callback must not stop a replacement.
                if (request?.SearchId is { } expectedSearch && expectedSearch != snapshot.SearchId ||
                    request?.SessionId is { } expectedSession && expectedSession != snapshot.SessionId) return false;
                wasRunning = snapshot.Running;
            }
            await StopCurrentAsync();
            return wasRunning;
        }
        finally { operations.Release(); }
    }
    public async Task ResetAsync()
    {
        await operations.WaitAsync();
        try { await StopCurrentAsync(); lock (gate) snapshot = Empty(); }
        finally { operations.Release(); }
    }
    private async Task StopCurrentAsync()
    {
        cancellation?.Cancel();
        if (work is not null) await work.ConfigureAwait(false);
        cancellation?.Dispose(); cancellation = null; work = null;
    }
    public async ValueTask DisposeAsync() => await ResetAsync();
    private static bool IsCancellation(Exception ex) => ex is OperationCanceledException || ex.InnerException is { } inner && IsCancellation(inner);
    private static SearchLimitException? FindLimit(Exception ex) => ex as SearchLimitException ?? (ex.InnerException is { } inner ? FindLimit(inner) : null);
    private sealed class SearchLimitException(string message) : Exception(message);
    private readonly record struct PointerEntry(ulong Location, ulong Value);
    private sealed record PathNode(ulong Target, long[] Offsets, ulong[] Visited);

    private sealed class SessionMemory(MemorySession session) : IPointerSearchMemory
    {
        public Guid Id => session.Id;
        public int PointerSize => session.PointerSize;
        public bool TryRead(ulong address, int count, out byte[] data) => session.TryRead(address, count, out data);
        public IEnumerable<MemoryRegion> Regions(ulong start, ulong end) => session.Regions(start, end);
        public IReadOnlyList<TargetModule> Modules() => session.Modules();
        public ulong Resolve(AddressRecipe recipe, Action check)
        {
            check();
            // Candidate depth is at most four; each resolution reads only a handful
            // of pointers. No pattern scan or arbitrary recipe is accepted here.
            return session.Resolve(recipe);
        }
    }
}

internal interface IPointerSearchMemory
{
    Guid Id { get; }
    int PointerSize { get; }
    bool TryRead(ulong address, int count, out byte[] data);
    IEnumerable<MemoryRegion> Regions(ulong start, ulong end);
    IReadOnlyList<TargetModule> Modules();
    ulong Resolve(AddressRecipe recipe, Action check);
}
