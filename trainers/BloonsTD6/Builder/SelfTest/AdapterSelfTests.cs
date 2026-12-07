using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using BloonsTD6.Builder;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Scripting;
using Microsoft.CodeAnalysis.Scripting;
using TrainerStudio.App.Services;
using TrainerStudio.Core;

internal static class AdapterSelfTests
{
    internal static async Task<int> RunAsync(string worker, string root)
    {
        int checks = 0;
        string fingerprint = await BuildFingerprint.ComputeAsync(worker);
        var adapter = await CreateSyntheticAdapterAsync(worker, root, fingerprint);
        var specification = new TrainerSpecification { Name = "Synthetic adapter builder contract test", ExecutablePath = worker, Adapter = adapter };
        var profile = ControlFactory.Create(specification, fingerprint);
        Check(profile.Controls.Count == 5 && profile.Helpers.Count == 0 && profile.Adapters.Count == 1, "adapter specification generates five adapter controls without raw-memory helpers");
        Check(profile.Controls.All(control => control.UpdateCompatibility is null && control.ActionDefinition is { Fields.Count: 0, CustomCode: false } && ActionComposerGenerator.MatchesGeneratedSource(control)), "adapter actions remain visual and require the exact accepted build");
        Check(profile.Controls.SelectMany(control => control.Parameters).All(input => input.Kind == TrainerParameterKind.Number && input.ValueKind == ValueKind.Float64), "adapter wire numeric types become exact Float64 input declarations");
        var inspect = profile.Controls.Single(control => control.Name == ControlFactory.AdapterInspectionName);
        Check(!ControlFactory.IsUnchangedInspection(inspect), "raw-only verifier never authorizes adapter inspection");
        var disguised = ControlFactory.Copy(inspect); disguised.Name = ControlFactory.InspectionName;
        Check(!ControlFactory.IsUnchangedInspection(disguised), "renaming an adapter inspection cannot enter the raw-only verifier");
        var readOnly = ControlFactory.Create(specification with { InspectOnly = true }, fingerprint);
        Check(readOnly.Controls.Count == 1 && readOnly.Controls[0].Parameters.Count == 0 &&
            ActionComposerGenerator.Flatten(readOnly.Controls[0].ActionDefinition!.OnSteps).All(step => step.Kind != ActionStepKind.AdapterCommand || step.CommandId == "inspect"), "adapter InspectOnly excludes every mutating command");
        Check(BuilderOptions.Parse(["activate", "--data-root", root, "--host", worker, "--profile-id", profile.Id.ToString(), "--control-id", inspect.Id.ToString(), "--pid", "1", "--start-time", "1", "--output", root]).Inputs is null,
            "explicit activation accepts a parameterless adapter inspection without an input file");
        var globals = new AdapterSyntheticGlobals(profile.Adapters.Single());
        await Run(inspect, []);
        Check(globals.Commands.SequenceEqual(new[] { "inspect", "inspect", "inspect" }) && globals.Mutations == 0, "inspection makes three separate read-only calls");
        Check(globals.Observations.Select(item => item.Label + "=" + item.Value).SequenceEqual(new[] { "Cash=1155", "Lives=200", "Shield=25" }) &&
            globals.Observations.All(item => item.Subject == "Adapter inspection: separate read"), "inspection reports each typed result with its separate-read subject");
        var add = profile.Controls.Single(control => control.Name == "Add match cash");
        Check(add.Parameters.Single().Minimum == "0" && add.Parameters.Single().Maximum == "100000", "add-cash input inherits declared command bounds");
        int previousCalls = globals.Commands.Count;
        await Run(add, new() { ["amount"] = "25.5" });
        Check(globals.Commands.Count == previousCalls + 1 && globals.Commands[^1] == "add-cash" && globals.Cash == 1180.5 && globals.Mutations == 1, "add-cash invokes its mutating command exactly once");
        var conditional = profile.Controls.Single(control => control.Name == "Add cash if below limit");
        previousCalls = globals.Commands.Count;
        await Run(conditional, new() { ["amount"] = "7.5", ["limit"] = "1000" });
        Check(globals.Commands.Count == previousCalls + 1 && globals.Mutations == 1 && globals.Observations[^1].Value == "1180.5", "false condition performs only inspection and reports its result");
        previousCalls = globals.Commands.Count;
        await Run(conditional, new() { ["amount"] = "7.5", ["limit"] = "2000" });
        Check(globals.Commands.Skip(previousCalls).SequenceEqual(new[] { "inspect", "add-cash" }) && globals.Cash == 1188 && globals.Mutations == 2, "true condition performs one inspection and exactly one cash mutation");
        await Run(profile.Controls.Single(control => control.Name == "Set match lives"), new() { ["lives"] = "250" });
        Check(globals.Lives == 250 && globals.Mutations == 3 && globals.Observations[^1].Label == "Lives", "set-lives reports the returned typed post-call value");
        await Run(profile.Controls.Single(control => control.Name == "Set match cash"), new() { ["cash"] = "1400.25" });
        Check(globals.Cash == 1400.25 && globals.Mutations == 4, "set-cash preserves a fractional Float64 value");
        Reject(() => ScriptInputValidation.Resolve(add.Parameters, new Dictionary<string, string> { ["amount"] = "100001" }), "input values above the adapter's published range are rejected");
        Reject(() => ScriptInputValidation.Resolve(add.Parameters, new Dictionary<string, string> { ["amount"] = "NaN" }), "nonfinite adapter input values are rejected");
        globals.FailInspection = true; previousCalls = globals.Mutations;
        try { await Run(conditional, new() { ["amount"] = "10", ["limit"] = "2000" }); throw new Exception("An unsuccessful inspection must stop the sequence."); }
        catch (InvalidOperationException error) when (error.Message == "Synthetic inspection failed.") { Check(globals.Mutations == previousCalls, "failed inspection stops conditional mutation without retry"); }
        globals.FailInspection = false;
        globals.InvalidInspectionValue = true;
        try { await Run(conditional, new() { ["amount"] = "10", ["limit"] = "2000" }); throw new Exception("An invalid numeric result must stop the sequence."); }
        catch (InvalidDataException) { Check(globals.Mutations == previousCalls, "malformed typed results stop conditional mutation"); }
        globals.InvalidInspectionValue = false;
        var invalid = ControlFactory.Copy(specification); invalid.Adapter!.Commands.Single(command => command.Id == "inspect").Mutates = true;
        Reject(() => ControlFactory.Create(invalid, fingerprint), "an inspect command marked as mutating is rejected");
        invalid = ControlFactory.Copy(specification); invalid.Adapter!.Commands.Single(command => command.Id == "inspect").Results.RemoveAt(2);
        Reject(() => ControlFactory.Create(invalid, fingerprint), "inspection must declare all three typed results");
        invalid = ControlFactory.Copy(specification); invalid.Adapter!.ExpectedTargetSha256 = new string('0', 64);
        Reject(() => ControlFactory.Create(invalid, fingerprint), "an adapter for a different target fingerprint is rejected");
        invalid = ControlFactory.Copy(specification); invalid.Fields.Add(new());
        Reject(() => ControlFactory.Create(invalid, fingerprint), "raw fields and adapter definitions cannot be mixed");
        var limited = ControlFactory.Copy(specification); limited.Adapter!.Commands.RemoveAll(command => command.Id == "set-cash");
        Check(ControlFactory.Create(limited, fingerprint).Controls.Count == 4, "undeclared optional set-cash command creates no action");
        string spec = Path.Combine(root, "synthetic-adapter-spec.json");
        await File.WriteAllTextAsync(spec, JsonSerializer.Serialize(specification, JsonDefaults.Options));
        var options = new BuilderOptions("build", Path.Combine(root, "adapter-evidence"), spec, worker, Path.Combine(root, "adapter-isolated-install"), Publish: true);
        var built = await BuilderRunner.BuildAsync(options);
        Check(built.Compilation.Count == 5 && built.Compilation.All(item => item.Success), "five adapter scripts compile in the real unattached worker");
        Check(built.RoundTrippedProfile.Adapters.Single().Id == adapter.Id && !built.RoundTrippedProfile.Adapters.Single().LaunchEnabled &&
            built.RoundTrippedProfile.Controls.All(ActionComposerGenerator.MatchesGeneratedSource), "package roundtrip preserves adapter identities and generated scripts with imported launch disabled");
        var installed = (await new ProfileStore(options.DataRoot).LoadAsync()).Profiles.Single();
        Check(installed.Adapters.Single().AssetRoot.StartsWith(options.DataRoot!, StringComparison.OrdinalIgnoreCase), "installed draft owns a copy of its adapter assets");
        var published = await new PublishedTrainerStore(options.DataRoot).LoadAsync(profile.Id);
        Check(published.Profile.Controls.Count == 5 && published.Profile.Adapters.Single().AssetRoot.StartsWith(Path.Combine(options.DataRoot!, "published"), StringComparison.OrdinalIgnoreCase), "publication owns an immutable copy of adapter assets");
        Check(File.Exists(AdapterAssetStore.EntryPath(built.RoundTrippedProfile.Adapters.Single())), "package import verifies and materializes the built adapter asset");
        Console.WriteLine($"PASS: {checks} synthetic adapter-builder assertions; no game or adapter process invoked.");
        return checks;

        async Task Run(TrainerControl control, Dictionary<string, string> inputs)
        {
            globals.Inputs = new(ScriptInputValidation.Resolve(control.Parameters, inputs));
            var options = ScriptOptions.Default.AddReferences(typeof(AdapterSyntheticGlobals).Assembly, typeof(ITrainerScriptApi).Assembly)
                .AddImports("System", "System.Threading", "System.Threading.Tasks", "TrainerStudio.Core");
            await CSharpScript.RunAsync(control.Script, options, globals, typeof(AdapterSyntheticGlobals));
        }
        void Check(bool condition, string description) { if (!condition) throw new InvalidOperationException(description); checks++; }
        void Reject(Action action, string description)
        {
            try { action(); }
            catch (Exception error) when (error is ArgumentException or FormatException or OverflowException) { checks++; return; }
            throw new InvalidOperationException(description);
        }
    }

    private static async Task<AdapterDefinition> CreateSyntheticAdapterAsync(string worker, string root, string fingerprint)
    {
        // Build an inert fixture assembly from real source for packaging checks.
        // Game commands are executed only by AdapterSyntheticGlobals below.
        const string source = "public static class SyntheticAdapterFixture { public const string Purpose = \"Unexecuted packaging fixture\"; }";
        string directory = Path.Combine(root, "synthetic-adapter-build"); Directory.CreateDirectory(directory);
        string asset = Path.Combine(directory, "SyntheticAdapterFixture.dll");
        using (var output = File.Create(asset))
        {
            var compilation = CSharpCompilation.Create("SyntheticAdapterFixture", [CSharpSyntaxTree.ParseText(source)],
                [MetadataReference.CreateFromFile(typeof(object).Assembly.Location)], new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
            var result = compilation.Emit(output);
            if (!result.Success) throw new InvalidOperationException(string.Join(Environment.NewLine, result.Diagnostics));
        }
        var adapter = new AdapterDefinition
        {
            Id = ControlFactory.Identity("synthetic-adapter"), Name = "Synthetic match adapter fixture", Runtime = AdapterRuntime.CoreClr,
            Sources = [new("Fixture.cs", source)], AssetRoot = directory, EntryPoint = Path.GetFileName(asset), ExpectedTargetSha256 = fingerprint, LaunchEnabled = true,
            Commands =
            [
                new() { Id = "inspect", Name = "Inspect", Results = [Number("cash", "Cash"), Number("lives", "Lives"), Number("shield", "Shield")] },
                new() { Id = "add-cash", Name = "Add cash", Mutates = true, Arguments = [Number("amount", "Cash to add", "0", "100000", "25")], Results = [Number("cash", "Cash")] },
                new() { Id = "set-lives", Name = "Set lives", Mutates = true, Arguments = [Number("lives", "Lives", "1", "10000", "200")], Results = [Number("lives", "Lives")] },
                new() { Id = "set-cash", Name = "Set cash", Mutates = true, Arguments = [Number("cash", "Cash", "0", "1000000", "1000")], Results = [Number("cash", "Cash")] }
            ]
        };
        adapter.Assets.Add(new(adapter.EntryPoint, Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(asset)))));
        adapter.RequiredModules.Add(new(Path.GetFileName(worker), Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(worker)))));
        adapter.BuiltSourceSha256 = AdapterValidation.SourceHash(adapter);
        AdapterAssetStore.Verify(adapter);
        return adapter;
    }

    private static AdapterArgumentDefinition Number(string key, string label, string minimum = "", string maximum = "", string defaultValue = "") =>
        new() { Key = key, Label = label, Kind = AdapterArgumentKind.Number, NumericType = ValueKind.Float64, Minimum = minimum, Maximum = maximum, DefaultValue = defaultValue };
}

public sealed class AdapterSyntheticGlobals(AdapterDefinition adapter) : ITrainerScriptApi
{
    public ITrainerScriptApi Api => this;
    public ScriptInputs Inputs { get; set; } = new();
    public CancellationToken Cancellation => CancellationToken.None;
    public double Cash { get; private set; } = 1155;
    public double Lives { get; private set; } = 200;
    public double Shield { get; private set; } = 25;
    public int Mutations { get; private set; }
    public bool FailInspection { get; set; }
    public bool InvalidInspectionValue { get; set; }
    public List<string> Commands { get; } = [];
    public List<(string Label, string Value, string? Subject)> Observations { get; } = [];
    public AdapterCallResult CallGameAction(AdapterCallRequest request)
    {
        var inputs = AdapterValidation.Arguments(adapter, request);
        Commands.Add(request.CommandId);
        if (request.CommandId == "inspect" && FailInspection) return new(false, "Synthetic inspection failed.", new Dictionary<string, string>());
        switch (request.CommandId)
        {
            case "inspect": break;
            case "add-cash": Cash += double.Parse(inputs["amount"], CultureInfo.InvariantCulture); Mutations++; break;
            case "set-lives": Lives = double.Parse(inputs["lives"], CultureInfo.InvariantCulture); Mutations++; break;
            case "set-cash": Cash = double.Parse(inputs["cash"], CultureInfo.InvariantCulture); Mutations++; break;
            default: throw new InvalidOperationException("Unexpected synthetic command.");
        }
        var values = new Dictionary<string, string>
        {
            ["cash"] = InvalidInspectionValue && request.CommandId == "inspect" ? "not a number" : Cash.ToString(CultureInfo.InvariantCulture),
            ["lives"] = Lives.ToString(CultureInfo.InvariantCulture), ["shield"] = Shield.ToString(CultureInfo.InvariantCulture)
        };
        var result = new AdapterCallResult(true, "Synthetic command completed.", values); AdapterValidation.ValidateResult(adapter, request.CommandId, result); return result;
    }
    public ulong Resolve(AddressRecipe recipe) => throw new InvalidOperationException("Adapter controls must not resolve raw memory.");
    public T Read<T>(ulong address) where T : struct => throw new InvalidOperationException("Adapter controls must not read raw memory.");
    public void Write<T>(ulong address, T value) where T : struct => throw new InvalidOperationException("Adapter controls must not write raw memory.");
    public void Log(object? value) { }
    public void ReportState(string key, string label, string value, string? subject = null) => Observations.Add((label, value, subject));
    public Task Delay(int milliseconds) => throw new InvalidOperationException("These controls must not delay.");
}
