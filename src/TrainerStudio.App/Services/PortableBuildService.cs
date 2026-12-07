using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Scripting;
using Microsoft.CodeAnalysis.Scripting;
using TrainerStudio.Core;
using TrainerStudio.Scripting;

namespace TrainerStudio.App.Services;

/// <summary>Builds a player from prepublished resources; no SDK or game execution is required.</summary>
public sealed class PortableBuildService(string? resourcesPath = null, string? dataRoot = null)
{
    private sealed record Template(int SchemaVersion, string RuntimeSha256, string StubSha256);
    private readonly string root = Path.GetFullPath(dataRoot ?? TrainerDataPaths.Root);

    public async Task<IReadOnlyList<string>> ValidateAsync(PortableBuildRequest request, IReadOnlyList<GameProfile> profiles, CancellationToken cancellation = default)
    {
        var errors = new List<string>();
        if (request.BundleId == Guid.Empty) errors.Add("A portable build identity is required.");
        if (request.ProjectIds is null || request.ProjectIds.Count is < 1 or > 1024 || request.ProjectIds.Contains(Guid.Empty) || request.ProjectIds.Distinct().Count() != request.ProjectIds.Count)
            errors.Add("Select at least one distinct game for the next build.");
        if (string.IsNullOrWhiteSpace(request.OutputPath) || !Path.IsPathFullyQualified(request.OutputPath) || !Path.GetExtension(request.OutputPath).Equals(".exe", StringComparison.OrdinalIgnoreCase))
            errors.Add("Choose an absolute output path ending in .exe.");
        if (errors.Count > 0) return errors;
        ValidateFileSelection(request, profiles, errors);
        if (errors.Count > 0) return errors;
        profiles = ApplyFileSelection(request, profiles);
        string output = Path.GetFullPath(request.OutputPath);
        foreach (var project in profiles)
            if (new[] { project.ExecutablePath, project.LaunchExecutablePath }.Concat(project.Files.Select(file => file.StoredPath))
                .Any(path => Path.IsPathFullyQualified(path) && string.Equals(Path.GetFullPath(path), output, StringComparison.OrdinalIgnoreCase)))
                errors.Add("The build cannot replace a game executable or a stored project file.");
        try
        {
            string resources = FindResources();
            if (string.Equals(output, Path.Combine(resources, "PortableLauncher.exe"), StringComparison.OrdinalIgnoreCase)) errors.Add("Choose an output outside the builder's portable executable template.");
            await ValidateResourcesAsync(resources, cancellation);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or JsonException) { errors.Add(error.Message); }
        foreach (Guid id in request.ProjectIds!)
        {
            cancellation.ThrowIfCancellationRequested();
            var profile = profiles.SingleOrDefault(profile => profile.Id == id);
            if (profile is null || profile.Archived) { errors.Add($"Selected game {id} is missing or archived. Refresh the build selection."); continue; }
            try
            {
                if (PublishedTrainerStore.PublicationError(profile) is { } invalid) { errors.Add(profile.DisplayName + ": " + invalid); continue; }
                _ = GameDiscoveryPaths.Capture(profile);
                if (!string.Equals(await BuildFingerprint.ComputeAsync(profile.ExecutablePath), profile.ExpectedSha256, StringComparison.OrdinalIgnoreCase))
                    errors.Add(profile.DisplayName + ": the current game build has not been accepted. Test the controls, then accept this build in Maker.");
                if (!string.IsNullOrWhiteSpace(profile.IconPath))
                {
                    if (!File.Exists(profile.IconPath)) errors.Add(profile.DisplayName + ": the custom icon is missing.");
                    else if (new FileInfo(profile.IconPath).Length > 4 * 1024 * 1024 || !new[] { ".png", ".jpg", ".jpeg", ".ico", ".bmp", ".gif", ".webp" }.Contains(Path.GetExtension(profile.IconPath), StringComparer.OrdinalIgnoreCase))
                        errors.Add(profile.DisplayName + ": choose a supported image icon no larger than 4 MB.");
                }
                foreach (var adapter in profile.Adapters) AdapterAssetStore.Verify(adapter);
                ProjectFileStore.Validate(profile.Files);
                ProjectFileStore.Verify(profile.Files.Where(file => file.IncludeInNextBuild && !file.BuilderOnly));
                var dependencyErrors = ScriptAssetResolvers.ValidateDependencies(profile);
                errors.AddRange(dependencyErrors.Select(error => profile.DisplayName + ": " + error));
                if (dependencyErrors.Count > 0) continue;
                var options = ScriptAssetResolvers.Apply(ScriptOptions.Default
                    .AddReferences(typeof(ScriptCompletionGlobals).Assembly, typeof(AddressRecipe).Assembly)
                    .AddImports("System", "System.Threading", "System.Threading.Tasks", "TrainerStudio.Core"), ProjectFileStore.CreateContext(profile, selectedOnly: true, strict: true));
                foreach (var control in profile.Controls.Where(control => control.Kind is ControlKind.Script or ControlKind.ScriptToggle))
                {
                    var scripts = control.Kind == ControlKind.ScriptToggle ? new[] { ("On", control.Script), ("Off", control.DisableScript) } : new[] { ("Script", control.Script) };
                    foreach (var (kind, source) in scripts)
                    {
                        var diagnostics = await Task.Run(() => CSharpScript.Create(source, options, typeof(ScriptCompletionGlobals)).Compile(cancellation), cancellation);
                        errors.AddRange(diagnostics.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).Take(20)
                            .Select(diagnostic => $"{profile.DisplayName} / {control.Name} ({kind}): {diagnostic.GetMessage()}"));
                    }
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException or ArgumentException)
            { errors.Add(profile.DisplayName + ": " + error.Message); }
        }
        return errors;
    }

    public async Task<PortableBuildResult> BuildAsync(PortableBuildRequest request, IReadOnlyList<GameProfile> profiles,
        Action<PortableBuildProgress>? progress = null, CancellationToken cancellation = default)
    {
        // Editing a profile during an asynchronous build must not change its snapshot or selections.
        request = request with { ProjectIds = request.ProjectIds?.ToArray() ?? [], SelectedFileIds = request.SelectedFileIds?.ToDictionary(pair => pair.Key,
            pair => pair.Value is null ? null! : (IReadOnlyList<Guid>)pair.Value.ToArray()) };
        var snapshot = JsonSerializer.Deserialize<List<GameProfile>>(JsonSerializer.Serialize(profiles, JsonDefaults.Options), JsonDefaults.Options)!;
        progress?.Invoke(new("validate", 0, request.ProjectIds.Count, "Checking selected games, scripts, and files"));
        var errors = await ValidateAsync(request, snapshot, cancellation);
        if (errors.Count > 0) throw new InvalidOperationException(string.Join(Environment.NewLine, errors));
        snapshot = ApplyFileSelection(request, snapshot);
        foreach (var profile in snapshot.Where(profile => request.ProjectIds.Contains(profile.Id)))
            await RuntimeBindingDependencyAnalyzer.PrepareAsync(profile, cancellation);
        string resources = FindResources();
        string history = PortableBundle.SafePath(root, "builds/" + request.BundleId.ToString("D") + "/" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N"));
        string staging = PortableBundle.SafePath(history, "staging"), symbols = PortableBundle.SafePath(history, "symbols");
        Directory.CreateDirectory(staging); Directory.CreateDirectory(symbols);
        string output = Path.GetFullPath(request.OutputPath), destinationDirectory = Path.GetDirectoryName(output)!;
        Directory.CreateDirectory(destinationDirectory);
        string temporaryOutput = Path.Combine(destinationDirectory, ".trainer-build-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            var selected = request.ProjectIds.Select(id => snapshot.Single(profile => profile.Id == id)).ToArray();
            Directory.CreateDirectory(Path.Combine(history, "source"));
            await File.WriteAllTextAsync(Path.Combine(history, "source", "projects.json"), JsonSerializer.Serialize(selected, JsonDefaults.Options), cancellation);
            await CopyTreeAsync(Path.Combine(resources, "symbols"), symbols, cancellation);
            int completed = 0; DateTimeOffset builtAt = DateTimeOffset.UtcNow;
            foreach (var profile in selected)
            {
                cancellation.ThrowIfCancellationRequested();
                progress?.Invoke(new("package", completed, selected.Length, "Bundling " + profile.DisplayName));
                string prefix = "data/published/" + profile.Id.ToString("D");
                string trainerRoot = PortableBundle.SafePath(staging, prefix);
                Directory.CreateDirectory(trainerRoot);
                if (!string.IsNullOrWhiteSpace(profile.IconPath))
                {
                    string relative = prefix + "/icon" + Path.GetExtension(profile.IconPath).ToLowerInvariant();
                    File.Copy(profile.IconPath, PortableBundle.SafePath(staging, relative));
                    profile.IconPath = "bundle:" + relative;
                }
                var originalFiles = profile.Files;
                profile.Files = await ProjectFileStore.CopySelectedAsync(profile, PortableBundle.SafePath(trainerRoot, "files"), cancellation);
                foreach (var file in profile.Files)
                    file.StoredPath = "bundle:" + Path.GetRelativePath(staging, file.StoredPath).Replace('\\', '/');
                // Source and debug artifacts remain in the builder. Keep matching runtime DLLs beside PDBs for debugger inspection.
                foreach (var file in originalFiles.Where(file => file.BuilderOnly || file.IncludeInNextBuild && Path.GetExtension(file.RelativePath).Equals(".dll", StringComparison.OrdinalIgnoreCase)))
                {
                    ProjectFileStore.Verify(file);
                    string destination = PortableBundle.SafePath(symbols, "projects/" + profile.Id.ToString("D") + "/" + file.RelativePath);
                    Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                    File.Copy(file.StoredPath, destination, overwrite: false);
                }
                for (int index = 0; index < profile.Adapters.Count; index++)
                {
                    var original = profile.Adapters[index];
                    AdapterAssetStore.Verify(original);
                    string adapterHistory = "adapters/" + profile.Id.ToString("D") + "/" + original.Id.ToString("D");
                    string sourceRoot = PortableBundle.SafePath(history, "source/" + adapterHistory);
                    Directory.CreateDirectory(sourceRoot);
                    await File.WriteAllTextAsync(Path.Combine(sourceRoot, "definition.json"), JsonSerializer.Serialize(original, JsonDefaults.Options), cancellation);
                    foreach (var source in original.Sources)
                    {
                        string sourcePath = PortableBundle.SafePath(sourceRoot, "source/" + source.Name);
                        Directory.CreateDirectory(Path.GetDirectoryName(sourcePath)!);
                        await File.WriteAllTextAsync(sourcePath, source.Content, cancellation);
                    }
                    foreach (var asset in original.Assets.Where(asset => Path.GetExtension(asset.RelativePath).Equals(".pdb", StringComparison.OrdinalIgnoreCase) || Path.GetExtension(asset.RelativePath).Equals(".dll", StringComparison.OrdinalIgnoreCase)))
                    {
                        string destination = PortableBundle.SafePath(symbols, adapterHistory + "/" + asset.RelativePath);
                        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                        File.Copy(AdapterAssetStore.AssetPath(original.AssetRoot, asset.RelativePath), destination);
                    }
                    // The runtime fingerprint still binds commands/modules; the verified binary assets retain
                    // their own hashes. Editable sources and PDBs stay in the build's authoring history.
                    var runtimeDefinition = original with { Sources = [], Assets = original.Assets.Where(asset => !Path.GetExtension(asset.RelativePath).Equals(".pdb", StringComparison.OrdinalIgnoreCase)).ToList() };
                    runtimeDefinition.BuiltSourceSha256 = AdapterValidation.SourceHash(runtimeDefinition);
                    var adapter = await AdapterAssetStore.CopyAsync(runtimeDefinition, PortableBundle.SafePath(trainerRoot, "adapters"), cancellation);
                    adapter.AssetRoot = "bundle:" + Path.GetRelativePath(staging, adapter.AssetRoot).Replace('\\', '/');
                    profile.Adapters[index] = adapter;
                }
                foreach (var control in profile.Controls) control.Recipe.SessionId = null;
                profile.SourceRoot = "";
                string document = PortableBundle.SafePath(staging, "documents/" + profile.Id.ToString("D") + ".json");
                Directory.CreateDirectory(Path.GetDirectoryName(document)!);
                await File.WriteAllTextAsync(document, JsonSerializer.Serialize(new PublishedTrainerSnapshot
                { SchemaVersion = AuthoringValidation.RequiredSchema(profile), Profile = GameDiscoveryPaths.ForExport(profile), PublishedAt = builtAt }, JsonDefaults.Options), cancellation);
                completed++;
            }
            await File.WriteAllTextAsync(Path.Combine(staging, "bundle.json"), JsonSerializer.Serialize(new PortableBundleManifest(1, request.BundleId, builtAt, request.ProjectIds), JsonDefaults.Options), cancellation);
            string archivePath = Path.Combine(history, "content.zip");
            progress?.Invoke(new("write", selected.Length, selected.Length, "Writing the portable executable"));
            using (var archive = ZipFile.Open(archivePath, ZipArchiveMode.Create))
                foreach (string file in Directory.EnumerateFiles(staging, "*", SearchOption.AllDirectories))
                {
                    cancellation.ThrowIfCancellationRequested();
                    await using var source = File.OpenRead(file);
                    await using var destination = archive.CreateEntry(Path.GetRelativePath(staging, file).Replace('\\', '/'), CompressionLevel.Optimal).Open();
                    await source.CopyToAsync(destination, cancellation);
                }
            cancellation.ThrowIfCancellationRequested();
            string buildId = await PortableBundle.WriteAsync(Path.Combine(resources, "PortableLauncher.exe"), Path.Combine(resources, "player-runtime.zip"), archivePath, temporaryOutput, cancellation);
            int totalControls = selected.Sum(profile => profile.Controls.Count);
            int rebindableControls = selected.Sum(profile => profile.Controls.Count(RuntimeRebindingCompatibility.CanRebind));
            var result = new PortableBuildResult(output, buildId, symbols,
                ["Matching runtime and helper symbols were retained in this build's symbols folder.",
                 $"{rebindableControls} of {totalControls} controls include checked runtime rebinding dependencies. Other controls keep their accepted-build requirements."]);
            await File.WriteAllTextAsync(Path.Combine(history, "build.json"), JsonSerializer.Serialize(new { request, result, builtAt }, JsonDefaults.Options), cancellation);
            cancellation.ThrowIfCancellationRequested();
            if (File.Exists(output)) File.Replace(temporaryOutput, output, null); else File.Move(temporaryOutput, output);
            progress?.Invoke(new("complete", selected.Length, selected.Length, "Portable executable built"));
            return result;
        }
        finally
        {
            if (File.Exists(temporaryOutput)) File.Delete(temporaryOutput);
            if (Directory.Exists(staging)) { _ = PortableBundle.SafePath(history, "staging"); Directory.Delete(staging, recursive: true); }
        }
    }

    private string FindResources()
    {
        if (!string.IsNullOrWhiteSpace(resourcesPath)) return Path.GetFullPath(resourcesPath);
        foreach (string start in new[] { AppContext.BaseDirectory, Environment.CurrentDirectory })
            for (DirectoryInfo? directory = new(start); directory is not null; directory = directory.Parent)
                foreach (string candidate in new[] { Path.Combine(directory.FullName, "builder-resources", "portable"), Path.Combine(directory.FullName, "artifacts", "current", "builder-resources", "portable"), Path.Combine(directory.FullName, "artifacts", "portable", "builder-resources", "portable") })
                    if (File.Exists(Path.Combine(candidate, "template.json"))) return candidate;
        throw new FileNotFoundException("Portable build resources are missing. Use a complete current Maker package, or run scripts/publish.ps1.");
    }
    private static void ValidateFileSelection(PortableBuildRequest request, IReadOnlyList<GameProfile> profiles, List<string> errors)
    {
        if (request.SelectedFileIds is not { } selections) return;
        if (selections.Count != request.ProjectIds.Count || selections.Keys.Any(id => !request.ProjectIds.Contains(id)))
            errors.Add("File selections must name every selected game and no other games.");
        foreach (Guid projectId in request.ProjectIds)
        {
            if (!selections.TryGetValue(projectId, out var ids) || ids is null) { errors.Add($"Game {projectId} needs an explicit selected-file list; use an empty list to exclude all files."); continue; }
            if (ids.Count > ProjectFileStore.MaximumFiles || ids.Contains(Guid.Empty) || ids.Distinct().Count() != ids.Count)
            { errors.Add($"Game {projectId} contains invalid or duplicate selected file IDs."); continue; }
            var profile = profiles.SingleOrDefault(profile => profile.Id == projectId);
            if (profile is null) continue; // The normal project validation reports the missing game.
            foreach (Guid fileId in ids)
            {
                var file = profile.Files.SingleOrDefault(file => file.Id == fileId);
                if (file is null) errors.Add($"{profile.DisplayName}: selected file {fileId} does not belong to this game. Refresh the file list.");
                else if (file.BuilderOnly) errors.Add($"{profile.DisplayName}: '{file.RelativePath}' is a builder-only file and cannot be included in the EXE.");
            }
        }
    }
    private static List<GameProfile> ApplyFileSelection(PortableBuildRequest request, IReadOnlyList<GameProfile> profiles) => profiles.Select(profile =>
        request.SelectedFileIds is { } selections && selections.TryGetValue(profile.Id, out var ids)
            ? profile with { Files = profile.Files.Select(file => file with { IncludeInNextBuild = !file.BuilderOnly && ids.Contains(file.Id) }).ToList() }
            : profile).ToList();
    private static async Task ValidateResourcesAsync(string resources, CancellationToken cancellation)
    {
        string manifestPath = PortableBundle.SafePath(resources, "template.json");
        if (!File.Exists(manifestPath) || new FileInfo(manifestPath).Length > 65536) throw new InvalidDataException("The portable player template manifest is missing or invalid.");
        var template = JsonSerializer.Deserialize<Template>(await File.ReadAllTextAsync(manifestPath, cancellation), JsonDefaults.Options);
        if (template?.SchemaVersion != 1) throw new InvalidDataException("The portable player template has an unsupported version.");
        foreach (var (name, expected) in new[] { ("PortableLauncher.exe", template.StubSha256), ("player-runtime.zip", template.RuntimeSha256) })
        {
            string path = PortableBundle.SafePath(resources, name);
            await using var stream = File.OpenRead(path);
            if (expected is not { Length: 64 } || !string.Equals(Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellation)), expected, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("A portable player template file changed: " + name + ". Restore the complete Maker package.");
        }
        if (!File.Exists(PortableBundle.SafePath(resources, "symbols/TrainerStudio.PortableBootstrap.pdb"))) throw new InvalidDataException("Portable launcher debug symbols are missing from the builder resources.");
    }
    private static async Task CopyTreeAsync(string source, string destination, CancellationToken cancellation)
    {
        foreach (string file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            string relative = Path.GetRelativePath(source, file).Replace('\\', '/');
            string inputPath = PortableBundle.SafePath(source, relative), outputPath = PortableBundle.SafePath(destination, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
            await using var input = File.OpenRead(inputPath); await using var output = new FileStream(outputPath, FileMode.CreateNew, FileAccess.Write);
            await input.CopyToAsync(output, cancellation);
        }
    }
}
