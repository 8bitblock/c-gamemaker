using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using TrainerStudio.App.Services;
using TrainerStudio.Core;

namespace BloonsTD6.External;

internal sealed record ExternalCompilation(Guid ControlId, string Name, string SourceSha256, bool Success, IReadOnlyList<ScriptDiagnostic> Diagnostics);
internal sealed record ExternalBuildResult(GameProfile Profile, GameProfile ImportedProfile, string Package, IReadOnlyList<ExternalCompilation> Compilation);

internal static class ExternalBuilder
{
    private static readonly JsonSerializerOptions Json = new(JsonDefaults.Options) { WriteIndented = true };

    internal static async Task<ExternalBuildResult> BuildAsync(ExternalBuildOptions options, CancellationToken cancellation = default)
    {
        if (options.Publish && options.DataRoot is null) throw new ArgumentException("Publishing requires an explicit --data-root.");
        RequireFile(options.Specification); RequireFile(options.Worker);
        RequireAbsolute(options.Output); if (options.DataRoot is not null) RequireAbsolute(options.DataRoot);
        if (new FileInfo(options.Specification).Length > 1_500_000) throw new InvalidDataException("The external specification exceeds 1.5 MB.");
        var specification = JsonSerializer.Deserialize<ExternalTrainerSpecification>(await File.ReadAllTextAsync(options.Specification, cancellation),
            new JsonSerializerOptions(JsonDefaults.Options) { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow }) ?? throw new InvalidDataException("An external trainer specification is required.");
        var profile = ExternalControlFactory.Create(specification);
        await RequireIdentityAsync(specification, cancellation);
        GameProfile? expectedPrevious = null;
        if (options.PreviousSpecification is { } previousPath)
        {
            if (options.DataRoot is null) throw new ArgumentException("Repairing a previous generated trainer requires an explicit data root.");
            RequireFile(previousPath);
            if (new FileInfo(previousPath).Length > 1_500_000) throw new InvalidDataException("The previous specification exceeds 1.5 MB.");
            var previousSpecification = JsonSerializer.Deserialize<ExternalTrainerSpecification>(await File.ReadAllTextAsync(previousPath, cancellation),
                new JsonSerializerOptions(JsonDefaults.Options) { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow }) ?? throw new InvalidDataException("A previous generated specification is required.");
            await RequireIdentityAsync(previousSpecification, cancellation);
            expectedPrevious = ExternalControlFactory.Create(previousSpecification);
            ValidateSourceRepair(expectedPrevious, profile);
        }
        CreateOutput(options.Output);
        await WriteAsync(Path.Combine(options.Output, "verified-input.json"), specification, cancellation);
        await WriteAsync(Path.Combine(options.Output, "profile.json"), profile, cancellation);

        var compilation = new List<ExternalCompilation>();
        await using (var worker = new RpcClient(options.Worker))
        {
            await RequireUnattachedAsync(worker, cancellation);
            foreach (var control in profile.Controls)
            {
                await File.WriteAllTextAsync(Path.Combine(options.Output, control.Id.ToString("N") + ".csx"), control.Script, cancellation);
                var result = await worker.InvokeAsync<ScriptCompileResult>("script.compile", new ScriptCompileRequest(control.Script), cancellation)
                    .WaitAsync(TimeSpan.FromSeconds(45), cancellation);
                compilation.Add(new(control.Id, control.Name, ExternalControlFactory.Hash(control.Script), result.Success, result.Diagnostics));
                Console.WriteLine($"{(result.Success ? "PASS" : "FAIL")} compile: {control.Name}");
            }
            await RequireUnattachedAsync(worker, cancellation);
        }
        await WriteAsync(Path.Combine(options.Output, "compilation.json"), compilation, cancellation);
        if (compilation.Any(item => !item.Success)) throw new InvalidOperationException("Compilation failed; no trainer was installed or published. Review compilation.json.");
        await RequireIdentityAsync(specification, cancellation);

        var staging = new ProfileStore(Path.Combine(options.Output, "staging")); var stagingDocument = await staging.LoadAsync();
        stagingDocument.SchemaVersion = 2; stagingDocument.Profiles.Add(profile); await staging.SaveAsync(stagingDocument);
        var saved = (await staging.LoadAsync()).Profiles.Single();
        if (Contract(saved) != Contract(profile)) throw new InvalidDataException("The saved trainer differs from the supplied script and input contract.");
        string package = Path.Combine(options.Output, "BloonsTD6.External.trainer.zip");
        await new TrainerPackageService(staging).ExportAsync(saved, package);
        using (var archive = ZipFile.OpenRead(package))
            if (archive.Entries.Count != 1 || archive.Entries[0].FullName != "project.json") throw new InvalidDataException("An external trainer package must contain only its project, without adapter assets.");

        var roundtrip = new ProfileStore(Path.Combine(options.Output, "roundtrip")); var roundtripDocument = await roundtrip.LoadAsync();
        var imported = await new TrainerPackageService(roundtrip).ImportAsync(package, profile.ExecutablePath);
        if (imported.Id == profile.Id || imported.ExpectedSha256 is not null || imported.Controls.Count != profile.Controls.Count || imported.Adapters.Count != 0)
            throw new InvalidDataException("Import did not preserve the external trainer while resetting identity and build acceptance.");
        for (int i = 0; i < profile.Controls.Count; i++)
        {
            var before = profile.Controls[i]; var after = imported.Controls[i];
            if (before.Id == after.Id || Contract(before) != Contract(after with { Id = before.Id }))
                throw new InvalidDataException("Package import changed an external script, input definition, or action setting.");
        }
        await RequireIdentityAsync(specification, cancellation);
        imported.ExpectedSha256 = specification.ExpectedSha256.ToUpperInvariant();
        roundtripDocument.SchemaVersion = 2; roundtripDocument.Profiles.Add(imported); await roundtrip.SaveAsync(roundtripDocument);
        var publication = new PublishedTrainerStore(roundtrip.Root); await publication.PublishAsync(imported);
        if (Contract((await publication.LoadAsync(imported.Id)).Profile) != Contract(imported)) throw new InvalidDataException("Publication changed the external trainer contract.");
        await WriteAsync(Path.Combine(options.Output, "build-report.json"), new
        {
            profile.Id, profile.DisplayName, profile.ExecutablePath, profile.ExpectedSha256, specification.Modules,
            Controls = profile.Controls.Select(control => new { control.Id, control.Name, control.Parameters, control.TimeoutSeconds, SourceSha256 = ExternalControlFactory.Hash(control.Script) }),
            CompiledScripts = compilation.Count, Package = package, ImportedProfileId = imported.Id,
            PackageRoundTripVerified = true, IsolatedPublicationVerified = true,
            RuntimeActions = "None. Only memory.status and script.compile were sent to an unattached worker.",
            LiveVerification = "Not performed by this builder. Compilation and packaging are not proof of game behavior."
        }, cancellation);

        if (options.DataRoot is not null)
        {
            var result = await InstallAsync(specification, profile, options.DataRoot, options.Publish, cancellation, expectedPrevious);
            await WriteAsync(Path.Combine(options.Output, "installed.json"), new { profile.Id, DataRoot = Path.GetFullPath(options.DataRoot), result.DraftAdded, result.Published, SourceRepairRequested = expectedPrevious is not null }, cancellation);
        }
        Console.WriteLine($"Built {profile.Controls.Count} external controls; profile {profile.Id:D}. Package: {package}");
        return new(profile, imported, package, compilation);
    }

    internal static async Task<(bool DraftAdded, bool Published)> InstallAsync(ExternalTrainerSpecification specification, GameProfile profile, string dataRoot, bool publish, CancellationToken cancellation = default, GameProfile? expectedPrevious = null)
    {
        RequireAbsolute(dataRoot); await RequireIdentityAsync(specification, cancellation);
        if (Contract(ExternalControlFactory.Create(specification)) != Contract(profile)) throw new InvalidOperationException("Installation requires the exact generated external profile.");
        if (expectedPrevious is not null) ValidateSourceRepair(expectedPrevious, profile);
        var destination = new ProfileStore(dataRoot); var document = await destination.LoadAsync();
        var previous = document.Profiles.SingleOrDefault(item => item.Id == profile.Id);
        if (previous is not null && !Matches(previous)) throw new InvalidOperationException("This external trainer identity contains different or custom changes. Its draft and publication were preserved. Use a new IdentityKey for a separate verified version.");
        var publications = new PublishedTrainerStore(dataRoot); PublishedTrainerSnapshot? previousPublication = null;
        try { previousPublication = await publications.LoadAsync(profile.Id); }
        catch (FileNotFoundException) { }
        if (previousPublication is not null && !Matches(previousPublication.Profile)) throw new InvalidOperationException("The existing publication differs from this external trainer. It was preserved; use a new IdentityKey for a separate version.");
        bool added = previous is null;
        if (added)
        {
            document.SchemaVersion = 2; document.Profiles.Add(ExternalControlFactory.Copy(profile)); await destination.SaveAsync(document);
        }
        else if (Contract(previous) != Contract(profile))
        {
            document.Profiles[document.Profiles.FindIndex(item => item.Id == profile.Id)] = ExternalControlFactory.Copy(profile);
            await destination.SaveAsync(document);
        }
        if (publish && (previousPublication is null || Contract(previousPublication.Profile) != Contract(profile))) { await RequireIdentityAsync(specification, cancellation); await publications.PublishAsync(profile); }
        return (added, publish || previousPublication is not null);
        bool Matches(GameProfile current) => Contract(current) == Contract(profile) || expectedPrevious is not null && Contract(current) == Contract(expectedPrevious);
    }

    private static void ValidateSourceRepair(GameProfile previous, GameProfile replacement)
    {
        var sourceOnly = ExternalControlFactory.Copy(previous);
        if (sourceOnly.Controls.Count != replacement.Controls.Count) throw new InvalidOperationException("Source repair cannot change the control contract.");
        for (int i = 0; i < sourceOnly.Controls.Count; i++) sourceOnly.Controls[i] = sourceOnly.Controls[i] with { Script = replacement.Controls[i].Script };
        if (Contract(sourceOnly) != Contract(replacement)) throw new InvalidOperationException("Source repair must preserve profile/control identities, inputs, bindings, settings, and build acceptance.");
    }

    internal static async Task RequireIdentityAsync(ExternalTrainerSpecification specification, CancellationToken cancellation = default)
    {
        ExternalControlFactory.ValidateSpecification(specification);
        if (!specification.ExpectedSha256.Equals(await BuildFingerprint.ComputeAsync(specification.ExecutablePath).WaitAsync(cancellation), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The accepted executable/runtime fingerprint does not match. Re-verify the external script contract against the current game build.");
        string directory = Path.GetDirectoryName(Path.GetFullPath(specification.ExecutablePath))!;
        foreach (var module in specification.Modules)
        {
            string path = Path.Combine(directory, module.Module); RequireFile(path);
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (!module.Sha256.Equals(Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellation)), StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("The exact " + module.Module + " hash differs from the verified external script contract.");
        }
    }

    private static async Task RequireUnattachedAsync(RpcClient worker, CancellationToken cancellation)
    {
        if ((await worker.InvokeAsync<MemoryStatus>("memory.status", cancellationToken: cancellation)).Attached)
            throw new InvalidOperationException("The compilation worker unexpectedly attached to a target.");
    }
    private static string Contract<T>(T value) => JsonSerializer.Serialize(value, JsonDefaults.Options);
    private static void RequireAbsolute(string path) { if (!Path.IsPathFullyQualified(path)) throw new ArgumentException("Every builder path must be absolute."); }
    private static void RequireFile(string path) { RequireAbsolute(path); if (!File.Exists(path)) throw new FileNotFoundException("A required file is missing.", path); }
    private static void CreateOutput(string path)
    {
        if (Directory.Exists(path) && Directory.EnumerateFileSystemEntries(path).Any()) throw new IOException("Choose a new or empty output folder so earlier evidence is preserved.");
        Directory.CreateDirectory(path);
    }
    private static Task WriteAsync<T>(string path, T value, CancellationToken cancellation) => File.WriteAllTextAsync(path, JsonSerializer.Serialize(value, Json), cancellation);
}
