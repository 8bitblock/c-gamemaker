using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TrainerStudio.Core;
using TrainerStudio.Memory;
using Microsoft.Win32.SafeHandles;

namespace TrainerStudio.TrainerWorker;

internal sealed record ClrAttachComponentManifest(int SchemaVersion, IReadOnlyList<HelperRuntimeProviderFile> Files);
internal sealed record PreparedClrRuntimeAttach(string Folder, string BootstrapPath, string InjectorPath, string SnapshotId);

/// <summary>Starts the helper's exact, private CLR provider after ordinary game startup, on first runtime use.</summary>
internal static class ClrRuntimeAttach
{
    internal const string BootstrapName = "TrainerStudio.ClrAttach.Bootstrap.dll";
    internal const string InjectorName = "TrainerStudio.ClrAttach.exe";
    internal const string NativeName = "TrainerStudio.ClrAttach.Native.dll";
    internal static readonly string[] RequiredComponents = [BootstrapName, InjectorName, NativeName];
    private static readonly ConcurrentDictionary<(int Pid, long Started), SemaphoreSlim> Gates = new();
    private static readonly ConcurrentDictionary<(int Pid, long Started), byte> Attempted = new();
    private static readonly ConcurrentDictionary<(int Pid, long Started), byte> Ready = new();
    // The provider reads its catalogs once, when it starts in the game. Catalogs refreshed for every
    // rebindable control during attach are collected here so that one start loads all of them.
    private static readonly ConcurrentDictionary<(int Pid, long Started), ConcurrentDictionary<string, (RuntimeBindingCatalog Catalog, string Provider)>> Staged = new();
    private static readonly ConcurrentDictionary<(int Pid, long Started), HashSet<string>> Loaded = new();

    /// <summary>Records a verified catalog to load when this process's provider first starts.</summary>
    internal static void Stage(MemorySession session, RuntimeBindingCatalog catalog, HelperRuntimeRunAuthorization bindings)
    {
        if (catalog.Runtime != HelperRuntimeKind.ClrFramework || session.PointerSize != 4) return;
        using var process = Process.GetProcessById(session.ProcessId);
        var identity = (session.ProcessId, process.StartTime.ToUniversalTime().Ticks);
        string provider = ProviderIdentity(bindings.ResolveProviderFiles(catalog.BindingId, "ClrFramework"));
        Staged.GetOrAdd(identity, _ => new(StringComparer.OrdinalIgnoreCase))[catalog.BindingId] = (catalog, provider);
    }

    private static string ProviderIdentity(IReadOnlyList<ProjectFile> files) => HelperRuntimeProviderStore.SnapshotId(HelperRuntimeKind.ClrFramework,
        files.Select(file => new HelperRuntimeProviderFile(Path.GetFileName(file.RelativePath), file.Sha256, file.Size)).ToArray());

    internal static async Task EnsureAsync(MemorySession session, RuntimeBindingCatalog catalog,
        HelperRuntimeRunAuthorization bindings, Func<bool> authorized, CancellationToken cancellation)
    {
        if (catalog.Runtime != HelperRuntimeKind.ClrFramework || session.PointerSize != 4)
            throw new NotSupportedException("Attach-time CLR support requires the 32-bit Terraria executable.");
        using var process = Process.GetProcessById(session.ProcessId);
        long started = process.StartTime.ToUniversalTime().Ticks;
        var identity = (session.ProcessId, started);
        void Check()
        {
            cancellation.ThrowIfCancellationRequested();
            process.Refresh();
            if (!session.IsAlive || process.HasExited || process.StartTime.ToUniversalTime().Ticks != started || !authorized())
                throw new InvalidOperationException("The attached process session ended before its runtime was ready.");
            if (!session.CanWrite || session.WritesPaused)
                throw new InvalidOperationException("Runtime attachment is unavailable while writes are paused or the target is read-only.");
        }
        Check();
        var gate = Gates.GetOrAdd(identity, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellation);
        try
        {
            Check();
            // A ready provider has one pipe instance, which can be busy with a
            // heartbeat. The real request waits its turn and reports any failure.
            void RequireLoaded()
            {
                if (Loaded.TryGetValue(identity, out var loaded) && !loaded.Contains(catalog.BindingId))
                    throw new InvalidOperationException("Terraria's trainer runtime started before this control's game bindings were prepared. " +
                        "Restart Terraria, then attach again; every control's bindings are loaded when the runtime first starts.");
            }
            if (Ready.ContainsKey(identity)) { RequireLoaded(); return; }
            if (await HelperRuntimeClient.IsAvailableAsync(identity.ProcessId, started, 2000, cancellation))
            { Ready.TryAdd(identity, 0); RequireLoaded(); return; }
            if (Attempted.ContainsKey(identity))
                throw new InvalidOperationException("A runtime attach was already attempted for this game process. It is not ready; inspect its attach log before retrying. No second loader was started.");
            // Never load arbitrary managed-game runtimes: only Terraria is supported, and the staged
            // catalog's module hashes must match this exact build before the provider binds anything.
            HelperRuntimeLaunch.VerifyClrFrameworkTarget(session.ExecutablePath);
            var provider = bindings.ResolveProviderFiles(catalog.BindingId, "ClrFramework");
            string providerIdentity = ProviderIdentity(provider);
            // This control's catalog first, then every other catalog staged for this process with the
            // same provider snapshot whose modules still match the installed game.
            var catalogs = new List<RuntimeBindingCatalog> { catalog };
            if (Staged.TryGetValue(identity, out var staged))
                foreach (var (other, otherProvider) in staged.Values.OrderBy(item => item.Catalog.BindingId, StringComparer.Ordinal))
                {
                    if (catalogs.Count >= 1024 || otherProvider != providerIdentity || catalogs.Any(item => item.BindingId.Equals(other.BindingId, StringComparison.OrdinalIgnoreCase))) continue;
                    try { HelperRuntimeCatalogStore.VerifyTarget(other, session.ExecutablePath); catalogs.Add(other); }
                    catch (Exception error) when (error is InvalidOperationException or IOException or ArgumentException) { }
                }
            string cache = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TrainerStudio", "helper-runtime", "attached-v2");
            var prepared = await PrepareAsync(catalogs, provider, session.ExecutablePath, started, session.ProcessId,
                FindComponents(), cache, cancellation);
            Loaded[identity] = catalogs.Select(item => item.BindingId).ToHashSet(StringComparer.OrdinalIgnoreCase);
            // A packaged host can see an AppData overlay that the game cannot.
            // Resolve the opened file's actual disk path before crossing processes.
            string physicalBootstrap = PhysicalPath(prepared.BootstrapPath);
            string physicalFolder = Path.GetDirectoryName(physicalBootstrap)!;
            string physicalInjector = PhysicalPath(prepared.InjectorPath);
            if (!string.Equals(Path.GetDirectoryName(physicalInjector), physicalFolder, StringComparison.OrdinalIgnoreCase))
                throw new IOException("The CLR attach components do not share the same physical folder.");
            if (physicalBootstrap.Length >= 260 || Path.Combine(physicalFolder, "bindings", "catalog-0000.runtime.json").Length >= 260)
                throw new IOException("The private CLR runtime path exceeds the game's supported path length.");
            Check();
            var start = new ProcessStartInfo(physicalInjector) { UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = physicalFolder };
            foreach (string argument in new[] { session.ProcessId.ToString(CultureInfo.InvariantCulture), started.ToString(CultureInfo.InvariantCulture),
                session.ExecutablePath, physicalBootstrap, physicalFolder }) start.ArgumentList.Add(argument);
            if (!Attempted.TryAdd(identity, 0)) throw new InvalidOperationException("Runtime attachment was already started.");
            using var loader = Process.Start(start) ?? throw new IOException("Could not start the CLR attach helper.");
            var output = loader.StandardOutput.ReadToEndAsync();
            var errors = loader.StandardError.ReadToEndAsync();
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            deadline.CancelAfter(TimeSpan.FromSeconds(25));
            // Cancelling this wait never terminates a target thread or frees its in-use memory.
            await loader.WaitForExitAsync(deadline.Token);
            string detail = (await errors + "\n" + await output).Trim();
            if (detail.Length > 4000) detail = detail[..4000];
            await File.WriteAllTextAsync(Path.Combine(prepared.Folder, "attach-loader.log"), detail, CancellationToken.None);
            if (loader.ExitCode != 0) throw new InvalidOperationException("Could not attach the CLR runtime: " + detail);
            var ready = Stopwatch.StartNew();
            while (ready.Elapsed < TimeSpan.FromSeconds(8))
            {
                Check();
                if (await HelperRuntimeClient.IsAvailableAsync(session.ProcessId, started, 150, cancellation))
                { Ready.TryAdd(identity, 0); return; }
                await Task.Delay(100, cancellation);
            }
            throw new InvalidOperationException("The CLR runtime was loaded after startup but did not become ready. See " + Path.Combine(prepared.Folder, "helper-runtime.log"));
        }
        finally { gate.Release(); }
    }

    internal static Task<PreparedClrRuntimeAttach> PrepareAsync(RuntimeBindingCatalog catalog,
        IReadOnlyList<ProjectFile> providerFiles, string targetExe, long startedTicks, int pid,
        string componentsRoot, string cacheRoot, CancellationToken cancellation = default) =>
        PrepareAsync([catalog], providerFiles, targetExe, startedTicks, pid, componentsRoot, cacheRoot, cancellation);

    internal static async Task<PreparedClrRuntimeAttach> PrepareAsync(IReadOnlyList<RuntimeBindingCatalog> catalogs,
        IReadOnlyList<ProjectFile> providerFiles, string targetExe, long startedTicks, int pid,
        string componentsRoot, string cacheRoot, CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        if (catalogs.Count is < 1 or > 1024 || catalogs.Select(item => item.BindingId).Distinct(StringComparer.OrdinalIgnoreCase).Count() != catalogs.Count)
            throw new ArgumentException("Choose 1-1024 distinct CLR binding catalogs.");
        foreach (var item in catalogs) HelperRuntimeValidation.Validate(item);
        if (catalogs.Any(item => item.Runtime != HelperRuntimeKind.ClrFramework) || pid <= 0 || startedTicks <= 0 || !Path.IsPathFullyQualified(targetExe))
            throw new ArgumentException("Invalid CLR attach target.");
        var requiredProvider = HelperRuntimeProviderStore.RequiredFiles("ClrFramework");
        if (providerFiles.Count != requiredProvider.Count || !requiredProvider.ToHashSet(StringComparer.Ordinal).SetEquals(providerFiles.Select(file => Path.GetFileName(file.RelativePath))))
            throw new InvalidDataException("The CLR provider snapshot must contain its exact four files.");
        foreach (var file in providerFiles) ProjectFileStore.Verify(file);
        string componentManifestPath = Path.Combine(componentsRoot, "components.json");
        if (new FileInfo(componentManifestPath).Length > 65536) throw new InvalidDataException("CLR attach component manifest exceeds its limit.");
        var components = JsonSerializer.Deserialize<ClrAttachComponentManifest>(await File.ReadAllTextAsync(componentManifestPath, cancellation), JsonDefaults.Options)
            ?? throw new InvalidDataException("The CLR attach component manifest is empty.");
        if (components.SchemaVersion != 1 || components.Files is null || components.Files.Count != RequiredComponents.Length ||
            !RequiredComponents.ToHashSet(StringComparer.Ordinal).SetEquals(components.Files.Select(file => file.RelativePath)))
            throw new InvalidDataException("The CLR attach components are incomplete or ambiguous.");
        foreach (var file in components.Files) VerifyFile(Path.Combine(componentsRoot, file.RelativePath), file);
        var providerIdentities = providerFiles.Select(file => new HelperRuntimeProviderFile(Path.GetFileName(file.RelativePath), file.Sha256, file.Size)).ToArray();
        string providerId = HelperRuntimeProviderStore.SnapshotId(HelperRuntimeKind.ClrFramework, providerIdentities);
        string componentId = HelperRuntimeProviderStore.SnapshotId(HelperRuntimeKind.ClrFramework, components.Files);
        // The pinned provider uses .NET Framework's traditional path limits. Full
        // identities remain verified in the manifest; a directory prefix collision
        // is rejected rather than replacing the other snapshot.
        string folder = Path.Combine(Path.GetFullPath(cacheRoot), pid + "-" + startedTicks, providerId[..16] + "-" + componentId[..16]);
        // The first catalog keeps its historical name; further catalogs are numbered. The provider
        // loads every *.runtime.json in this folder and verifies each against the game folder.
        var catalogFiles = catalogs.Select((item, index) =>
        {
            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(item, JsonDefaults.Options);
            string name = index == 0 ? "bindings/catalog.runtime.json" : "bindings/catalog-" + (index + 1).ToString("D4", CultureInfo.InvariantCulture) + ".runtime.json";
            return (Bytes: bytes, File: new HelperRuntimeProviderFile(name, Convert.ToHexString(SHA256.HashData(bytes)), bytes.Length));
        }).ToArray();
        var identities = providerIdentities.Concat(catalogFiles.Select(item => item.File)).OrderBy(file => file.RelativePath, StringComparer.Ordinal).ToArray();
        string manifest = "TrainerStudio.ClrAttach.v1\n" + string.Join("\n", identities.Select(file => file.Sha256.ToUpperInvariant() + "\t" + file.Size.ToString(CultureInfo.InvariantCulture) + "\t" + file.RelativePath)) + "\n";
        void VerifyPrepared()
        {
            RefuseLinks(folder);
            if (File.ReadAllText(Path.Combine(folder, "attach-manifest.txt")) != manifest)
                throw new InvalidDataException("This process runtime cache contains a different binding or changed manifest; it was not replaced.");
            foreach (var file in identities.Concat(components.Files)) VerifyFile(Path.Combine(folder, file.RelativePath.Replace('/', Path.DirectorySeparatorChar)), file);
        }
        if (Directory.Exists(folder)) VerifyPrepared();
        else
        {
            string parent = Path.GetDirectoryName(folder)!;
            Directory.CreateDirectory(parent); RefuseLinks(parent);
            string staging = Path.Combine(parent, ".pending-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.Combine(staging, "bindings"));
            try
            {
                foreach (var file in providerFiles)
                {
                    cancellation.ThrowIfCancellationRequested();
                    File.Copy(file.StoredPath, Path.Combine(staging, Path.GetFileName(file.RelativePath)));
                }
                foreach (var file in components.Files) File.Copy(Path.Combine(componentsRoot, file.RelativePath), Path.Combine(staging, file.RelativePath));
                foreach (var (bytes, file) in catalogFiles)
                    await File.WriteAllBytesAsync(Path.Combine(staging, file.RelativePath.Replace('/', Path.DirectorySeparatorChar)), bytes, cancellation);
                await File.WriteAllTextAsync(Path.Combine(staging, "attach-manifest.txt"), manifest, new UTF8Encoding(false), cancellation);
                foreach (var file in identities.Concat(components.Files)) VerifyFile(Path.Combine(staging, file.RelativePath.Replace('/', Path.DirectorySeparatorChar)), file);
                cancellation.ThrowIfCancellationRequested();
                try { Directory.Move(staging, folder); }
                catch (IOException) when (Directory.Exists(folder)) { VerifyPrepared(); }
            }
            finally
            {
                if (Directory.Exists(staging) && Path.GetFullPath(staging).StartsWith(Path.GetFullPath(parent) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    Directory.Delete(staging, recursive: true);
            }
            VerifyPrepared();
        }
        return new(folder, Path.Combine(folder, BootstrapName), Path.Combine(folder, InjectorName), providerId);
    }

    internal static string PhysicalPath(string path)
    {
        using var file = File.OpenRead(path);
        var buffer = new StringBuilder(32768);
        uint length = GetFinalPathNameByHandle(file.SafeFileHandle, buffer, (uint)buffer.Capacity, 0);
        if (length == 0 || length >= buffer.Capacity) throw new IOException("Could not resolve the physical runtime file path.");
        string resolved = buffer.ToString();
        if (resolved.StartsWith(@"\\?\", StringComparison.Ordinal)) resolved = resolved[4..];
        if (resolved.Length < 3 || resolved[1] != ':' || resolved[2] != '\\')
            throw new IOException("The CLR runtime must be staged on a local drive.");
        return resolved;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandle(SafeFileHandle file, StringBuilder path, uint length, uint flags);

    private static void VerifyFile(string path, HelperRuntimeProviderFile expected)
    {
        if (!HelperRuntimeValidation.IsHash(expected.Sha256) || expected.Size is < 1 or > ProjectFileStore.MaximumFileBytes)
            throw new InvalidDataException("Invalid CLR attach file identity.");
        RefuseLinks(path);
        using var file = File.OpenRead(path);
        if (file.Length != expected.Size || !Convert.ToHexString(SHA256.HashData(file)).Equals(expected.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("A CLR attach file changed: " + expected.RelativePath);
    }

    private static void RefuseLinks(string path)
    {
        for (string? current = Path.GetFullPath(path); current is not null; current = Path.GetDirectoryName(current))
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("CLR attach files cannot traverse filesystem links.");
    }

    private static string FindComponents()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            string packaged = Path.Combine(directory.FullName, "helper-runtime", "attach", "ClrFramework");
            if (File.Exists(Path.Combine(packaged, "components.json"))) return packaged;
            if (File.Exists(Path.Combine(directory.FullName, "TrainerStudio.sln")))
            {
                string development = Path.Combine(directory.FullName, ".cache", "clr-runtime-attach");
                if (File.Exists(Path.Combine(development, "components.json"))) return development;
            }
        }
        throw new FileNotFoundException("This app build does not include CLR attach support. Update Maker or rebuild the portable trainer.");
    }
}
