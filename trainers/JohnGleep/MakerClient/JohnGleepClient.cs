using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace JohnGleep.Maker;

public sealed class JohnGleepClient
{
    private const int MaximumReplyBytes = 8192;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private readonly int targetPid;
    private readonly long targetStartTicks;
    private readonly string pipeName;
    private readonly byte[] launcherHash;

    public JohnGleepClient(int targetPid, string registeredLauncherPath)
    {
        if (targetPid <= 0) throw new ArgumentOutOfRangeException(nameof(targetPid));
        ArgumentException.ThrowIfNullOrWhiteSpace(registeredLauncherPath);
        if (!Path.IsPathFullyQualified(registeredLauncherPath))
            throw new ArgumentException("Use this project's registered session launcher.", nameof(registeredLauncherPath));
        this.targetPid = targetPid;
        using var game = OpenTarget();
        targetStartTicks = game.StartTime.ToUniversalTime().Ticks;
        CheckTarget(game);
        pipeName = FormattableString.Invariant($"TrainerStudio.JohnGleep.{targetPid}.{targetStartTicks}");
        launcherHash = Hash(registeredLauncherPath);
    }

    public Task<string> SendAsync(string action, int amount, CancellationToken cancellation)
    {
        ArgumentNullException.ThrowIfNull(action);
        bool validAmount = action switch
        {
            "status" or "invuln-on" or "invuln-off" => amount == 0,
            "speed" => amount is >= 10 and <= 300,
            "credits" => amount is >= 1 and <= 1_000_000,
            "peg-coins" => amount is >= 1 and <= 10_000,
            _ => throw new ArgumentException("Unknown JOHN GLEEP trainer action.", nameof(action))
        };
        if (!validAmount) throw new ArgumentOutOfRangeException(nameof(amount), "The amount is outside this action's supported range.");
        return ExchangeAsync(FormattableString.Invariant($"TSJG1 {action} {amount}\n"), cancellation);
    }

    private async Task<string> ExchangeAsync(string frame, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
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
            catch (TimeoutException error)
            {
                throw new InvalidOperationException("Use this trainer's Launch game button, then attach to its JOHN GLEEP session.", error);
            }
            VerifyServer(pipe.SafePipeHandle);
            CheckTarget(game);
            byte[] request = Encoding.ASCII.GetBytes(frame);
            await pipe.WriteAsync(request, token).ConfigureAwait(false);
            await pipe.FlushAsync(token).ConfigureAwait(false);
            string response = await ReadResponseAsync(pipe, token).ConfigureAwait(false);
            CheckTarget(game);
            return DecodeResponse(response);
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            throw new TimeoutException("JOHN GLEEP did not confirm the action in time. Check the game before retrying.");
        }
    }

    private static string DecodeResponse(string response)
    {
        string[] fields = response.Split(' ', 3);
        if (fields.Length != 3 || fields[0] != "TSJG1" || fields[1] is not ("ok" or "error") || fields[2].Any(char.IsWhiteSpace))
            throw new InvalidDataException("Invalid reply from the JOHN GLEEP session.");
        string message;
        try
        {
            byte[] payload = Convert.FromBase64String(fields[2]);
            if (payload.Length > MaximumReplyBytes) throw new InvalidDataException("The JOHN GLEEP reply exceeds its size limit.");
            message = Utf8.GetString(payload);
        }
        catch (Exception error) when (error is FormatException or DecoderFallbackException)
        {
            throw new InvalidDataException("The JOHN GLEEP session returned an invalid message.", error);
        }
        if (fields[1] == "error") throw new InvalidOperationException(message);
        return message;
    }

    private Process OpenTarget()
    {
        try { return Process.GetProcessById(targetPid); }
        catch (ArgumentException error)
        {
            throw new InvalidOperationException("The attached JOHN GLEEP process has ended. Attach the current game again.", error);
        }
    }

    private void CheckTarget(Process game)
    {
        if (game.HasExited || game.StartTime.ToUniversalTime().Ticks != targetStartTicks)
            throw new InvalidOperationException("The attached JOHN GLEEP process has ended or changed. Attach the current game again.");
    }

    private void VerifyServer(SafePipeHandle pipe)
    {
        if (!GetNamedPipeServerProcessId(pipe, out uint pid))
            throw new IOException("Windows could not identify the JOHN GLEEP session owner.");
        using var server = Process.GetProcessById(checked((int)pid));
        string? path = server.MainModule?.FileName;
        if (path == null || !CryptographicOperations.FixedTimeEquals(launcherHash, Hash(path)))
            throw new InvalidDataException("The JOHN GLEEP session owner differs from this project's registered launcher.");
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint processId);

    private static byte[] Hash(string path)
    {
        using var stream = File.OpenRead(path);
        return SHA256.HashData(stream);
    }

    private static async Task<string> ReadResponseAsync(Stream stream, CancellationToken token)
    {
        const int maximumFrameBytes = (MaximumReplyBytes + 2) / 3 * 4 + 32;
        byte[] bytes = new byte[maximumFrameBytes];
        int used = 0;
        while (used < bytes.Length)
        {
            int count = await stream.ReadAsync(bytes.AsMemory(used), token).ConfigureAwait(false);
            if (count == 0) throw new EndOfStreamException("The JOHN GLEEP session closed before it replied.");
            for (int i = used; i < used + count; i++)
                if (bytes[i] > 127) throw new InvalidDataException("The JOHN GLEEP reply frame was not ASCII.");
            int newline = Array.IndexOf(bytes, (byte)'\n', used, count);
            used += count;
            if (newline >= 0)
            {
                if (newline != used - 1) throw new InvalidDataException("Unexpected data after the JOHN GLEEP session reply.");
                if (newline > 0 && bytes[newline - 1] == '\r') newline--;
                return Encoding.ASCII.GetString(bytes, 0, newline);
            }
        }
        throw new InvalidDataException("The JOHN GLEEP session reply was too long.");
    }
}
