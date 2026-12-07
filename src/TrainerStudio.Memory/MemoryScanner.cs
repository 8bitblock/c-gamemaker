using System.Diagnostics;
using TrainerStudio.Core;

namespace TrainerStudio.Memory;

public sealed class MemoryScanner : IAsyncDisposable
{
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
            foreach (var region in session.Regions(request.StartAddress, request.EndAddress, request.WritableOnly))
            {
                ulong end = region.Address + region.Size;
                for (ulong cursor = region.Address; cursor < end;)
                {
                    token.ThrowIfCancellationRequested();
                    int mainLength = (int)Math.Min(64 * 1024UL, end - cursor);
                    int readLength = (int)Math.Min((ulong)mainLength + (ulong)size - 1, end - cursor);
                    if (!session.TryRead(cursor, readLength, out var block))
                    {
                        // Retry individual pages when one page changed protection inside a large chunk.
                        mainLength = (int)Math.Min(4096UL, end - cursor); readLength = mainLength;
                        if (!session.TryRead(cursor, readLength, out block)) { cursor += (ulong)mainLength; continue; }
                    }
                    int first = request.Aligned ? (int)(((ulong)size - cursor % (ulong)size) % (ulong)size) : 0;
                    for (int i = first; i < mainLength && i + size <= block.Length; i += step)
                    {
                        if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
                        var bytes = block.AsSpan(i, size);
                        if (!TypedValues.Matches(bytes, bytes, target, request.ValueKind, request.Comparison)) continue;
                        pending.Add(new(cursor + (ulong)i, Bits(bytes)));
                        if (++matchCount >= request.MaximumResults) { limited = true; break; }
                    }
                    scanned += mainLength; cursor += (ulong)mainLength;
                    if (watch.ElapsedMilliseconds >= 200) { Publish(id, ref pending, scanned, false, "running"); watch.Restart(); }
                    if (limited) break;
                }
                if (limited) break;
            }
            Publish(id, ref pending, scanned, limited, "completed");
        }
        catch (OperationCanceledException) { Publish(id, ref pending, scanned, limited, "cancelled"); }
        catch (Exception ex) { Publish(id, ref pending, scanned, limited, "failed", ex.Message); }
    }
    private void Refine(MemorySession session, List<Candidate> previous, ValueKind valueKind, RefineScanRequest request, byte[] target, Guid id, bool inheritedTruncation, CancellationToken token)
    {
        var pending = new List<Candidate>(); long scanned = 0; var watch = Stopwatch.StartNew();
        int size = TypedValues.Size(valueKind); ulong cachedPage = ulong.MaxValue; byte[] page = [];
        Span<byte> previousBytes = stackalloc byte[sizeof(ulong)];
        try
        {
            foreach (var candidate in previous)
            {
                token.ThrowIfCancellationRequested();
                ulong pageBase = candidate.Address & ~4095UL;
                if (pageBase != cachedPage)
                {
                    cachedPage = pageBase;
                    session.TryRead(pageBase, 4096, out page);
                }
                ReadOnlySpan<byte> bytes;
                int offset = (int)(candidate.Address - pageBase);
                if (offset + size <= page.Length) bytes = page.AsSpan(offset, size);
                else if (session.TryRead(candidate.Address, size, out var range)) bytes = range;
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
