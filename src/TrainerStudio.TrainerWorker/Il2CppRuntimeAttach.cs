using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TrainerStudio.Core;
using TrainerStudio.Memory;

namespace TrainerStudio.TrainerWorker;

internal sealed record PreparedIl2CppRuntimeAttach(string Folder, string RuntimePath, string ConfigPath, string LogPath);

/// <summary>
/// Loads the native Unity IL2CPP helper runtime into an already running x64 game on first use.
/// It replaces the BepInEx provider: nothing is installed in the game folder and the game is launched normally.
/// </summary>
internal static class Il2CppRuntimeAttach
{
    internal const string RuntimeName = "TrainerStudio.Il2CppRuntime.Native.dll";
    internal const string CatalogHeader = "TrainerStudio.Il2CppCatalog.v1";
    private static readonly ConcurrentDictionary<(int Pid, long Started), SemaphoreSlim> Gates = new();
    private static readonly ConcurrentDictionary<(int Pid, long Started, string Binding), byte> Ready = new();
    private static string CacheRoot => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TrainerStudio", "helper-runtime", "il2cpp-attached");

    internal static async Task EnsureAsync(MemorySession session, RuntimeBindingCatalog catalog, Func<bool> authorized, CancellationToken cancellation)
    {
        if (catalog.Runtime != HelperRuntimeKind.UnityIl2Cpp || session.PointerSize != 8)
            throw new NotSupportedException("The attached IL2CPP runtime requires an x64 Unity IL2CPP game.");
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
            string components = FindComponents();
            var prepared = await PrepareAsync(catalog, session.ExecutablePath, session.ProcessId, started, components, CacheRoot, cancellation);
            // A packaged host can see an AppData overlay that the game cannot.
            string runtime = ClrRuntimeAttach.PhysicalPath(prepared.RuntimePath);
            string config = ClrRuntimeAttach.PhysicalPath(prepared.ConfigPath);
            string attachLog = Path.Combine(prepared.Folder, "attach.log");
            void Trace(string message)
            {
                try { File.AppendAllText(attachLog, DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture) + " " + message + Environment.NewLine); }
                catch (IOException) { }
            }
            bool serving = await HelperRuntimeClient.IsAvailableAsync(identity.ProcessId, started, 500, cancellation);
            // Any build of this runtime counts: a game left running across a Trainer Studio update keeps the
            // copy it loaded first, and that copy still accepts additional helper catalogs.
            bool loaded = RemoteRuntimeLoaded(identity.ProcessId);
            Trace("Binding " + binding + ": pipe serving=" + serving + ", native runtime loaded=" + loaded + ".");
            if (serving && !loaded)
            {
                // A previously installed provider (for example an older loader setup) already serves this process.
                Ready.TryAdd((identity.ProcessId, started, binding), 0); return;
            }
            Check();
            try { await Task.Run(() => AttachedRuntimeInjection.Inject(identity.ProcessId, started, session.ExecutablePath, runtime, config, prepared.LogPath, OwnRuntime, "IL2CPP runtime", TimeSpan.FromSeconds(40)), cancellation); }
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
            throw new InvalidOperationException("The IL2CPP runtime started but its connection did not become ready. See " + prepared.LogPath);
        }
        finally { gate.Release(); }
    }

    internal static async Task<PreparedIl2CppRuntimeAttach> PrepareAsync(RuntimeBindingCatalog catalog, string targetExe, int pid, long startedTicks,
        string componentsRoot, string cacheRoot, CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        HelperRuntimeValidation.Validate(catalog);
        if (catalog.Runtime != HelperRuntimeKind.UnityIl2Cpp || pid <= 0 || startedTicks <= 0 || !Path.IsPathFullyQualified(targetExe))
            throw new ArgumentException("Invalid IL2CPP attach target.");
        var component = ReadComponent(componentsRoot);
        string folder = Path.Combine(Path.GetFullPath(cacheRoot), pid.ToString(CultureInfo.InvariantCulture) + "-" + startedTicks.ToString(CultureInfo.InvariantCulture), component.Sha256[..16]);
        Directory.CreateDirectory(folder);
        RefuseLinks(folder);
        string runtime = Path.Combine(folder, RuntimeName);
        if (!File.Exists(runtime))
        {
            string staging = runtime + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try { File.Copy(Path.Combine(componentsRoot, RuntimeName), staging); VerifyFile(staging, component); File.Move(staging, runtime); }
            catch (IOException) when (File.Exists(runtime)) { }
            finally { if (File.Exists(staging)) File.Delete(staging); }
        }
        VerifyFile(runtime, component);
        string binding = catalog.BindingId.ToUpperInvariant();
        string catalogPath = Path.Combine(folder, "catalog-" + binding[..16] + ".tsv");
        byte[] catalogBytes = CatalogBytes(catalog);
        if (!File.Exists(catalogPath) || !SHA256.HashData(await File.ReadAllBytesAsync(catalogPath, cancellation)).AsSpan().SequenceEqual(SHA256.HashData(catalogBytes)))
            await AtomicWriteAsync(catalogPath, catalogBytes, cancellation);
        string logPath = Path.Combine(folder, "runtime.log");
        string configPath = Path.Combine(folder, "runtime-" + binding[..16] + ".config");
        string configText = string.Join("\n",
            "pipe=\\\\.\\pipe\\" + HelperRuntimeClient.PipeName(pid, startedTicks),
            "pid=" + pid.ToString(CultureInfo.InvariantCulture),
            "started=" + startedTicks.ToString(CultureInfo.InvariantCulture),
            "catalog=" + ClrRuntimeAttach.PhysicalPath(catalogPath),
            "log=" + Path.Combine(Path.GetDirectoryName(ClrRuntimeAttach.PhysicalPath(catalogPath))!, "runtime.log"),
            "binding=" + binding) + "\n";
        await AtomicWriteAsync(configPath, new UTF8Encoding(false).GetBytes(configText), cancellation);
        return new(folder, runtime, configPath, logPath);
    }

    // A compact, line-based copy of the verified catalog. The game-side runtime
    // indexes it by member ID without a general JSON parser for 100k+ members.
    internal static byte[] CatalogBytes(RuntimeBindingCatalog catalog)
    {
        using var output = new MemoryStream();
        using (var writer = new StreamWriter(output, new UTF8Encoding(false), 1 << 16, leaveOpen: true) { NewLine = "\n" })
        {
            writer.Write(CatalogHeader); writer.Write('\t'); writer.Write(catalog.BindingId.ToUpperInvariant()); writer.Write('\t');
            writer.Write(catalog.Members.Count.ToString(CultureInfo.InvariantCulture)); writer.Write('\n');
            foreach (var member in catalog.Members)
            {
                writer.Write(member.Id.ToUpperInvariant()); writer.Write('\t'); writer.Write(member.Module); writer.Write('\t');
                writer.Write(member.DeclaringType); writer.Write('\t'); writer.Write(member.Name); writer.Write('\t');
                writer.Write(member.Kind == RuntimeMemberKind.Field ? 'F' : 'M'); writer.Write('\t');
                writer.Write(member.IsStatic ? '1' : '0'); writer.Write('\t'); writer.Write(member.IsReadOnly ? '1' : '0'); writer.Write('\t');
                writer.Write(member.ValueType); writer.Write('\t'); writer.Write(member.ParameterTypes.Count.ToString(CultureInfo.InvariantCulture));
                foreach (string parameter in member.ParameterTypes) { writer.Write('\t'); writer.Write(parameter); }
                writer.Write('\n');
            }
        }
        return output.ToArray();
    }

    // Any build of this runtime staged in Trainer Studio's private attach cache.
    private static bool OwnRuntime(string path) => Path.GetFileName(path).Equals(RuntimeName, StringComparison.OrdinalIgnoreCase) &&
        path.StartsWith(Path.GetFullPath(CacheRoot) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    private static bool RemoteRuntimeLoaded(int pid) => AttachedRuntimeInjection.RemoteModuleLoaded(pid, OwnRuntime);

    private static HelperRuntimeProviderFile ReadComponent(string root)
    {
        string manifest = Path.Combine(root, "components.json");
        if (new FileInfo(manifest).Length > 65536) throw new InvalidDataException("IL2CPP attach component manifest exceeds its limit.");
        var components = JsonSerializer.Deserialize<ClrAttachComponentManifest>(File.ReadAllText(manifest), JsonDefaults.Options)
            ?? throw new InvalidDataException("The IL2CPP attach component manifest is empty.");
        if (components.SchemaVersion != 1 || components.Files is not { Count: 1 } || components.Files[0].RelativePath != RuntimeName)
            throw new InvalidDataException("The IL2CPP attach components are incomplete or ambiguous.");
        VerifyFile(Path.Combine(root, RuntimeName), components.Files[0]);
        return components.Files[0];
    }

    private static void VerifyFile(string path, HelperRuntimeProviderFile expected)
    {
        if (!HelperRuntimeValidation.IsHash(expected.Sha256) || expected.Size is < 1 or > ProjectFileStore.MaximumFileBytes) throw new InvalidDataException("Invalid IL2CPP attach file identity.");
        RefuseLinks(path);
        using var file = File.OpenRead(path);
        if (file.Length != expected.Size || !Convert.ToHexString(SHA256.HashData(file)).Equals(expected.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("An IL2CPP attach file changed: " + expected.RelativePath);
    }

    private static void RefuseLinks(string path)
    {
        for (string? current = Path.GetFullPath(path); current is not null; current = Path.GetDirectoryName(current))
            if ((File.Exists(current) || Directory.Exists(current)) && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("IL2CPP attach files cannot traverse filesystem links.");
    }

    private static async Task AtomicWriteAsync(string path, byte[] bytes, CancellationToken cancellation)
    {
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try { await File.WriteAllBytesAsync(temporary, bytes, cancellation); File.Move(temporary, path, true); }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    private static string FindComponents()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            string packaged = Path.Combine(directory.FullName, "helper-runtime", "attach", "UnityIl2Cpp");
            if (File.Exists(Path.Combine(packaged, "components.json"))) return packaged;
            if (File.Exists(Path.Combine(directory.FullName, "TrainerStudio.sln")))
            {
                string development = Path.Combine(directory.FullName, ".cache", "il2cpp-runtime-attach");
                if (File.Exists(Path.Combine(development, "components.json"))) return development;
            }
        }
        throw new FileNotFoundException("This app build does not include the attached IL2CPP runtime. Update Maker or rebuild the portable trainer.");
    }
}
