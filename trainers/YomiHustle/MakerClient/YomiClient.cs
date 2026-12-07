using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace YomiPractice.Maker;

public sealed record YomiReply(bool Waiting, string Message);

public sealed class YomiClient
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private readonly string pipeName;
    private readonly byte[] launcherHash;
    private readonly int targetPid;
    private readonly long targetStartTicks;

    public YomiClient(int targetPid, string registeredLauncherPath)
    {
        this.targetPid = targetPid;
        using var game = OpenTarget();
        targetStartTicks = game.StartTime.ToUniversalTime().Ticks;
        CheckTarget(game);
        pipeName = FormattableString.Invariant($"TrainerStudio.Yomi.{targetPid}.{targetStartTicks}");
        launcherHash = Hash(registeredLauncherPath);
    }

    public Task<YomiReply> SendAsync(string action, int side, int amount, CancellationToken cancellation)
    {
        if (action.Length is 0 or > 32 || action.Any(ch => !(ch is >= 'a' and <= 'z' || ch == '-')))
            throw new ArgumentException("Invalid YOMI action.", nameof(action));
        return ExchangeAsync(FormattableString.Invariant($"TSY2 {action} {side} {amount}\n"), cancellation);
    }

    /// <summary>Inspects or edits combat data in the current local match. A blank move follows the native action selection.</summary>
    public async Task<JsonElement> CombatAsync(object request, CancellationToken cancellation = default)
    {
        JsonElement json = JsonSerializer.SerializeToElement(request);
        if (json.ValueKind != JsonValueKind.Object)
            throw new ArgumentException("Supply a HUSTLE combat request object.", nameof(request));
        string payload = CombatFrame.Encode(json.GetRawText());
        var reply = await ExchangeAsync("TSY2 " + CombatFrame.Action + " " + payload + "\n", cancellation, CombatFrame.MaxReplyBytes).ConfigureAwait(false);
        using var document = JsonDocument.Parse(reply.Message);
        if (reply.Waiting || document.RootElement.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("The HUSTLE combat editor returned an invalid result.");
        return document.RootElement.Clone();
    }

    internal Task<YomiReply> SendPayloadAsync(string command, string payload, CancellationToken cancellation)
    {
        if (!NetworkActionFrame.IsAction(command)) throw new ArgumentException("Invalid HUSTLE action route.", nameof(command));
        return ExchangeAsync("TSY2 " + command + " " + payload + "\n", cancellation);
    }

    private async Task<YomiReply> ExchangeAsync(string frame, CancellationToken cancellation, int maxReplyBytes = NetworkActionFrame.MaxLockReplyBytes)
    {
        using var game = OpenTarget();
        CheckTarget(game);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        var token = deadline.Token;
        using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, TokenImpersonationLevel.Identification);
        try
        {
            try { await pipe.ConnectAsync(3000, token).ConfigureAwait(false); }
            catch (TimeoutException ex)
            {
                throw new InvalidOperationException("Close HUSTLE, use this trainer’s Launch game button, then attach to HUSTLE.", ex);
            }
            VerifyServer(pipe.SafePipeHandle);
            CheckTarget(game);
            byte[] request = Encoding.ASCII.GetBytes(frame);
            await pipe.WriteAsync(request, token).ConfigureAwait(false);
            await pipe.FlushAsync(token).ConfigureAwait(false);
            var fields = (await ReadResponseAsync(pipe, token, maxReplyBytes).ConfigureAwait(false)).Split(' ', 3);
            CheckTarget(game);
            if (fields.Length != 3 || fields[0] != "TSY2" || fields[1] is not ("ok" or "waiting" or "error"))
                throw new InvalidDataException("Invalid reply from the YOMI session.");
            byte[] payload = Convert.FromBase64String(fields[2]);
            if (payload.Length > maxReplyBytes) throw new InvalidDataException("The YOMI reply exceeds its limit.");
            string message = Utf8.GetString(payload);
            if (fields[1] == "error") throw new InvalidOperationException(message);
            return new(fields[1] == "waiting", message);
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            throw new TimeoutException("HUSTLE did not confirm the action in time. Inspect the current turn before retrying.");
        }
    }

    private Process OpenTarget()
    {
        try { return Process.GetProcessById(targetPid); }
        catch (ArgumentException ex) { throw new InvalidOperationException("The attached HUSTLE process has ended. Attach the current game again.", ex); }
    }

    private void CheckTarget(Process game)
    {
        if (game.HasExited || game.StartTime.ToUniversalTime().Ticks != targetStartTicks)
            throw new InvalidOperationException("The attached HUSTLE process has ended or changed. Attach the current game again.");
    }

    private void VerifyServer(SafePipeHandle handle)
    {
        if (!GetNamedPipeServerProcessId(handle, out uint pid))
            throw new IOException("Windows could not identify the YOMI session owner.");
        using var server = Process.GetProcessById(checked((int)pid));
        string? path = server.MainModule?.FileName;
        if (path == null || !CryptographicOperations.FixedTimeEquals(launcherHash, Hash(path)))
            throw new InvalidDataException("The YOMI session owner differs from this project’s registered launcher.");
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint processId);

    private static byte[] Hash(string path)
    {
        using var stream = File.OpenRead(path);
        return SHA256.HashData(stream);
    }

    private static async Task<string> ReadResponseAsync(Stream stream, CancellationToken token, int maxReplyBytes)
    {
        int maxResponseBytes = (maxReplyBytes + 2) / 3 * 4 + 32;
        byte[] bytes = new byte[4096];
        int offset = 0;
        while (offset < maxResponseBytes)
        {
            if (offset == bytes.Length) Array.Resize(ref bytes, Math.Min(bytes.Length * 2, maxResponseBytes));
            int count = await stream.ReadAsync(bytes.AsMemory(offset), token).ConfigureAwait(false);
            if (count == 0) throw new EndOfStreamException("The YOMI session closed before it replied.");
            int end = Array.IndexOf(bytes, (byte)'\n', offset, count);
            if (end >= 0)
            {
                if (end != offset + count - 1) throw new InvalidDataException("Unexpected data after the YOMI session reply.");
                return Encoding.ASCII.GetString(bytes, 0, end).TrimEnd('\r');
            }
            offset += count;
        }
        throw new InvalidDataException("The YOMI session reply was too long.");
    }
}
