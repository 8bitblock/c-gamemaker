using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace TrainerStudio.Core;

public static class JsonDefaults
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = false,
        Converters = { new JsonStringEnumConverter() }
    };
}

public sealed record RpcRequest(long Id, string Method, JsonElement Parameters)
{
    public T Read<T>() => Parameters.Deserialize<T>(JsonDefaults.Options) ?? throw new ArgumentException("Missing request parameters.");
}

public sealed record RpcMessage(long? Id = null, object? Result = null, string? Error = null, string? Event = null, object? Data = null);

public sealed class WorkerHost
{
    private readonly SemaphoreSlim output = new(1, 1);
    private readonly TextWriter protocolOutput = Console.Out;
    public async Task EmitAsync(string name, object? data) => await SendAsync(new(Event: name, Data: data));
    private async Task SendAsync(RpcMessage message)
    {
        string line = JsonSerializer.Serialize(message, JsonDefaults.Options);
        await output.WaitAsync();
        try { await protocolOutput.WriteLineAsync(line); await protocolOutput.FlushAsync(); }
        finally { output.Release(); }
    }
    public async Task RunAsync(Func<RpcRequest, Task<object?>> dispatch)
    {
        var inFlight = new ConcurrentDictionary<long, Task>();
        string? line;
        while ((line = await Console.In.ReadLineAsync()) is not null)
        {
            RpcRequest? request;
            try { request = JsonSerializer.Deserialize<RpcRequest>(line, JsonDefaults.Options); }
            catch (JsonException) { continue; }
            if (request is null) continue;
            var task = HandleAsync(request, dispatch);
            inFlight[request.Id] = task;
            _ = task.ContinueWith(_ => inFlight.TryRemove(request.Id, out var ignored), TaskScheduler.Default);
        }
        // EOF means the owning UI has gone away; workers must release their target immediately.
    }
    private async Task HandleAsync(RpcRequest request, Func<RpcRequest, Task<object?>> dispatch)
    {
        try { await SendAsync(new(request.Id, await dispatch(request))); }
        catch (Exception ex) { await SendAsync(new(request.Id, Error: ex.GetBaseException().Message)); }
    }
}

public sealed class RpcClient : IAsyncDisposable
{
    private readonly Process process;
    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonElement>> pending = new();
    private readonly SemaphoreSlim input = new(1, 1);
    private readonly object lifetimeGate = new();
    private readonly CancellationTokenSource transportStopped = new();
    private long nextId;
    private bool disposed;
    private IOException? transportFailure;
    private readonly bool killEntireProcessTree;
    public event Action<string, JsonElement>? EventReceived;
    public event Action<string>? DiagnosticReceived;
    public event Action? Disconnected;
    public bool IsAlive { get { lock (lifetimeGate) return !disposed && transportFailure is null && !process.HasExited; } }

    public RpcClient(string executable, string arguments = "", bool killEntireProcessTree = false)
    {
        this.killEntireProcessTree = killEntireProcessTree;
        process = new Process { StartInfo = new ProcessStartInfo(executable, arguments)
        {
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetDirectoryName(executable) ?? AppContext.BaseDirectory
        }};
        process.Start();
        _ = ReadAsync();
        _ = ReadErrorsAsync();
    }
    public async Task<T> InvokeAsync<T>(string method, object? parameters = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        long id = Interlocked.Increment(ref nextId);
        var request = new { id, method, parameters = parameters ?? new { } };
        var json = JsonSerializer.Serialize(request, JsonDefaults.Options);
        var completion = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        // Registration and terminal failure share a gate: a request cannot be
        // added just after the reader has failed every outstanding request.
        lock (lifetimeGate) { RequireConnected(); pending[id] = completion; }
        using var registration = cancellationToken.Register(() => { if (pending.TryRemove(id, out var item)) item.TrySetCanceled(cancellationToken); });
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, transportStopped.Token);
        try
        {
            await input.WaitAsync(operation.Token);
            try
            {
                Task write;
                lock (lifetimeGate)
                {
                    RequireConnected();
                    write = process.StandardInput.WriteLineAsync(json.AsMemory(), operation.Token);
                }
                await write;
                Task flush;
                lock (lifetimeGate)
                {
                    RequireConnected();
                    flush = process.StandardInput.FlushAsync(operation.Token);
                }
                await flush;
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
            {
                Disconnect(ex);
                throw DisconnectionError();
            }
            finally { input.Release(); }
            var response = await completion.Task;
            if (typeof(T) == typeof(JsonElement)) return (T)(object)response;
            return response.Deserialize<T>(JsonDefaults.Options)!;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && transportStopped.IsCancellationRequested)
        { throw DisconnectionError(); }
        finally { pending.TryRemove(id, out _); }
    }
    private async Task ReadAsync()
    {
        Exception? failure = null;
        try
        {
            while (await process.StandardOutput.ReadLineAsync() is { } line)
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Worker returned an invalid protocol message.");
                if (root.TryGetProperty("event", out var eventName) && eventName.ValueKind == JsonValueKind.String)
                {
                    if (!root.TryGetProperty("data", out var eventData)) throw new InvalidDataException("Worker event is missing its data.");
                    var data = eventData.Clone();
                    try { EventReceived?.Invoke(eventName.GetString()!, data); } catch { }
                }
                else
                {
                    if (!root.TryGetProperty("id", out var id) || !id.TryGetInt64(out long requestId))
                        throw new InvalidDataException("Worker response is missing a valid request ID.");
                    string? errorMessage = null;
                    if (root.TryGetProperty("error", out var error) && error.ValueKind != JsonValueKind.Null)
                    {
                        if (error.ValueKind != JsonValueKind.String) throw new InvalidDataException("Worker response contains an invalid error.");
                        errorMessage = error.GetString();
                    }
                    JsonElement result = default;
                    if (errorMessage is null)
                    {
                        if (!root.TryGetProperty("result", out var value)) throw new InvalidDataException("Worker response is missing its result.");
                        result = value.Clone();
                    }
                    // Validate and copy the entire reply before removing its
                    // waiter, so malformed replies cannot orphan that caller.
                    if (pending.TryRemove(requestId, out var completion))
                    {
                        if (errorMessage is not null) completion.TrySetException(new InvalidOperationException(errorMessage));
                        else completion.TrySetResult(result);
                    }
                }
            }
        }
        catch (Exception ex) { failure = ex; }
        finally { Disconnect(failure); }
        if (failure is not null) ReportDiagnostic(failure.Message);
    }
    private async Task ReadErrorsAsync()
    {
        try { while (await process.StandardError.ReadLineAsync() is { } line) ReportDiagnostic(line); } catch { }
    }
    private void RequireConnected()
    {
        if (transportFailure is not null) throw new IOException(transportFailure.Message, transportFailure.InnerException);
        if (disposed || process.HasExited) throw new IOException("Worker is not running.");
    }
    private IOException DisconnectionError()
    {
        lock (lifetimeGate) return new IOException("Worker disconnected.", transportFailure?.InnerException);
    }
    private void Disconnect(Exception? cause = null)
    {
        lock (lifetimeGate)
        {
            if (transportFailure is not null) return;
            transportFailure = new IOException("Worker disconnected.", cause);
            foreach (var request in pending)
                if (pending.TryRemove(request.Key, out var completion)) completion.TrySetException(transportFailure);
        }
        // Close the pipe itself even when StreamWriter has an asynchronous
        // write in flight. EOF lets the worker stop controls and release targets.
        try { process.StandardInput.BaseStream.Dispose(); } catch { }
        transportStopped.Cancel();
        try { Disconnected?.Invoke(); } catch { }
    }
    private void ReportDiagnostic(string message)
    {
        if (DiagnosticReceived is not { } handlers) return;
        foreach (Action<string> handler in handlers.GetInvocationList())
            try { handler(message); } catch { }
    }
    public async ValueTask DisposeAsync()
    {
        lock (lifetimeGate) { if (disposed) return; disposed = true; }
        Disconnect();
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(18));
            try { await process.WaitForExitAsync(timeout.Token); }
            catch (OperationCanceledException) { if (!process.HasExited) process.Kill(entireProcessTree: killEntireProcessTree); }
        }
        finally { process.Dispose(); }
    }
}
