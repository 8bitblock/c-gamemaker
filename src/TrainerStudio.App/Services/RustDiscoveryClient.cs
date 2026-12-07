using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using TrainerStudio.Core;

namespace TrainerStudio.App.Services;

/// <summary>Compatibility transport only. Discovery algorithms execute in the Rust component.</summary>
public static class RustDiscoveryClient
{
    public const string EnvironmentVariable = "TRAINER_STUDIO_RUST_DISCOVERY";
    public static bool Enabled => Environment.GetEnvironmentVariable(RustHelperEmitter.EnvironmentVariable) is not null ||
        Environment.GetEnvironmentVariable(EnvironmentVariable) is not null;
    public static string Executable
    {
        get
        {
            string? configured = Environment.GetEnvironmentVariable(EnvironmentVariable);
            string path = configured is not null ? configured : Path.Combine(Path.GetDirectoryName(RustHelperEmitter.Executable)!, "trainer-studio-discovery.exe");
            if (string.IsNullOrWhiteSpace(path)) throw new FileNotFoundException("The Rust discovery path is empty. No C# discovery fallback was used.");
            path = Path.GetFullPath(path);
            if (!File.Exists(path)) throw new FileNotFoundException("The Rust discovery component is missing. Restore trainer-studio-discovery.exe beside the Rust helper executable. No C# discovery fallback was used.", path);
            return path;
        }
    }
    public static T Run<T>(string method, string path, object? options = null, CancellationToken cancellation = default) =>
        RunAsync<T>(method, path, options, cancellation).GetAwaiter().GetResult();

    public static async Task<T> RunAsync<T>(string method, string path, object? options = null, CancellationToken cancellation = default)
    {
        string executable = Executable;
        cancellation.ThrowIfCancellationRequested();
        string stagingRoot = Path.Combine(Path.GetTempPath(), "TrainerStudioRustDiscovery");
        string stage = Path.Combine(stagingRoot, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stage);
        string input = Path.Combine(stage, "request.json"), output = Path.Combine(stage, "result.json");
        try
        {
            await File.WriteAllBytesAsync(input, JsonSerializer.SerializeToUtf8Bytes(new { Method = method, ExecutablePath = Path.GetFullPath(path), Options = options }, JsonDefaults.Options), cancellation);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            deadline.CancelAfter(TimeSpan.FromMinutes(3));
            var start = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = stage };
            start.ArgumentList.Add("--input"); start.ArgumentList.Add(input);
            start.ArgumentList.Add("--output"); start.ArgumentList.Add(output);
            using var process = new Process { StartInfo = start };
            if (!process.Start()) throw new IOException("The Rust discovery process could not start.");
            Task<string> stdout = ReadBoundedAsync(process.StandardOutput, deadline.Token), stderr = ReadBoundedAsync(process.StandardError, deadline.Token);
            try
            {
                await process.WaitForExitAsync(deadline.Token);
                string diagnostics = await stderr; await stdout;
                if (process.ExitCode != 0)
                {
                    string message = diagnostics.Trim();
                    try { using var error = JsonDocument.Parse(message); message = error.RootElement.GetProperty("error").GetString() ?? message; }
                    catch (JsonException) { }
                    if (method.StartsWith("managed.recovery", StringComparison.Ordinal))
                    {
                        if (message.StartsWith("Select ", StringComparison.Ordinal) || message.StartsWith("Invalid metadata token", StringComparison.Ordinal)) throw new ArgumentException(message);
                        if (message.StartsWith("This is a native executable", StringComparison.Ordinal)) throw new NotSupportedException(message);
                        if (message.Contains("assembly changed", StringComparison.Ordinal) || message.Contains("assembly identity does not match", StringComparison.Ordinal)) throw new InvalidOperationException(message);
                    }
                    if (message.Contains("qualified", StringComparison.OrdinalIgnoreCase) || message.StartsWith("Select ", StringComparison.Ordinal) && !message.StartsWith("Select between", StringComparison.Ordinal) || message.Contains("supports Windows x86", StringComparison.Ordinal)) throw new NotSupportedException(message);
                    if (message.StartsWith("Select between", StringComparison.Ordinal) || message.StartsWith("A scalar target must", StringComparison.Ordinal)) throw new ArgumentOutOfRangeException("options", message);
                    if (message.Contains("binary changed", StringComparison.Ordinal) || message.StartsWith("Disassembly requires", StringComparison.Ordinal) || message.StartsWith("A value target must", StringComparison.Ordinal) || message.StartsWith("The selected PE data section", StringComparison.Ordinal)) throw new InvalidOperationException(message);
                    if (message.Contains("no valid SHA-256 identity", StringComparison.Ordinal)) throw new ArgumentException(message);
                    if (message.Contains("metadata discovery limits", StringComparison.Ordinal) || message.Contains("must be", StringComparison.Ordinal) || message.StartsWith("Use ", StringComparison.Ordinal)) throw new ArgumentException(message);
                    throw new InvalidDataException("Rust discovery failed: " + message);
                }
                var file = new FileInfo(output);
                if (!file.Exists || file.Length is < 1 or > 256L * 1024 * 1024 || (file.Attributes & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException("The Rust discovery result is missing or exceeds 256 MiB.");
                await using var stream = new FileStream(output, FileMode.Open, FileAccess.Read, FileShare.Read);
                using var document = await JsonDocument.ParseAsync(stream, cancellationToken: deadline.Token);
                if (!document.RootElement.TryGetProperty("success", out var success) || !success.GetBoolean()) throw new InvalidDataException("Rust discovery did not report success.");
                return document.RootElement.GetProperty("result").Deserialize<T>(JsonDefaults.Options) ?? throw new InvalidDataException("Rust discovery returned an empty result.");
            }
            catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
            { throw new TimeoutException("Rust discovery exceeded its three-minute deadline and was stopped."); }
            finally
            {
                if (!process.HasExited)
                {
                    try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) when (process.HasExited) { }
                    await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
                }
                try { await stdout; } catch { }
                try { await stderr; } catch { }
            }
        }
        finally
        {
            try
            {
                if (Path.GetDirectoryName(Path.GetFullPath(stage))!.Equals(Path.GetFullPath(stagingRoot), StringComparison.OrdinalIgnoreCase)) Directory.Delete(stage, recursive: true);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }
    public static T RunBytes<T>(string method, byte[] image, CancellationToken cancellation = default)
    {
        if (image.LongLength is < 1 or > NativeBinaryRecovery.MaximumFileBytes) throw new InvalidDataException("The discovery image exceeds its bounded size.");
        string stagingRoot = Path.Combine(Path.GetTempPath(), "TrainerStudioRustDiscoveryImages");
        string stage = Path.Combine(stagingRoot, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stage);
        string path = Path.Combine(stage, "inspection.exe");
        try { File.WriteAllBytes(path, image); return Run<T>(method, path, cancellation: cancellation); }
        finally
        {
            try { if (Path.GetDirectoryName(Path.GetFullPath(stage))!.Equals(Path.GetFullPath(stagingRoot), StringComparison.OrdinalIgnoreCase)) Directory.Delete(stage, recursive: true); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }
    private static async Task<string> ReadBoundedAsync(StreamReader reader, CancellationToken cancellation)
    {
        var text = new StringBuilder(); char[] buffer = new char[4096]; int count;
        while ((count = await reader.ReadAsync(buffer.AsMemory(), cancellation)) != 0)
            text.Append(buffer, 0, Math.Min(count, Math.Max(0, 65536 - text.Length)));
        return text.ToString();
    }
}
