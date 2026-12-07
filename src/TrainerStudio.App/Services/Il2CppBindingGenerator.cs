using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using TrainerStudio.Core;

namespace TrainerStudio.App.Services;

public sealed record Il2CppBindingBuild(string Directory, string InteropDirectory, string SourceDirectory,
    ManagedGameCatalog Catalog, ManagedGameCatalog InteropCatalog, IReadOnlyList<RuntimeModuleIdentity> Inputs, IReadOnlyList<string> Notes);

/// <summary>Builds IL2CPP authoring metadata and runtime proxies without loading or launching the game.</summary>
public static class Il2CppBindingGenerator
{
    public const string ToolchainId = "bepinex-6.0.0-be.791-b782da4";
    public const string Unity6000LibrariesSha256 = "7FD81244413F3B15281A30AD1E3C28F6EF1FB9C879581111A9E46BAE8A2F5CCF";
    public static readonly TimeSpan OperationTimeout = TimeSpan.FromMinutes(10);
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private sealed record CacheFile(string RelativePath, string Sha256);
    private sealed record CacheManifest(string Key, string UnityVersion, IReadOnlyList<CacheFile> Files, IReadOnlyList<string> Notes);

    public static async Task<Il2CppBindingBuild> BuildAsync(GameProfile profile, string dataRoot,
        Action<string>? progress = null, CancellationToken cancellation = default)
    {
        string executable = Path.GetFullPath(profile.ExecutablePath), gameRoot = Path.GetDirectoryName(executable)!;
        string binary = Path.Combine(gameRoot, "GameAssembly.dll");
        string metadata = Path.Combine(gameRoot, Path.GetFileNameWithoutExtension(executable) + "_Data", "il2cpp_data", "Metadata", "global-metadata.dat");
        if (!File.Exists(binary) || !File.Exists(metadata))
            throw new FileNotFoundException("Unity IL2CPP helpers need GameAssembly.dll and this game's matching _Data/il2cpp_data/Metadata/global-metadata.dat.");
        string version = Il2CppRecovery.DetectUnityVersion(binary);
        if (version.Length == 0) throw new InvalidOperationException("The exact Unity version could not be detected from the installed game.");
        var inputs = new List<RuntimeModuleIdentity>();
        foreach (string path in new[] { executable, binary, Path.Combine(gameRoot, "UnityPlayer.dll"), metadata })
            inputs.Add(new() { RelativePath = Path.GetRelativePath(gameRoot, path).Replace('\\', '/'), Sha256 = await HashAsync(path, cancellation) });
        string key = CacheKey(version, inputs);
        string parent = Path.Combine(Path.GetFullPath(dataRoot), "helpers", profile.Id.ToString("D"), "il2cpp-bindings");
        string destination = Path.Combine(parent, key);
        await Gate.WaitAsync(cancellation);
        try
        {
            var cached = await ReadCacheAsync(destination, key, cancellation);
            IReadOnlyList<string> notes;
            if (cached is not null) { notes = cached.Notes; progress?.Invoke("Reusing verified IL2CPP bindings…"); }
            else
            {
                progress?.Invoke("Checking the matching Unity libraries…");
                string unity = await UnityLibrariesAsync(version, dataRoot, cancellation, progress);
                Directory.CreateDirectory(parent);
                string staging = Path.Combine(parent, "build-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(staging);
                try
                {
                    progress?.Invoke("Generating IL2CPP reference and runtime assemblies…");
                    var response = await RunWorkerAsync(new(executable, binary, metadata, version, unity, staging, inputs), cancellation);
                    if (!Path.GetFullPath(response.SourceDirectory).Equals(Path.Combine(staging, "source"), StringComparison.OrdinalIgnoreCase) ||
                        !Path.GetFullPath(response.InteropDirectory).Equals(Path.Combine(staging, "interop"), StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("The IL2CPP worker returned files outside its generation folder.");
                    var files = new List<CacheFile>();
                    foreach (string file in Directory.EnumerateFiles(staging, "*", SearchOption.AllDirectories).Order(StringComparer.OrdinalIgnoreCase))
                    {
                        string relative = Path.GetRelativePath(staging, file).Replace('\\', '/');
                        if (!ProjectFileStore.SafeRelativePath(relative) || files.Count >= 1024) throw new InvalidDataException("IL2CPP generation produced an invalid or oversized file set.");
                        files.Add(new(relative, await HashAsync(file, cancellation)));
                    }
                    notes = response.Notes ?? [];
                    await File.WriteAllTextAsync(Path.Combine(staging, "bindings.json"), JsonSerializer.Serialize(new CacheManifest(key, version, files, notes), JsonDefaults.Options), cancellation);
                    // A damaged cache is preserved for diagnosis; new generation gets a fresh owned folder.
                    if (Directory.Exists(destination)) destination += "-" + Guid.NewGuid().ToString("N");
                    Directory.Move(staging, destination);
                }
                finally
                {
                    string resolved = Path.GetFullPath(staging);
                    if (Path.GetDirectoryName(resolved) == Path.GetFullPath(parent) && Path.GetFileName(resolved).StartsWith("build-", StringComparison.Ordinal) && Directory.Exists(resolved))
                        Directory.Delete(resolved, recursive: true);
                }
            }
            foreach (var input in inputs)
                if (await HashAsync(ProjectFileStore.AssetPath(gameRoot, input.RelativePath), cancellation) != input.Sha256)
                    throw new IOException("The game files changed during IL2CPP generation. Generate again after its update finishes.");
            string source = Path.Combine(destination, "source"), interop = Path.Combine(destination, "interop");
            string entry = SelectEntry(source);
            var catalog = await ManagedGameDiscovery.DiscoverAsync(entry, cancellation);
            var interopCatalog = await ManagedGameDiscovery.DiscoverAsync(SelectEntry(interop), cancellation, new()
            {
                IncludedModules = catalog.Assemblies.Select(assembly => assembly.Module).ToArray(), PlanFieldPaths = false,
                MaximumAssemblies = 512, MaximumTypes = 200_000, MaximumFields = 1_000_000
            });
            if (catalog.Types.Count == 0 || interopCatalog.Types.Count == 0) throw new InvalidDataException("The generated IL2CPP assemblies do not contain usable type metadata.");
            return new(destination, interop, source, catalog, interopCatalog, inputs, notes);
        }
        finally { Gate.Release(); }
    }

    private static string SelectEntry(string directory)
    {
        string preferred = Path.Combine(directory, "Assembly-CSharp.dll");
        if (File.Exists(preferred)) return preferred;
        return Directory.EnumerateFiles(directory, "*.dll").Order(StringComparer.OrdinalIgnoreCase).FirstOrDefault(path =>
            !new[] { "System", "Microsoft", "Unity", "Il2Cpp", "mscorlib", "netstandard" }.Any(prefix => Path.GetFileName(path).StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
            ?? throw new InvalidDataException("No game assembly was recovered from the IL2CPP metadata.");
    }

    /// <summary>Gets matching hash-pinned Unity libraries from the authoring cache, downloading only on a cache miss.</summary>
    public static async Task<string> ResolveUnityLibrariesAsync(string version, string dataRoot, CancellationToken cancellation = default)
    {
        await Gate.WaitAsync(cancellation);
        try { return await UnityLibrariesAsync(version, dataRoot, cancellation, progress: null); }
        finally { Gate.Release(); }
    }

    private static async Task<CacheManifest?> ReadCacheAsync(string directory, string key, CancellationToken token)
    {
        string path = Path.Combine(directory, "bindings.json");
        if (!File.Exists(path)) return null;
        try
        {
            if (new FileInfo(path).Length > 1024 * 1024) return null;
            var manifest = JsonSerializer.Deserialize<CacheManifest>(await File.ReadAllTextAsync(path, token), JsonDefaults.Options);
            if (manifest is null || manifest.Key != key || manifest.Files is null || manifest.Files.Count is < 1 or > 1024 ||
                manifest.Files.Select(file => file.RelativePath).Distinct(StringComparer.OrdinalIgnoreCase).Count() != manifest.Files.Count) return null;
            var actual = OwnedFiles(directory);
            var expected = manifest.Files.Select(file => file.RelativePath).Append("bindings.json").ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (!expected.SetEquals(actual.Select(file => Path.GetRelativePath(directory, file).Replace('\\', '/')))) return null;
            foreach (var file in manifest.Files)
                if (!ProjectFileStore.SafeRelativePath(file.RelativePath) || await HashAsync(ProjectFileStore.AssetPath(directory, file.RelativePath), token) != file.Sha256) return null;
            return manifest;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or ArgumentException) { return null; }
    }

    /// <summary>Checks every generated file before setup copies runtime assemblies into the game.</summary>
    public static async Task<IReadOnlyList<string>> VerifyRuntimeFilesAsync(string interopDirectory,
        IReadOnlyList<RuntimeModuleIdentity> expectedInputs, CancellationToken cancellation = default)
    {
        string interop = Path.GetFullPath(interopDirectory).TrimEnd(Path.DirectorySeparatorChar);
        if (!Path.GetFileName(interop).Equals("interop", StringComparison.OrdinalIgnoreCase) ||
            expectedInputs.Count is < 1 or > 128 || expectedInputs.Any(input => !ProjectFileStore.SafeRelativePath(input.RelativePath) || !HelperRuntimeValidation.IsHash(input.Sha256)))
            throw new InvalidDataException("The IL2CPP runtime files have an invalid generation identity.");
        string directory = Path.GetDirectoryName(interop)!;
        string path = Path.Combine(directory, "bindings.json");
        if (!File.Exists(path) || new FileInfo(path).Length > 1024 * 1024) throw new InvalidDataException("The IL2CPP runtime file manifest is missing or invalid. Generate the helpers again.");
        var identity = JsonSerializer.Deserialize<CacheManifest>(await File.ReadAllTextAsync(path, cancellation), JsonDefaults.Options)
            ?? throw new InvalidDataException("The IL2CPP runtime file manifest is invalid.");
        var manifest = await ReadCacheAsync(directory, CacheKey(identity.UnityVersion, expectedInputs), cancellation)
            ?? throw new InvalidDataException("The IL2CPP runtime files changed or belong to another game build. Generate the helpers again.");
        var result = manifest.Files.Where(file => file.RelativePath.StartsWith("interop/", StringComparison.Ordinal))
            .Select(file => ProjectFileStore.AssetPath(directory, file.RelativePath)).ToArray();
        if (result.Length == 0) throw new InvalidDataException("The IL2CPP runtime file manifest contains no assemblies.");
        return result;
    }

    private static string CacheKey(string version, IReadOnlyList<RuntimeModuleIdentity> inputs) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(ToolchainId + "\n" + version + "\n" +
            string.Join("\n", inputs.Select(input => input.RelativePath + "|" + input.Sha256))))).ToLowerInvariant();

    private static IReadOnlyList<string> OwnedFiles(string directory)
    {
        var pending = new Stack<string>(); pending.Push(directory);
        var files = new List<string>(); int count = 0;
        while (pending.TryPop(out string? current))
        {
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("Generated files cannot use directory links.");
            foreach (string entry in Directory.EnumerateFileSystemEntries(current))
            {
                if (++count > 2048) throw new InvalidDataException("The IL2CPP generated file set exceeds its limit.");
                var attributes = File.GetAttributes(entry);
                if ((attributes & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("Generated files cannot use file links.");
                if ((attributes & FileAttributes.Directory) != 0) pending.Push(entry); else files.Add(entry);
            }
        }
        return files;
    }

    private static async Task<string> UnityLibrariesAsync(string version, string dataRoot, CancellationToken token, Action<string>? progress)
    {
        var match = Regex.Match(version, @"^(\d+\.\d+\.\d+)[abcfpx]\d+$", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
        if (!match.Success) throw new InvalidOperationException("The Unity version has an unsupported format.");
        string coreVersion = match.Groups[1].Value;
        string? expected = coreVersion == "6000.3.23" ? Unity6000LibrariesSha256 : null;
        // Exact manifests are intentionally qualified rather than silently substituting another Unity version.
        if (expected is null) throw new NotSupportedException($"Unity {version} needs a qualified base-library/toolchain manifest before runnable IL2CPP helpers can be generated.");
        string folder = "unity-libs-" + coreVersion;
        var locations = new[] { Path.Combine(AppContext.BaseDirectory, "helper-runtime", "components", folder),
                Path.Combine(AppContext.BaseDirectory, "helper-runtime", folder) }
            .Concat(WorkerLocator.CandidateRoots().Select(root => Path.Combine(root, ".cache", "helper-runtime-components", folder)))
            .Append(Path.Combine(Path.GetFullPath(dataRoot), "helper-runtime-cache", folder));
        foreach (string location in locations)
        {
            string archive = Path.Combine(location, coreVersion + ".zip");
            if (File.Exists(archive) && await HashAsync(archive, token) == expected)
                return await ExtractLibrariesAsync(archive, location, token);
        }
        string cache = Path.Combine(Path.GetFullPath(dataRoot), "helper-runtime-cache", folder); Directory.CreateDirectory(cache);
        string temporary = Path.Combine(cache, Guid.NewGuid().ToString("N") + ".download");
        try
        {
            progress?.Invoke($"Downloading and verifying Unity {coreVersion} libraries for this first generation…");
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
            using var response = await http.GetAsync("https://unity.bepinex.dev/libraries/" + coreVersion + ".zip", HttpCompletionOption.ResponseHeadersRead, token);
            response.EnsureSuccessStatusCode();
            await using (var input = await response.Content.ReadAsStreamAsync(token))
            await using (var target = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                byte[] buffer = new byte[81920]; int count; long total = 0;
                while ((count = await input.ReadAsync(buffer, token)) > 0)
                {
                    total += count; if (total > 128L * 1024 * 1024) throw new InvalidDataException("The Unity base-library package exceeds 128 MiB.");
                    await target.WriteAsync(buffer.AsMemory(0, count), token);
                }
            }
            if (await HashAsync(temporary, token) != expected) throw new InvalidDataException("The downloaded Unity libraries do not match their pinned SHA-256.");
            string archive = Path.Combine(cache, coreVersion + ".zip"); File.Move(temporary, archive, overwrite: true);
            return await ExtractLibrariesAsync(archive, cache, token);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    private static async Task<string> ExtractLibrariesAsync(string archivePath, string cache, CancellationToken token)
    {
        string directory = Path.Combine(cache, "libraries"); Directory.CreateDirectory(directory);
        using var archive = ZipFile.OpenRead(archivePath); long total = 0;
        if (archive.Entries.Count > 512) throw new InvalidDataException("The Unity base-library package contains too many entries.");
        foreach (var entry in archive.Entries)
        {
            token.ThrowIfCancellationRequested(); if (entry.FullName.EndsWith('/')) continue;
            if (!ProjectFileStore.SafeRelativePath(entry.FullName) || !entry.FullName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ||
                ((entry.ExternalAttributes >> 16) & 0xf000) == 0xa000 || entry.Length > 128L * 1024 * 1024)
                throw new InvalidDataException("The Unity base-library package contains an unexpected file.");
            total += entry.Length; if (total > 512L * 1024 * 1024) throw new InvalidDataException("The expanded Unity libraries exceed 512 MiB.");
            string path = ProjectFileStore.AssetPath(directory, entry.FullName); Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            // Always extract from the hash-checked archive, repairing a stale or altered cache.
            await using var input = entry.Open(); await using var output = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
            await input.CopyToAsync(output, token);
        }
        return directory;
    }

    internal static async Task<Il2CppBindingResponse> RunWorkerAsync(Il2CppBindingRequest request, CancellationToken cancellation,
        string? executablePath = null, TimeSpan? deadline = null)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(deadline ?? OperationTimeout);
        timeout.Token.ThrowIfCancellationRequested();
        executablePath ??= WorkerLocator.ResolvePath("il2cpp-bindings", "TrainerStudio.Il2CppBindingWorker");
        var start = new ProcessStartInfo(executablePath) { UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            WorkingDirectory = Path.GetDirectoryName(executablePath)! };
        foreach (string variable in new[] { "DOTNET_STARTUP_HOOKS", "DOTNET_ADDITIONAL_DEPS", "DOTNET_SHARED_STORE", "CORECLR_ENABLE_PROFILING", "COR_ENABLE_PROFILING" }) start.Environment.Remove(variable);
        start.Environment["DOTNET_GCHeapHardLimit"] = "0x100000000";
        using var process = new Process { StartInfo = start };
        if (!process.Start()) throw new IOException("Could not start the IL2CPP binding worker.");
        Task<string>? stdout = null, stderr = null;
        try
        {
            stdout = ReadBoundedAsync(process.StandardOutput, 65536, timeout.Token);
            stderr = ReadBoundedAsync(process.StandardError, 32768, timeout.Token, truncate: true);
            string payload = JsonSerializer.Serialize(request, JsonDefaults.Options);
            if (payload.Length > 60000) throw new InvalidDataException("The IL2CPP binding request exceeds its limit.");
            await process.StandardInput.WriteLineAsync(payload.AsMemory(), timeout.Token); process.StandardInput.Close();
            Task exit = process.WaitForExitAsync(timeout.Token);
            if (await Task.WhenAny(exit, stdout) == stdout && stdout.IsFaulted) await stdout;
            await exit; string result = await stdout; string diagnostics = await stderr;
            var response = JsonSerializer.Deserialize<Il2CppBindingResponse>(result, JsonDefaults.Options) ?? throw new InvalidDataException("The IL2CPP binding worker returned no result.");
            if (!response.Success || process.ExitCode != 0) throw new InvalidOperationException(response.Error ?? ("IL2CPP binding generation failed. " + diagnostics.Trim()));
            return response;
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        { throw new TimeoutException("IL2CPP binding generation exceeded its deadline; the worker was stopped."); }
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
    private static async Task<string> ReadBoundedAsync(StreamReader reader, int maximum, CancellationToken token, bool truncate = false)
    {
        var text = new StringBuilder(); char[] buffer = new char[4096]; int count;
        while ((count = await reader.ReadAsync(buffer.AsMemory(), token)) != 0)
        {
            int remaining = maximum - text.Length;
            if (count > remaining && !truncate) throw new InvalidDataException("IL2CPP worker output exceeds its limit.");
            text.Append(buffer, 0, Math.Min(count, remaining));
        }
        return text.ToString();
    }
    private static async Task<string> HashAsync(string path, CancellationToken token)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length > 256L * 1024 * 1024) throw new InvalidDataException("An IL2CPP input or output exceeds 256 MiB.");
        return Convert.ToHexString(await SHA256.HashDataAsync(stream, token));
    }
}
