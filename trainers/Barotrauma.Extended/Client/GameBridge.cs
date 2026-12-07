using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace Barotrauma.Extended;

/// <summary>Connects an explicit trainer action to the bridge loaded by the game's scoped launcher.</summary>
public static class GameBridge
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private const int MaximumResponseCharacters = 4 * 1024 * 1024;

    public static (int ProcessId, long StartTimeUtcTicks, ulong ImageBase) FindTarget(string executablePath, ulong imageBase = 0)
    {
        string path = Path.GetFullPath(executablePath);
        if (!File.Exists(path) || !Path.GetFileName(path).Equals("Barotrauma.exe", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Choose the installed Barotrauma.exe.", nameof(executablePath));
        var matches = new List<(int ProcessId, long StartTimeUtcTicks, ulong ImageBase)>();
        foreach (var process in Process.GetProcessesByName("Barotrauma"))
        {
            using (process)
            {
                try
                {
                    if (process.HasExited || !string.Equals(process.MainModule?.FileName, path, StringComparison.OrdinalIgnoreCase)) continue;
                    ulong actual = (ulong)process.MainModule!.BaseAddress;
                    if (imageBase != 0 && imageBase != actual) continue;
                    matches.Add((process.Id, process.StartTime.ToUniversalTime().Ticks, actual));
                }
                catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { }
            }
        }
        if (matches.Count != 1) throw new InvalidOperationException("Expected exactly one running Barotrauma matching this trainer. Launch the game through this trainer and attach it first.");
        return matches[0];
    }

    public static BridgeResponse Execute(string executablePath, ulong imageBase, BridgeRequest request, CancellationToken cancellation = default) =>
        ExecuteAsync(executablePath, imageBase, request, cancellation).GetAwaiter().GetResult();

    public static BridgeResponse Run(string executablePath, ulong imageBase, BridgeRequest request, CancellationToken cancellation = default)
    {
        var response = Execute(executablePath, imageBase, request, cancellation);
        if (!response.Success) throw new InvalidOperationException(response.Message);
        return response;
    }

    private static async Task<BridgeResponse> ExecuteAsync(string executablePath, ulong imageBase, BridgeRequest request, CancellationToken cancellation)
    {
        ArgumentNullException.ThrowIfNull(request); cancellation.ThrowIfCancellationRequested();
        var target = FindTarget(executablePath, imageBase);
        if (request.ProcessId != 0 && request.ProcessId != target.ProcessId || request.ProcessStartTimeUtcTicks != 0 && request.ProcessStartTimeUtcTicks != target.StartTimeUtcTicks)
            throw new InvalidOperationException("The game session changed. Reload the item list before choosing an action.");
        using var process = Process.GetProcessById(target.ProcessId);
        _ = process.Handle;
        if (process.StartTime.ToUniversalTime().Ticks != target.StartTimeUtcTicks) throw new InvalidOperationException("The game process changed. Attach again.");
        var command = request with { Protocol = 1, RequestId = Guid.NewGuid(), ProcessId = target.ProcessId,
            ProcessStartTimeUtcTicks = target.StartTimeUtcTicks, DeadlineUtcTicks = DateTime.UtcNow.AddSeconds(8).Ticks };
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        using var pipe = new NamedPipeClientStream(".", $"TrainerStudio.Barotrauma.Extended.{target.ProcessId}.{target.StartTimeUtcTicks}", PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        bool sendAttempted = false;
        try
        {
            try { await pipe.ConnectAsync(2000, timeout.Token).ConfigureAwait(false); }
            catch (TimeoutException ex) { throw new InvalidOperationException("The Barotrauma helper is not loaded. Close Barotrauma, then use this trainer's Launch game button and attach again.", ex); }
            if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out uint serverId) || serverId != target.ProcessId)
                throw new InvalidOperationException("The helper pipe does not belong to the selected game process.");
            using var writer = new StreamWriter(pipe, new UTF8Encoding(false), 4096, leaveOpen: true) { AutoFlush = true };
            using var reader = new StreamReader(pipe, Encoding.UTF8, false, 4096, leaveOpen: true);
            string payload = JsonSerializer.Serialize(command, Json);
            if (Encoding.UTF8.GetByteCount(payload) >= 8192) throw new ArgumentException("The helper request exceeds the protocol limit.", nameof(request));
            sendAttempted = true;
            await writer.WriteLineAsync(payload.AsMemory(), timeout.Token).ConfigureAwait(false);
            var response = JsonSerializer.Deserialize<BridgeResponse>(await ReadBoundedLineAsync(reader, timeout.Token).ConfigureAwait(false), Json)
                ?? throw new IOException("The game helper returned no result.");
            if (response.Protocol != 1 || response.RequestId != command.RequestId || response.ProcessId != target.ProcessId ||
                response.ProcessStartTimeUtcTicks != target.StartTimeUtcTicks || response.Action != command.Action)
                throw new IOException("The helper result does not match this action or game process.");
            if (response.Values is null || response.Items is null || response.Message is null || response.AffectedCount < 0 ||
                response.Items.Count > 30000 || response.Values.Count > 256 || response.Values.Any(pair => pair.Value is null) ||
                response.Items.Any(item => item is null || string.IsNullOrWhiteSpace(item.Identifier) || item.Name is null || item.Category is null))
                throw new IOException("The helper returned an invalid result. Check the game before repeating the action.");
            if (response.Success && !response.CheatFlagsUnchanged)
                throw new IOException("The helper did not confirm that cheat flags stayed unchanged. Check the game before repeating the action.");
            process.Refresh();
            if (process.HasExited || process.StartTime.ToUniversalTime().Ticks != target.StartTimeUtcTicks)
                throw new InvalidOperationException("The game ended during the action. Its result cannot be confirmed.");
            return response;
        }
        catch (OperationCanceledException ex)
        {
            string state = sendAttempted ? "The action may have started; check the game before repeating it. No automatic retry was made." : "The action was not sent to the game.";
            if (cancellation.IsCancellationRequested) throw new OperationCanceledException("The helper request was cancelled. " + state, ex, cancellation);
            throw new TimeoutException("The helper request timed out. " + state, ex);
        }
    }

    internal static async Task<string> ReadBoundedLineAsync(StreamReader reader, CancellationToken cancellation)
    {
        var text = new StringBuilder(); var buffer = new char[4096];
        while (true)
        {
            int count = await reader.ReadAsync(buffer.AsMemory(), cancellation).ConfigureAwait(false);
            if (count == 0) throw new IOException("The game helper disconnected before returning a complete result. Do not automatically repeat a spawn or money action.");
            int newline = Array.IndexOf(buffer, '\n', 0, count);
            int length = newline >= 0 ? newline : count;
            if (text.Length + length > MaximumResponseCharacters) throw new IOException("The helper result exceeded the response limit.");
            text.Append(buffer, 0, length);
            if (newline >= 0) return text.ToString().TrimEnd('\r');
        }
    }

    public static void OpenItemSpawner(string executablePath, ulong imageBase)
    {
        _ = FindTarget(executablePath, imageBase);
        string tool = Path.Combine(Path.GetDirectoryName(typeof(GameBridge).Assembly.Location)!, "Barotrauma.Extended.Tools.exe");
        if (!File.Exists(tool)) throw new FileNotFoundException("The item picker is missing. Reinstall the complete Barotrauma Extended helper folder.", tool);
        var start = new ProcessStartInfo(tool) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(tool)! };
        start.ArgumentList.Add("--spawn"); start.ArgumentList.Add(Path.GetFullPath(executablePath));
        start.ArgumentList.Add("--image-base"); start.ArgumentList.Add(imageBase.ToString(System.Globalization.CultureInfo.InvariantCulture));
        using var child = Process.Start(start) ?? throw new IOException("The item picker could not start.");
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint serverProcessId);
}
