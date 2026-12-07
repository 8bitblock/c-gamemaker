using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace TrainerStudio.App.Services;

/// <summary>File/process transport only. All Rust-mode helper planning happens in studio-planner.</summary>
public static class RustPlannerClient
{
    public static bool Enabled => RustHelperEmitter.Enabled;
    public static string Executable
    {
        get
        {
            string? configured = Environment.GetEnvironmentVariable("TRAINER_STUDIO_RUST_PLANNER");
            string path = string.IsNullOrWhiteSpace(configured)
                ? Path.Combine(Path.GetDirectoryName(RustHelperEmitter.Executable)!, "trainer-studio-planner.exe") : Path.GetFullPath(configured);
            if (!File.Exists(path)) throw new FileNotFoundException("The Rust helper planner is missing. No C# planning fallback was used.", path);
            return path;
        }
    }
    public static JsonObject Invoke(object request, CancellationToken cancellation = default) =>
        InvokeAsync(JsonSerializer.SerializeToNode(request, TrainerStudio.Core.JsonDefaults.Options)!.AsObject(), cancellation).GetAwaiter().GetResult();
    public static async Task<JsonObject> InvokeAsync(JsonObject request, CancellationToken cancellation = default)
    {
        request["schemaVersion"] = 1;
        string executable = Executable;
        byte[] input = JsonSerializer.SerializeToUtf8Bytes(request, TrainerStudio.Core.JsonDefaults.Options);
        if (input.LongLength > 256L * 1024 * 1024) throw new InvalidDataException("The helper planning input exceeds 256 MiB.");
        string parent = Path.Combine(Path.GetTempPath(), "TrainerStudioRustPlanner");
        string stage = Path.Combine(parent, Guid.NewGuid().ToString("N")); Directory.CreateDirectory(stage);
        string inputPath = Path.Combine(stage, "input.json"), outputPath = Path.Combine(stage, "output.json");
        try
        {
            await File.WriteAllBytesAsync(inputPath, input, cancellation).ConfigureAwait(false);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation); deadline.CancelAfter(TimeSpan.FromMinutes(10));
            var start = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = stage };
            start.ArgumentList.Add("--input"); start.ArgumentList.Add(inputPath); start.ArgumentList.Add("--output"); start.ArgumentList.Add(outputPath);
            using var process = new Process { StartInfo = start };
            if (!process.Start()) throw new IOException("Cannot start the Rust helper planner.");
            var stdout = Drain(process.StandardOutput, deadline.Token); var stderr = Drain(process.StandardError, deadline.Token);
            try
            {
                await process.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
                string diagnostics = await stderr.ConfigureAwait(false); await stdout.ConfigureAwait(false);
                if (process.ExitCode != 0)
                {
                    string message = diagnostics.Trim();
                    try { message = JsonNode.Parse(message)?["error"]?.GetValue<string>() ?? message; } catch (JsonException) { }
                    if (message.StartsWith("[NotSupported]", StringComparison.Ordinal)) throw new NotSupportedException(message[14..].Trim());
                    if (message.StartsWith("[ArgumentOutOfRange]", StringComparison.Ordinal)) throw new ArgumentOutOfRangeException("request", message[20..].Trim());
                    if (message.StartsWith("[InvalidOperation]", StringComparison.Ordinal)) throw new InvalidOperationException(message[18..].Trim());
                    throw new ArgumentException("Rust helper planning failed: " + message);
                }
                var file = new FileInfo(outputPath);
                if (!file.Exists || file.Length > 256L * 1024 * 1024 || (file.Attributes & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException("The Rust planner response is missing or exceeds its limit.");
                var response = JsonNode.Parse(await File.ReadAllBytesAsync(outputPath, cancellation).ConfigureAwait(false))!.AsObject();
                if (response["success"]?.GetValue<bool>() != true || response["result"] is not JsonObject result)
                    throw new InvalidDataException("The Rust planner returned an invalid response.");
                return result;
            }
            finally
            {
                if (!process.HasExited) { try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) when (process.HasExited) { } await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false); }
                try { await stdout.ConfigureAwait(false); } catch { } try { await stderr.ConfigureAwait(false); } catch { }
            }
        }
        finally
        {
            if (Path.GetDirectoryName(Path.GetFullPath(stage))!.Equals(Path.GetFullPath(parent), StringComparison.OrdinalIgnoreCase))
                try { Directory.Delete(stage, recursive: true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }
    public static GameHelperPlan Game(object request, CancellationToken cancellation = default)
    {
        var response = Invoke(request, cancellation);
        var plan = response["plan"]!.Deserialize<GameHelperPlan>(TrainerStudio.Core.JsonDefaults.Options) ?? throw new InvalidDataException("Rust planner returned no game plan.");
        return plan with { RustProvider = "RustPlanner", RustProviderData = response["assemblyPlan"]!.AsObject().DeepClone() };
    }
    private static async Task<string> Drain(StreamReader reader, CancellationToken cancellation)
    {
        var output = new StringBuilder(); char[] buffer = new char[4096]; int count;
        while ((count = await reader.ReadAsync(buffer, cancellation).ConfigureAwait(false)) != 0)
            output.Append(buffer, 0, Math.Min(count, Math.Max(0, 65536 - output.Length)));
        return output.ToString();
    }
}
