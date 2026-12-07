using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using dnlib.DotNet;
using dnlib.DotNet.Emit;
using TrainerStudio.Core;

namespace TrainerStudio.DebugWorker;

/// <summary>Optional, reversible preparation. It never overwrites an existing mod loader or game file.</summary>
internal static class UnityDoorstopPreparation
{
    private const string PackageUrl = "https://github.com/NeighTools/UnityDoorstop/releases/download/v4.6.0/doorstop_win_release_4.6.0.zip";
    private const string PackageSha256 = "D423E73E4A92CB168565AC53031F04082DAA17133057E53C24343D580C260B25";
    private const string ManifestName = ".trainerstudio-unity-preparation.json";
    private static readonly string[] OwnedNames = ["winhttp.dll", "doorstop_config.ini", "TrainerStudio.UnityBootstrap.dll", "TrainerStudio.Doorstop.LICENSE", "TrainerStudio.Doorstop.NOTICE.txt"];

    public static UnityPreparationInfo Inspect(string executablePath)
    {
        var exe = Path.GetFullPath(executablePath);
        if (!File.Exists(exe)) throw new FileNotFoundException("Target executable was not found.", exe);
        var directory = Path.GetDirectoryName(exe)!;
        var player = Path.Combine(directory, "UnityPlayer.dll");
        var data = Path.Combine(directory, Path.GetFileNameWithoutExtension(exe) + "_Data");
        var version = FileVersionInfo.GetVersionInfo(File.Exists(player) ? player : exe).FileVersion ?? "";
        Machine machine;
        using (var pe = new PEReader(File.OpenRead(exe)))
            machine = pe.PEHeaders.CoffHeader.Machine;
        string architecture = machine switch { Machine.Amd64 => "x64", Machine.I386 => "x86", _ => "unsupported" };
        string? mono = RuntimeSelector.FindUnityMonoRuntime(directory, data, machine);
        bool prepared = File.Exists(Path.Combine(directory, ManifestName));
        string message = prepared ? "Trainer Studio preparation is recorded; restore it before changing versions."
            : File.Exists(Path.Combine(directory, "GameAssembly.dll")) ? "IL2CPP game code requires a native debugger; Mono preparation is not applicable."
            : mono == null ? "A supported Unity Mono runtime layout was not found."
            : architecture == "unsupported" ? "Only Windows x86 and x64 Unity Mono players are supported."
            : string.IsNullOrWhiteSpace(version) ? "Unity player version could not be identified."
            : OwnedNames.Any(name => File.Exists(Path.Combine(directory, name))) ? "An existing proxy, Doorstop configuration or bootstrap conflicts with preparation. Keep the existing mod loader intact."
            : "Preparation is available for this detected version. Successful Mono debugging must still be verified with this game and runtime build.";
        bool canPrepare = !prepared && mono != null && architecture != "unsupported" && !string.IsNullOrWhiteSpace(version)
            && !File.Exists(Path.Combine(directory, "GameAssembly.dll")) && !OwnedNames.Any(name => File.Exists(Path.Combine(directory, name)));
        return new(exe, version, architecture, mono, prepared, canPrepare, message);
    }

    public static async Task<OperationResult> PrepareAsync(UnityPrepareRequest request)
    {
        var info = Inspect(request.ExecutablePath);
        if (!info.CanPrepare) throw new InvalidOperationException(info.Message);
        if (!string.Equals(info.UnityVersion, request.ExpectedUnityVersion, StringComparison.Ordinal))
            throw new InvalidOperationException($"Unity version changed or was not confirmed: detected '{info.UnityVersion}'. Inspect this installation again before preparing it.");
        if (request.Port is < 1024 or > 65535) throw new ArgumentOutOfRangeException(nameof(request.Port), "Choose a debugger port between 1024 and 65535.");
        EnsureNotRunning(info.ExecutablePath);
        string packagePath = request.PackageZipPath;
        if (string.IsNullOrWhiteSpace(packagePath))
        {
            var cache = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TrainerStudio", "Components");
            Directory.CreateDirectory(cache);
            packagePath = Path.Combine(cache, "doorstop_win_release_4.6.0.zip");
            if (!File.Exists(packagePath) || FileHash(packagePath) != PackageSha256)
            {
                using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
                var bytes = await http.GetByteArrayAsync(PackageUrl).ConfigureAwait(false);
                if (Convert.ToHexString(SHA256.HashData(bytes)) != PackageSha256) throw new InvalidDataException("The official Doorstop package failed its pinned SHA-256 check.");
                await File.WriteAllBytesAsync(packagePath, bytes).ConfigureAwait(false);
            }
        }
        if (FileHash(packagePath) != PackageSha256) throw new InvalidDataException("Select the unmodified official Doorstop 4.6.0 Windows release ZIP.");

        using var archive = ZipFile.OpenRead(packagePath);
        byte[] ReadEntry(string name)
        {
            var entry = archive.GetEntry(name) ?? throw new InvalidDataException("Missing package entry: " + name);
            using var input = entry.Open(); using var result = new MemoryStream(); input.CopyTo(result); return result.ToArray();
        }
        var config = $"[General]\nenabled=true\ntarget_assembly=TrainerStudio.UnityBootstrap.dll\nredirect_output_log=false\nignore_disable_switch=false\n\n[UnityMono]\ndll_search_path_override=\ndebug_enabled=true\ndebug_address=127.0.0.1:{request.Port}\ndebug_suspend={request.WaitForDebugger.ToString().ToLowerInvariant()}\n\n[Il2Cpp]\ncoreclr_path=\ncorlib_dir=\n";
        var notice = "Unity Doorstop 4.6.0 is a separate, replaceable LGPL-2.1 component.\n"
            + "Copyright and full license: TrainerStudio.Doorstop.LICENSE\n"
            + "Corresponding source: https://github.com/NeighTools/UnityDoorstop/tree/v4.6.0\n"
            + "Source archive: https://github.com/NeighTools/UnityDoorstop/archive/refs/tags/v4.6.0.zip\n"
            + "No Doorstop source is linked into the Trainer Studio application.\n"
            + "This installation can be restored from Trainer Studio. Keep the license with redistributed components.\n";
        var files = new Dictionary<string, byte[]>
        {
            ["winhttp.dll"] = ReadEntry(info.Architecture + "/winhttp.dll"),
            ["doorstop_config.ini"] = Encoding.UTF8.GetBytes(config),
            ["TrainerStudio.UnityBootstrap.dll"] = BuildEmptyBootstrap(),
            ["TrainerStudio.Doorstop.LICENSE"] = ReadEntry("LICENSE"),
            ["TrainerStudio.Doorstop.NOTICE.txt"] = Encoding.UTF8.GetBytes(notice)
        };
        var folder = Path.GetDirectoryName(info.ExecutablePath)!;
        var manifestPath = Path.Combine(folder, ManifestName);
        // Journal is written before components; restore can recover a partial installation after a crash.
        var manifest = new PreparationManifest(info.ExecutablePath, info.UnityVersion, FileHash(info.MonoRuntimePath!), "4.6.0",
            files.Select(pair => new PreparedFile(pair.Key, Convert.ToHexString(SHA256.HashData(pair.Value)))).ToArray());
        EnsureNotRunning(info.ExecutablePath);
        using (var output = new FileStream(manifestPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            await JsonSerializer.SerializeAsync(output, manifest, JsonDefaults.Options).ConfigureAwait(false);
            output.Flush(true);
        }
        var written = new List<string>();
        try
        {
            foreach (var file in files)
            {
                var target = Path.Combine(folder, file.Key);
                using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                await output.WriteAsync(file.Value).ConfigureAwait(false);
                output.Flush(true); written.Add(target);
            }
        }
        catch
        {
            foreach (var path in written)
            {
                var expected = manifest.Files.Single(f => f.Name == Path.GetFileName(path));
                if (File.Exists(path) && FileHash(path) == expected.Sha256) File.Delete(path);
            }
            // Retain the journal if any partial file remains; restoration will not remove changed files.
            if (!OwnedNames.Any(name => File.Exists(Path.Combine(folder, name)))) File.Delete(manifestPath);
            throw;
        }
        return new(true, $"Prepared Unity {info.UnityVersion} {info.Architecture} with Doorstop 4.6.0. Launch the game and attach to 127.0.0.1:{request.Port}. Runtime compatibility remains game-specific.");
    }

    public static OperationResult Restore(string executablePath)
    {
        var exe = Path.GetFullPath(executablePath);
        EnsureNotRunning(exe);
        var directory = Path.GetDirectoryName(exe)!;
        var manifestPath = Path.Combine(directory, ManifestName);
        if (!File.Exists(manifestPath)) return new(false, "No Trainer Studio Unity preparation is recorded.");
        var manifest = JsonSerializer.Deserialize<PreparationManifest>(File.ReadAllText(manifestPath), JsonDefaults.Options)
            ?? throw new InvalidDataException("The preparation manifest is unreadable.");
        if (!string.Equals(manifest.ExecutablePath, exe, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("The preparation record belongs to a different executable.");
        foreach (var file in manifest.Files)
        {
            if (!OwnedNames.Contains(file.Name, StringComparer.Ordinal)) throw new InvalidDataException("The preparation record contains an unexpected filename.");
            var path = Path.Combine(directory, file.Name);
            if (File.Exists(path) && FileHash(path) != file.Sha256) throw new InvalidOperationException($"'{file.Name}' changed after preparation. Preserve or move your edits before restoring; no files were removed.");
        }
        foreach (var file in manifest.Files)
        {
            var path = Path.Combine(directory, file.Name);
            if (File.Exists(path)) File.Delete(path);
        }
        File.Delete(manifestPath);
        return new(true, "Removed the unchanged Trainer Studio preparation files. Original game files were never replaced.");
    }

    private static void EnsureNotRunning(string exe)
    {
        foreach (var process in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(exe)))
        {
            using (process)
            {
                string? path;
                try { path = process.MainModule?.FileName; }
                catch (System.ComponentModel.Win32Exception) { throw new InvalidOperationException("Close the target game before changing its Mono preparation."); }
                if (string.Equals(path, exe, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Close the target game before changing its Mono preparation.");
            }
        }
    }

    private static string FileHash(string path) { using var file = File.OpenRead(path); return Convert.ToHexString(SHA256.HashData(file)); }

    private static byte[] BuildEmptyBootstrap()
    {
        // A no-op .NET 2.0-compatible entrypoint supports both legacy and current Unity Mono profiles.
        var core = new AssemblyRefUser(new AssemblyNameInfo("mscorlib, Version=2.0.0.0, Culture=neutral, PublicKeyToken=b77a5c561934e089"));
        using var module = new ModuleDefUser("TrainerStudio.UnityBootstrap.dll", Guid.NewGuid(), core) { Kind = ModuleKind.Dll, RuntimeVersion = "v2.0.50727" };
        var assembly = new AssemblyDefUser("TrainerStudio.UnityBootstrap", new Version(1, 0, 0, 0)); assembly.Modules.Add(module);
        var type = new TypeDefUser("Doorstop", "Entrypoint", new TypeRefUser(module, "System", "Object", core)) { Attributes = TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed };
        module.Types.Add(type);
        var method = new MethodDefUser("Start", MethodSig.CreateStatic(module.CorLibTypes.Void), MethodImplAttributes.IL | MethodImplAttributes.Managed, MethodAttributes.Public | MethodAttributes.Static) { Body = new CilBody() };
        method.Body.Instructions.Add(OpCodes.Ret.ToInstruction()); type.Methods.Add(method);
        using var bytes = new MemoryStream(); module.Write(bytes); return bytes.ToArray();
    }

    private sealed record PreparationManifest(string ExecutablePath, string UnityVersion, string MonoRuntimeSha256, string DoorstopVersion, PreparedFile[] Files);
    private sealed record PreparedFile(string Name, string Sha256);
}
