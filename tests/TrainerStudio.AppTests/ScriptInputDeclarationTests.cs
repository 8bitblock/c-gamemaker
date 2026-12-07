using System.Globalization;
using Microsoft.CodeAnalysis.CSharp.Scripting;
using Microsoft.CodeAnalysis.Scripting;
using TrainerStudio.App.Services;
using TrainerStudio.Core;
using Xunit;

namespace TrainerStudio.AppTests;

public sealed class ScriptInputDeclarationTests
{
    [Fact]
    public async Task CheckboxDeclarationsUseBooleanDefaultsAndTheValidatedRunValue()
    {
        const string code = "var enabled = Inputs.Toggle(\"enabled\", true, label: \"Enable feature\"); enabled";
        var definition = Assert.Single(ScriptInputDeclarations.Preview(code).Parameters);
        Assert.Equal(TrainerParameterKind.Boolean, definition.Kind);
        Assert.Equal("true", definition.DefaultValue); Assert.Equal("Enable feature", definition.Label);
        Assert.Equal("false", Assert.Single(ScriptInputDeclarations.Preview("Inputs.Toggle(\"optional\");").Parameters).DefaultValue);
        var values = ScriptInputValidation.Resolve([definition], new Dictionary<string, string> { ["enabled"] = "0" });
        var options = ScriptOptions.Default.AddReferences(typeof(ScriptInputs).Assembly, typeof(InputGlobals).Assembly);
        Assert.False(await CSharpScript.EvaluateAsync<bool>(code, options, new InputGlobals(values), typeof(InputGlobals)));
        Assert.Throws<ScriptInputDeclarationException>(() => ScriptInputDeclarations.Preview("Inputs.Toggle(\"enabled\", 1);"));
        Assert.Throws<ScriptInputDeclarationException>(() => ScriptInputDeclarations.Preview("Inputs.Toggle(\"enabled\", game.IsReady);"));
        Assert.Throws<ArgumentException>(() => ScriptInputDeclarations.Preview(code, "Inputs.Toggle(\"enabled\", false);"));
        Assert.Throws<ArgumentException>(() => new ScriptInputs().Toggle("missing"));
    }

    [Fact]
    public void TextNumberAndSliderProduceTypedInputsFromOneLineEach()
    {
        var result = ScriptInputDeclarations.Preview("""
            var name = Inputs.Text("name", "Player", label: "Character name");
            var amount = Inputs.Number<int>("amount", 100, label: "Amount");
            var speed = Inputs.Slider("speed", 1.5, 0.0, 3.0, 0.5, label: "Speed");
            game.Player.Speed = speed;
            """);
        Assert.True(result.ScriptDefinesInputs);
        Assert.Collection(result.Parameters,
            text => { Assert.Equal("name", text.Key); Assert.Equal("Character name", text.Label); Assert.Equal(TrainerParameterKind.Identifier, text.Kind); Assert.Equal("Player", text.DefaultValue); },
            number => { Assert.Equal(ValueKind.Int32, number.ValueKind); Assert.False(number.UseSlider); Assert.Equal("100", number.DefaultValue); },
            slider => { Assert.Equal(ValueKind.Float64, slider.ValueKind); Assert.True(slider.UseSlider); Assert.Equal("1.5", slider.DefaultValue); Assert.Equal("0", slider.Minimum); Assert.Equal("3", slider.Maximum); Assert.Equal("0.5", slider.Step); });
    }

    [Theory]
    [InlineData("Inputs.Slider(\"x\", 3, 0, 10, 1)", ValueKind.Int32, "3")]
    [InlineData("Inputs.Slider(\"x\", 3, 0, 10d, 1)", ValueKind.Float64, "3")]
    [InlineData("Inputs.Slider(\"x\", .3f, 0, 1, .1f)", ValueKind.Float32, "0.3")]
    [InlineData("Inputs.Number(\"x\", 2147483648)", ValueKind.UInt32, "2147483648")]
    [InlineData("Inputs.Number<ulong>(\"x\", 18446744073709551615UL)", ValueKind.UInt64, "18446744073709551615")]
    [InlineData("Inputs.Number<byte>(\"x\", (byte)7)", ValueKind.UInt8, "7")]
    [InlineData("Inputs.Number<System.Int64>(\"x\", -9223372036854775808L)", ValueKind.Int64, "-9223372036854775808")]
    public void UsesCSharpTypeInferenceAndLiteralConversions(string expression, ValueKind kind, string value)
    {
        var definition = Assert.Single(ScriptInputDeclarations.Preview("var value = " + expression + ";").Parameters);
        Assert.Equal(kind, definition.ValueKind); Assert.Equal(value, definition.DefaultValue);
    }

    [Fact]
    public void NamedArgumentsReorderSettingsAndTextDefaultsAreOptional()
    {
        var result = ScriptInputDeclarations.Preview("""
            var text = Inputs.Text(label: "Text", key: "text");
            var slider = Inputs.Slider(maximum: 10, minimum: -10, key: "slider", step: 2, defaultValue: 0);
            """);
        Assert.Equal("", result.Parameters[0].DefaultValue);
        Assert.Equal("-10", result.Parameters[1].Minimum);
        Assert.Equal("slider", result.Parameters[1].Label);
    }

    [Fact]
    public void CommentsStringsDisabledCodeAndUnrelatedMethodsAreNotInputs()
    {
        var result = ScriptInputDeclarations.Preview("""
            // Inputs.Text("comment", "no");
            var description = "Inputs.Text(\"literal\", \"no\")";
            #if false
            Inputs.Text("disabled", "no");
            #endif
            other.Inputs.Text("unrelated", "no");
            Something.Slider("unrelated", 0, 0, 10, 1);
            """);
        Assert.Empty(result.Parameters); Assert.False(result.ScriptDefinesInputs);
    }

    [Theory]
    [InlineData("Inputs.Text(MakeKey(), \"\")", "literals")]
    [InlineData("Inputs.Number<int>(\"amount\", game.Player.Life)", "literals")]
    [InlineData("Inputs.Text(\"text\", $\"{1}\")", "literals")]
    [InlineData("Inputs.Slider(\"amount\", 5, 0, 10, 0)", "positive")]
    [InlineData("Inputs.Slider(\"amount\", 5, 10, 0, 1)", "reversed")]
    [InlineData("Inputs.Slider(\"amount\", 11, 0, 10, 1)", "bounds")]
    [InlineData("Inputs.Slider(\"amount\", 3, 0, 10, 2)", "step")]
    [InlineData("Inputs.Number<int>(\"amount\", 1.5)", "Invalid input declaration")]
    [InlineData("Inputs.Number<decimal>(\"amount\", 1m)", "integer, float and double")]
    [InlineData("Inputs.Slider(\"amount\", 0L, 0L, 9007199254740992L, 1L)", "exact JavaScript")]
    [InlineData("Inputs.Text(\"invalid key\", \"\")", "invalid")]
    [InlineData("Inputs.Text(\"text\", null)", "cannot be null")]
    public void InvalidDeclarationsAreRejectedBeforeAnyExecution(string declaration, string reason)
    {
        var exception = Assert.Throws<ScriptInputDeclarationException>(() => ScriptInputDeclarations.Preview("\nvar value = " + declaration + ";"));
        Assert.Contains(reason, exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(2, exception.Line); Assert.Equal(13, exception.Column);
    }

    [Fact]
    public void InputShadowingDoesNotInventAnUnrelatedUi()
    {
        Assert.Contains("reserved", Assert.Throws<ScriptInputDeclarationException>(() =>
            ScriptInputDeclarations.Preview("var Inputs = new Other(); var text = Inputs.Text(\"text\", \"\");")).Message);
    }

    [Fact]
    public void ToggleSidesShareIdenticalDefinitionsAndRejectConflicts()
    {
        const string code = "var amount = Inputs.Slider(\"amount\", 10, 0, 100, 1);";
        var result = ScriptInputDeclarations.Preview(code, code + " Log(amount);");
        Assert.Single(result.Parameters);
        Assert.Throws<ArgumentException>(() => ScriptInputDeclarations.Preview(code, "var amount = Inputs.Slider(\"amount\", 20, 0, 100, 1);"));
    }

    [Fact]
    public void InputRemovalRetainsOwnershipAndLegacyInputsRemainUntouched()
    {
        var legacy = new TrainerControl { Kind = ControlKind.Script, Script = "Log(Inputs.Get<int>(\"amount\"));", Parameters = [new() { DefaultValue = "7" }] };
        var preserved = ScriptInputDeclarations.Apply(legacy);
        Assert.False(preserved.ScriptDefinesInputs); Assert.Equal("7", Assert.Single(preserved.Parameters).DefaultValue);
        Assert.NotSame(legacy.Parameters[0], preserved.Parameters[0]);
        var declared = ScriptInputDeclarations.Apply(legacy with { Script = "var amount = Inputs.Number<int>(\"amount\", 9);" });
        Assert.True(declared.ScriptDefinesInputs); Assert.Equal("9", Assert.Single(declared.Parameters).DefaultValue);
        var removed = ScriptInputDeclarations.Apply(declared with { Script = "Log(1);" });
        Assert.True(removed.ScriptDefinesInputs); Assert.Empty(removed.Parameters);
    }

    [Fact]
    public void SwitchingLegacyInputsToDeclarationsRequiresExistingReadsToBeDeclared()
    {
        var legacy = new TrainerControl { Kind = ControlKind.ScriptToggle, Parameters = [new() { Key = "amount", DefaultValue = "7" }],
            Script = "var name = Inputs.Text(\"name\", \"\");", DisableScript = "Log(Inputs.Get<int>(key: \"amount\"));" };
        var error = Assert.Throws<ArgumentException>(() => ScriptInputDeclarations.Apply(legacy));
        Assert.Contains("'amount'", error.Message); Assert.Contains("one-line", error.Message);
        Assert.False(legacy.ScriptDefinesInputs); Assert.Equal("7", Assert.Single(legacy.Parameters).DefaultValue);
        var converted = ScriptInputDeclarations.Apply(legacy with { Script = legacy.Script + " var amount = Inputs.Number(\"amount\", 7);" });
        Assert.True(converted.ScriptDefinesInputs); Assert.Equal(2, converted.Parameters.Count);
        // Compilation of one toggle side has no metadata and may read the other side's input.
        Assert.Single(ScriptInputDeclarations.Preview(legacy.Script + legacy.DisableScript).Parameters);
        // Once source owns the UI, deleting a declaration must not revive its old metadata.
        var removed = ScriptInputDeclarations.Apply(converted with { Script = legacy.Script });
        Assert.Equal("name", Assert.Single(removed.Parameters).Key);
    }

    [Fact]
    public void SwitchingToRunDropsOffSideDeclarations()
    {
        var toggle = ScriptInputDeclarations.Apply(new TrainerControl { Kind = ControlKind.ScriptToggle, Script = "Log(1);", DisableScript = "var off = Inputs.Text(\"off\", \"value\");" });
        Assert.Single(toggle.Parameters);
        Assert.Empty(ScriptInputDeclarations.Apply(toggle with { Kind = ControlKind.Script }).Parameters);
    }

    [Fact]
    public void ExplicitComposerRegenerationRestoresItsOwnInputDefinitions()
    {
        var original = ScriptInputDeclarations.Apply(new TrainerControl { Kind = ControlKind.Script, Script = "var amount = Inputs.Number(\"amount\", 7);" });
        var definition = new VisualActionDefinition { OnSteps = [new() { Kind = ActionStepKind.Log, Value = new() { Kind = ActionOperandKind.Parameter, Value = "amount" } }] };
        var generated = ActionComposerGenerator.GenerateControl("Regenerated", definition, original.Parameters, original: original);
        Assert.False(generated.ScriptDefinesInputs); Assert.True(ActionComposerGenerator.MatchesGeneratedSource(generated));
        Assert.Contains("Inputs.Get<int>", generated.Script);
        Assert.Equal("amount", Assert.Single(ScriptInputDeclarations.Apply(generated).Parameters).Key);
        Assert.True(original.ScriptDefinesInputs);
    }

    [Fact]
    public void ActiveSideRunRefreshesItsDefinitionsAndPreservesOppositeSideInputs()
    {
        var preview = ScriptInputDeclarations.Preview("Inputs.Number(\"on\", 1);", "Inputs.Text(\"off\", \"default\");");
        var run = ScriptInputDeclarations.ForRun("Inputs.Number(\"on\", 3);", preview.Parameters);
        var values = ScriptInputValidation.Resolve(run, new Dictionary<string, string> { ["on"] = "4", ["off"] = "retained" });
        Assert.Equal("3", run.Single(p => p.Key == "on").DefaultValue);
        Assert.Equal("retained", values["off"]);
    }

    [Fact]
    public void AtMost32DistinctInputsCanBeDeclared()
    {
        string code = string.Join("\n", Enumerable.Range(0, 33).Select(i => $"Inputs.Text(\"input{i}\", \"\");"));
        Assert.Contains("32", Assert.Throws<ArgumentException>(() => ScriptInputDeclarations.Preview(code)).Message);
    }

    [Fact]
    public async Task DeclarationsCompileAndReturnTheValidatedRunSnapshot()
    {
        const string code = """
            var text = Inputs.Text("text", "default");
            var amount = Inputs.Number<ulong>("amount", 0UL);
            var speed = Inputs.Slider("speed", 1.0, 0.0, 3.0, 0.5);
            (text, amount, speed)
            """;
        var definitions = ScriptInputDeclarations.Preview(code).Parameters;
        var inputs = ScriptInputValidation.Resolve(definitions, new Dictionary<string, string>
        { ["text"] = "\"; throw new Exception(); //", ["amount"] = ulong.MaxValue.ToString(CultureInfo.InvariantCulture), ["speed"] = "2.5" });
        var globals = new InputGlobals(inputs);
        var options = ScriptOptions.Default.AddReferences(typeof(ScriptInputs).Assembly, typeof(InputGlobals).Assembly);
        var output = await CSharpScript.EvaluateAsync<(string, ulong, double)>(code, options, globals, typeof(InputGlobals));
        Assert.Equal(inputs["text"], output.Item1); Assert.Equal(ulong.MaxValue, output.Item2); Assert.Equal(2.5, output.Item3);
        Assert.Throws<ArgumentException>(() => new ScriptInputs().Text("missing", "default"));
        Assert.Throws<ArgumentException>(() => new ScriptInputs().Slider("missing", 1, 0, 10, 1));
    }

    public sealed class InputGlobals(IReadOnlyDictionary<string, string> values)
    {
        public ScriptInputs Inputs { get; } = new(values);
    }
}
