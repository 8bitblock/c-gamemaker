using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using TrainerStudio.App.Services;
using TrainerStudio.Core;

namespace BloonsTD6.Builder;

internal sealed record CompiledControl(Guid ControlId, string Name, string Side, string SourceSha256, bool Success, IReadOnlyList<ScriptDiagnostic> Diagnostics);
internal sealed record BuildResult(GameProfile Profile, GameProfile RoundTrippedProfile, string Package, IReadOnlyList<CompiledControl> Compilation);

internal static class BuilderRunner
{
    private static readonly JsonSerializerOptions Json = new(JsonDefaults.Options) { WriteIndented = true };
    internal static async Task<BuildResult> BuildAsync(BuilderOptions options, CancellationToken cancellation = default)
    {
        if (options.Publish && options.DataRoot is null) throw new ArgumentException("Publishing requires an explicit --data-root.");
        RequireFile(options.Spec!); RequireFile(options.Worker!); CreateOutput(options.Output);
        if (new FileInfo(options.Spec!).Length > 1_000_000) throw new InvalidDataException("The recipe specification exceeds 1 MB.");
        var specification = JsonSerializer.Deserialize<TrainerSpecification>(await File.ReadAllTextAsync(options.Spec!, cancellation),
            new JsonSerializerOptions(JsonDefaults.Options) { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow }) ?? throw new InvalidDataException("A verified recipe specification is required.");
        string fingerprint = await BuildFingerprint.ComputeAsync(specification.ExecutablePath);
        var profile = ControlFactory.Create(specification, fingerprint);
        await RequireFingerprintAsync(profile);
        for (int i = 0; i < profile.Adapters.Count; i++)
            profile.Adapters[i] = await AdapterAssetStore.CopyAsync(profile.Adapters[i], Path.Combine(options.Output, "adapter-builds"), cancellation);
        var moduleEvidence = new List<AdapterAsset>();
        foreach (string module in specification.Fields.Select(field => field.Recipe.Module)
            .Concat(profile.Adapters.SelectMany(adapter => adapter.RequiredModules.Select(module => module.RelativePath))).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            string path = AdapterAssetStore.AssetPath(Path.GetDirectoryName(profile.ExecutablePath)!, module); RequireFile(path);
            await using var stream = File.OpenRead(path); moduleEvidence.Add(new(module, Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellation))));
        }
        await WriteAsync(Path.Combine(options.Output, "verified-input.json"), specification, cancellation);
        await WriteAsync(Path.Combine(options.Output, "profile.json"), profile, cancellation);
        var compilation = new List<CompiledControl>();
        await using (var worker = new RpcClient(options.Worker!))
        {
            if ((await worker.InvokeAsync<MemoryStatus>("memory.status", cancellationToken: cancellation)).Attached) throw new InvalidOperationException("The compile worker unexpectedly attached to a target.");
            foreach (var control in profile.Controls)
            {
                await File.WriteAllTextAsync(Path.Combine(options.Output, control.Id.ToString("N") + ".csx"), control.Script, cancellation);
                foreach (var part in control.Kind == ControlKind.ScriptToggle ? new[] { ("on", control.Script), ("off", control.DisableScript) } : new[] { ("action", control.Script) })
                {
                    var result = await worker.InvokeAsync<ScriptCompileResult>("script.compile", new ScriptCompileRequest(part.Item2), cancellation).WaitAsync(TimeSpan.FromSeconds(45), cancellation);
                    compilation.Add(new(control.Id, control.Name, part.Item1, Hash(part.Item2), result.Success, result.Diagnostics));
                    Console.WriteLine($"{(result.Success ? "PASS" : "FAIL")} compile: {control.Name}");
                }
            }
            if ((await worker.InvokeAsync<MemoryStatus>("memory.status", cancellationToken: cancellation)).Attached) throw new InvalidOperationException("The compile worker unexpectedly attached to a target.");
        }
        await WriteAsync(Path.Combine(options.Output, "compilation.json"), compilation, cancellation);
        if (compilation.Any(result => !result.Success)) throw new InvalidOperationException("Compilation failed. No trainer was installed or published; review compilation.json.");
        await RequireFingerprintAsync(profile);
        var stage = new ProfileStore(Path.Combine(options.Output, "staging")); var document = await stage.LoadAsync(); document.SchemaVersion = 2; document.Profiles.Add(profile); await stage.SaveAsync(document);
        var saved = (await stage.LoadAsync()).Profiles.Single();
        string package = Path.Combine(options.Output, "BloonsTD6.trainer.zip");
        await new TrainerPackageService(stage).ExportAsync(saved, package);
        var roundTrip = new ProfileStore(Path.Combine(options.Output, "roundtrip")); var roundDocument = await roundTrip.LoadAsync();
        var imported = await new TrainerPackageService(roundTrip).ImportAsync(package, profile.ExecutablePath);
        if (imported.Id == profile.Id || imported.ExpectedSha256 is not null || imported.Controls.Count != profile.Controls.Count) throw new InvalidDataException("Package import did not reset the trainer identity and build acceptance correctly.");
        for (int i = 0; i < profile.Controls.Count; i++)
        {
            var before = profile.Controls[i]; var after = imported.Controls[i];
            if (before.Id == after.Id || before.Script != after.Script || before.DisableScript != after.DisableScript ||
                JsonSerializer.Serialize(before.Parameters, JsonDefaults.Options) != JsonSerializer.Serialize(after.Parameters, JsonDefaults.Options) ||
                JsonSerializer.Serialize(before.ActionDefinition, JsonDefaults.Options) != JsonSerializer.Serialize(after.ActionDefinition, JsonDefaults.Options))
                throw new InvalidDataException("The package did not preserve a visual action and its typed input contract.");
        }
        if (imported.Adapters.Count != profile.Adapters.Count || imported.Adapters.Where((adapter, index) =>
            adapter.LaunchEnabled || AdapterContract(adapter) != AdapterContract(profile.Adapters[index])).Any())
            throw new InvalidDataException("The package did not preserve the adapter definition, verified assets, and inactive imported launch state.");
        imported.ExpectedSha256 = fingerprint; roundDocument.SchemaVersion = 2; roundDocument.Profiles.Add(imported); await roundTrip.SaveAsync(roundDocument);
        var isolatedPublication = new PublishedTrainerStore(roundTrip.Root); await isolatedPublication.PublishAsync(imported); await isolatedPublication.LoadAsync(imported.Id);
        await WriteAsync(Path.Combine(options.Output, "build-report.json"), new
        {
            profile.Id, profile.DisplayName, profile.ExecutablePath, specification.InspectOnly, ExpectedSha256 = fingerprint, Modules = moduleEvidence,
            Adapters = profile.Adapters.Select(adapter => new { adapter.Id, adapter.Name, adapter.Runtime, adapter.EntryPoint, adapter.BuiltSourceSha256, adapter.ExpectedTargetSha256, adapter.Assets, adapter.Commands }),
            Controls = profile.Controls.Select(control => new { control.Id, control.Name, control.Kind, control.Parameters, ScriptSha256 = Hash(control.Script) }),
            CompiledScripts = compilation.Count, SchemaVersion = (await stage.LoadAsync()).SchemaVersion,
            Package = package, RoundTripProfileId = imported.Id, RoundTripPublicationVerified = true,
            RuntimeActions = "None. The worker was used only for memory.status and script.compile."
        }, cancellation);
        if (options.DataRoot is not null)
        {
            await RequireFingerprintAsync(profile); var destination = new ProfileStore(options.DataRoot); var library = await destination.LoadAsync();
            int index = library.Profiles.FindIndex(item => item.Id == profile.Id);
            if (index >= 0)
            {
                var previous = library.Profiles[index];
                if (previous.ExecutablePath != profile.ExecutablePath || previous.Controls.Any(control => !profile.Controls.Any(next => next.Id == control.Id) ||
                    control.ActionDefinition is not { CustomCode: false } || !ActionComposerGenerator.MatchesGeneratedSource(control)))
                    throw new InvalidOperationException("This trainer identity already contains custom changes. Its profile and publication were preserved.");
            }
            var installed = ControlFactory.Copy(profile);
            for (int i = 0; i < installed.Adapters.Count; i++)
                installed.Adapters[i] = await AdapterAssetStore.CopyAsync(installed.Adapters[i], Path.Combine(destination.Root, "adapters", "builder"), cancellation);
            if (index >= 0) library.Profiles[index] = installed;
            else library.Profiles.Add(installed);
            await destination.SaveAsync(library);
            await WriteAsync(Path.Combine(options.Output, "installed.json"), new { profile.Id, DataRoot = destination.Root, DraftSaved = true, Published = false }, cancellation);
            if (options.Publish) await new PublishedTrainerStore(destination.Root).PublishAsync(installed);
            await WriteAsync(Path.Combine(options.Output, "installed.json"), new { profile.Id, DataRoot = destination.Root, DraftSaved = true, Published = options.Publish }, cancellation);
        }
        Console.WriteLine($"Built {profile.Controls.Count} controls; profile {profile.Id:D}. Package: {package}");
        return new(profile, imported, package, compilation);
    }

    internal static async Task<LauncherStatus> RunLiveAsync(BuilderOptions options, CancellationToken cancellation = default)
    {
        RequireFile(options.Host!); CreateOutput(options.Output);
        var publication = await new PublishedTrainerStore(options.DataRoot).LoadAsync(options.ProfileId!.Value);
        var profile = publication.Profile; await RequireFingerprintAsync(profile);
        TrainerControl control = options.Command == "verify" ? profile.Controls.SingleOrDefault(ControlFactory.IsUnchangedInspection)
            ?? throw new InvalidOperationException("Verification needs exactly one unchanged generated Inspect current values control.") :
            profile.Controls.SingleOrDefault(control => control.Id == options.ControlId) ?? throw new ArgumentException("The selected control is not in this publication.");
        Dictionary<string, string>? supplied = null;
        if (options.Inputs is not null)
        {
            RequireFile(options.Inputs);
            if (new FileInfo(options.Inputs).Length > 32768) throw new ArgumentException("The input JSON exceeds 32 KB.");
            supplied = JsonSerializer.Deserialize<Dictionary<string, string>>(await File.ReadAllTextAsync(options.Inputs, cancellation), JsonDefaults.Options) ?? throw new ArgumentException("Input JSON must be an object of string values.");
        }
        if (options.Command == "activate" && control.Parameters.Any(parameter => supplied?.ContainsKey(parameter.Key) != true))
            throw new ArgumentException("Explicit activation requires every control input in --inputs; CLI tests never assume mutation defaults.");
        var inputs = ScriptInputValidation.Resolve(control.Parameters, supplied);
        await WriteAsync(Path.Combine(options.Output, "request.json"), new { options.Command, profile.Id, ControlId = control.Id, control.Name,
            options.ProcessId, StartTimeUtcTicks = options.StartTime!.Value.ToString(CultureInfo.InvariantCulture), Inputs = inputs, ScriptSha256 = Hash(control.Script) }, cancellation);
        var events = new ConcurrentQueue<object>(); string? previousRoot = Environment.GetEnvironmentVariable("TRAINER_STUDIO_DATA_ROOT");
        Environment.SetEnvironmentVariable("TRAINER_STUDIO_DATA_ROOT", options.DataRoot);
        try
        {
            await using var host = new RpcClient(options.Host!); host.EventReceived += (name, data) => events.Enqueue(new { Event = name, Data = data });
            host.DiagnosticReceived += message => events.Enqueue(new { Diagnostic = message });
            bool attached = false;
            try
            {
                var opened = await host.InvokeAsync<LauncherTrainer>("launcher.open", new LauncherIdRequest(profile.Id), cancellation);
                if (!opened.BuildMatches) throw new InvalidOperationException("The published game build no longer matches.");
                await host.InvokeAsync<LauncherStatus>("launcher.attach", new LauncherAttachRequest(profile.Id, options.ProcessId, options.StartTime.Value.ToString(CultureInfo.InvariantCulture)), cancellation); attached = true;
                var accepted = await host.InvokeAsync<OperationResult>("launcher.activate", new LauncherActivateRequest(profile.Id, control.Id, Inputs: inputs), cancellation);
                if (!accepted.Success) throw new InvalidOperationException(accepted.Message);
                var first = await host.InvokeAsync<LauncherStatus>("launcher.status", cancellationToken: cancellation);
                var run = first.ScriptRun;
                if (run is null || run.ControlId != control.Id || run.TrainerId != profile.Id) throw new InvalidOperationException("The Launcher did not identify this control run.");
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation); deadline.CancelAfter(TimeSpan.FromSeconds(control.TimeoutSeconds + 30));
                var status = first;
                while (status.ScriptRun?.RunId == run.RunId && status.ScriptRun.Status.Running)
                {
                    await Task.Delay(50, deadline.Token); status = await host.InvokeAsync<LauncherStatus>("launcher.status", cancellationToken: deadline.Token);
                }
                await WriteAsync(Path.Combine(options.Output, "status.json"), status, cancellation);
                if (status.ScriptRun?.RunId != run.RunId || status.ScriptRun.Status.State != "completed") throw new InvalidOperationException("The control did not complete: " + status.ScriptRun?.Status.Error);
                if (options.Command == "verify" && control.ActionDefinition!.Fields.Any(field => status.ScriptObservations?.Any(observation => observation.Key == "verified." + field.Id.ToString("N")) != true))
                    throw new InvalidOperationException("Inspection completed without returning every declared field.");
                Console.WriteLine($"PASS {control.Name}; run {run.RunId:D}.");
                foreach (var observation in status.ScriptObservations ?? []) Console.WriteLine(observation.Label + ": " + observation.Value);
                return status;
            }
            catch (Exception error) { await WriteAsync(Path.Combine(options.Output, "error.json"), new { Error = error.GetBaseException().Message }, CancellationToken.None); throw; }
            finally
            {
                if (attached) try { await host.InvokeAsync<OperationResult>("launcher.detach").WaitAsync(TimeSpan.FromSeconds(10)); }
                    catch (Exception error) { events.Enqueue(new { DetachError = error.Message }); }
                await WriteAsync(Path.Combine(options.Output, "events.json"), events.ToArray(), CancellationToken.None);
            }
        }
        finally { Environment.SetEnvironmentVariable("TRAINER_STUDIO_DATA_ROOT", previousRoot); }
    }
    private static async Task RequireFingerprintAsync(GameProfile profile)
    {
        if (!string.Equals(profile.ExpectedSha256, await BuildFingerprint.ComputeAsync(profile.ExecutablePath), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The game binaries changed. Verify the recipes and build again before using this trainer.");
        foreach (var adapter in profile.Adapters)
        {
            if (!string.Equals(adapter.ExpectedTargetSha256, profile.ExpectedSha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("The adapter does not target the accepted executable/runtime fingerprint.");
            AdapterAssetStore.Verify(adapter);
            AdapterAssetStore.VerifyTargetModules(adapter, profile.ExecutablePath);
        }
    }
    private static string AdapterContract(AdapterDefinition adapter) => JsonSerializer.Serialize(adapter with { AssetRoot = "", LaunchEnabled = false }, JsonDefaults.Options);
    private static void RequireFile(string path) { if (!Path.IsPathFullyQualified(path) || !File.Exists(path)) throw new FileNotFoundException("A required absolute file path is missing.", path); }
    private static void CreateOutput(string path)
    {
        if (Directory.Exists(path) && Directory.EnumerateFileSystemEntries(path).Any()) throw new IOException("Choose a new or empty output folder so prior evidence is preserved.");
        Directory.CreateDirectory(path);
    }
    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    private static Task WriteAsync<T>(string path, T value, CancellationToken cancellation) => File.WriteAllTextAsync(path, JsonSerializer.Serialize(value, Json), cancellation);
}
