using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using TrainerStudio.Core;

namespace TrainerStudio.AdapterSdk
{
    public interface IGameAdapter
    {
        // The SDK invokes all three members only from the application's Pump call.
        AdapterCallResult Execute(string command, IReadOnlyDictionary<string, string> arguments);
        IReadOnlyList<AdapterCollection> Collections { get; }
        AdapterCallResult Browse(string collection, int offset, int count);
    }

    /// <summary>Cooperative main-thread dispatcher. Integrate Pump into the game's own update loop.</summary>
    public sealed class AdapterServer : IDisposable
    {
        private sealed record Pending(AdapterWireRequest Request, TaskCompletionSource<AdapterCallResult> Completion, CancellationToken Cancellation);
        // The pipe serves one connection at a time. Expired work must not accumulate between frames.
        private Pending? pending;
        private readonly CancellationTokenSource lifetime = new();
        private readonly Dictionary<Guid, (string Hash, AdapterWireResponse Response)> completed = new();
        private readonly Queue<Guid> completedOrder = new();
        private readonly AdapterDefinition definition;
        private readonly IGameAdapter adapter;
        private readonly int processId = Environment.ProcessId;
        private readonly long started;
        private readonly Task server;
        public string PipeName => $"TrainerStudio.Adapter.{definition.Id:N}.{processId}.{started}";
        public AdapterServer(AdapterDefinition definition, IGameAdapter adapter)
        {
            AdapterValidation.Validate(definition);
            this.definition = definition; this.adapter = adapter;
            using var process = Process.GetCurrentProcess(); started = process.StartTime.ToUniversalTime().Ticks;
            server = RunAsync(lifetime.Token);
        }
        public void Pump()
        {
            // One request per frame keeps work bounded; application handlers must also be bounded.
            var item = Interlocked.Exchange(ref pending, null);
            if (item is null) return;
            if (item.Cancellation.IsCancellationRequested || item.Request.DeadlineUtcTicks <= DateTime.UtcNow.Ticks)
            { item.Completion.TrySetResult(Failure("The request expired before execution.")); return; }
            try
            {
                var request = item.Request;
                var arguments = AdapterValidation.Arguments(definition, new(definition.Id, request.CommandId, request.Arguments));
                var result = request.CommandId switch
                {
                    "$describe" => new AdapterCallResult(true, "Adapter ready", new Dictionary<string, string>(), Commands: definition.Commands, Collections: adapter.Collections),
                    "$browse" => adapter.Browse(arguments["collection"], int.Parse(arguments["offset"]), int.Parse(arguments["count"])),
                    _ => adapter.Execute(request.CommandId, arguments)
                };
                item.Completion.TrySetResult(result);
            }
            catch (Exception ex) { item.Completion.TrySetResult(Failure(ex.GetBaseException().Message)); }
        }
        private async Task RunAsync(CancellationToken cancellation)
        {
            while (!cancellation.IsCancellationRequested)
            {
                using var pipe = new NamedPipeServerStream(PipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                try
                {
                    await pipe.WaitForConnectionAsync(cancellation);
                    using var connection = CancellationTokenSource.CreateLinkedTokenSource(cancellation); connection.CancelAfter(TimeSpan.FromSeconds(12));
                    var raw = await ReadLineAsync(pipe, connection.Token);
                    var request = JsonSerializer.Deserialize<AdapterWireRequest>(raw, JsonDefaults.Options) ?? throw new InvalidDataException("A request is required.");
                    var response = await HandleAsync(request, raw, pipe, connection.Token);
                    byte[] bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(response, JsonDefaults.Options) + "\n");
                    if (bytes.Length > 1024 * 1024) throw new InvalidDataException("The adapter result exceeds 1 MB.");
                    await pipe.WriteAsync(bytes, connection.Token);
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or OperationCanceledException or JsonException or ArgumentException) { }
            }
        }
        private async Task<AdapterWireResponse> HandleAsync(AdapterWireRequest request, string raw, Stream pipe, CancellationToken cancellation)
        {
            AdapterWireResponse Envelope(AdapterCallResult result) => new(1, request.RequestId, definition.Id, processId, started, request.CommandId, result);
            if (request.Protocol != 1 || request.RequestId == Guid.Empty || request.AdapterId != definition.Id || request.ProcessId != processId || request.ProcessStartTimeUtcTicks != started)
                return Envelope(Failure("The adapter protocol or process identity does not match."));
            if (completed.TryGetValue(request.RequestId, out var earlier)) return earlier.Hash == raw ? earlier.Response : Envelope(Failure("A request ID cannot be reused with different content."));
            long remaining = request.DeadlineUtcTicks - DateTime.UtcNow.Ticks;
            if (remaining <= 0 || remaining > TimeSpan.FromSeconds(15).Ticks) return Envelope(Failure("The request deadline is invalid or expired."));
            using var execution = CancellationTokenSource.CreateLinkedTokenSource(cancellation); execution.CancelAfter(TimeSpan.FromTicks(remaining));
            var completion = new TaskCompletionSource<AdapterCallResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            var item = new Pending(request, completion, execution.Token);
            Interlocked.Exchange(ref pending, item);
            // EOF means the client was stopped/detached. A queued action then cannot run later.
            var disconnected = ObserveDisconnectAsync(pipe, execution);
            AdapterCallResult result;
            try { result = await completion.Task.WaitAsync(execution.Token); }
            catch (OperationCanceledException) { result = Failure("The request expired or disconnected. An action already executing cannot be undone."); }
            finally { Interlocked.CompareExchange(ref pending, null, item); }
            execution.Cancel();
            try { await disconnected; } catch (OperationCanceledException) { }
            var response = Envelope(result);
            completed.Add(request.RequestId, (raw, response)); completedOrder.Enqueue(request.RequestId);
            if (completedOrder.Count > 256) completed.Remove(completedOrder.Dequeue());
            return response;
        }
        private static async Task ObserveDisconnectAsync(Stream pipe, CancellationTokenSource execution)
        {
            try { byte[] byteBuffer = new byte[1]; await pipe.ReadAsync(byteBuffer, execution.Token); execution.Cancel(); }
            catch (IOException) { execution.Cancel(); }
        }
        private static async Task<string> ReadLineAsync(Stream stream, CancellationToken cancellation)
        {
            using var bytes = new MemoryStream();
            var buffer = new byte[4096];
            while (true)
            {
                int read = await stream.ReadAsync(buffer, cancellation);
                if (read == 0) throw new EndOfStreamException();
                int newline = Array.IndexOf(buffer, (byte)'\n', 0, read);
                int count = newline < 0 ? read : newline;
                if (bytes.Length + count > 65536) throw new InvalidDataException("Adapter request exceeds 64 KB.");
                bytes.Write(buffer, 0, count);
                if (newline >= 0)
                {
                    if (newline + 1 != read) throw new InvalidDataException("Send one adapter request per connection.");
                    return Encoding.UTF8.GetString(bytes.GetBuffer(), 0, (int)bytes.Length);
                }
            }
        }
        private static AdapterCallResult Failure(string message) => new(false, message, new Dictionary<string, string>());
        public void Dispose() { lifetime.Cancel(); try { server.GetAwaiter().GetResult(); } catch (OperationCanceledException) { } lifetime.Dispose(); }
    }
}

namespace TrainerStudio.Core
{
    // Wire names match Core; embedding avoids a dependency on Maker's runtime assembly.
    public enum ValueKind { Int8, UInt8, Int16, UInt16, Int32, UInt32, Int64, UInt64, Float32, Float64 }
    // Adapter builds embed contracts so they do not load Maker or its .NET runtime into the game.
    internal static class JsonDefaults
    {
        internal static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
        { Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() } };
    }
}
