using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;

namespace Barotrauma.Extended;

internal interface IBridgeDispatcher
{
    Task<BridgeResponse> ExecuteAsync(BridgeRequest request);
}

internal sealed class BridgeServer
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    internal const int MaximumRequestBytes = 8192;
    private readonly IBridgeDispatcher dispatcher;
    private readonly int processId;
    private readonly long started;
    private readonly Dictionary<Guid, (string Request, BridgeResponse Response)> completed = [];
    private readonly Queue<Guid> completionOrder = [];
    internal string PipeName => $"TrainerStudio.Barotrauma.Extended.{processId}.{started}";

    internal BridgeServer(IBridgeDispatcher dispatcher)
    {
        this.dispatcher = dispatcher;
        using var process = Process.GetCurrentProcess();
        processId = process.Id; started = process.StartTime.ToUniversalTime().Ticks;
    }

    internal async Task RunAsync(CancellationToken cancellation = default)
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
                var response = await HandleAsync(request);
                byte[] bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(response, Json) + "\n");
                await pipe.WriteAsync(bytes, connection.Token);
                await pipe.FlushAsync(connection.Token);
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or JsonException or ArgumentException)
            { /* A disconnected or malformed client must not stop future requests. */ }
        }
    }

    internal async Task<BridgeResponse> HandleAsync(BridgeRequest request)
    {
        BridgeResponse Envelope(BridgeResponse response) => response with { RequestId = request.RequestId, Action = request.Action,
            ProcessId = processId, ProcessStartTimeUtcTicks = started };
        try
        {
            if (request.Protocol != 1 || request.RequestId == Guid.Empty || request.ProcessId != processId || request.ProcessStartTimeUtcTicks != started)
                throw new InvalidOperationException("The bridge protocol or target process identity does not match.");
            string fingerprint = JsonSerializer.Serialize(request, Json);
            if (completed.TryGetValue(request.RequestId, out var earlier))
                return earlier.Request == fingerprint ? earlier.Response : Envelope(new() { Message = "A request ID cannot be reused with different contents." });
            GameDispatcher.CheckDeadline(request);
            BridgeResponse result;
            try { result = Envelope(await dispatcher.ExecuteAsync(request)); }
            catch (Exception ex) { result = Envelope(new() { Message = ex.GetBaseException().Message }); }
            completed.Add(request.RequestId, (fingerprint, result)); completionOrder.Enqueue(request.RequestId);
            if (completionOrder.Count > 256) completed.Remove(completionOrder.Dequeue());
            return result;
        }
        catch (Exception ex) { return Envelope(new() { Message = ex.GetBaseException().Message }); }
    }

    private static async Task<string> ReadLineAsync(Stream stream, CancellationToken cancellation)
    {
        var bytes = new List<byte>(); byte[] buffer = new byte[1];
        while (bytes.Count < MaximumRequestBytes)
        {
            if (await stream.ReadAsync(buffer, cancellation) == 0) throw new EndOfStreamException();
            if (buffer[0] == '\n') return Encoding.UTF8.GetString(bytes.ToArray());
            bytes.Add(buffer[0]);
        }
        throw new InvalidDataException("The bridge request is too large.");
    }
}
