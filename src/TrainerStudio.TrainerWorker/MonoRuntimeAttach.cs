using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TrainerStudio.Core;
using TrainerStudio.Memory;

namespace TrainerStudio.TrainerWorker;

internal sealed record PreparedMonoRuntimeAttach(string Folder, string LoaderPath, string ConfigPath, string LogPath);

/// <summary>
/// Loads Trainer Studio's own Unity Mono helper runtime into an already running x86 or x64 game on first use.
/// No BepInEx, Doorstop or other loader is used, nothing is installed in the game folder and the game is launched normally.
/// </summary>
internal static class MonoRuntimeAttach
{
    internal const string LoaderName = "TrainerStudio.MonoRuntime.Native.dll";
    internal static readonly string[] ComponentNames = [LoaderName, "TrainerStudio.HelperRuntime.UnityMonoAttach.dll", "TrainerStudio.HelperRuntime.dll", "Newtonsoft.Json.dll"];
    private static readonly ConcurrentDictionary<(int Pid, long Started), SemaphoreSlim> Gates = new();
    private static readonly ConcurrentDictionary<(int Pid, long Started, string Binding), byte> Ready = new();
    private static string CacheRoot => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TrainerStudio", "helper-runtime", "mono-attached");

    internal static async Task StageAsync(MemorySession session, RuntimeBindingCatalog catalog, CancellationToken cancellation)
    {
        if (catalog.Runtime != HelperRuntimeKind.UnityMono || session.PointerSize is not (4 or 8))
            throw new NotSupportedException("The attached Mono runtime requires an x86 or x64 Unity Mono game.");
        using var process = Process.GetProcessById(session.ProcessId);
        await PrepareAsync(catalog, session.ExecutablePath, session.ProcessId, process.StartTime.ToUniversalTime().Ticks,
            FindComponents(session.PointerSize), CacheRoot, cancellation);
    }

    internal static async Task EnsureAsync(MemorySession session, RuntimeBindingCatalog catalog, Func<bool> authorized, CancellationToken cancellation)
    {
        if (catalog.Runtime != HelperRuntimeKind.UnityMono || session.PointerSize is not (4 or 8))
            throw new NotSupportedException("The attached Mono runtime requires an x86 or x64 Unity Mono game.");
        using var process = Process.GetProcessById(session.ProcessId);
        long started = process.StartTime.ToUniversalTime().Ticks;
        var identity = (session.ProcessId, started);
        string binding = catalog.BindingId.ToUpperInvariant();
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
        if (Ready.ContainsKey((identity.ProcessId, started, binding))) return;
        var gate = Gates.GetOrAdd(identity, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellation);
        try
        {
            Check();
            if (Ready.ContainsKey((identity.ProcessId, started, binding))) return;
            var prepared = await PrepareAsync(catalog, session.ExecutablePath, session.ProcessId, started, FindComponents(session.PointerSize), CacheRoot, cancellation);
            // A packaged host can see an AppData overlay that the game cannot.
            string loader = ClrRuntimeAttach.PhysicalPath(prepared.LoaderPath);
            string config = ClrRuntimeAttach.PhysicalPath(prepared.ConfigPath);
            string attachLog = Path.Combine(prepared.Folder, "attach.log");
            void Trace(string message)
            {
                try { File.AppendAllText(attachLog, DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture) + " " + message + Environment.NewLine); }
                catch (IOException) { }
            }
            bool serving = await HelperRuntimeClient.IsAvailableAsync(identity.ProcessId, started, 500, cancellation);
            // Any build of this loader counts: a game left running across a Trainer Studio update keeps the
            // copy it loaded first, and that copy still accepts additional helper catalogs.
            bool loaded = AttachedRuntimeInjection.RemoteModuleLoaded(identity.ProcessId, OwnLoader);
            Trace("Binding " + binding + ": pipe serving=" + serving + ", Mono runtime loaded=" + loaded + ".");
            if (serving && !loaded)
            {
                // A runtime from an earlier Trainer Studio setup already owns this process's helper pipe.
                Ready.TryAdd((identity.ProcessId, started, binding), 0); return;
            }
            Check();
            // The first start reads and verifies the whole catalog and the game files it binds inside the game.
            try { await Task.Run(() => AttachedRuntimeInjection.Inject(identity.ProcessId, started, session.ExecutablePath, loader, config, prepared.LogPath, OwnLoader, "Mono runtime", TimeSpan.FromSeconds(120)), cancellation); }
            catch (Exception error) when (error is not OperationCanceledException) { Trace("Attach failed: " + error.Message); throw; }
            Trace("Runtime started for binding " + binding + ".");
            var ready = Stopwatch.StartNew();
            while (ready.Elapsed < TimeSpan.FromSeconds(8))
            {
                Check();
                if (await HelperRuntimeClient.IsAvailableAsync(identity.ProcessId, started, 150, cancellation))
                { Ready.TryAdd((identity.ProcessId, started, binding), 0); return; }
                await Task.Delay(100, cancellation);
            }
            throw new InvalidOperationException("The Mono runtime started but its connection did not become ready. See " + prepared.LogPath);
        }
        finally { gate.Release(); }
    }

    internal static async Task<PreparedMonoRuntimeAttach> PrepareAsync(RuntimeBindingCatalog catalog, string targetExe, int pid, long startedTicks,
        string componentsRoot, string cacheRoot, CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        HelperRuntimeValidation.Validate(catalog);
        if (catalog.Runtime != HelperRuntimeKind.UnityMono || pid <= 0 || startedTicks <= 0 || !Path.IsPathFullyQualified(targetExe))
            throw new ArgumentException("Invalid Mono attach target.");
        var components = ReadComponents(componentsRoot);
        string identity = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n", components.Select(file => file.RelativePath + "|" + file.Sha256.ToUpperInvariant())))));
        string folder = Path.Combine(Path.GetFullPath(cacheRoot), pid.ToString(CultureInfo.InvariantCulture) + "-" + startedTicks.ToString(CultureInfo.InvariantCulture), identity[..16]);
        Directory.CreateDirectory(folder);
        RefuseLinks(folder);
        foreach (var component in components)
        {
            string target = Path.Combine(folder, component.RelativePath);
            if (!File.Exists(target))
            {
                string staging = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try { File.Copy(Path.Combine(componentsRoot, component.RelativePath), staging); VerifyFile(staging, component); File.Move(staging, target); }
                catch (IOException) when (File.Exists(target)) { }
                finally { if (File.Exists(staging)) File.Delete(staging); }
            }
            VerifyFile(target, component);
        }
        string binding = catalog.BindingId.ToUpperInvariant();
        string bindings = Path.Combine(folder, "bindings");
        Directory.CreateDirectory(bindings);
        string catalogPath = Path.Combine(bindings, binding + ".runtime.json");
        byte[] catalogBytes = JsonSerializer.SerializeToUtf8Bytes(catalog, JsonDefaults.Options);
        if (!File.Exists(catalogPath) || !SHA256.HashData(await File.ReadAllBytesAsync(catalogPath, cancellation)).AsSpan().SequenceEqual(SHA256.HashData(catalogBytes)))
            await AtomicWriteAsync(catalogPath, catalogBytes, cancellation);
        string logPath = Path.Combine(folder, "runtime.log");
        string configPath = Path.Combine(folder, "runtime-" + binding[..16] + ".config");
        // Physical paths are resolved through files, which exist in both folders.
        string configText = string.Join("\n",
            "pid=" + pid.ToString(CultureInfo.InvariantCulture),
            "started=" + startedTicks.ToString(CultureInfo.InvariantCulture),
            "binding=" + binding,
            "bindings=" + Path.GetDirectoryName(ClrRuntimeAttach.PhysicalPath(catalogPath)),
            "game=" + Path.GetDirectoryName(Path.GetFullPath(targetExe)),
            "log=" + Path.Combine(Path.GetDirectoryName(ClrRuntimeAttach.PhysicalPath(Path.Combine(folder, LoaderName)))!, "runtime.log")) + "\n";
        await AtomicWriteAsync(configPath, new UTF8Encoding(false).GetBytes(configText), cancellation);
        return new(folder, Path.Combine(folder, LoaderName), configPath, logPath);
    }

    // Any build of this loader staged in Trainer Studio's private attach cache.
    private static bool OwnLoader(string path) => Path.GetFileName(path).Equals(LoaderName, StringComparison.OrdinalIgnoreCase) &&
        path.StartsWith(Path.GetFullPath(CacheRoot) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    private static IReadOnlyList<HelperRuntimeProviderFile> ReadComponents(string root)
    {
        string manifest = Path.Combine(root, "components.json");
        if (new FileInfo(manifest).Length > 65536) throw new InvalidDataException("Mono attach component manifest exceeds its limit.");
        var components = JsonSerializer.Deserialize<ClrAttachComponentManifest>(File.ReadAllText(manifest), JsonDefaults.Options)
            ?? throw new InvalidDataException("The Mono attach component manifest is empty.");
        if (components.SchemaVersion != 1 || components.Files is null || components.Files.Count != ComponentNames.Length ||
            !components.Files.Select(file => file.RelativePath).ToHashSet(StringComparer.Ordinal).SetEquals(ComponentNames))
            throw new InvalidDataException("The Mono attach components are incomplete or ambiguous.");
        foreach (var file in components.Files) VerifyFile(Path.Combine(root, file.RelativePath), file);
        return components.Files.OrderBy(file => file.RelativePath, StringComparer.Ordinal).ToArray();
    }

    private static void VerifyFile(string path, HelperRuntimeProviderFile expected)
    {
        if (!HelperRuntimeValidation.IsHash(expected.Sha256) || expected.Size is < 1 or > ProjectFileStore.MaximumFileBytes) throw new InvalidDataException("Invalid Mono attach file identity.");
        RefuseLinks(path);
        using var file = File.OpenRead(path);
        if (file.Length != expected.Size || !Convert.ToHexString(SHA256.HashData(file)).Equals(expected.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("A Mono attach file changed: " + expected.RelativePath);
    }

    private static void RefuseLinks(string path)
    {
        for (string? current = Path.GetFullPath(path); current is not null; current = Path.GetDirectoryName(current))
            if ((File.Exists(current) || Directory.Exists(current)) && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Mono attach files cannot traverse filesystem links.");
    }

    private static async Task AtomicWriteAsync(string path, byte[] bytes, CancellationToken cancellation)
    {
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try { await File.WriteAllBytesAsync(temporary, bytes, cancellation); File.Move(temporary, path, true); }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    internal static string FindComponents(int pointerSize = 8)
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            string packaged = Path.Combine(directory.FullName, "helper-runtime", "attach", "UnityMono");
            if (pointerSize == 4) packaged = Path.Combine(packaged, "x86");
            if (File.Exists(Path.Combine(packaged, "components.json"))) return packaged;
            if (File.Exists(Path.Combine(directory.FullName, "TrainerStudio.sln")))
            {
                string development = Path.Combine(directory.FullName, ".cache", "mono-runtime-attach");
                if (pointerSize == 4) development = Path.Combine(development, "x86");
                if (File.Exists(Path.Combine(development, "components.json"))) return development;
            }
        }
        throw new FileNotFoundException("This app build does not include the attached Mono runtime. Update Maker or rebuild the portable trainer.");
    }
}
