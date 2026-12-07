using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BloonsTD6.Builder;
using Microsoft.CodeAnalysis.CSharp.Scripting;
using Microsoft.CodeAnalysis.Scripting;
using TrainerStudio.App.Services;
using TrainerStudio.Core;

if (args.Length != 1 || !Path.IsPathFullyQualified(args[0]) || !File.Exists(args[0])) throw new ArgumentException("Pass the absolute TrainerWorker executable for unattached compilation checks.");
string worker = args[0]; int checks = 0;
string directory = Path.Combine(Path.GetTempPath(), "BloonsBuilder-Synthetic-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(directory);
try
{
    // These offsets belong only to the in-memory fake API below. They are never resolved in a process.
    var specification = new TrainerSpecification
    {
        Name = "Synthetic builder contract test", ExecutablePath = worker, Fields =
        [
            new() { Name = "Cash", ValueKind = ValueKind.Float64, Minimum = "0", Maximum = "1000000", Recipe = new() { Kind = AddressKind.ModuleOffset, Module = Path.GetFileName(worker), Offset = 16 } },
            new() { Name = "Lives", ValueKind = ValueKind.Int32, Minimum = "1", Maximum = "5000", Recipe = new() { Kind = AddressKind.ModuleOffset, Module = Path.GetFileName(worker), Offset = 20 } }
        ]
    };
    var profile = ControlFactory.Create(specification, await BuildFingerprint.ComputeAsync(worker));
    Check(profile.Controls.Count == 4, "four visual controls");
    var readOnly = ControlFactory.Create(specification with { InspectOnly = true }, profile.ExpectedSha256!);
    Check(readOnly.Controls.Count == 1 && ControlFactory.IsUnchangedInspection(readOnly.Controls[0]), "InspectOnly excludes every mutating action even for fields named Cash/Lives");
    Check(profile.Controls.All(ActionComposerGenerator.MatchesGeneratedSource), "all controls retain generated source hashes");
    Check(profile.Controls.All(control => control.ActionDefinition is { CustomCode: false }), "all actions stay editable in the visual composer");
    var inspect = profile.Controls.Single(control => control.Name == ControlFactory.InspectionName);
    Check(ControlFactory.IsUnchangedInspection(inspect), "read-only verification recognizes inspection");
    var forged = ControlFactory.Copy(inspect); forged.Script += "\nWrite<int>(16UL, 0);";
    forged.ActionDefinition!.GeneratedScriptSha256 = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(forged.Script)));
    Check(!ControlFactory.IsUnchangedInspection(forged), "verification rejects changed source even with a replaced checksum");
    var global = new SyntheticGlobals();
    await Run(inspect, []); Check(global.Writes == 0 && global.Values[16] == 1155 && global.Values[20] == 200, "inspection never writes");
    Check(global.Observations.Any(item => item == "Cash=1155") && global.Observations.Any(item => item == "Lives=200"), "inspection reports real typed results from the synthetic API");
    var add = profile.Controls.Single(control => control.Name == "Add match cash");
    Check(add.Parameters.Single().ValueKind == ValueKind.Float64, "cash input preserves Float64");
    await Run(add, new() { ["amount"] = "25.5" }); Check(global.Values[16] == 1180.5, "typed cash addition");
    var conditional = profile.Controls.Single(control => control.Name == "Add cash if below limit");
    int priorWrites = global.Writes;
    await Run(conditional, new() { ["amount"] = "7.5", ["limit"] = "1000" }); Check(global.Writes == priorWrites, "false condition does not write");
    await Run(conditional, new() { ["amount"] = "7.5", ["limit"] = "2000" }); Check(global.Values[16] == 1188, "true condition adds once");
    var lives = profile.Controls.Single(control => control.Name == "Set match lives");
    await Run(lives, new() { ["lives"] = "250" }); Check(global.Values[20] == 250, "lives input preserves integer type");
    Reject(() => ScriptInputValidation.Resolve(lives.Parameters, new Dictionary<string, string> { ["lives"] = "6000" }), "invalid input bounds rejected");
    var invalid = ControlFactory.Copy(specification); invalid.Fields[0].Recipe.Kind = AddressKind.Absolute;
    Reject(() => ControlFactory.Create(invalid, profile.ExpectedSha256!), "session-only recipes rejected");
    Reject(() => BuilderOptions.Parse(["build", "--spec", worker, "--worker", worker, "--output", directory, "--publish"]), "publication requires explicit data root");
    Reject(() => BuilderOptions.Parse(["verify", "--data-root", directory, "--host", worker, "--profile-id", profile.Id.ToString(), "--pid", "1", "--start-time", "1", "--output", directory, "--inputs", worker]), "read-only verification rejects mutation input options");
    string spec = Path.Combine(directory, "synthetic-spec.json"); await File.WriteAllTextAsync(spec, JsonSerializer.Serialize(specification, JsonDefaults.Options));
    var options = new BuilderOptions("build", Path.Combine(directory, "evidence"), spec, worker, Path.Combine(directory, "isolated-install"), Publish: true);
    var built = await BuilderRunner.BuildAsync(options);
    Check(built.Compilation.Count == 4 && built.Compilation.All(item => item.Success), "all generated scripts compile through the real unattached worker");
    var installed = await new ProfileStore(options.DataRoot).LoadAsync(); Check(installed.SchemaVersion == 2 && installed.Profiles.Single().Id == profile.Id, "schema 2 authoring installed only in isolated test root");
    var publication = await new PublishedTrainerStore(options.DataRoot).LoadAsync(profile.Id); Check(publication.Profile.Controls.Count == 4, "publication includes all controls");
    Check(built.RoundTrippedProfile.Id != profile.Id && built.RoundTrippedProfile.Controls.Select(control => control.Id).Intersect(profile.Controls.Select(control => control.Id)).Count() == 0, "package import assigns new profile/control identities");
    Check(built.RoundTrippedProfile.Controls.All(ActionComposerGenerator.MatchesGeneratedSource), "package roundtrip retains visual recipes and source hashes");
    checks += await AdapterSelfTests.RunAsync(worker, directory);
    Console.WriteLine($"PASS: {checks} synthetic builder assertions. No game process was attached or modified.");

    async Task Run(TrainerControl control, Dictionary<string, string> inputs)
    {
        global.Inputs = new ScriptInputs(ScriptInputValidation.Resolve(control.Parameters, inputs));
        var scriptOptions = ScriptOptions.Default.AddReferences(typeof(SyntheticGlobals).Assembly, typeof(ITrainerScriptApi).Assembly)
            .AddImports("System", "System.Threading", "System.Threading.Tasks", "TrainerStudio.Core");
        await CSharpScript.RunAsync(control.Script, scriptOptions, global, typeof(SyntheticGlobals));
    }
    void Check(bool condition, string description) { if (!condition) throw new InvalidOperationException(description); checks++; }
    void Reject(Action action, string description) { try { action(); } catch (ArgumentException) { checks++; return; } throw new InvalidOperationException(description); }
}
finally
{
    string owned = Path.GetFullPath(directory), parent = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar);
    if (Path.GetDirectoryName(owned) == parent && Path.GetFileName(owned).StartsWith("BloonsBuilder-Synthetic-", StringComparison.Ordinal)) Directory.Delete(owned, true);
}

public sealed class SyntheticGlobals : ITrainerScriptApi
{
    public ITrainerScriptApi Api => this;
    public ScriptInputs Inputs { get; set; } = new();
    public CancellationToken Cancellation => CancellationToken.None;
    public Dictionary<ulong, double> Values { get; } = new() { [16] = 1155, [20] = 200 };
    public int Writes { get; private set; }
    public List<string> Observations { get; } = [];
    public ulong Resolve(AddressRecipe recipe) => checked((ulong)recipe.Offset);
    public T Read<T>(ulong address) where T : struct => (T)Convert.ChangeType(Values[address], typeof(T), CultureInfo.InvariantCulture);
    public void Write<T>(ulong address, T value) where T : struct { Values[address] = Convert.ToDouble(value, CultureInfo.InvariantCulture); Writes++; }
    public void Log(object? value) { }
    public void ReportState(string key, string label, string value, string? subject = null) => Observations.Add(label + "=" + value);
    public Task Delay(int milliseconds) => throw new InvalidOperationException("These controls must not delay.");
}
