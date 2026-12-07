using System.Globalization;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Scripting;
using Microsoft.CodeAnalysis.Scripting;
using TrainerStudio.Core;

namespace BloonsTD6.External;

internal static class ResourceWorkshopSelfTests
{
    internal static async Task<int> RunAsync(ExternalTrainerSpecification baseSpecification, string worker, string temporaryDirectory)
    {
        int checks = 0;
        string helper = await File.ReadAllTextAsync(ProtectedScriptSelfTests.FindSource());
        string Source(string operation, string input = "0", string secondary = "0") =>
            $"new ProtectedBtdMatch(Api).Run(\"{operation}\", {input}, {secondary});\n{helper}";
        string Input(string key) => $"Inputs.Get<int>(\"{key}\")";
        var specification = baseSpecification with
        {
            Name = "Synthetic Resource Workshop", IdentityKey = "resource-workshop-synthetic-v1",
            Scripts = new()
            {
                Inspect = Source("inspect"), AddCash = Source("add-cash", Input("amount")),
                SetCash = Source("set-cash", Input("cash")), SetLives = Source("set-lives", Input("lives")),
                TopUpCash = Source("top-up-cash", Input("cash")), SpendCash = Source("spend-cash", Input("amount")),
                ScaleCash = Source("scale-cash", Input("percent")), CapCash = Source("cap-cash", Input("cash")),
                HealLives = Source("heal-lives", Input("amount")), LoseLives = Source("lose-lives", Input("amount")),
                RestoreLives = Source("restore-lives"), PercentLives = Source("percent-lives", Input("percent")),
                Rescue = Source("rescue", Input("threshold"), Input("cash")), GlassCannon = Source("glass-cannon", Input("cash")),
                BuyLives = Source("buy-lives", Input("amount"), Input("price")), SellLives = Source("sell-lives", Input("amount"), Input("price"))
            }
        };
        var profile = ExternalControlFactory.Create(specification);
        Check(profile.Controls.Count == 16 && profile.Controls.Select(control => control.Id).Distinct().Count() == 16, "workshop provides sixteen stable distinct controls");
        Check(profile.Id != ExternalControlFactory.Create(baseSpecification).Id, "workshop identity preserves existing external trainer");
        Check(profile.Controls.All(control => control.UpdateCompatibility is null && control.ActionDefinition is null), "every workshop control retains exact-build acceptance");
        foreach (var control in profile.Controls) ScriptInputValidation.Resolve(control.Parameters);
        Check(profile.Controls.Where(control => control.Parameters.Count == 2).Count() == 3, "rescue and both trades publish both adjustable inputs");
        string specificationPath = Path.Combine(temporaryDirectory, "workshop-specification.json");
        await File.WriteAllTextAsync(specificationPath, JsonSerializer.Serialize(specification, JsonDefaults.Options));
        var built = await ExternalBuilder.BuildAsync(new(specificationPath, worker, Path.Combine(temporaryDirectory, "workshop-build"), null, false));
        Check(built.Compilation.Count == 16 && built.Compilation.All(result => result.Success), "all sixteen actual helper scripts compile in the unattached worker");
        Check(built.ImportedProfile.Controls.Count == 16 && File.Exists(built.Package), "all sixteen controls survive package round-trip and isolated publication");

        var script = CSharpScript.Create("new ProtectedBtdMatch(Api).Run(Inputs.Get<string>(\"operation\"), Inputs.Get<int>(\"input\"), Inputs.Get<int>(\"secondary\"));\n" + helper,
            ScriptOptions.Default.AddReferences(typeof(ProtectedScriptFixture).Assembly, typeof(ITrainerScriptApi).Assembly)
                .AddImports("System", "System.Threading", "System.Threading.Tasks", "TrainerStudio.Core"), typeof(ProtectedScriptFixture));
        // The operation is supplied as a normal string input, not a source fragment from the user.
        var errors = script.Compile().Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).ToArray();
        Check(errors.Length == 0, "resource helper fixture compiles: " + string.Join("; ", errors.Select(error => error.ToString())));

        await Case("top-up-cash", 5000, 0, 1155.25, 100, 5000, 100);
        await Case("top-up-cash", 500, 0, 1155.25, 100, 1155.25, 100);
        await Case("spend-cash", 500, 0, 1155.25, 100, 655.25, 100);
        await Case("scale-cash", 150, 0, 1155.25, 100, 1732, 100);
        await Case("scale-cash", 0, 0, 1155.25, 100, 0, 100);
        await Case("cap-cash", 1000, 0, 1155.25, 100, 1000, 100);
        await Case("cap-cash", 5000, 0, 1155.25, 100, 1155.25, 100);
        await Case("heal-lives", 25, 0, 1155.25, 100, 1155.25, 125);
        await Case("heal-lives", 10000, 0, 1155.25, 100, 1155.25, 200);
        await Case("lose-lives", 25, 0, 1155.25, 100, 1155.25, 75);
        await Case("lose-lives", 10000, 0, 1155.25, 100, 1155.25, 1);
        await Case("restore-lives", 0, 0, 1155.25, 100, 1155.25, 200);
        await Case("restore-lives", 0, 0, 1155.25, 200, 1155.25, 200);
        await Case("percent-lives", 25, 0, 1155.25, 100, 1155.25, 50);
        await Case("rescue", 25, 5000, 1155.25, 20, 5000, 200);
        await Case("rescue", 25, 5000, 1155.25, 26, 1155.25, 26);
        await Case("rescue", 25, 500, 1155.25, 25, 1155.25, 200);
        await Case("glass-cannon", 10000, 0, 1155.25, 100, 10000, 1);
        await Case("buy-lives", 10, 100, 1155.25, 100, 155.25, 110);
        await Case("buy-lives", 10, 100, 1155.25, 195, 655.25, 200);
        await Case("buy-lives", 10, 100, 1155.25, 200, 1155.25, 200);
        await Case("sell-lives", 10, 100, 1155.25, 100, 2155.25, 90);
        await Case("sell-lives", 10, 100, 1155.25, 5, 1555.25, 1);
        await Case("sell-lives", 10, 100, 1155.25, 1, 1155.25, 1);

        foreach (var action in new[] { ("spend-cash", 2000, 0), ("buy-lives", 100, 100), ("sell-lives", 100, 10000),
            ("scale-cash", 501, 0), ("percent-lives", 0, 0), ("rescue", 25, -1), ("buy-lives", 10, 0), ("top-up-cash", -1, 0),
            ("heal-lives", 0, 0), ("unknown", 0, 0) })
        {
            using var fixture = Fixture(1155.25, 150); var before = fixture.Snapshot();
            await Reject(fixture, action.Item1, action.Item2, action.Item3);
            Check(fixture.CompareCalls == 0 && fixture.Unchanged(before), action + " rejects before committing any resource changes");
        }
        using (var fixture = Fixture(900000, 100))
        {
            var before = fixture.Snapshot(); await Reject(fixture, "scale-cash", 200, 0);
            Check(fixture.CompareCalls == 0 && fixture.Unchanged(before), "cash multiplication rejects overflow instead of clipping or partially applying");
        }
        using (var fixture = Fixture(1155.25, 0))
        {
            var before = fixture.Snapshot(); await Reject(fixture, "restore-lives", 0, 0);
            Check(fixture.CompareCalls == 0 && fixture.Unchanged(before), "workshop never claims to revive a lost match");
        }
        using (var fixture = Fixture(1155.25, 20))
        {
            Dictionary<ulong, byte>? concurrent = null;
            fixture.BeforeCompare = () => { fixture.ReplaceProtectedValue(2, 190); concurrent = fixture.Snapshot(); };
            await Reject(fixture, "rescue", 25, 5000);
            Check(fixture.CompareCalls == 1 && fixture.AppliedTransactions == 0 && fixture.Unchanged(concurrent!), "combined rescue refuses stale maximum with no partial cash write");
        }
        using (var fixture = Fixture(1155.25, 100))
        {
            fixture.Put(fixture.Simulation + 361, (byte)2); var before = fixture.Snapshot();
            await Reject(fixture, "glass-cannon", 10000, 0);
            Check(fixture.CompareCalls == 0 && fixture.Unchanged(before), "invalid life flag prevents the already-planned cash change");
        }
        Console.WriteLine($"PASS: {checks} Resource Workshop assertions; sixteen controls compiled and packaged. No game process was opened.");
        return checks;

        void Check(bool condition, string description) { if (!condition) throw new InvalidOperationException(description); checks++; }
        ProtectedScriptFixture Fixture(double cash, double lives)
        {
            var fixture = new ProtectedScriptFixture(); fixture.ReplaceProtectedValue(0, cash); fixture.ReplaceProtectedValue(1, lives); return fixture;
        }
        async Task Run(ProtectedScriptFixture fixture, string operation, int input, int secondary)
        {
            fixture.Inputs = new(new Dictionary<string, string> { ["operation"] = operation, ["input"] = input.ToString(CultureInfo.InvariantCulture), ["secondary"] = secondary.ToString(CultureInfo.InvariantCulture) });
            await script.RunAsync(fixture);
        }
        async Task Reject(ProtectedScriptFixture fixture, string operation, int input, int secondary)
        {
            try { await Run(fixture, operation, input, secondary); }
            catch (InvalidOperationException) { checks++; return; }
            throw new InvalidOperationException("Expected rejection: " + operation);
        }
        async Task Case(string operation, int input, int secondary, double cash, double lives, double expectedCash, double expectedLives)
        {
            using var fixture = Fixture(cash, lives); var before = fixture.Snapshot(); await Run(fixture, operation, input, secondary);
            bool changed = cash != expectedCash || lives != expectedLives;
            Check(fixture.ReadDouble(fixture.Values[0].Address + 40) == expectedCash && fixture.ReadDouble(fixture.Values[1].Address + 40) == expectedLives, operation + " produces the requested resource result");
            Check(fixture.CompareCalls == (changed ? 1 : 0) && fixture.AppliedTransactions == (changed ? 1 : 0) && fixture.WriteCalls == 0, operation + " uses one guarded commit or a read-only no-op");
            Check(fixture.ReadDouble(fixture.Values[2].Address + 40) == 200 && fixture.ReadDouble(fixture.Values[3].Address + 40) == 25, operation + " preserves maximum lives and shield");
            if (changed)
            {
                var request = fixture.LastRequest!; MemoryCompareValidation.Validate(request);
                Check(fixture.OnlyPatched(before) && request.ForbiddenCodeRanges!.Count == 4, operation + " preserves byte scope and all four protected code bands");
                var replacements = request.Ranges.Where(range => range.Replacement is not null).ToArray();
                Check(replacements.Length == (cash != expectedCash ? 4 : 0) + (lives != expectedLives ? 4 : 0), operation + " changes exactly the relevant encoded values, history, and UI flags");
                foreach (int valueIndex in new[] { 0, 1 })
                {
                    var value = fixture.Values[valueIndex]; double expected = valueIndex == 0 ? expectedCash : expectedLives;
                    Check(fixture.ReadDouble(value.Buffer + 32 + (ulong)value.Index * 8) - value.Offset == expected, operation + " keeps the protected encoding coherent");
                }
            }
            else Check(fixture.Unchanged(before), operation + " no-op leaves every byte unchanged");
        }
    }
}
