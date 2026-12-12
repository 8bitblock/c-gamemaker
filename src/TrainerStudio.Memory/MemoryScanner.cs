using System.Buffers;
using System.Diagnostics;
using System.Runtime.InteropServices;
using TrainerStudio.Core;

namespace TrainerStudio.Memory;

public sealed class MemoryScanner : IAsyncDisposable
{
    private const int ScanChunkBytes = 256 * 1024;
    private const int RefineBlockBytes = 64 * 1024;
    private const int PageBytes = 4096;
    private readonly object gate = new();
    private readonly SemaphoreSlim operations = new(1, 1);
    private CancellationTokenSource? cancellation;
    private Task? work;
    private List<Candidate> results = [];
    private Guid? scanId;
    private Guid? sessionId;
    private ValueKind kind;
    private bool running, truncated;
    private readonly record struct Candidate(ulong Address, ulong Bits);
    public event Action<ScanProgress>? Progress;
    public async Task<ScanStarted> StartAsync(MemorySession session, ScanRequest request)
    {
        if (request.MaximumResults is < 1 or > 5_000_000) throw new ArgumentException("Maximum results must be between 1 and 5,000,000.");
        if (request.EndAddress != 0 && request.EndAddress <= request.StartAddress) throw new ArgumentException("The end address must follow the start address.");
        if (request.Comparison is ScanComparison.Changed or ScanComparison.Unchanged or ScanComparison.Increased or ScanComparison.Decreased) throw new ArgumentException("A previous scan is required for this comparison.");
        var target = request.Comparison == ScanComparison.Unknown ? new byte[TypedValues.Size(request.ValueKind)] : TypedValues.Parse(request.Value, request.ValueKind);
        await operations.WaitAsync();
        try
        {
            await StopCurrentAsync();
            var source = new CancellationTokenSource();
            cancellation = source;
            var id = Guid.NewGuid();
            lock (gate) { results = []; scanId = id; sessionId = session.Id; kind = request.ValueKind; running = true; truncated = false; }
            work = Task.Run(() => Initial(session, request, target, id, source.Token));
            return new(id);
        }
        finally { operations.Release(); }
    }
    public async Task<ScanStarted> RefineAsync(MemorySession session, RefineScanRequest request)
    {
        await operations.WaitAsync();
        try
        {
            await StopCurrentAsync();
            List<Candidate> previous; ValueKind valueKind; bool inheritedTruncation;
            lock (gate)
            {
                if (scanId is null || sessionId != session.Id) throw new InvalidOperationException("Run an initial scan for this process first.");
                previous = results; valueKind = kind; inheritedTruncation = truncated;
            }
            var target = request.Comparison is ScanComparison.Exact or ScanComparison.GreaterThan or ScanComparison.LessThan ? TypedValues.Parse(request.Value, valueKind) : new byte[TypedValues.Size(valueKind)];
            var source = new CancellationTokenSource(); cancellation = source;
            var id = Guid.NewGuid();
            lock (gate) { results = []; scanId = id; running = true; }
            work = Task.Run(() => Refine(session, previous, valueKind, request, target, id, inheritedTruncation, source.Token));
            return new(id);
        }
        finally { operations.Release(); }
    }
    private void Initial(MemorySession session, ScanRequest request, byte[] target, Guid id, CancellationToken token)
    {
        var pending = new List<Candidate>(); long scanned = 0; int matchCount = 0; bool limited = false;
        var watch = Stopwatch.StartNew();
        try
        {
            int size = TypedValues.Size(request.ValueKind), step = request.Aligned ? size : 1;
            var regions = session.Regions(request.StartAddress, request.EndAddress, request.WritableOnly).ToArray();
            bool useParallel = regions.Length >= 4 && request.MaximumResults > 512 && Environment.ProcessorCount > 1;

            if (!useParallel)
            {
                byte[] buffer = ArrayPool<byte>.Shared.Rent(ScanChunkBytes + size);
                try
                {
                    foreach (var region in regions)
                    {
                        ScanRegion(session, region, request, target, size, step, buffer, pending, ref scanned, ref matchCount, ref limited, token,
                            () => { if (watch.ElapsedMilliseconds >= 200) { Publish(id, ref pending, scanned, false, "running"); watch.Restart(); } });
                        if (limited) break;
                    }
                }
                finally { ArrayPool<byte>.Shared.Return(buffer); }
            }
            else
            {
                var publishGate = new object();
                int sharedMatches = 0;
                int sharedLimited = 0;
                var parallelOptions = new ParallelOptions { MaxDegreeOfParallelism = Math.Min(Environment.ProcessorCount, 8), CancellationToken = token };
                Parallel.ForEach(regions, parallelOptions,
                    () => (Buffer: ArrayPool<byte>.Shared.Rent(ScanChunkBytes + size), Local: new List<Candidate>(256)),
                    (region, loopState, local) =>
                    {
                        if (Volatile.Read(ref sharedLimited) != 0) { loopState.Stop(); return local; }
                        long localScanned = 0;
                        int localMatches = 0;
                        bool localLimited = false;
                        int remainingBudget = Math.Max(0, request.MaximumResults - Volatile.Read(ref sharedMatches));
                        if (remainingBudget == 0) { Interlocked.Exchange(ref sharedLimited, 1); loopState.Stop(); return local; }
                        var cappedRequest = request with { MaximumResults = remainingBudget };
                        ScanRegion(session, region, cappedRequest, target, size, step, local.Buffer, local.Local, ref localScanned, ref localMatches, ref localLimited, token, null);
                        long totalScanned = Interlocked.Add(ref scanned, localScanned);
                        int newMatches = Interlocked.Add(ref sharedMatches, localMatches);
                        if (localLimited || newMatches >= request.MaximumResults) { Interlocked.Exchange(ref sharedLimited, 1); loopState.Stop(); }
                        if (local.Local.Count >= 4096 || watch.ElapsedMilliseconds >= 200)
                        {
                            lock (publishGate)
                            {
                                if (local.Local.Count > 0)
                                {
                                    int allowed = Math.Max(0, request.MaximumResults - (results.Count + pending.Count));
                                    if (allowed > 0)
                                    {
                                        if (local.Local.Count <= allowed) pending.AddRange(local.Local);
                                        else { pending.AddRange(local.Local.Take(allowed)); Interlocked.Exchange(ref sharedLimited, 1); }
                                    }
                                    local.Local.Clear();
                                }
                                if (watch.ElapsedMilliseconds >= 200) { Publish(id, ref pending, totalScanned, false, "running"); watch.Restart(); }
                            }
                        }
                        return local;
                    },
                    local =>
                    {
                        ArrayPool<byte>.Shared.Return(local.Buffer);
                        if (local.Local.Count > 0)
                        {
                            lock (publishGate)
                            {
                                int allowed = Math.Max(0, request.MaximumResults - (results.Count + pending.Count));
                                if (allowed > 0)
                                {
                                    if (local.Local.Count <= allowed) pending.AddRange(local.Local);
                                    else { pending.AddRange(local.Local.Take(allowed)); Interlocked.Exchange(ref sharedLimited, 1); }
                                }
                            }
                        }
                    });
                limited = Volatile.Read(ref sharedLimited) != 0;
            }
            Publish(id, ref pending, scanned, limited, "completed");
        }
        catch (OperationCanceledException) { Publish(id, ref pending, scanned, limited, "cancelled"); }
        catch (Exception ex) { Publish(id, ref pending, scanned, limited, "failed", ex.Message); }
    }
    private static void ScanRegion(MemorySession session, MemoryRegion region, ScanRequest request, byte[] target, int size, int step,
        byte[] buffer, List<Candidate> pending, ref long scanned, ref int matchCount, ref bool limited, CancellationToken token, Action? maybePublish)
    {
        ulong end = region.Address + region.Size;
        bool exactIntegerFastPath = request.Comparison == ScanComparison.Exact &&
            request.ValueKind is not (ValueKind.Float32 or ValueKind.Float64);
        ulong targetBits = exactIntegerFastPath ? Bits(target) : 0;

        for (ulong cursor = region.Address; cursor < end;)
        {
            token.ThrowIfCancellationRequested();
            int mainLength = (int)Math.Min((ulong)ScanChunkBytes, end - cursor);
            int readLength = (int)Math.Min((ulong)mainLength + (ulong)size - 1, end - cursor);
            if (!session.TryReadInto(cursor, buffer, readLength))
            {
                // Retry individual pages when one page changed protection inside a large chunk.
                mainLength = (int)Math.Min((ulong)PageBytes, end - cursor);
                readLength = mainLength;
                if (!session.TryReadInto(cursor, buffer, readLength)) { cursor += (ulong)mainLength; continue; }
            }

            int first = request.Aligned ? (int)(((ulong)size - cursor % (ulong)size) % (ulong)size) : 0;
            var block = buffer.AsSpan(0, readLength);

            if (exactIntegerFastPath)
            {
                ScanExactFast(block, cursor, first, mainLength, size, step, target, targetBits, request.MaximumResults, pending, ref matchCount, ref limited, token);
            }
            else
            {
                for (int i = first; i < mainLength && i + size <= block.Length; i += step)
                {
                    if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
                    var bytes = block.Slice(i, size);
                    if (!TypedValues.Matches(bytes, bytes, target, request.ValueKind, request.Comparison)) continue;
                    pending.Add(new(cursor + (ulong)i, Bits(bytes)));
                    if (++matchCount >= request.MaximumResults) { limited = true; break; }
                }
            }
            scanned += mainLength; cursor += (ulong)mainLength;
            maybePublish?.Invoke();
            if (limited) break;
        }
    }
    private static void ScanExactFast(ReadOnlySpan<byte> block, ulong cursor, int first, int mainLength, int size, int step,
        ReadOnlySpan<byte> target, ulong targetBits, int maxResults, List<Candidate> pending, ref int matchCount, ref bool limited, CancellationToken token)
    {
        // Leverage SIMD-accelerated Span.IndexOf for exact integer matches.
        if (step == size && size == 4 && (first & 3) == 0)
        {
            int targetInt = MemoryMarshal.Read<int>(target);
            var ints = MemoryMarshal.Cast<byte, int>(block.Slice(first, (Math.Min(mainLength + size - 1, block.Length) - first) & ~3));
            int offset = 0;
            while (offset < ints.Length)
            {
                int found = ints.Slice(offset).IndexOf(targetInt);
                if (found < 0) break;
                int idx = offset + found;
                int byteIndex = first + (idx << 2);
                if (byteIndex >= mainLength) break;
                pending.Add(new(cursor + (ulong)byteIndex, targetBits));
                if (++matchCount >= maxResults) { limited = true; return; }
                offset = idx + 1;
            }
            return;
        }

        int pos = first;
        while (pos < mainLength && pos + size <= block.Length)
        {
            if ((pos & 16383) == 0) token.ThrowIfCancellationRequested();
            int found = block.Slice(pos).IndexOf(target);
            if (found < 0) break;
            int hit = pos + found;
            if (hit >= mainLength) break;
            if (step == 1 || (hit - first) % step == 0)
            {
                pending.Add(new(cursor + (ulong)hit, targetBits));
                if (++matchCount >= maxResults) { limited = true; return; }
                pos = hit + step;
            }
            else
            {
                pos = hit + 1;
            }
        }
    }
    private void Refine(MemorySession session, List<Candidate> previous, ValueKind valueKind, RefineScanRequest request, byte[] target, Guid id, bool inheritedTruncation, CancellationToken token)
    {
        var pending = new List<Candidate>(); long scanned = 0; var watch = Stopwatch.StartNew();
        int size = TypedValues.Size(valueKind);
        ulong cachedBase = ulong.MaxValue;
        int cachedLength = 0;
        byte[] blockBuffer = ArrayPool<byte>.Shared.Rent(RefineBlockBytes);
        byte[] singleBuffer = ArrayPool<byte>.Shared.Rent(Math.Max(size, 16));
        Span<byte> previousBytes = stackalloc byte[sizeof(ulong)];
        try
        {
            foreach (var candidate in previous)
            {
                token.ThrowIfCancellationRequested();
                if (candidate.Address < cachedBase || candidate.Address + (ulong)size > cachedBase + (ulong)cachedLength)
                {
                    ulong blockBase = candidate.Address & ~((ulong)RefineBlockBytes - 1);
                    if (session.TryReadInto(blockBase, blockBuffer, RefineBlockBytes))
                    {
                        cachedBase = blockBase;
                        cachedLength = RefineBlockBytes;
                    }
                    else
                    {
                        ulong pageBase = candidate.Address & ~((ulong)PageBytes - 1);
                        if (session.TryReadInto(pageBase, blockBuffer, PageBytes))
                        {
                            cachedBase = pageBase;
                            cachedLength = PageBytes;
                        }
                        else
                        {
                            cachedBase = ulong.MaxValue;
                            cachedLength = 0;
                        }
                    }
                }
                ReadOnlySpan<byte> bytes;
                if (cachedLength > 0 && candidate.Address >= cachedBase && candidate.Address + (ulong)size <= cachedBase + (ulong)cachedLength)
                {
                    bytes = blockBuffer.AsSpan((int)(candidate.Address - cachedBase), size);
                }
                else if (session.TryReadInto(candidate.Address, singleBuffer, size))
                {
                    bytes = singleBuffer.AsSpan(0, size);
                }
                else continue;
                scanned += size;
                BitConverter.TryWriteBytes(previousBytes, candidate.Bits);
                if (TypedValues.Matches(bytes, previousBytes[..size], target, valueKind, request.Comparison)) pending.Add(new(candidate.Address, Bits(bytes)));
                if (watch.ElapsedMilliseconds >= 200) { Publish(id, ref pending, scanned, inheritedTruncation, "running"); watch.Restart(); }
            }
            Publish(id, ref pending, scanned, inheritedTruncation, "completed");
        }
        catch (OperationCanceledException) { Publish(id, ref pending, scanned, inheritedTruncation, "cancelled"); }
        catch (Exception ex) { Publish(id, ref pending, scanned, inheritedTruncation, "failed", ex.Message); }
        finally
        {
            ArrayPool<byte>.Shared.Return(blockBuffer);
            ArrayPool<byte>.Shared.Return(singleBuffer);
        }
    }
    private static ulong Bits(ReadOnlySpan<byte> bytes) { Span<byte> storage = stackalloc byte[8]; storage.Clear(); bytes.CopyTo(storage); return BitConverter.ToUInt64(storage); }
    private void Publish(Guid id, ref List<Candidate> pending, long scanned, bool limited, string state, string? error = null)
    {
        int total;
        lock (gate)
        {
            if (scanId != id) return;
            running = state == "running";
            // The scan owns pending. Page readers see only batches committed under this lock.
            if (results.Count == 0) (results, pending) = (pending, results);
            else { results.AddRange(pending); pending.Clear(); }
            total = results.Count;
            truncated = limited;
        }
        Progress?.Invoke(new(id, state, scanned, total, limited, error));
    }
    public ScanResults GetResults(ScanResultsRequest request)
    {
        if (request.Offset < 0 || request.Count is < 1 or > 1000) throw new ArgumentOutOfRangeException(nameof(request), "Request 1–1000 results at a nonnegative offset.");
        lock (gate)
        {
            var items = results.Skip(request.Offset).Take(request.Count).Select(x => new MemoryValue(x.Address, TypedValues.Format(BitConverter.GetBytes(x.Bits), kind), kind)).ToArray();
            return new(scanId, results.Count, items, running, truncated);
        }
    }
    public async Task CancelAsync() { await operations.WaitAsync(); try { await StopCurrentAsync(); } finally { operations.Release(); } }
    private async Task StopCurrentAsync()
    {
        cancellation?.Cancel();
        if (work is not null) await work;
        cancellation?.Dispose(); cancellation = null; work = null;
    }
    public async Task ResetAsync()
    {
        await operations.WaitAsync();
        try
        {
            await StopCurrentAsync();
            lock (gate) { results = []; scanId = null; sessionId = null; running = false; truncated = false; }
        }
        finally { operations.Release(); }
    }
    public async ValueTask DisposeAsync() { await CancelAsync(); operations.Dispose(); }
}
