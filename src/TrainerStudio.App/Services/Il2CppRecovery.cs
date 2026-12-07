using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using TrainerStudio.Core;

namespace TrainerStudio.App.Services;

public sealed record Il2CppRecoverySnapshot(string BinaryPath, string MetadataPath, Il2CppRecoveryCatalog Catalog);

/// <summary>Runs a disposable, offline parser. Target binaries are data, never loaded as executable code.</summary>
public static class Il2CppRecovery
{
    public const long MaximumFileBytes = 256L * 1024 * 1024;
    internal const int MaximumOutputCharacters = 64 * 1024 * 1024;
    public static readonly TimeSpan OperationTimeout = TimeSpan.FromSeconds(180);
    private static readonly SemaphoreSlim Gate = new(1);
    private static readonly Regex UnityVersionPattern = new(@"^[0-9]{1,5}\.[0-9]{1,5}\.[0-9]{1,5}[abcfpx][0-9]{1,5}$", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

    public static async Task<Il2CppRecoverySnapshot> LoadAsync(string binaryPath, string metadataPath, string unityVersion, CancellationToken cancellation = default)
    {
        ValidateUnityVersion(unityVersion);
        binaryPath = NormalizePath(binaryPath); metadataPath = NormalizePath(metadataPath);
        var binaryHash = await HashAsync(binaryPath, cancellation);
        var metadataHash = await HashAsync(metadataPath, cancellation);
        var response = await RunWorkerAsync(new(binaryPath, metadataPath, unityVersion, ExpectedBinarySha256: binaryHash, ExpectedMetadataSha256: metadataHash), cancellation);
        var catalog = RequireCatalog(response, binaryHash, metadataHash, unityVersion);
        ValidateCatalog(catalog);
        return new(binaryPath, metadataPath, catalog);
    }

    public static async Task<Il2CppRecoveredType> RecoverTypeAsync(Il2CppRecoverySnapshot snapshot, int typeIndex, CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var summary = snapshot.Catalog.Types.SingleOrDefault(type => type.Index == typeIndex)
            ?? throw new InvalidOperationException("Select a type from this recovered metadata catalog.");
        // The worker checks both selected hashes on the exact byte arrays it parses.
        var response = await RunWorkerAsync(new(snapshot.BinaryPath, snapshot.MetadataPath, snapshot.Catalog.UnityVersion,
            typeIndex, snapshot.Catalog.BinarySha256, snapshot.Catalog.MetadataSha256), cancellation);
        RequireCatalog(response, snapshot.Catalog.BinarySha256, snapshot.Catalog.MetadataSha256, snapshot.Catalog.UnityVersion);
        var result = response.Type ?? throw new InvalidDataException("The IL2CPP parser did not return the selected type.");
        ValidateType(result, summary);
        return result;
    }

    public static async Task VerifyAsync(Il2CppRecoverySnapshot snapshot, CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (!SameHash(await HashAsync(snapshot.BinaryPath, cancellation), snapshot.Catalog.BinarySha256) ||
            !SameHash(await HashAsync(snapshot.MetadataPath, cancellation), snapshot.Catalog.MetadataSha256))
            throw new InvalidOperationException("The native binary or IL2CPP metadata changed. Open recovery again before using these results.");
    }

    public static string DetectUnityVersion(string binaryPath)
    {
        try
        {
            string directory = Path.GetDirectoryName(Path.GetFullPath(binaryPath))!;
            foreach (string dataDirectory in Directory.EnumerateDirectories(directory, "*_Data", SearchOption.TopDirectoryOnly).Take(128))
            {
                if ((File.GetAttributes(dataDirectory) & FileAttributes.ReparsePoint) != 0) continue;
                string path = Path.Combine(dataDirectory, "globalgamemanagers");
                if (!File.Exists(path)) continue;
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                byte[] header = new byte[256]; int count = stream.Read(header);
                foreach (int start in new[] { 0x14, 0x30 })
                {
                    if (count <= start) continue;
                    int end = Array.IndexOf(header, (byte)0, start, count - start);
                    if (end < 0) continue;
                    string version = Encoding.ASCII.GetString(header, start, end - start);
                    if (UnityVersionPattern.IsMatch(version)) return version;
                }
            }
            string playerPath = Path.Combine(directory, "UnityPlayer.dll");
            if (File.Exists(playerPath))
            {
                string value = FileVersionInfo.GetVersionInfo(playerPath).ProductVersion ?? "";
                string version = value.Split(' ', '+', '(')[0];
                if (UnityVersionPattern.IsMatch(version)) return version;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException) { }
        return "";
    }

    public static string FormatType(Il2CppRecoverySnapshot snapshot, Il2CppRecoveredType type)
    {
        var text = new StringBuilder();
        text.AppendLine("// IL2CPP type layout recovered from native registration tables and metadata.");
        text.AppendLine("// This is a reference schema, not original C# or reconstructed method bodies.");
        text.AppendLine("// Instance/static field offsets are layout offsets, NOT module RVAs or live addresses.");
        text.AppendLine("// A field name or offset does not establish that changing it is valid gameplay behavior.");
        text.AppendLine("// Binary: " + OneLine(snapshot.BinaryPath));
        text.AppendLine("// Binary SHA-256: " + snapshot.Catalog.BinarySha256);
        text.AppendLine("// Metadata: " + OneLine(snapshot.MetadataPath));
        text.AppendLine("// Metadata SHA-256: " + snapshot.Catalog.MetadataSha256);
        text.AppendLine($"// Unity {snapshot.Catalog.UnityVersion}; metadata {snapshot.Catalog.MetadataVersion}; image {OneLine(type.ImageName)}; type index {type.Index}");
        foreach (var warning in snapshot.Catalog.Warnings.Concat(type.Warnings).Distinct(StringComparer.Ordinal)) text.AppendLine("// " + OneLine(warning));
        text.AppendLine().AppendLine(OneLine(type.FullName)).AppendLine("{");
        foreach (var field in type.Fields)
            text.AppendLine($"    {(field.IsStatic ? "static " : "")}{(field.IsReadOnly ? "readonly " : "")}{(field.IsLiteral ? "const " : "")}{OneLine(field.TypeName)} {OneLine(field.Name)}; // {(field.IsStatic ? "static storage" : "instance layout")} offset {(field.Offset is { } offset ? $"0x{offset:X}" : "unresolved")}; field index {field.Index}");
        foreach (var method in type.Methods)
            text.AppendLine($"    {OneLine(method.Signature)}; // token 0x{method.Token:X8}; native RVA {(method.Rva is { } rva ? $"0x{rva:X}" : "unresolved/shared/abstract")}; method index {method.Index}");
        text.AppendLine("}");
        return text.ToString();
    }

    internal static async Task<Il2CppRecoveryResponse> RunWorkerAsync(Il2CppRecoveryRequest request, CancellationToken cancellation = default,
        string? executablePath = null, TimeSpan? deadline = null)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(deadline ?? OperationTimeout);
        bool entered = false;
        try
        {
            await Gate.WaitAsync(timeout.Token); entered = true;
            executablePath ??= WorkerLocator.ResolvePath("recovery", "TrainerStudio.RecoveryWorker");
            var start = new ProcessStartInfo(executablePath)
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                WorkingDirectory = Path.GetDirectoryName(Path.GetFullPath(executablePath))!
            };
            foreach (string variable in new[] { "DOTNET_STARTUP_HOOKS", "DOTNET_ADDITIONAL_DEPS", "DOTNET_SHARED_STORE", "CORECLR_ENABLE_PROFILING", "COR_ENABLE_PROFILING" })
                start.Environment.Remove(variable);
            start.Environment["DOTNET_GCHeapHardLimit"] = "0x80000000";
            using var process = new Process { StartInfo = start };
            if (!process.Start()) throw new IOException("Could not start the offline IL2CPP parser.");
            Task<string>? stdout = null, stderr = null;
            try
            {
                stdout = ReadBoundedAsync(process.StandardOutput, MaximumOutputCharacters, timeout.Token);
                stderr = ReadBoundedAsync(process.StandardError, 32768, timeout.Token, truncate: true);
                string payload = JsonSerializer.Serialize(request, JsonDefaults.Options);
                if (payload.Length > 32768) throw new InvalidDataException("The recovery request exceeds its size limit.");
                await process.StandardInput.WriteLineAsync(payload.AsMemory(), timeout.Token);
                process.StandardInput.Close();
                // A pipe bound must abort immediately rather than waiting for a blocked producer.
                Task exit = process.WaitForExitAsync(timeout.Token);
                Task first = await Task.WhenAny(exit, stdout);
                if (first == stdout && stdout.IsFaulted) await stdout;
                await exit;
                string output = await stdout;
                string diagnostics = await stderr;
                if (process.ExitCode != 0 && string.IsNullOrWhiteSpace(output))
                    throw new InvalidOperationException("The offline IL2CPP parser stopped before returning results. " + diagnostics.Trim());
                var response = JsonSerializer.Deserialize<Il2CppRecoveryResponse>(output, JsonDefaults.Options)
                    ?? throw new InvalidDataException("The offline IL2CPP parser returned no result.");
                if (!response.Success) throw new InvalidOperationException(response.Error ?? "The native binary/metadata pair could not be recovered.");
                if (process.ExitCode != 0) throw new InvalidDataException("The offline IL2CPP parser returned an incomplete result.");
                return response;
            }
            finally
            {
                if (!process.HasExited)
                {
                    try { process.Kill(entireProcessTree: true); }
                    catch (InvalidOperationException) when (process.HasExited) { }
                    await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
                }
                if (stdout is not null) { try { await stdout; } catch { } }
                if (stderr is not null) { try { await stderr; } catch { } }
            }
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        { throw new TimeoutException("Offline IL2CPP recovery exceeded its deadline and its parser was stopped. Select the correct Unity version and binary/metadata pair, then retry explicitly."); }
        finally { if (entered) Gate.Release(); }
    }

    private static async Task<string> ReadBoundedAsync(StreamReader reader, int maximum, CancellationToken cancellation, bool truncate = false)
    {
        var result = new StringBuilder(); char[] buffer = new char[8192]; int count;
        while ((count = await reader.ReadAsync(buffer.AsMemory(), cancellation)) != 0)
        {
            int remaining = maximum - result.Length;
            if (count > remaining && !truncate) throw new InvalidDataException("The offline parser output exceeds the 64-million-character recovery limit.");
            result.Append(buffer, 0, Math.Min(count, remaining));
        }
        return result.ToString();
    }

    private static Il2CppRecoveryCatalog RequireCatalog(Il2CppRecoveryResponse response, string binaryHash, string metadataHash, string version)
    {
        var catalog = response.Catalog ?? throw new InvalidDataException("The IL2CPP parser returned no file identities.");
        if (!SameHash(catalog.BinarySha256, binaryHash) || !SameHash(catalog.MetadataSha256, metadataHash) || catalog.UnityVersion != version)
            throw new InvalidDataException("The IL2CPP parser result belongs to a different binary, metadata file, or Unity version.");
        return catalog;
    }

    internal static void ValidateCatalog(Il2CppRecoveryCatalog catalog)
    {
        if (catalog.Types is null || catalog.Images is null || catalog.Warnings is null || catalog.Types.Count > 50000 || catalog.Images.Count > 4096 || catalog.Warnings.Count > 256)
            throw new InvalidDataException("The IL2CPP catalog exceeds its size limits.");
        var images = new HashSet<int>(); var types = new HashSet<int>();
        foreach (var image in catalog.Images)
            if (image.Index < 0 || !images.Add(image.Index) || !Bounded(image.Name)) throw new InvalidDataException("Invalid IL2CPP image identity.");
        foreach (var type in catalog.Types)
            if (type.Index < 0 || !types.Add(type.Index) || (type.ImageIndex != -1 && !images.Contains(type.ImageIndex)) || !Bounded(type.FullName) || !Bounded(type.Name) || !Bounded(type.Namespace))
                throw new InvalidDataException("Invalid IL2CPP type identity.");
        if (catalog.Warnings.Any(warning => !Bounded(warning))) throw new InvalidDataException("Invalid IL2CPP catalog warning.");
    }

    internal static void ValidateType(Il2CppRecoveredType type, Il2CppRecoveryTypeSummary summary)
    {
        if (type.Index != summary.Index || type.FullName != summary.FullName || !Bounded(type.ImageName) || type.Fields is null || type.Methods is null || type.Warnings is null ||
            type.Fields.Count > 4096 || type.Methods.Count > 4096 || type.Warnings.Count > 256)
            throw new InvalidDataException("The recovered IL2CPP type is invalid or belongs to another selection.");
        if (type.Fields.Any(field => field.Index < 0 || !Bounded(field.Name) || !Bounded(field.TypeName) || field.Offset is < 0 || (field.NumericKind is { } kind && !Enum.IsDefined(kind))) ||
            type.Methods.Any(method => method.Index < 0 || !Bounded(method.Name) || !Bounded(method.Signature)) || type.Warnings.Any(warning => !Bounded(warning)) ||
            type.Fields.Select(field => field.Index).Distinct().Count() != type.Fields.Count || type.Methods.Select(method => method.Index).Distinct().Count() != type.Methods.Count)
            throw new InvalidDataException("The recovered IL2CPP members contain invalid identities or layouts.");
    }

    private static bool Bounded(string value) => value is not null && value.Length <= 16384;
    private static bool SameHash(string first, string second) => first is { Length: 64 } && second is { Length: 64 } && first.All(Uri.IsHexDigit) && first.Equals(second, StringComparison.OrdinalIgnoreCase);
    private static string OneLine(string value) => value.Replace('\r', ' ').Replace('\n', ' ');
    private static string NormalizePath(string path) => Path.IsPathFullyQualified(path) ? Path.GetFullPath(path) : throw new ArgumentException("Choose an absolute local file path.");
    private static void ValidateUnityVersion(string version)
    {
        if (string.IsNullOrWhiteSpace(version) || !UnityVersionPattern.IsMatch(version))
            throw new ArgumentException("Enter the exact Unity version, for example 6000.3.23f1.");
    }
    private static async Task<string> HashAsync(string path, CancellationToken cancellation)
    {
        path = NormalizePath(path);
        var information = new FileInfo(path);
        if (!information.Exists || (information.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0 || information.Length > MaximumFileBytes)
            throw new InvalidDataException("Offline recovery requires a regular local file no larger than 256 MB.");
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (stream.Length > MaximumFileBytes) throw new InvalidDataException("The recovery file exceeds 256 MB.");
        return Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellation));
    }
}
