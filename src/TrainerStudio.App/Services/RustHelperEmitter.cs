using System.Diagnostics;
using System.IO;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using TrainerStudio.Core;

namespace TrainerStudio.App.Services;

public sealed record RustHelperEmission(byte[] Image, byte[] Symbols, byte[] Listing, long DurationMs);

/// <summary>Runs the Rust PE/CLI writer. The selected Rust route never invokes a C# compiler for helper assemblies.</summary>
public static class RustHelperEmitter
{
    public const string EnvironmentVariable = "TRAINER_STUDIO_RUST_HELPER";
    public const string Version = "rust-cil-1";
    public static bool Enabled => Environment.GetEnvironmentVariable(EnvironmentVariable) is not null;
    public static string Generator => Enabled ? "rust-cil" : "roslyn-csharp";
    public static string Executable
    {
        get
        {
            string? configured = Environment.GetEnvironmentVariable(EnvironmentVariable);
            if (string.IsNullOrWhiteSpace(configured)) throw new FileNotFoundException("The Rust helper generator path is not configured. Keep trainer-studio-helper.exe beside the Rust desktop application.");
            string path = Path.GetFullPath(configured);
            if (!File.Exists(path)) throw new FileNotFoundException("The Rust helper generator is missing. Restore trainer-studio-helper.exe beside the Rust desktop application. No C# fallback was used.", path);
            return path;
        }
    }

    public static Task<RustHelperEmission> EmitAsync(GameHelperPlan plan, string source, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        var schema = RustHelperPlan.Create(plan);
        var resources = schema["resources"]!.AsArray();
        foreach (var resource in plan.EmbeddedResources.OrderBy(item => item.Key, StringComparer.Ordinal))
        {
            string encoded = Convert.ToBase64String(resource.Value);
            var existing = resources.SingleOrDefault(item => item?["name"]?.GetValue<string>() == resource.Key);
            if (existing is null) resources.Add(new JsonObject { ["name"] = resource.Key, ["dataBase64"] = encoded });
            else if (existing["dataBase64"]?.GetValue<string>() != encoded)
                throw new InvalidDataException("The Rust planner returned conflicting bytes for resource " + resource.Key);
        }
        return EmitPlanAsync(schema, plan.Prefix + "GameHelper", source, cancellation);
    }

    public static async Task<RustHelperEmission> EmitPlanAsync(JsonObject schema, string assemblyName, string source, CancellationToken cancellation)
    {
        string executable = Executable;
        cancellation.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(assemblyName) || assemblyName.Length > 160 || assemblyName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            assemblyName is "." or ".." || schema["assemblyName"]?.GetValue<string>() != assemblyName)
            throw new ArgumentException("The Rust helper assembly name is invalid or differs from its emission plan.");
        schema["sourceDocument"] = assemblyName + ".cs";
        schema["sourceText"] = source;
        var resources = schema["resources"]!.AsArray();
        resources.Add(new JsonObject
        {
            ["name"] = "TrainerStudio.RustHelper.json",
            ["dataBase64"] = Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(new
            {
                Generator = "rust-cil", GeneratorVersion = Version, SchemaVersion = 1,
                GeneratorSha256 = await HashAsync(executable, cancellation),
                SupportSha256 = await HashAsync(typeof(RustDirectHelperRuntime).Assembly.Location, cancellation),
                PlannerSha256 = await HashAsync(RustPlannerClient.Executable, cancellation),
                DiscoverySha256 = await HashAsync(RustDiscoveryClient.Executable, cancellation),
                TransportSha256 = await HashAsync(typeof(RustHelperEmitter).Assembly.Location, cancellation),
                SourceSha256 = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(source)))
            }, JsonDefaults.Options))
        });
        byte[] serialized = JsonSerializer.SerializeToUtf8Bytes(schema, JsonDefaults.Options);
        if (serialized.LongLength > ProjectFileStore.MaximumFileBytes) throw new InvalidDataException("The Rust helper emission plan exceeds 128 MB.");
        string stagingRoot = Path.Combine(Path.GetTempPath(), "TrainerStudioRustHelper");
        string stage = Path.Combine(stagingRoot, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stage);
        string input = Path.Combine(stage, "plan.json"), dll = Path.Combine(stage, assemblyName + ".dll");
        try
        {
            await File.WriteAllBytesAsync(input, serialized, cancellation);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            timeout.CancelAfter(TimeSpan.FromMinutes(10));
            var start = new ProcessStartInfo(executable)
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
                WorkingDirectory = stage
            };
            start.ArgumentList.Add("--plan"); start.ArgumentList.Add(input);
            start.ArgumentList.Add("--output"); start.ArgumentList.Add(dll);
            using var process = new Process { StartInfo = start };
            var elapsed = Stopwatch.StartNew();
            if (!process.Start()) throw new IOException("The Rust helper generator could not start.");
            Task<string>? stdout = null, stderr = null;
            try
            {
                stdout = ReadBoundedAsync(process.StandardOutput, 65536, timeout.Token, false);
                stderr = ReadBoundedAsync(process.StandardError, 65536, timeout.Token, true);
                Task exit = process.WaitForExitAsync(timeout.Token);
                if (await Task.WhenAny(exit, stdout) == stdout && stdout.IsFaulted) await stdout;
                await exit;
                string output = await stdout, diagnostics = await stderr;
                elapsed.Stop();
                if (process.ExitCode != 0) throw new InvalidOperationException("The Rust helper generator failed: " + diagnostics.Trim() + " " + output.Trim());
                using var response = JsonDocument.Parse(output);
                if (!response.RootElement.TryGetProperty("success", out var success) || !success.GetBoolean())
                    throw new InvalidDataException("The Rust helper generator did not report successful emission.");
                string pdb = Path.ChangeExtension(dll, ".pdb"), listing = Path.ChangeExtension(dll, ".il");
                VerifyOutputPath(response.RootElement, "dllPath", dll);
                VerifyOutputPath(response.RootElement, "pdbPath", pdb);
                VerifyOutputPath(response.RootElement, "sourcePath", listing);
                byte[] image = await ReadArtifactAsync(dll, cancellation), symbols = await ReadArtifactAsync(pdb, cancellation), text = await ReadArtifactAsync(listing, cancellation);
                string hash = Convert.ToHexString(SHA256.HashData(image));
                if (!hash.Equals(response.RootElement.GetProperty("sha256").GetString(), StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("The Rust helper DLL changed after emission.");
                using var pe = new PEReader(new MemoryStream(image, writable: false));
                if (!pe.HasMetadata || pe.PEHeaders.CorHeader is null) throw new InvalidDataException("The Rust generator did not emit a managed DLL.");
                var metadata = pe.GetMetadataReader();
                if (!metadata.IsAssembly || metadata.GetString(metadata.GetAssemblyDefinition().Name) != assemblyName)
                    throw new InvalidDataException("The Rust generator emitted a different assembly identity.");
                return new(image, symbols, text, elapsed.ElapsedMilliseconds);
            }
            catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
            { throw new TimeoutException("Rust helper emission exceeded its deadline; the generator was stopped."); }
            finally
            {
                if (!process.HasExited)
                {
                    try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) when (process.HasExited) { }
                    await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
                }
                if (stdout is not null) { try { await stdout; } catch { } }
                if (stderr is not null) { try { await stderr; } catch { } }
            }
        }
        finally
        {
            // This random directory is created by this invocation and never contains project assets.
            try
            {
                if (Path.GetDirectoryName(Path.GetFullPath(stage))!.Equals(Path.GetFullPath(stagingRoot), StringComparison.OrdinalIgnoreCase))
                    Directory.Delete(stage, recursive: true);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }
    private static void VerifyOutputPath(JsonElement response, string property, string expected)
    {
        if (!response.TryGetProperty(property, out var value) || value.GetString() is not { } path ||
            !NormalizedPath(path).Equals(NormalizedPath(expected), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The Rust generator returned an unexpected " + property + ".");
    }
    private static string NormalizedPath(string path)
    {
        if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) path = @"\\" + path[8..];
        else if (path.StartsWith(@"\\?\", StringComparison.Ordinal)) path = path[4..];
        return Path.GetFullPath(path);
    }
    private static async Task<byte[]> ReadArtifactAsync(string path, CancellationToken cancellation)
    {
        var file = new FileInfo(path);
        if (!file.Exists || file.Length is < 1 or > ProjectFileStore.MaximumFileBytes || (file.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("A Rust generated artifact is missing or exceeds its size limit: " + file.Name);
        return await File.ReadAllBytesAsync(path, cancellation);
    }
    private static async Task<string> HashAsync(string path, CancellationToken cancellation)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellation));
    }
    private static async Task<string> ReadBoundedAsync(StreamReader reader, int maximum, CancellationToken cancellation, bool truncate)
    {
        var text = new StringBuilder(); char[] buffer = new char[4096]; int count;
        while ((count = await reader.ReadAsync(buffer.AsMemory(), cancellation)) != 0)
        {
            int remaining = maximum - text.Length;
            if (count > remaining && !truncate) throw new InvalidDataException("The Rust helper generator output exceeds its limit.");
            text.Append(buffer, 0, Math.Min(count, remaining));
        }
        return text.ToString();
    }
}
