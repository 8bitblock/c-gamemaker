using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace TrainerStudio.Core;

/// <summary>One explicit request to a cooperating adapter. Mutating requests are never replayed.</summary>
public static class AdapterClient
{
    public static string PipeName(Guid adapterId, int processId, long started) => $"TrainerStudio.Adapter.{adapterId:N}.{processId}.{started}";
    public static async Task<AdapterCallResult> ExecuteAsync(AdapterDefinition adapter, int processId, long started,
        AdapterCallRequest request, CancellationToken cancellation = default)
    {
        var arguments = AdapterValidation.Arguments(adapter, request);
        using var process = Process.GetProcessById(processId);
        if (process.HasExited || process.StartTime.ToUniversalTime().Ticks != started) throw new InvalidOperationException("The adapter target process changed.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation); timeout.CancelAfter(TimeSpan.FromSeconds(10));
        using var pipe = new NamedPipeClientStream(".", PipeName(adapter.Id, processId, started), PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        bool sent = false;
        try
        {
            try { await pipe.ConnectAsync(2000, timeout.Token).ConfigureAwait(false); }
            catch (TimeoutException ex) { throw new InvalidOperationException("This adapter is not loaded. Use Launch with adapter for a compatible target or install its game-specific plugin integration.", ex); }
            if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out var serverId) || serverId != processId) throw new IOException("The adapter pipe does not belong to the attached process.");
            var command = new AdapterWireRequest(1, Guid.NewGuid(), adapter.Id, processId, started, DateTime.UtcNow.AddSeconds(8).Ticks, request.CommandId, arguments);
            string payload = JsonSerializer.Serialize(command, JsonDefaults.Options);
            if (Encoding.UTF8.GetByteCount(payload) > 64 * 1024) throw new ArgumentException("The adapter request exceeds 64 KB.");
            using var reader = new StreamReader(pipe, Encoding.UTF8, false, 4096, leaveOpen: true);
            sent = true; await pipe.WriteAsync(Encoding.UTF8.GetBytes(payload+"\n"), timeout.Token).ConfigureAwait(false);
            var response = JsonSerializer.Deserialize<AdapterWireResponse>(await ReadLineAsync(reader, timeout.Token), JsonDefaults.Options) ?? throw new IOException("The adapter returned no result.");
            if (response.Protocol != 1 || response.RequestId != command.RequestId || response.AdapterId != adapter.Id || response.ProcessId != processId ||
                response.ProcessStartTimeUtcTicks != started || response.CommandId != command.CommandId || response.Result is null)
                throw new IOException("The adapter result does not match this request and process.");
            ValidateResult(response.Result);
            AdapterValidation.ValidateResult(adapter,request.CommandId,response.Result);
            process.Refresh();
            if (process.HasExited || process.StartTime.ToUniversalTime().Ticks != started) throw new IOException("The game exited before its result could be confirmed.");
            return response.Result;
        }
        catch (OperationCanceledException ex)
        {
            string detail = sent ? "The action may have started. Check the game before repeating it; no retry was made." : "The request was not sent.";
            if (cancellation.IsCancellationRequested) throw new OperationCanceledException("Adapter request cancelled. " + detail, ex, cancellation);
            throw new TimeoutException("Adapter request timed out. " + detail, ex);
        }
        catch (Exception ex) when (sent && ex is IOException or InvalidDataException or JsonException) { throw new IOException(ex.Message + " The action may have started; no retry was made.", ex); }
    }
    private static void ValidateResult(AdapterCallResult result)
    {
        if (result.Message is null || result.Message.Length > 16000 || result.Values is null || result.Values.Count > 128 ||
            result.Values.Any(pair => pair.Key.Length > 128 || pair.Value is null || pair.Value.Length > 4096) ||
            result.Entities is { Count: > 100 } || result.Commands is { Count: > 128 } || result.Collections is { Count: > 128 } ||
            result.Entities?.Any(entity => entity is null || entity.Id is null || entity.Id.Length > 256 || entity.Name is null || entity.Name.Length > 256 || entity.Values is null || entity.Values.Count > 64 || entity.Values.Any(pair => pair.Value is null || pair.Value.Length > 4096)) == true)
            throw new IOException("The adapter returned an invalid or oversized result.");
    }
    private static async Task<string> ReadLineAsync(StreamReader reader, CancellationToken cancellation)
    {
        var text = new StringBuilder(); var buffer = new char[4096];
        while (true)
        {
            int count = await reader.ReadAsync(buffer.AsMemory(), cancellation).ConfigureAwait(false);
            if (count == 0) throw new IOException("The adapter disconnected before returning a result.");
            int newline = Array.IndexOf(buffer, '\n', 0, count), length = newline >= 0 ? newline : count;
            if (text.Length + length > 1024 * 1024) throw new IOException("The adapter result exceeds 1 MB.");
            text.Append(buffer, 0, length);
            if (newline >= 0) return text.ToString().TrimEnd('\r');
        }
    }
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint serverProcessId);
}
