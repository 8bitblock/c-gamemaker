using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using BloonsTD6.External;
using Microsoft.CodeAnalysis.CSharp.Scripting;
using Microsoft.CodeAnalysis.Scripting;
using TrainerStudio.App.Services;
using TrainerStudio.Core;

if (args.Length != 1 || !Path.IsPathFullyQualified(args[0]) || !File.Exists(args[0])) throw new ArgumentException("Pass the absolute TrainerWorker executable for unattached compilation.");
string worker = args[0]; int checks = 0;
string directory = Path.Combine(Path.GetTempPath(), "BloonsExternal-Synthetic-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(directory);
try
{
    // These files and script addresses are synthetic fixtures. No target process is opened or run.
    string gameDirectory = Path.Combine(directory, "fake-game"); Directory.CreateDirectory(gameDirectory);
    string executable = Path.Combine(gameDirectory, "SyntheticGame.exe"); await File.WriteAllTextAsync(executable, "Synthetic executable identity, never executed");
    await File.WriteAllTextAsync(Path.Combine(gameDirectory, "GameAssembly.dll"), "Synthetic game module identity");
    await File.WriteAllTextAsync(Path.Combine(gameDirectory, "UnityPlayer.dll"), "Synthetic runtime identity");
    var specification = new ExternalTrainerSpecification
    {
        Name = "Synthetic external pipeline test", ExecutablePath = executable, ExpectedSha256 = await BuildFingerprint.ComputeAsync(executable),
        Modules = [await Module("GameAssembly.dll"), await Module("UnityPlayer.dll")],
        Scripts = new()
        {
            Inspect = "ReportState(\"cash\", \"Cash\", Read<double>(16UL).ToString(System.Globalization.CultureInfo.InvariantCulture));\nReportState(\"lives\", \"Lives\", Read<float>(24UL).ToString(System.Globalization.CultureInfo.InvariantCulture));",
            AddCash = "int amount = Inputs.Get<int>(\"amount\"); Write<double>(16UL, Read<double>(16UL) + amount);",
            SetCash = "Write<double>(16UL, Inputs.Get<int>(\"cash\"));",
            SetLives = "int lives = Inputs.Get<int>(\"lives\"); if (lives > Read<float>(32UL)) throw new ArgumentException(\"Lives exceed the current maximum.\"); Write<float>(24UL, lives);"
        }
    };
    var profile = ExternalControlFactory.Create(specification);
    Check(profile.Controls.Count == 4 && profile.Adapters.Count == 0 && profile.Helpers.Count == 0, "four external controls without adapters or helper assets");
    Check(profile.Controls.All(control => control.Kind == ControlKind.Script && control.ActionDefinition is null && control.UpdateCompatibility is null && control.DisableScript.Length == 0), "custom actions require the exact accepted build");
    Check(profile.Controls.Select(control => control.Id).Distinct().Count() == 4 && ExternalControlFactory.Create(specification).Id == profile.Id, "stable distinct external identities");
    Check(ExternalControlFactory.Create(specification with { IdentityKey = "separate-version" }).Id != profile.Id, "explicit version key creates a separate profile");
    var inspect = profile.Controls[0]; var add = profile.Controls[1]; var cash = profile.Controls[2]; var lives = profile.Controls[3];
    Check(inspect.Parameters.Count == 0 && add.Parameters.Single().Key == "amount" && cash.Parameters.Single().Key == "cash" && lives.Parameters.Single().Key == "lives", "published input keys match the script contract");
    Check(profile.Controls.SelectMany(control => control.Parameters).All(parameter => parameter.ValueKind == ValueKind.Int32 && parameter.Step == "1"), "all mutations require whole-unit inputs");
    var global = new SyntheticExternalGlobals();
    await Run(inspect, []); Check(global.Writes == 0 && global.Observations.SequenceEqual(new[] { "Cash=1155.25", "Lives=200" }), "synthetic inspection reports typed values without writing");
    await Run(add, new() { ["amount"] = "25" }); Check((double)global.Values[16] == 1180.25 && global.Writes == 1, "whole-unit cash addition preserves the existing fractional part");
    await Run(cash, new() { ["cash"] = "1024" }); Check((double)global.Values[16] == 1024 && global.Writes == 2, "whole-unit cash assignment reaches the Float64 value");
    await Run(lives, new() { ["lives"] = "250" }); Check((float)global.Values[24] == 250 && global.Writes == 3, "typed lives input reaches its declared source conversion");
    Reject(() => ScriptInputValidation.Resolve(add.Parameters, new Dictionary<string, string> { ["amount"] = "100001" }), "cash bounds reject out-of-contract values");
    Reject(() => ScriptInputValidation.Resolve(add.Parameters, new Dictionary<string, string> { ["amount"] = "25.5" }), "fractional additions rejected");
    Reject(() => ScriptInputValidation.Resolve(cash.Parameters, new Dictionary<string, string> { ["cash"] = "1024.125" }), "fractional cash assignments rejected");
    await RejectAsync(() => Run(lives, new() { ["lives"] = "301" }), "synthetic script validates lives against the current maximum before writing");
    Check(global.Writes == 3, "failed current-maximum check does not write");
    Reject(() => ScriptInputValidation.Resolve(lives.Parameters, new Dictionary<string, string> { ["lives"] = "NaN" }), "nonfinite lives rejected");
    Reject(() => ExternalControlFactory.Create(specification with { Scripts = new() }), "missing real inspection source rejected");
    Reject(() => ExternalControlFactory.Create(specification with { Scripts = new() { Inspect = "Api.CallGameAction(null);" } }), "adapter command invocation rejected");
    Reject(() => ExternalControlFactory.Create(specification with { Modules = [new("../GameAssembly.dll", new string('A', 64)), specification.Modules[1]] }), "module paths cannot escape the game directory");
    Reject(() => ExternalBuildOptions.Parse(["activate"]), "external build tool has no live activation command");
    Reject(() => ExternalBuildOptions.Parse(["build", "--spec", executable, "--worker", worker, "--output", directory, "--publish"]), "publication requires explicit data root");
    await RejectAsync(() => ExternalBuilder.RequireIdentityAsync(specification with { ExpectedSha256 = new string('0', 64) }), "mismatched accepted fingerprint rejected");
    await RejectAsync(() => ExternalBuilder.RequireIdentityAsync(specification with { Modules = [specification.Modules[0] with { Sha256 = new string('0', 64) }, specification.Modules[1]] }), "mismatched exact module hash rejected");

    string spec = Path.Combine(directory, "synthetic-spec.json"); await File.WriteAllTextAsync(spec, JsonSerializer.Serialize(specification, JsonDefaults.Options));
    string install = Path.Combine(directory, "isolated-install");
    var store = new ProfileStore(install); var initial = await store.LoadAsync();
    var unrelated = new GameProfile { DisplayName = "Existing user project", ExecutablePath = executable, Controls = [new() { Name = "Existing custom action", Kind = ControlKind.Script, Script = "Log(\"preserve\");" }] };
    initial.Profiles.Add(unrelated); await store.SaveAsync(initial);
    var built = await ExternalBuilder.BuildAsync(new(spec, worker, Path.Combine(directory, "evidence"), install, true));
    Check(built.Compilation.Count == 4 && built.Compilation.All(item => item.Success), "four scripts compile through the real unattached worker");
    Check(built.ImportedProfile.Id != profile.Id && built.ImportedProfile.Controls.All(control => profile.Controls.All(original => original.Id != control.Id)), "package import resets profile and control identities");
    Check(built.ImportedProfile.Adapters.Count == 0 && built.ImportedProfile.Controls.All(control => control.UpdateCompatibility is null), "package stays external and exact-build-only");
    var installed = await store.LoadAsync();
    Check(installed.SchemaVersion == 2 && installed.Profiles.Count == 2 && Json(installed.Profiles.Single(item => item.Id == unrelated.Id)) == Json(unrelated), "installation preserves the unrelated existing user project");
    var publications = new PublishedTrainerStore(install); var publication = await publications.LoadAsync(profile.Id);
    Check(Json(publication.Profile) == Json(profile), "published controls retain every source and input definition");
    string libraryBefore = await File.ReadAllTextAsync(store.FilePath); string publicationPath = Path.Combine(install, "published", profile.Id.ToString("D"), "trainer.json");
    string publicationBefore = await File.ReadAllTextAsync(publicationPath);
    var repeat = await ExternalBuilder.InstallAsync(specification, profile, install, true);
    Check(!repeat.DraftAdded && await File.ReadAllTextAsync(store.FilePath) == libraryBefore && await File.ReadAllTextAsync(publicationPath) == publicationBefore, "identical installation is idempotent without republishing");
    string repairRoot = Path.Combine(directory, "source-repair");
    await ExternalBuilder.InstallAsync(specification, profile, repairRoot, true);
    var repairedSpecification = specification with { Scripts = specification.Scripts with { Inspect = specification.Scripts.Inspect + "\n// Corrected generated source." } };
    var repairedProfile = ExternalControlFactory.Create(repairedSpecification);
    await ExternalBuilder.InstallAsync(repairedSpecification, repairedProfile, repairRoot, true, expectedPrevious: profile);
    var repairStore = new ProfileStore(repairRoot); var repairedDocument = await repairStore.LoadAsync();
    Check(Json(repairedDocument.Profiles.Single()) == Json(repairedProfile) && repairedProfile.Id == profile.Id && repairedProfile.Controls.Select(control => control.Id).SequenceEqual(profile.Controls.Select(control => control.Id)), "source repair retains profile/control identities and replaces the exact generated draft");
    var repairPublications = new PublishedTrainerStore(repairRoot);
    Check(Json((await repairPublications.LoadAsync(profile.Id)).Profile) == Json(repairedProfile) && File.Exists(repairStore.BackupPath), "source repair publishes corrected source and preserves the previous library backup");
    string repairedBytes = await File.ReadAllTextAsync(repairStore.FilePath);
    await ExternalBuilder.InstallAsync(repairedSpecification, repairedProfile, repairRoot, true, expectedPrevious: profile);
    Check(await File.ReadAllTextAsync(repairStore.FilePath) == repairedBytes, "source repair can recover or repeat idempotently");
    var renamedSpecification = repairedSpecification with { Name = "Changed contract" };
    await RejectAsync(() => ExternalBuilder.InstallAsync(renamedSpecification, ExternalControlFactory.Create(renamedSpecification), repairRoot, true, expectedPrevious: profile), "source repair refuses unrelated contract changes");
    repairedDocument = await repairStore.LoadAsync(); repairedDocument.Profiles[0].Controls[0].Script += "\n// User custom source."; await repairStore.SaveAsync(repairedDocument);
    string customRepairBytes = await File.ReadAllTextAsync(repairStore.FilePath);
    await RejectAsync(() => ExternalBuilder.InstallAsync(repairedSpecification, repairedProfile, repairRoot, true, expectedPrevious: profile), "source repair refuses custom source");
    Check(await File.ReadAllTextAsync(repairStore.FilePath) == customRepairBytes && Json((await repairPublications.LoadAsync(profile.Id)).Profile) == Json(repairedProfile), "rejected repair preserves custom draft and published source");
    Reject(() => ExternalBuildOptions.Parse(["build", "--spec", spec, "--worker", worker, "--output", directory, "--previous-spec", spec]), "source repair needs an explicit destination");
    installed = await store.LoadAsync(); installed.Profiles.Single(item => item.Id == profile.Id).Controls[0].Script += "\nLog(\"custom edit\");"; await store.SaveAsync(installed);
    libraryBefore = await File.ReadAllTextAsync(store.FilePath);
    await RejectAsync(() => ExternalBuilder.InstallAsync(specification, profile, install, true), "custom same-ID changes reject replacement");
    Check(await File.ReadAllTextAsync(store.FilePath) == libraryBefore && await File.ReadAllTextAsync(publicationPath) == publicationBefore, "rejected replacement preserves draft and publication bytes");

    var invalid = specification with { IdentityKey = "invalid-source", Scripts = new() { Inspect = "this is not valid C#;" } };
    string invalidSpec = Path.Combine(directory, "invalid.json"); await File.WriteAllTextAsync(invalidSpec, JsonSerializer.Serialize(invalid, JsonDefaults.Options));
    string invalidInstall = Path.Combine(directory, "not-installed"); string invalidOutput = Path.Combine(directory, "invalid-output");
    await RejectAsync(() => ExternalBuilder.BuildAsync(new(invalidSpec, worker, invalidOutput, invalidInstall, true)), "compilation errors prevent installation and publication");
    Check(!Directory.Exists(invalidInstall) && File.Exists(Path.Combine(invalidOutput, "compilation.json")), "failed compile retains diagnostics without creating a destination library");
    checks += await ProtectedScriptSelfTests.RunAsync();
    checks += await ResourceWorkshopSelfTests.RunAsync(specification, worker, directory);
    Console.WriteLine($"PASS: {checks} synthetic external builder assertions. No game process was attached, launched, or modified.");

    async Task<ExternalModule> Module(string module) => new(module, Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(Path.Combine(gameDirectory, module)))));
    async Task Run(TrainerControl control, Dictionary<string, string> inputs)
    {
        global.Inputs = new(ScriptInputValidation.Resolve(control.Parameters, inputs));
        await CSharpScript.RunAsync(control.Script, ScriptOptions.Default.AddReferences(typeof(SyntheticExternalGlobals).Assembly, typeof(ITrainerScriptApi).Assembly)
            .AddImports("System", "System.Threading", "System.Threading.Tasks", "TrainerStudio.Core"), global, typeof(SyntheticExternalGlobals));
    }
    string Json<T>(T value) => JsonSerializer.Serialize(value, JsonDefaults.Options);
    void Check(bool condition, string description) { if (!condition) throw new InvalidOperationException(description); checks++; }
    void Reject(Action action, string description) { try { action(); } catch (Exception error) when (error is ArgumentException or InvalidOperationException or InvalidDataException or FormatException or OverflowException) { checks++; return; } throw new InvalidOperationException(description); }
    async Task RejectAsync(Func<Task> action, string description) { try { await action(); } catch (Exception error) when (error is ArgumentException or InvalidOperationException or InvalidDataException or FormatException or OverflowException) { checks++; return; } throw new InvalidOperationException(description); }
}
finally
{
    string owned = Path.GetFullPath(directory), parent = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar);
    if (Path.GetDirectoryName(owned) == parent && Path.GetFileName(owned).StartsWith("BloonsExternal-Synthetic-", StringComparison.Ordinal)) Directory.Delete(owned, recursive: true);
}

public sealed class SyntheticExternalGlobals : ITrainerScriptApi
{
    public ITrainerScriptApi Api => this;
    public ScriptInputs Inputs { get; set; } = new();
    public CancellationToken Cancellation => CancellationToken.None;
    public Dictionary<ulong, object> Values { get; } = new() { [16] = 1155.25d, [24] = 200f, [32] = 300f };
    public int Writes { get; private set; }
    public List<string> Observations { get; } = [];
    public ulong Resolve(AddressRecipe recipe) => throw new InvalidOperationException("This synthetic fixture has no process resolver.");
    public T Read<T>(ulong address) where T : struct => (T)Values[address];
    public void Write<T>(ulong address, T value) where T : struct { Values[address] = value; Writes++; }
    public void Log(object? value) { }
    public void ReportState(string key, string label, string value, string? subject = null) => Observations.Add(label + "=" + value);
    public Task Delay(int milliseconds) => throw new InvalidOperationException("This synthetic fixture does not delay.");
}
