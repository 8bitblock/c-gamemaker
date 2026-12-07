using System.Collections.Concurrent;
using System.IO;
using System.Security.Cryptography;
using System.Reflection.PortableExecutable;
using System.Text;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Scripting;
using Microsoft.CodeAnalysis.Scripting;
using TrainerStudio.Core;
using TrainerStudio.Scripting;

namespace TrainerStudio.App.Services;

public sealed record HelperGenerationProgress(Guid ProjectId, string Stage, string Message);
public sealed record HelperInputFile(string Path, string Sha256);
public sealed record GameHelperManifest
{
    public int SchemaVersion { get; init; } = 1;
    public string Generator { get; init; } = "roslyn-csharp";
    public string GeneratorVersion { get; init; } = "";
    public bool ReadableNames { get; init; }
    public long EmitterDurationMs { get; init; }
    public Guid ProjectId { get; init; }
    public string ArtifactId { get; init; } = "";
    public string InputHash { get; init; } = "";
    public string Directory { get; init; } = "";
    public string DllPath { get; init; } = "";
    public string Example { get; init; } = "";
    public Guid StarterId { get; init; }
    public string StarterFingerprint { get; init; } = "";
    public int PlayerValues { get; init; }
    public int RootValues { get; init; }
    public int MethodCount { get; init; }
    public int CollectionCount { get; init; }
    public string PlayerPath { get; init; } = "";
    public string Runtime { get; init; } = "Clr";
    public string BindingId { get; init; } = "";
    public string InteropDirectory { get; init; } = "";
    public string RuntimeCatalogPath { get; init; } = "";
    public string AccessInstructions { get; init; } = "";
    public int NativeProviderVersion { get; init; }
    public string? ProjectEngine { get; init; }
    public int ProjectResourceCount { get; init; }
    public IReadOnlyList<string> Notes { get; init; } = [];
    public string PdbPath { get; init; } = "";
    public IReadOnlyList<HelperInputFile> Inputs { get; init; } = [];
    public IReadOnlyList<HelperInputFile> Outputs { get; init; } = [];
}
public sealed record PreparedGameHelper(GameProfile Profile, TrainerControl Starter, GameHelperManifest Manifest,
    bool Reused, ScriptCompileResult Compilation, int CaretPosition);

/// <summary>Offline authoring transaction shared by both Makers. The caller commits the returned project before the cache pointer.</summary>
public static class OneClickHelperService
{
    private const string GeneratorVersion = "one-click-16";
    public const int HitmanProviderVersion = 2;
    public const int HunterProviderVersion = 2;
    public const int EnfusionProviderVersion = 3;
    public const int GeneralNativeProviderVersion = 5;

    private static int NativeProviderVersionFor(string runtime) => runtime switch
    {
        "HitmanGlacier" => HitmanProviderVersion,
        "TheHunterApex" => HunterProviderVersion,
        "ArmaReforgerEnfusion" => EnfusionProviderVersion,
        "Native" => GeneralNativeProviderVersion,
        _ => 0
    };
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Gates = new(StringComparer.OrdinalIgnoreCase);

    public static Task<PreparedGameHelper> PrepareAsync(GameProfile profile, string dataRoot,
        Action<HelperGenerationProgress>? progress = null, CancellationToken cancellation = default) =>
        PrepareAsync(profile, dataRoot, progress, cancellation, null);

    public static async Task<PreparedGameHelper> PrepareAsync(GameProfile profile, string dataRoot,
        Action<HelperGenerationProgress>? progress, CancellationToken cancellation, Guid? protectedControlId, bool readableNames = false)
    {
        ArgumentNullException.ThrowIfNull(profile);
        string root = Path.GetFullPath(dataRoot);
        var gate = Gates.GetOrAdd(root + "|" + profile.Id, _ => new(1, 1));
        await gate.WaitAsync(cancellation);
        try
        {
            var copy = JsonSerializer.Deserialize<GameProfile>(JsonSerializer.Serialize(profile, JsonDefaults.Options), JsonDefaults.Options)!;
            Report("detect", "Identifying the game and checking helper inputs…");
            var detected = InspectRuntime(copy.ExecutablePath, cancellation);
            string runtime = detected.Runtime;
            bool useReadableNames = readableNames && !RustHelperEmitter.Enabled && !NativeGameHelperPreparation.IsNativeRuntime(runtime);
            var inputs = await FingerprintInputsAsync(copy.ExecutablePath, detected, cancellation);
            async Task<EngineProjectCatalog?> ReadProject() => runtime == "Native"
                ? await Task.Run(() => EngineProjectDiscovery.Read(copy, cancellation), cancellation)
                : null;
            var projectCatalog = await ReadProject();
            static string ProjectHash(EngineProjectCatalog? catalog) => catalog is null ? "" :
                Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(catalog, JsonDefaults.Options)));
            string projectHash = ProjectHash(projectCatalog);
            string generatorIdentity = RustHelperEmitter.Enabled ? RustHelperEmitter.Version : GeneratorVersion;
            string inputHash = Hash(GeneratorVersion + "\n" + RustHelperEmitter.Generator + "\n" + generatorIdentity + "\n" + copy.DisplayName + "\n" + runtime + "\n" +
                (useReadableNames ? "readable-names\n" : "") +
                (runtime == "Native" ? projectHash + "\n" + JsonSerializer.Serialize(copy.Helpers, JsonDefaults.Options) + "\n" : "") +
                string.Join('\n', inputs.Select(file => file.Path + "|" + file.Sha256)));
            var (previous, currentProvider) = await ReadManifestAsync(copy.Id, root, allowOlderProvider: true, cancellation);
            bool reused = currentProvider && previous?.InputHash == inputHash && Directory.Exists(previous.Directory) &&
                File.Exists(Path.Combine(previous.Directory, Path.GetFileName(previous.DllPath)));
            GameHelperManifest manifest;
            if (reused)
            {
                Report("reuse", "Reusing the verified helper for this game build…");
                manifest = previous!;
                // Importing is idempotent and also restores assets in a project copied from an older library.
                var registered = await HelperArtifactStore.RegisterAsync(copy, manifest.Directory,
                    Path.Combine(manifest.Directory, Path.GetFileName(manifest.DllPath)), root, cancellation);
                manifest = manifest with { DllPath = registered.DllPath };
            }
            else
            {
                Report("discover", "Reading game fields and types…");
                GameHelperPlan plan;
                string interopDirectory = "";
                if (NativeGameHelperPreparation.IsNativeRuntime(runtime))
                {
                    Report("discover", projectCatalog is not null ? $"Preparing {projectCatalog.Engine} resources and native symbols…" :
                        runtime == "Native" ? "Inspecting native symbols and preparing saved memory recipes…" : "Reading the native game's verified helper mappings…");
                    plan = runtime == "Native"
                        ? await GeneralNativeHelperGenerator.PlanAsync(copy, cancellation, detected.ExecutableHash, projectCatalog)
                        : await NativeGameHelperPreparation.PlanAsync(copy, runtime, cancellation, detected.ExecutableHash);
                }
                else if (runtime == "UnityIl2Cpp")
                {
                    var bindings = await Il2CppBindingGenerator.BuildAsync(copy, root, message => Report("interop", message), cancellation);
                    plan = RuntimeHelperGenerator.Plan(bindings.Catalog, copy.DisplayName, copy.ExecutablePath, HelperRuntimeKind.UnityIl2Cpp,
                        bindings.Inputs, bindings.InteropCatalog, cancellation, readableNames: useReadableNames);
                    interopDirectory = bindings.InteropDirectory;
                }
                else
                {
                    // Unity Mono always uses the runtime catalog, which needs no automatic static field paths.
                    var catalog = await ManagedGameDiscovery.DiscoverAsync(copy.ExecutablePath, cancellation, new() { PlanFieldPaths = runtime != "UnityMono" });
                    bool barotrauma = catalog.Assemblies.Any(assembly => assembly.Module.Equals("Barotrauma.dll", StringComparison.OrdinalIgnoreCase)) &&
                        inputs.Any(file => Path.GetFileName(file.Path).Equals("Barotrauma.dll", StringComparison.OrdinalIgnoreCase) && HelperRuntimeValidation.IsSupportedBarotraumaAssembly(file.Sha256));
                    bool frameworkProvider = IsFrameworkProviderTarget(copy.ExecutablePath, inputs);
                    if (runtime == "UnityMono" || barotrauma || frameworkProvider)
                    {
                        string gameRoot = Path.GetDirectoryName(Path.GetFullPath(copy.ExecutablePath))!;
                        var usedInputs = catalog.Assemblies.Select(assembly => assembly.Path).Append(copy.ExecutablePath)
                            .Concat(inputs.Where(file => Path.GetFileName(file.Path).Equals("UnityPlayer.dll", StringComparison.OrdinalIgnoreCase)).Select(file => file.Path))
                            .ToHashSet(StringComparer.OrdinalIgnoreCase);
                        var modules = inputs.Where(input => usedInputs.Contains(input.Path)).Select(input => new RuntimeModuleIdentity
                            { RelativePath = Path.GetRelativePath(gameRoot, input.Path).Replace('\\', '/'), Sha256 = input.Sha256 }).ToArray();
                        runtime = frameworkProvider ? "ClrFramework" : barotrauma ? "Barotrauma" : runtime;
                        plan = RuntimeHelperGenerator.Plan(catalog, copy.DisplayName, copy.ExecutablePath,
                            frameworkProvider ? HelperRuntimeKind.ClrFramework : barotrauma ? HelperRuntimeKind.Barotrauma : HelperRuntimeKind.UnityMono,
                            modules, cancellation: cancellation, readableNames: useReadableNames);
                    }
                    else
                    {
                        plan = GameHelperGenerator.Plan(catalog, copy.DisplayName, copy.ExecutablePath, readableNames: useReadableNames);
                        if (!RustHelperEmitter.Enabled) plan = GameHelperGenerator.WithMemberIndex(plan, catalog);
                    }
                }
                HelperRuntimeProviderSnapshot? providerSnapshot = null;
                if (plan.RuntimeCatalog is { Runtime: not HelperRuntimeKind.UnityMono })
                {
                    Report("bridge", "Saving the matching runtime bridge with the helper…");
                    providerSnapshot = await HelperRuntimeProviderAssets.CaptureAsync(plan.RuntimeCatalog.Runtime, cancellation);
                    var resources = plan.EmbeddedResources.ToDictionary(item => item.Key, item => item.Value);
                    resources.Add(HelperRuntimeProviderStore.ResourceName, providerSnapshot.Resource);
                    plan = plan with { EmbeddedResources = resources };
                }
                Report("generate", RustHelperEmitter.Enabled ? "Emitting the typed helper DLL with Rust…" : "Generating and compiling the typed helper…");
                var build = await GameHelperGenerator.BuildAsync(plan, Path.Combine(root, "helpers", copy.Id.ToString("D"), "game-helper"), cancellation);
                if (providerSnapshot is not null) await HelperRuntimeProviderAssets.StageAsync(build.Directory, plan.RuntimeCatalog!, providerSnapshot, cancellation);
                var registered = await HelperArtifactStore.RegisterAsync(copy, build.Directory, build.DllPath, root, cancellation);
                string example = GameHelperGenerator.ExampleScript(plan, registered.Reference);
                manifest = new()
                {
                    Generator = RustHelperEmitter.Generator, GeneratorVersion = generatorIdentity, EmitterDurationMs = build.EmitterDurationMs,
                    ProjectId = copy.Id, ArtifactId = registered.ArtifactId, InputHash = inputHash, ReadableNames = plan.ReadableNames,
                    Directory = build.Directory, DllPath = registered.DllPath, Example = example,
                    StarterId = StarterIdentity(copy.Id, registered.ArtifactId), PlayerValues = plan.RuntimeCatalog is null && plan.SourceOverride is null ? plan.PlayerMembers.Count : plan.PlayerValueCount,
                    RootValues = plan.RootValueCount ?? plan.RuntimeCatalog?.Members.Count(member => member.Kind == RuntimeMemberKind.Field) ?? plan.RootMembers.Count + plan.ReachableMembers.Count,
                    MethodCount = plan.MethodCount ?? plan.RuntimeCatalog?.Members.Count(member => member.Kind == RuntimeMemberKind.Method) ?? 0,
                    CollectionCount = plan.CollectionCount ?? plan.RuntimeCatalog?.Members.Count(member => member.Kind == RuntimeMemberKind.Field && (member.ValueType.EndsWith("[]", StringComparison.Ordinal) || member.ValueType.StartsWith("System.Collections.Generic.List`1<", StringComparison.Ordinal))) ?? plan.Collections.Count,
                    PlayerPath = plan.PlayerPathOverride ?? plan.Player?.Reason ?? "",
                    Runtime = runtime, Notes = plan.Notes, PdbPath = build.PdbPath, Inputs = inputs,
                    BindingId = plan.RuntimeCatalog?.BindingId ?? "", InteropDirectory = interopDirectory,
                    RuntimeCatalogPath = plan.RuntimeCatalog is null ? "" : Path.Combine(build.Directory, Path.GetFileNameWithoutExtension(build.DllPath) + ".runtime.json"),
                    AccessInstructions = plan.AccessInstructions,
                    NativeProviderVersion = NativeProviderVersionFor(runtime),
                    ProjectEngine = projectCatalog?.Engine, ProjectResourceCount = projectCatalog?.Entries.Count ?? 0,
                    Outputs = await FingerprintOutputsAsync(build.Directory, cancellation)
                };
            }
            cancellation.ThrowIfCancellationRequested();
            Report("compile", "Checking the starter and preparing autocomplete…");
            var compiled = Compile(manifest.Example, ProjectFileStore.CreateContext(copy), cancellation);
            if (!compiled.Success) throw new InvalidOperationException("The generated starter did not compile: " +
                string.Join("\n", compiled.Diagnostics.Where(item => item.Severity == "Error").Take(8).Select(item => item.Message)));
            using (var completion = new ScriptCompletionService())
                await completion.GetCompletionsAsync(manifest.Example + "\ngame.", manifest.Example.Length + 6,
                    cancellation, ProjectFileStore.CreateContext(copy));
            // Recheck the whole input set after discovery/compilation so mixed game updates never become current.
            var finalRuntime = InspectRuntime(copy.ExecutablePath, cancellation);
            if (finalRuntime != detected || !inputs.SequenceEqual(await FingerprintInputsAsync(copy.ExecutablePath, finalRuntime, cancellation)) ||
                ProjectHash(await ReadProject()) != projectHash)
                throw new IOException("The game files changed during helper generation. Generate again after the update finishes.");
            if (!reused && previous is not null && !string.IsNullOrEmpty(previous.StarterFingerprint) &&
                previous.StarterId != protectedControlId && copy.Controls.FirstOrDefault(control => control.Id == previous.StarterId) is { } untouched &&
                untouched.Script == previous.Example &&
                Hash(JsonSerializer.Serialize(untouched, JsonDefaults.Options)) == previous.StarterFingerprint)
            {
                untouched.Script = manifest.Example;
                manifest = manifest with { StarterId = untouched.Id };
            }
            else if (!reused && previous is not null && copy.Controls.Any(control => control.Id == manifest.StarterId))
            {
                // Identical emitted bytes produce the same default ID. Give a customized or open
                // starter its own place and fingerprint only the new generated control.
                manifest = manifest with { StarterId = Guid.NewGuid() };
            }
            var starter = copy.Controls.FirstOrDefault(control => control.Id == manifest.StarterId);
            if (starter is null)
            {
                string stem = copy.DisplayName + " · Helper starter", name = stem; int suffix = 2;
                while (copy.Controls.Any(control => control.Name.Equals(name, StringComparison.OrdinalIgnoreCase))) name = stem + " " + suffix++;
                starter = new TrainerControl { Id = manifest.StarterId, Name = name, Kind = ControlKind.Script, Script = manifest.Example };
                copy.Controls.Add(starter);
            }
            if (!reused) manifest = manifest with { StarterFingerprint = Hash(JsonSerializer.Serialize(starter, JsonDefaults.Options)) };
            Report("save", "Helper compiled. Saving the starter…");
            return new(copy, starter, manifest, reused, compiled, starter.Script.Length);
        }
        finally { gate.Release(); }

        void Report(string stage, string message) { cancellation.ThrowIfCancellationRequested(); progress?.Invoke(new(profile.Id, stage, message)); }
    }

    public static async Task CommitAsync(PreparedGameHelper prepared, string dataRoot, CancellationToken cancellation = default)
    {
        string path = CurrentFile(prepared.Profile.Id, dataRoot);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllTextAsync(temporary, JsonSerializer.Serialize(prepared.Manifest, JsonDefaults.Options), cancellation);
            cancellation.ThrowIfCancellationRequested();
            File.Move(temporary, path, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    public static async Task<GameHelperManifest?> GetCurrentAsync(Guid projectId, string dataRoot, CancellationToken cancellation = default) =>
        (await ReadManifestAsync(projectId, dataRoot, allowOlderProvider: false, cancellation)).Manifest;

    private static async Task<(GameHelperManifest? Manifest, bool CurrentProvider)> ReadManifestAsync(Guid projectId, string dataRoot,
        bool allowOlderProvider, CancellationToken cancellation)
    {
        string path = CurrentFile(projectId, dataRoot);
        if (!File.Exists(path)) return default;
        try
        {
            var current = JsonSerializer.Deserialize<GameHelperManifest>(await File.ReadAllTextAsync(path, cancellation), JsonDefaults.Options);
            if (current is null || current.SchemaVersion != 1 || current.ProjectId != projectId || current.StarterId == Guid.Empty ||
                current.ArtifactId is not { Length: 64 } || !current.ArtifactId.All(Uri.IsHexDigit) ||
                string.IsNullOrWhiteSpace(current.Directory) || !File.Exists(current.DllPath)) return default;
            if (RustHelperEmitter.Enabled && (current.Generator != "rust-cil" || current.GeneratorVersion != RustHelperEmitter.Version)) return default;
            int providerVersion = NativeProviderVersionFor(current.Runtime);
            bool currentProvider = providerVersion == 0 || current.NativeProviderVersion == providerVersion;
            // Verified older metadata may identify its unchanged starter during regeneration.
            if (!currentProvider && (!allowOlderProvider || current.NativeProviderVersion < 0 || current.NativeProviderVersion > providerVersion)) return default;
            await using var dll = File.OpenRead(current.DllPath);
            if (dll.Length > ProjectFileStore.MaximumGeneratedFileBytes || !Convert.ToHexString(await SHA256.HashDataAsync(dll, cancellation)).Equals(current.ArtifactId, StringComparison.OrdinalIgnoreCase)) return default;
            if (current.Outputs is not { Count: > 0 } || !current.Outputs.SequenceEqual(await FingerprintOutputsAsync(current.Directory, cancellation))) return default;
            return (current, currentProvider);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or UnauthorizedAccessException) { return default; }
    }

    public static string DetectRuntime(string executable, CancellationToken cancellation = default) =>
        InspectRuntime(executable, cancellation).Runtime;

    private sealed record DetectedRuntime(string Runtime, string? ExecutableHash = null);

    private static DetectedRuntime InspectRuntime(string executable, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        string directory = Path.GetDirectoryName(Path.GetFullPath(executable))!;
        string data = Path.Combine(directory, Path.GetFileNameWithoutExtension(executable) + "_Data");
        if (File.Exists(Path.Combine(directory, "GameAssembly.dll")) && Directory.Exists(Path.Combine(data, "il2cpp_data")))
            return new("UnityIl2Cpp");
        if (Directory.Exists(Path.Combine(data, "Managed"))) return new("UnityMono");
        // .NET apphosts are native executables. Their managed companion and runtime configuration
        // distinguish them from games whose code is actually native.
        string companion = Path.ChangeExtension(executable, ".dll");
        if (File.Exists(Path.ChangeExtension(executable, ".runtimeconfig.json")) && File.Exists(companion))
        {
            try
            {
                using var assembly = new PEReader(File.OpenRead(companion));
                if (assembly.HasMetadata) return new("Clr");
            }
            catch (BadImageFormatException) { /* An unrelated sidecar is not CLR evidence. */ }
        }
        var identity = NativeGameDetection.Detect(executable, cancellation);
        return new(identity.Kind switch
        {
            NativeGameKind.Managed => "Clr",
            NativeGameKind.HitmanGlacier => "HitmanGlacier",
            NativeGameKind.TheHunterApex => "TheHunterApex",
            NativeGameKind.ArmaReforgerEnfusion => "ArmaReforgerEnfusion",
            _ => "Native"
        }, identity.Sha256);
    }

    public static Task<IReadOnlyList<HelperInputFile>> FingerprintInputsAsync(string executable, CancellationToken cancellation = default) =>
        FingerprintInputsAsync(executable, InspectRuntime(executable, cancellation), cancellation);

    private static async Task<IReadOnlyList<HelperInputFile>> FingerprintInputsAsync(string executable, DetectedRuntime detected, CancellationToken cancellation)
    {
        string selected = Path.GetFullPath(executable), directory = Path.GetDirectoryName(selected)!;
        if (!File.Exists(selected)) throw new FileNotFoundException("The selected game executable is missing.", selected);
        string runtime = detected.Runtime;
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { selected, typeof(ITrainerScriptApi).Assembly.Location, typeof(OneClickHelperService).Assembly.Location };
        if (RustHelperEmitter.Enabled)
        {
            paths.Add(RustHelperEmitter.Executable);
            paths.Add(RustPlannerClient.Executable);
            paths.Add(RustDiscoveryClient.Executable);
            string runtimeLibrary = Environment.GetEnvironmentVariable("TRAINER_STUDIO_RUST_RUNTIME_DLL")
                ?? Path.Combine(Path.GetDirectoryName(RustHelperEmitter.Executable)!, "studio_runtime.dll");
            if (!File.Exists(runtimeLibrary)) throw new FileNotFoundException("The native Rust runtime library is missing. No managed service fallback was used.", runtimeLibrary);
            paths.Add(Path.GetFullPath(runtimeLibrary));
        }
        if (!NativeGameHelperPreparation.IsNativeRuntime(runtime))
            foreach (string path in ManagedGameDiscovery.InputFiles(selected, cancellation)) paths.Add(path);
        string metadata = Path.Combine(directory, Path.GetFileNameWithoutExtension(selected) + "_Data", "il2cpp_data", "Metadata", "global-metadata.dat");
        if (runtime == "UnityIl2Cpp" && File.Exists(metadata)) paths.Add(metadata);
        if (paths.Count > 1024) throw new InvalidDataException("The game has more than 1,024 helper input files.");
        var inputs = new List<HelperInputFile>();
        foreach (string path in paths.Order(StringComparer.OrdinalIgnoreCase))
        {
            cancellation.ThrowIfCancellationRequested();
            if (path.Equals(selected, StringComparison.OrdinalIgnoreCase) && detected.ExecutableHash is { } hash)
            {
                inputs.Add(new(path, hash));
                continue;
            }
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            inputs.Add(new(path, Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellation))));
        }
        if (runtime is "HitmanGlacier" or "TheHunterApex" or "ArmaReforgerEnfusion")
        {
            string nativeComponents = NativeGameRuntimeAssets.FindComponents();
            NativeGameRuntimeAssets.ReadComponent(nativeComponents);
            foreach (string name in new[] { "components.json", NativeGameRuntimeAssets.RuntimeName })
            {
                string path = Path.Combine(nativeComponents, name);
                await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                inputs.Add(new(path, Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellation))));
            }
        }
        HelperRuntimeKind? providerRuntime = runtime switch
        {
            "UnityMono" => HelperRuntimeKind.UnityMono,
            "UnityIl2Cpp" => HelperRuntimeKind.UnityIl2Cpp,
            _ when NativeGameHelperPreparation.IsNativeRuntime(runtime) => null,
            _ => IsFrameworkProviderTarget(selected, inputs) ? HelperRuntimeKind.ClrFramework :
                inputs.Any(file => Path.GetFileName(file.Path).Equals("Barotrauma.dll", StringComparison.OrdinalIgnoreCase) &&
                HelperRuntimeValidation.IsSupportedBarotraumaAssembly(file.Sha256)) ? HelperRuntimeKind.Barotrauma : null
        };
        if (providerRuntime is { } kind)
            foreach (string path in HelperRuntimeProviderAssets.SourceFiles(kind))
            {
                await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                inputs.Add(new(path, Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellation))));
            }
        return inputs.OrderBy(input => input.Path, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    // Any 32-bit .NET Framework Terraria build. The generated catalog pins this build's hashes.
    private static bool IsFrameworkProviderTarget(string executable, IReadOnlyList<HelperInputFile> inputs) =>
        inputs.Any(file => file.Path.Equals(Path.GetFullPath(executable), StringComparison.OrdinalIgnoreCase)) &&
        TerrariaExecutable.IsSupported(executable);

    private static ScriptCompileResult Compile(string code, ScriptAssetContext assets, CancellationToken cancellation)
    {
        var options = ScriptAssetResolvers.Apply(ScriptOptions.Default.AddReferences(typeof(ScriptCompletionGlobals).Assembly, typeof(ITrainerScriptApi).Assembly)
            .AddImports("System", "System.Threading", "System.Threading.Tasks", "TrainerStudio.Core"), assets);
        var diagnostics = CSharpScript.Create(code, options, typeof(ScriptCompletionGlobals)).Compile(cancellation)
            .Where(item => item.Severity is DiagnosticSeverity.Error or DiagnosticSeverity.Warning).Select(item =>
            {
                var point = item.Location.GetLineSpan().StartLinePosition;
                return new ScriptDiagnostic(item.Severity.ToString(), item.GetMessage(), point.Line + 1, point.Character + 1);
            }).ToArray();
        return new(!diagnostics.Any(item => item.Severity == "Error"), diagnostics);
    }
    private static async Task<IReadOnlyList<HelperInputFile>> FingerprintOutputsAsync(string directory, CancellationToken cancellation)
    {
        var files = new List<HelperInputFile>();
        foreach (string path in HelperArtifactStore.ListGeneratedFiles(directory, cancellation))
        {
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            files.Add(new(Path.GetRelativePath(directory, path).Replace('\\', '/'), Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellation))));
        }
        return files;
    }
    private static Guid StarterIdentity(Guid profileId, string artifact) => new(SHA256.HashData(Encoding.UTF8.GetBytes(profileId + "|" + artifact))[..16]);
    private static string CurrentFile(Guid profileId, string root) => Path.Combine(Path.GetFullPath(root), "helpers", profileId.ToString("D"), "current.json");
    private static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
}
