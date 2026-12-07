using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace TrainerStudio.Core;

public static class GlacierNativeBuild
{
    public const string Module = "HITMAN3.exe";
    public const string Sha256 = "0E0DC96305BF26C2D9B1D3E65C31F549987A779901FA2750D2F93CB0D4A441EF";
    public const string UpdatedSha256 = "0A337C7979A48B1C2D2E4CF7E80A63BF634C527B6BD301DFE46DB8BB7F977B52";
    public const string Version = "3.290.1.0";
    public static bool IsQualifiedSha256(string? sha256) =>
        string.Equals(sha256, Sha256, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(sha256, UpdatedSha256, StringComparison.OrdinalIgnoreCase);

    public static void Validate(string module, string sha256)
    {
        if (!string.Equals(module, Module, StringComparison.OrdinalIgnoreCase) || !IsQualifiedSha256(sha256))
            throw new NotSupportedException("Trainer Studio's native HITMAN runtime currently supports build " + Version + ". A new executable must be qualified before using this runtime; regenerating a helper cannot accept unknown native layouts.");
    }
}

public sealed record NativeGameRuntimeRequest(int ProtocolVersion, Guid RequestId, int ProcessId,
    long ProcessStartTimeUtcTicks, long DeadlineUtcTicks, string Token, GlacierRequest Request);
public sealed record NativeGameRuntimeResponse(int ProtocolVersion, Guid RequestId, GlacierResult? Result = null, string? Error = null);

public enum NativeGameRuntimeKind { Glacier, Apex, Enfusion }

/// <summary>Exact game identities accepted by the bundled native component.</summary>
public static class NativeGameRuntimeBuild
{
    public static NativeGameRuntimeKind Validate(string module, string sha256)
    {
        if (string.Equals(module, GlacierNativeBuild.Module, StringComparison.OrdinalIgnoreCase) &&
            GlacierNativeBuild.IsQualifiedSha256(sha256)) return NativeGameRuntimeKind.Glacier;
        if (string.Equals(module, ApexNativeBuild.Module, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(sha256, ApexNativeBuild.Sha256, StringComparison.OrdinalIgnoreCase)) return NativeGameRuntimeKind.Apex;
        if (string.Equals(module, EnfusionNativeBuild.Module, StringComparison.OrdinalIgnoreCase) &&
            EnfusionNativeBuild.IsQualifiedSha256(sha256)) return NativeGameRuntimeKind.Enfusion;
        throw new NotSupportedException("Trainer Studio's native runtime requires an exactly qualified HITMAN, theHunter or Arma Reforger executable. Unknown native builds must be qualified before their runtime is loaded.");
    }
}

/// <summary>Authenticated, bounded connection to Trainer Studio's own in-process native game runtime.</summary>
public static class NativeGameRuntimeClient
{
    private sealed record WireRequest(int ProtocolVersion, Guid RequestId, int ProcessId,
        long ProcessStartTimeUtcTicks, long DeadlineUtcTicks, string Token, JsonElement Request);
    private sealed record WireResponse(int ProtocolVersion, Guid RequestId, JsonElement? Result = null, string? Error = null);
    public const int ProtocolVersion = 1;
    public const int MaximumRequestBytes = 65536;
    public const int MaximumResponseBytes = 4 * 1024 * 1024;
    public static string PipeName(int processId, long started) => $"TrainerStudio.NativeGame.v1.{processId}.{started}";

    public static Task<GlacierResult> ExecuteAsync(int processId, long started, string token, GlacierRequest request,
        Action? validateAuthorization = null, CancellationToken cancellation = default)
    {
        GlacierValidation.Validate(request);
        bool pin = request.Operation is GlacierOperation.SignalInput or GlacierOperation.SignalOutput;
        return ExecuteCoreAsync<GlacierResult>(processId, started, token, JsonSerializer.SerializeToElement(request, JsonDefaults.Options),
            GlacierValidation.IsMutation(request.Operation), pin, result => result.Ready && (result.Confirmed || pin && result.DispatchCompleted),
            result => result.Message, validateAuthorization, cancellation);
    }

    public static Task<ApexResult> ExecuteAsync(int processId, long started, string token, ApexRequest request,
        Action? validateAuthorization = null, CancellationToken cancellation = default)
    {
        ApexValidation.Validate(request);
        return ExecuteCoreAsync<ApexResult>(processId, started, token, JsonSerializer.SerializeToElement(request, JsonDefaults.Options),
            ApexValidation.IsMutation(request.Operation), false, result => result.Ready && result.Confirmed,
            result => result.Message, validateAuthorization, cancellation);
    }

    public static Task<EnfusionResult> ExecuteAsync(int processId, long started, string token, EnfusionRequest request,
        Action? validateAuthorization = null, CancellationToken cancellation = default)
    {
        EnfusionValidation.Validate(request);
        return ExecuteCoreAsync<EnfusionResult>(processId, started, token, JsonSerializer.SerializeToElement(request, JsonDefaults.Options),
            EnfusionValidation.IsMutation(request.Operation), false, result => result.Ready && result.Confirmed,
            result => result.Message, validateAuthorization, cancellation);
    }

    private static async Task<TResult> ExecuteCoreAsync<TResult>(int processId, long started, string token, JsonElement request,
        bool mutation, bool dispatchMayComplete, Func<TResult, bool> confirmed, Func<TResult, string?> message,
        Action? validateAuthorization, CancellationToken cancellation) where TResult : class
    {
        if (token is not { Length: 64 } || !token.All(Uri.IsHexDigit)) throw new ArgumentException("A native runtime request requires its current 256-bit session token.");
        if (processId <= 0 || started <= 0) throw new ArgumentException("A native runtime request requires the current process identity.");
        using var process = Process.GetProcessById(processId);
        void Check()
        {
            cancellation.ThrowIfCancellationRequested();
            validateAuthorization?.Invoke();
            process.Refresh();
            if (process.HasExited || process.StartTime.ToUniversalTime().Ticks != started)
                throw new InvalidOperationException("The native runtime's attached process changed or exited.");
        }
        Check();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        using var pipe = new NamedPipeClientStream(".", PipeName(processId, started), PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        bool sent = false;
        try
        {
            await pipe.ConnectAsync(2000, deadline.Token).ConfigureAwait(false);
            Check();
            if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out uint owner) || owner != processId)
                throw new IOException("The native runtime connection does not belong to the attached game.");
            var wire = new WireRequest(ProtocolVersion, Guid.NewGuid(), processId, started,
                DateTime.UtcNow.AddSeconds(8).Ticks, token, request);
            byte[] payload = JsonSerializer.SerializeToUtf8Bytes(wire, JsonDefaults.Options);
            if (payload.Length > MaximumRequestBytes) throw new ArgumentException("The native runtime request exceeds 64 KiB.");
            Check();
            sent = true;
            await pipe.WriteAsync(payload, deadline.Token).ConfigureAwait(false);
            await pipe.WriteAsync("\n"u8.ToArray(), deadline.Token).ConfigureAwait(false);
            byte[] bytes = await ReadResponseAsync(pipe, deadline.Token).ConfigureAwait(false);
            Check();
            var reply = JsonSerializer.Deserialize<WireResponse>(bytes, JsonDefaults.Options)
                ?? throw new IOException("The native runtime returned an empty reply.");
            if (reply.ProtocolVersion != ProtocolVersion || reply.RequestId != wire.RequestId)
                throw new IOException("The native runtime reply does not match this operation.");
            if (!string.IsNullOrEmpty(reply.Error)) throw new InvalidOperationException(reply.Error);
            if (reply.Result is not JsonElement data || data.ValueKind != JsonValueKind.Object)
                throw new IOException("The native runtime reply contains no result object.");
            // DTO defaults are not evidence that a mutation completed. Require explicit wire flags,
            // including confirmed=false when a pin reports only that engine dispatch completed.
            if (mutation && !HasExplicitCompletion(data, dispatchMayComplete))
                throw new IOException("The native runtime reply lacks explicit ready and completion flags for the change.");
            var result = data.Deserialize<TResult>(JsonDefaults.Options) ?? throw new IOException("The native runtime reply contains no result.");
            if (mutation && !confirmed(result))
                throw new InvalidOperationException(message(result) is { Length: > 0 } detail ? detail : "The native runtime could not confirm the requested change.");
            return result;
        }
        catch (Exception error) when (sent && mutation)
        {
            // Broker/UI error surfaces use GetBaseException; keep the uncertain outcome in that message.
            throw new InvalidOperationException("The native game change was not confirmed. It may have started; inspect the game before retrying. No mutation was replayed. " + error.Message);
        }
        catch (OperationCanceledException error) when (!cancellation.IsCancellationRequested)
        { throw new TimeoutException("Trainer Studio's native runtime did not respond before the deadline.", error); }
    }

    private static bool HasExplicitCompletion(JsonElement result, bool dispatchMayComplete)
    {
        if (!result.TryGetProperty("ready", out var ready) || ready.ValueKind != JsonValueKind.True ||
            !result.TryGetProperty("confirmed", out var confirmed) || confirmed.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return false;
        return confirmed.ValueKind == JsonValueKind.True || dispatchMayComplete &&
            result.TryGetProperty("dispatchCompleted", out var dispatched) && dispatched.ValueKind == JsonValueKind.True;
    }

    private static async Task<byte[]> ReadResponseAsync(Stream pipe, CancellationToken cancellation)
    {
        using var bytes = new MemoryStream();
        byte[] buffer = new byte[8192];
        while (true)
        {
            int count = await pipe.ReadAsync(buffer, cancellation).ConfigureAwait(false);
            if (count == 0) throw new IOException("The native runtime disconnected before replying.");
            int newline = Array.IndexOf(buffer, (byte)'\n', 0, count);
            int length = newline < 0 ? count : newline;
            if (bytes.Length + length > MaximumResponseBytes) throw new IOException("The native runtime reply exceeds 4 MiB.");
            bytes.Write(buffer, 0, length);
            if (newline >= 0) return bytes.ToArray();
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint serverProcessId);
}
