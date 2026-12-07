using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using TrainerStudio.Core;

namespace TrainerStudio.App.Services;

public sealed record HelperRuntimeSetupInfo(bool Installed, bool CanInstall, string Runtime, string ComponentVersion, string Message, IReadOnlyList<string> Changes);

/// <summary>Explicit runtime installation. Helper generation never calls this service.</summary>
public static class HelperRuntimeSetup
{
    private const string JournalName = ".trainerstudio-helper-runtime.json";
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private sealed record OwnedFile(string RelativePath, string Sha256);
    private sealed record Journal(string ExecutablePath, HelperRuntimeKind Runtime, string BindingId, List<OwnedFile> Files);
    private sealed record InstallFile(string RelativePath, string? Source, byte[]? Contents, string Sha256);

    public static Task<HelperRuntimeSetupInfo> InspectAsync(GameProfile profile, string bindingId, CancellationToken cancellation = default) => Task.Run(() =>
    {
        cancellation.ThrowIfCancellationRequested();
        try
        {
            var catalog = Catalog(profile, bindingId);
            if (catalog.Runtime == HelperRuntimeKind.UnityIl2Cpp) return AttachedIl2Cpp;
            if (catalog.Runtime == HelperRuntimeKind.UnityMono) return AttachedUnityMono;
            string installation = InstallationRoot(profile, catalog.Runtime), journalPath = Path.Combine(installation, JournalName);
            bool installed = File.Exists(journalPath);
            if (installed)
            {
                var journal = ReadJournal(journalPath, profile.ExecutablePath); VerifyOwned(installation, journal);
                installed = journal.BindingId.Equals(bindingId, StringComparison.OrdinalIgnoreCase) && journal.Files.All(file => File.Exists(SafePath(installation, file.RelativePath)));
                if (installed && catalog.Runtime == HelperRuntimeKind.ClrFramework)
                {
                    if (!File.Exists(HelperRuntimeLaunch.RegistrationPath(profile.ExecutablePath))) installed = false;
                    else HelperRuntimeLaunch.Apply(new ProcessStartInfo(profile.ExecutablePath), profile.ExecutablePath);
                }
            }
            bool running = IsRunning(profile.ExecutablePath);
            string version = catalog.Runtime == HelperRuntimeKind.ClrFramework ? "Terraria / .NET Framework (32-bit)" : "Barotrauma " + (catalog.Modules.Any(module => module.Sha256 == HelperRuntimeValidation.Barotrauma135AssemblySha256) ? "1.13.5.0" : "1.13.4.0");
            return new HelperRuntimeSetupInfo(installed, !running, catalog.Runtime.ToString(), version,
                catalog.Runtime == HelperRuntimeKind.ClrFramework
                    ? "Launch Terraria normally through Steam, then attach. Collections, object references, supported value types, methods and hooks load the bundled runtime on first use." +
                        (installed ? " A legacy startup component is installed and still applies to launches from Maker or Launcher." : "") +
                        (running ? " Close the game only to change the legacy startup installation." : "")
                : running ? "Close the game before installing or removing its helper runtime." : installed ? "Runtime files are installed. Restart the game, attach, then run an inspection to verify the connection." :
                "Install the helper runtime separately, then start the game and attach to test your code.",
                catalog.Runtime == HelperRuntimeKind.ClrFramework
                    ? new[] { "Automatic attachment verifies Terraria, the helper's matching runtime snapshot and the exact game build its bindings were generated or refreshed for, then stages runtime files in Trainer Studio's private data folder.", "Numeric and Boolean fields on supported static-root paths use direct process access. Fields on objects returned by a method or collection run on the game thread.", "Optional legacy startup installation adds the helper bootstrap beside Terraria.exe and stores runtime files in TrainerStudio.HelperRuntime/ClrFramework. It loads only for launches from Maker or Launcher.", "Legacy setup preserves the original executable, configuration, launch path and working directory, and records hashes of its own files for removal." }
                : new[] { "Install the exact-build bridge in Trainer Studio's local data folder.", "Append its startup hook only when this game is launched through Maker or Launcher.", "Keep the current game launch path and existing Barotrauma Extended controls." });
        }
        catch (Exception error) when (error is IOException or ArgumentException or InvalidOperationException or UnauthorizedAccessException)
        { return new HelperRuntimeSetupInfo(false, false, "Unavailable", "", error.GetBaseException().Message, []); }
    }, cancellation);

    // IL2CPP helpers need no game-folder setup: the worker loads the native runtime into the
    // running game on first use. Existing loader files are neither required nor changed.
    private static readonly HelperRuntimeSetupInfo AttachedIl2Cpp = new(true, false, nameof(HelperRuntimeKind.UnityIl2Cpp), "Attached native IL2CPP runtime",
        "No setup is needed. Start the game normally, attach, then run a control: Trainer Studio loads its native IL2CPP runtime into the running game on first use. Nothing is installed in the game folder and BepInEx is not used.",
        ["Automatic attachment verifies the exact game build and the helper's binding catalog, then stages the runtime in Trainer Studio's private data folder.",
         "Supported fields, methods, collections and small value structs run on the game's main thread. No game files, loader or BepInEx are added.",
         "The runtime stays loaded until the game exits. Restart the game to unload it."]);

    // Unity Mono helpers also load Trainer Studio's own runtime into the running game on first use,
    // through the game's Mono runtime. No mod loader is installed, required or changed.
    private static readonly HelperRuntimeSetupInfo AttachedUnityMono = new(true, false, nameof(HelperRuntimeKind.UnityMono), "Attached Mono runtime",
        "No setup is needed. Start the game normally, attach, then run a control: Trainer Studio loads its own Mono runtime into the running game on first use. Nothing is installed in the game folder and no mod loader such as BepInEx is used.",
        ["Automatic attachment verifies the exact game build and the helper's binding catalog, then stages the runtime in Trainer Studio's private data folder.",
         "Supported fields, methods, collections and small value structs run on the game's main thread. No game files or loader are added, and an existing mod loader is left alone.",
         "The runtime stays loaded until the game exits. Restart the game to unload it."]);

    public static async Task<HelperRuntimeSetupInfo> InstallAsync(GameProfile profile, string bindingId, CancellationToken cancellation = default)
    {
        await Gate.WaitAsync(cancellation);
        try
        {
            var runtime = Catalog(profile, bindingId).Runtime;
            if (runtime == HelperRuntimeKind.UnityIl2Cpp) return AttachedIl2Cpp;
            if (runtime == HelperRuntimeKind.UnityMono) return AttachedUnityMono;
            RequireStopped(profile.ExecutablePath);
            var catalog = Catalog(profile, bindingId);
            string installation = InstallationRoot(profile, catalog.Runtime), journalPath = Path.Combine(installation, JournalName);
            Journal? previous = File.Exists(journalPath) ? ReadJournal(journalPath, profile.ExecutablePath) : null;
            if (previous is not null)
            {
                if (previous.Runtime != catalog.Runtime) throw new InvalidOperationException("A different helper runtime is already installed for this game. Remove it before changing runtime families.");
                VerifyOwned(installation, previous);
            }
            var files = new List<InstallFile>();
            string provider, pluginPrefix;
            if (catalog.Runtime == HelperRuntimeKind.Barotrauma) { provider = "Barotrauma"; pluginPrefix = ""; }
            else if (catalog.Runtime == HelperRuntimeKind.ClrFramework)
            {
                HelperRuntimeLaunch.VerifyClrFrameworkTarget(profile.ExecutablePath);
                provider = "ClrFramework"; pluginPrefix = HelperRuntimeLaunch.ClrFrameworkDirectory + "/";
            }
            else throw new NotSupportedException("This helper runtime needs no installation.");
            var providerErrors = HelperRuntimeProviderStore.ValidateSelection(profile);
            if (providerErrors.Count != 0) throw new InvalidDataException(string.Join("\n", providerErrors));
            var providerFiles = HelperRuntimeProviderStore.Resolve(ProjectFileStore.CreateContext(profile, selectedOnly: true, strict: true), bindingId, provider);
            if (providerFiles is not null)
                foreach (var file in providerFiles) AddFile(files, file.StoredPath, Destination(Path.GetFileName(file.RelativePath)));
            else
            {
                // Old developer fixtures predate portable snapshots. Packaged apps
                // must regenerate those helpers instead of silently changing bridges.
                _ = DevelopmentRoot();
                if (profile.Files.Any(HelperRuntimeProviderStore.IsProviderAsset))
                    throw new InvalidDataException("Select this helper's matching runtime bridge files before setup.");
                string providerRoot = ProviderPath(provider);
                foreach (string name in HelperRuntimeProviderStore.RequiredFiles(provider))
                    AddFile(files, Path.Combine(providerRoot, name), Destination(name));
            }
            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(catalog, JsonDefaults.Options);
            files.Add(new(pluginPrefix + "bindings/" + bindingId + ".runtime.json", null, bytes, Hash(bytes)));
            // A changed build replaces the old binding catalog while old client
            // artifacts remain immutable in the project/publication library.
            var obsolete = previous?.Files.Where(file => file.RelativePath.EndsWith(".runtime.json", StringComparison.OrdinalIgnoreCase) &&
                !files.Any(next => next.RelativePath.Equals(file.RelativePath, StringComparison.OrdinalIgnoreCase))).ToArray() ?? [];
            var priorByPath = previous?.Files.ToDictionary(file => file.RelativePath, StringComparer.OrdinalIgnoreCase) ?? [];
            var newFiles = new List<InstallFile>();
            foreach (var file in files)
            {
                string target = SafePath(installation, file.RelativePath);
                if (File.Exists(target))
                {
                    string hash = HashFile(target);
                    if (hash == file.Sha256) continue;
                    if (!priorByPath.TryGetValue(file.RelativePath, out var owned) || hash != owned.Sha256)
                        throw new InvalidOperationException("Runtime setup would overwrite an existing file: " + file.RelativePath + ". The file was preserved.");
                }
                newFiles.Add(file);
            }
            RequireStopped(profile.ExecutablePath); cancellation.ThrowIfCancellationRequested();
            Directory.CreateDirectory(installation);
            var ownedFiles = previous?.Files.Where(file => !obsolete.Contains(file)).ToDictionary(file => file.RelativePath, StringComparer.OrdinalIgnoreCase) ?? [];
            foreach (var file in newFiles) ownedFiles[file.RelativePath] = new(file.RelativePath, file.Sha256);
            // Journal before file creation; a crash leaves an inspectable record.
            var nextJournal = new Journal(Path.GetFullPath(profile.ExecutablePath), catalog.Runtime, bindingId, ownedFiles.Values.ToList());
            var rollback = new Dictionary<string, byte[]?>();
            byte[]? oldJournal = File.Exists(journalPath) ? await File.ReadAllBytesAsync(journalPath, cancellation) : null;
            try
            {
                await AtomicWriteAsync(journalPath, JsonSerializer.SerializeToUtf8Bytes(nextJournal, JsonDefaults.Options), cancellation);
                foreach (var file in newFiles)
                {
                    cancellation.ThrowIfCancellationRequested(); string target = SafePath(installation, file.RelativePath);
                    rollback[target] = File.Exists(target) ? await File.ReadAllBytesAsync(target, cancellation) : null;
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    byte[] content = file.Contents ?? await File.ReadAllBytesAsync(file.Source!, cancellation);
                    if (Hash(content) != file.Sha256) throw new IOException("A runtime component changed during installation.");
                    await AtomicWriteAsync(target, content, cancellation);
                }
                foreach (var file in obsolete)
                {
                    string target = SafePath(installation, file.RelativePath);
                    // Missing owned files are repairable. An already-removed old
                    // binding must not prevent installation of its replacement.
                    if (!File.Exists(target)) continue;
                    rollback[target] = await File.ReadAllBytesAsync(target, cancellation); File.Delete(target);
                }
                var registration = new HelperRuntimeRegistration { ExecutablePath = Path.GetFullPath(profile.ExecutablePath), Runtime = catalog.Runtime, BindingId = bindingId, InstallationRoot = installation };
                if (catalog.Runtime == HelperRuntimeKind.Barotrauma)
                { registration.BootstrapPath = Path.Combine(installation, "TrainerStudio.HelperRuntime.Barotrauma.dll"); registration.BootstrapSha256 = HashFile(registration.BootstrapPath); }
                if (catalog.Runtime == HelperRuntimeKind.ClrFramework)
                {
                    registration.BootstrapPath = Path.Combine(installation, HelperRuntimeLaunch.ClrFrameworkBootstrap); registration.BootstrapSha256 = HashFile(registration.BootstrapPath);
                    registration.Files = files.Select(file => new HelperRuntimeProviderFile(file.RelativePath, file.Sha256, new FileInfo(SafePath(installation, file.RelativePath)).Length)).ToArray();
                }
                await AtomicWriteAsync(HelperRuntimeLaunch.RegistrationPath(profile.ExecutablePath), JsonSerializer.SerializeToUtf8Bytes(registration, JsonDefaults.Options), cancellation);
            }
            catch
            {
                foreach (var entry in rollback.Reverse())
                {
                    if (entry.Value is null) File.Delete(entry.Key); else await AtomicWriteAsync(entry.Key, entry.Value, CancellationToken.None);
                }
                if (oldJournal is null) File.Delete(journalPath); else await AtomicWriteAsync(journalPath, oldJournal, CancellationToken.None);
                throw;
            }
            return await InspectAsync(profile, bindingId, cancellation);
            string Destination(string name) => catalog.Runtime == HelperRuntimeKind.ClrFramework && name == HelperRuntimeLaunch.ClrFrameworkBootstrap ? name : pluginPrefix + name;
        }
        finally { Gate.Release(); }
    }

    public static async Task<OperationResult> RemoveAsync(GameProfile profile, CancellationToken cancellation = default)
    {
        await Gate.WaitAsync(cancellation);
        try
        {
            RequireStopped(profile.ExecutablePath);
            string registrationPath = HelperRuntimeLaunch.RegistrationPath(profile.ExecutablePath);
            if (!File.Exists(registrationPath)) return new(false, "No helper runtime setup is recorded for this game.");
            var registration = JsonSerializer.Deserialize<HelperRuntimeRegistration>(await File.ReadAllTextAsync(registrationPath, cancellation), JsonDefaults.Options) ?? throw new InvalidDataException("Invalid runtime registration.");
            if (!registration.ExecutablePath.Equals(Path.GetFullPath(profile.ExecutablePath), StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("The runtime registration belongs to another executable.");
            string root = InstallationRoot(profile, registration.Runtime);
            if (!root.Equals(Path.GetFullPath(registration.InstallationRoot), StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("The runtime installation root changed.");
            string journalPath = Path.Combine(root, JournalName); var journal = ReadJournal(journalPath, profile.ExecutablePath); VerifyOwned(root, journal);
            cancellation.ThrowIfCancellationRequested(); RequireStopped(profile.ExecutablePath);
            foreach (var file in journal.Files) File.Delete(SafePath(root, file.RelativePath));
            foreach (var directory in journal.Files.Select(file => Path.GetDirectoryName(SafePath(root, file.RelativePath))!).Distinct(StringComparer.OrdinalIgnoreCase).OrderByDescending(path => path.Length))
            {
                string? current = directory;
                while (current is not null && !current.Equals(root, StringComparison.OrdinalIgnoreCase) && Directory.Exists(current) && !Directory.EnumerateFileSystemEntries(current).Any())
                { Directory.Delete(current, recursive: false); current = Path.GetDirectoryName(current); }
            }
            File.Delete(journalPath); File.Delete(registrationPath);
            return new(true, "Removed unchanged files owned by Trainer Studio's runtime setup. Other loader files and configuration were preserved.");
        }
        finally { Gate.Release(); }
    }

    private static RuntimeBindingCatalog Catalog(GameProfile profile, string bindingId)
    {
        if (!HelperRuntimeValidation.IsHash(bindingId)) throw new ArgumentException("Generate this project's helper before runtime setup.");
        var catalog = HelperRuntimeCatalogStore.LoadBinding(ProjectFileStore.CreateContext(profile), bindingId);
        HelperRuntimeCatalogStore.VerifyTarget(catalog, profile.ExecutablePath);
        if (catalog.Runtime == HelperRuntimeKind.ClrFramework) HelperRuntimeLaunch.VerifyClrFrameworkTarget(profile.ExecutablePath);
        return catalog;
    }
    private static string InstallationRoot(GameProfile profile, HelperRuntimeKind runtime) => runtime == HelperRuntimeKind.Barotrauma
        ? Path.Combine(TrainerDataPaths.Root, "helper-runtime", "installed", Path.GetFileNameWithoutExtension(HelperRuntimeLaunch.RegistrationPath(profile.ExecutablePath)))
        : Path.GetDirectoryName(Path.GetFullPath(profile.ExecutablePath))!;
    private static bool IsRunning(string executable) => ProcessCatalog.Read().Any(process => process.ExecutablePath.Equals(Path.GetFullPath(executable), StringComparison.OrdinalIgnoreCase));
    private static void RequireStopped(string executable) { if (IsRunning(executable)) throw new InvalidOperationException("Close the game before changing its helper runtime setup."); }
    private static Journal ReadJournal(string path, string executable)
    {
        var journal = JsonSerializer.Deserialize<Journal>(File.ReadAllText(path), JsonDefaults.Options) ?? throw new InvalidDataException("The helper runtime setup journal is unreadable.");
        if (journal.ExecutablePath != Path.GetFullPath(executable) || journal.Files is null || journal.Files.Count > 4096 || journal.Files.Select(file => file.RelativePath).Distinct(StringComparer.OrdinalIgnoreCase).Count() != journal.Files.Count ||
            journal.Files.Any(file => !HelperRuntimeValidation.RelativePath(file.RelativePath) || !HelperRuntimeValidation.IsHash(file.Sha256))) throw new InvalidDataException("Invalid helper runtime setup journal.");
        return journal;
    }
    private static void VerifyOwned(string root, Journal journal)
    {
        foreach (var file in journal.Files)
        {
            string path = SafePath(root, file.RelativePath);
            if (File.Exists(path) && HashFile(path) != file.Sha256) throw new InvalidOperationException("A setup-owned file changed: " + file.RelativePath + ". Preserve your edits before removing or updating setup.");
        }
    }
    private static string SafePath(string root, string relative) => AdapterAssetStore.AssetPath(Path.GetFullPath(root), relative);
    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
    private static string HashFile(string path) { using var file = File.OpenRead(path); return Convert.ToHexString(SHA256.HashData(file)); }
    private static void AddFile(List<InstallFile> files, string source, string relative) => files.Add(new(relative, source, null, HashFile(source)));
    private static async Task AtomicWriteAsync(string path, byte[] bytes, CancellationToken cancellation)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!); string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try { await File.WriteAllBytesAsync(temporary, bytes, cancellation); File.Move(temporary, path, true); }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
    private static string DevelopmentRoot()
    {
        for (string? current = AppContext.BaseDirectory; current is not null; current = Path.GetDirectoryName(current))
            if (File.Exists(Path.Combine(current, "TrainerStudio.sln"))) return current;
        throw new FileNotFoundException("The helper runtime components were not included in this portable app build.");
    }
    private static string ProviderPath(string provider)
    {
        string packaged = Path.Combine(AppContext.BaseDirectory, "helper-runtime/providers", provider);
        if (Directory.Exists(packaged)) return packaged;
        string framework = provider == "ClrFramework" ? "net48" : "net8.0";
        foreach (string configuration in new[] { "Release", "Debug" })
        {
            string path = Path.Combine(DevelopmentRoot(), "trainers/HelperRuntime", provider, "bin", configuration, framework);
            if (File.Exists(Path.Combine(path, "TrainerStudio.HelperRuntime." + provider + ".dll"))) return path;
        }
        throw new FileNotFoundException("Build the helper runtime providers before installing them.");
    }
}
