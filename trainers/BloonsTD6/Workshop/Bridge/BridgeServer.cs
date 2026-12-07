using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;

namespace BloonsTD6.Workshop;

/// <summary>One bounded command per Unity frame, with no automatic action retries.</summary>
internal sealed class BridgeServer : IDisposable
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    internal const int MaximumRequestBytes = 8192;
    private const int MaximumResponseBytes = 4 * 1024 * 1024;
    private readonly Func<BridgeRequest, BridgeResponse> execute;
    private readonly Action tick;
    private readonly Action<string> reportError;
    private readonly ConcurrentQueue<Pending> pending = new();
    private readonly CancellationTokenSource lifetime = new();
    private readonly SemaphoreSlim handling = new(1, 1);
    private readonly Dictionary<Guid, (string Request, BridgeResponse Response)> completed = new();
    private readonly Queue<Guid> completionOrder = new();
    private readonly int processId;
    private readonly long started;
    private int threadId, disposed;
    private DateTime nextTickError;
    private Task? running;
    internal string PipeName => $"TrainerStudio.BloonsTD6.Workshop.{processId}.{started}";

    internal BridgeServer(Func<BridgeRequest, BridgeResponse> execute, Action? tick = null, Action<string>? reportError = null)
    {
        this.execute = execute;
        this.tick = tick ?? (() => { });
        this.reportError = reportError ?? (_ => { });
        using var process = Process.GetCurrentProcess();
        processId = process.Id; started = process.StartTime.ToUniversalTime().Ticks;
    }

    internal Task StartAsync() => running ??= Task.Run(() => RunAsync(lifetime.Token));

    internal void Pump()
    {
        if (Volatile.Read(ref disposed) != 0) return;
        if (threadId == 0) threadId = Environment.CurrentManagedThreadId;
        if (threadId != Environment.CurrentManagedThreadId)
        {
            Report("Workshop pump refused a different execution thread.");
            return;
        }
        try { tick(); }
        catch (Exception error)
        {
            if (DateTime.UtcNow >= nextTickError)
            {
                nextTickError = DateTime.UtcNow.AddSeconds(5);
                Report("Workshop update: " + error.GetBaseException().Message);
            }
        }
        if (!pending.TryDequeue(out var work)) return;
        try
        {
            work.Cancellation.ThrowIfCancellationRequested();
            lifetime.Token.ThrowIfCancellationRequested();
            CheckDeadline(work.Request);
            work.Result.TrySetResult(execute(work.Request));
        }
        catch (Exception error) { work.Result.TrySetResult(new() { Message = error.GetBaseException().Message }); }
    }

    private async Task RunAsync(CancellationToken cancellation)
    {
        while (!cancellation.IsCancellationRequested)
        {
            using var pipe = new NamedPipeServerStream(PipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await pipe.WaitForConnectionAsync(cancellation);
            try
            {
                using var connection = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
                connection.CancelAfter(TimeSpan.FromSeconds(18));
                string text = await ReadLineAsync(pipe, connection.Token);
                var request = JsonSerializer.Deserialize<BridgeRequest>(text, Json) ?? throw new InvalidDataException("A request is required.");
                using var observerStop = CancellationTokenSource.CreateLinkedTokenSource(connection.Token);
                var observer = ObserveDisconnectAsync(pipe, connection, observerStop.Token);
                try
                {
                    var response = await HandleAsync(request, connection.Token);
                    byte[] bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(response, Json) + "\n");
                    if (bytes.Length > MaximumResponseBytes)
                        bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(Envelope(request, new() { Message = "The result exceeds the response limit." }), Json) + "\n");
                    await pipe.WriteAsync(bytes, connection.Token);
                    await pipe.FlushAsync(connection.Token);
                }
                finally { observerStop.Cancel(); await observer; }
            }
            catch (Exception error) when (error is IOException or OperationCanceledException or JsonException or ArgumentException)
            { /* Malformed, cancelled and disconnected clients cannot stop the server. */ }
        }
    }

    internal async Task<BridgeResponse> HandleAsync(BridgeRequest request, CancellationToken cancellation = default)
    {
        await handling.WaitAsync(cancellation);
        try
        {
            if (request.Protocol != 1 || request.RequestId == Guid.Empty || request.ProcessId != processId || request.ProcessStartTimeUtcTicks != started)
                throw new InvalidOperationException("The bridge protocol or target process identity does not match.");
            if (string.IsNullOrWhiteSpace(request.Action) || request.Action.Length > 64 || request.Action.Any(char.IsControl) ||
                request.Arguments is null || request.Arguments.Count > 16 || request.Arguments.Any(pair =>
                    string.IsNullOrEmpty(pair.Key) || pair.Key.Length > 64 || pair.Key.Any(char.IsControl) || pair.Value is null || pair.Value.Length > 512 || pair.Value.Any(char.IsControl)))
                throw new ArgumentException("The action name or arguments exceed their allowed bounds.");
            string fingerprint = JsonSerializer.Serialize(request, Json);
            if (Encoding.UTF8.GetByteCount(fingerprint) >= MaximumRequestBytes) throw new ArgumentException("The request exceeds its byte limit.");
            if (completed.TryGetValue(request.RequestId, out var earlier))
                return earlier.Request == fingerprint ? earlier.Response : Envelope(request, new() { Message = "A request ID cannot be reused with different contents." });
            CheckDeadline(request);
            if (pending.Count >= 16) throw new InvalidOperationException("The game update queue is full.");
            using var queued = CancellationTokenSource.CreateLinkedTokenSource(cancellation, lifetime.Token);
            var snapshot = request with { Arguments = new Dictionary<string, string>(request.Arguments, StringComparer.Ordinal) };
            var work = new Pending(snapshot, queued.Token);
            pending.Enqueue(work);
            BridgeResponse response;
            try
            {
                var remaining = TimeSpan.FromTicks(request.DeadlineUtcTicks - DateTime.UtcNow.Ticks);
                if (remaining <= TimeSpan.Zero) throw new TimeoutException("The request expired before dispatch.");
                response = Envelope(request, await work.Result.Task.WaitAsync(remaining, queued.Token));
            }
            catch (Exception error) { response = Envelope(request, new() { Message = error.GetBaseException().Message }); }
            finally { queued.Cancel(); }
            completed.Add(request.RequestId, (fingerprint, response)); completionOrder.Enqueue(request.RequestId);
            if (completionOrder.Count > 256) completed.Remove(completionOrder.Dequeue());
            return response;
        }
        catch (Exception error) { return Envelope(request, new() { Message = error.GetBaseException().Message }); }
        finally { handling.Release(); }
    }

    private BridgeResponse Envelope(BridgeRequest request, BridgeResponse response) => response with
    { Protocol = 1, RequestId = request.RequestId, Action = request.Action, ProcessId = processId, ProcessStartTimeUtcTicks = started };

    internal static void CheckDeadline(BridgeRequest request)
    {
        long remaining = request.DeadlineUtcTicks - DateTime.UtcNow.Ticks;
        if (remaining <= 0 || remaining > TimeSpan.FromSeconds(15).Ticks)
            throw new TimeoutException("The request expired or its deadline exceeds 15 seconds.");
    }

    private static async Task ObserveDisconnectAsync(Stream stream, CancellationTokenSource connection, CancellationToken cancellation)
    {
        try
        {
            var one = new byte[1];
            int count = await stream.ReadAsync(one, cancellation);
            // EOF or additional bytes both retire this one-request connection.
            if (count is 0 or 1) connection.Cancel();
        }
        catch (OperationCanceledException) { }
        catch (IOException) { connection.Cancel(); }
    }

    private static async Task<string> ReadLineAsync(Stream stream, CancellationToken cancellation)
    {
        var bytes = new List<byte>(); var one = new byte[1];
        while (bytes.Count < MaximumRequestBytes)
        {
            if (await stream.ReadAsync(one, cancellation) == 0) throw new EndOfStreamException();
            if (one[0] == '\n') return Encoding.UTF8.GetString(bytes.ToArray());
            bytes.Add(one[0]);
        }
        throw new InvalidDataException("The bridge request is too large.");
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        lifetime.Cancel();
        while (pending.TryDequeue(out var work)) work.Result.TrySetResult(new() { Message = "The workshop runtime stopped before execution." });
    }

    private void Report(string message)
    {
        try { reportError(message); }
        catch { /* A logger failure must not escape into Unity's update loop. */ }
    }

    private sealed record Pending(BridgeRequest Request, CancellationToken Cancellation)
    {
        internal TaskCompletionSource<BridgeResponse> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
