using System.Globalization;
using System.Text.Json;
using Microsoft.CodeAnalysis.CSharp.Scripting;
using Microsoft.CodeAnalysis.Scripting;
using TrainerStudio.App.Services;
using TrainerStudio.Core;
using Xunit;

namespace TrainerStudio.AppTests;

public sealed class ScriptChoiceInputTests
{
    [Fact]
    public async Task TextChoicesPreserveExactValuesAndCustomLabelsThroughSerializationAndExecution()
    {
        const string code = """
            var mode = Inputs.Choice("mode", "01", new[] { "01", "1", "Fast mode" }, new[] { "Padded ID", "Plain ID", "Quick" }, label: "Mode");
            mode
            """;
        var input = Assert.Single(ScriptInputDeclarations.Preview(code).Parameters);
        Assert.Equal(TrainerParameterKind.Choice, input.Kind); Assert.True(input.TextChoices);
        Assert.Equal("01", input.DefaultValue); Assert.Equal("Mode", input.Label);
        Assert.Equal(new[] { "Padded ID", "Plain ID", "Quick" }, input.Choices.Select(choice => choice.Label));
        var saved = JsonSerializer.Deserialize<TrainerParameter>(JsonSerializer.Serialize(input, JsonDefaults.Options), JsonDefaults.Options)!;
        Assert.True(saved.TextChoices);
        var values = ScriptInputValidation.Resolve([saved], new Dictionary<string, string> { ["mode"] = "Fast mode" });
        Assert.Equal("Fast mode", await EvaluateAsync<string>(code, values));
        Assert.Throws<ArgumentException>(() => ScriptInputValidation.Resolve([saved], new Dictionary<string, string> { ["mode"] = "fast mode" }));
        Assert.Throws<ArgumentException>(() => ScriptInputValidation.Resolve([saved], new Dictionary<string, string> { ["mode"] = " 01" }));
    }

    [Theory]
    [InlineData("Inputs.Choice(\"id\", 2147483648L, new[] { 2147483648L, 9223372036854775807L })", ValueKind.Int64, "2147483648", "9223372036854775807")]
    [InlineData("Inputs.Choice<ulong>(\"id\", 0UL, new[] { 0UL, 18446744073709551615UL })", ValueKind.UInt64, "0", "18446744073709551615")]
    [InlineData("Inputs.Choice<byte>(\"id\", 1, new byte[] { 1, 255 })", ValueKind.UInt8, "1", "255")]
    [InlineData("Inputs.Choice(\"id\", 1.5f, new[] { 1.5f, 2.5f })", ValueKind.Float32, "1.5", "2.5")]
    [InlineData("Inputs.Choice<int>(\"id\", 1, [1, 2])", ValueKind.Int32, "1", "2")]
    public void NumericChoicesKeepTheirInferredTypeAndExactWireValues(string expression, ValueKind kind, string first, string second)
    {
        var input = Assert.Single(ScriptInputDeclarations.Preview(expression + ";").Parameters);
        Assert.False(input.TextChoices); Assert.Equal(kind, input.ValueKind); Assert.Equal(first, input.DefaultValue);
        Assert.Equal(new[] { first, second }, input.Choices.Select(choice => choice.Value));
        Assert.Equal(second, ScriptInputValidation.Resolve([input], new Dictionary<string, string> { ["id"] = second })["id"]);
    }

    [Fact]
    public async Task LocalEnumChoicesUseUnderlyingValuesAndMemberLabelsWithoutExecutingOtherCode()
    {
        const string code = """
            enum Mode : ulong { Normal = 9007199254740992UL, Fast = 18446744073709551615UL }
            var mode = Inputs.Choice("mode", Mode.Normal, new[] { Mode.Normal, Mode.Fast });
            (ulong)mode
            """;
        var input = Assert.Single(ScriptInputDeclarations.Preview(code).Parameters);
        Assert.Equal(ValueKind.UInt64, input.ValueKind); Assert.Equal("9007199254740992", input.DefaultValue);
        Assert.Equal(new[] { "Normal", "Fast" }, input.Choices.Select(choice => choice.Label));
        var values = ScriptInputValidation.Resolve([input], new Dictionary<string, string> { ["mode"] = ulong.MaxValue.ToString(CultureInfo.InvariantCulture) });
        Assert.Equal(ulong.MaxValue, await EvaluateAsync<ulong>(code, values));
        Assert.Single(ScriptInputDeclarations.Preview(code + "\nSystem.IO.File.WriteAllText(\"never-run.txt\", \"no\");").Parameters);
    }

    [Fact]
    public async Task SystemEnumsAndExplicitNumericEnumCastsWorkWithNamedArguments()
    {
        const string code = """
            var day = Inputs.Choice<System.DayOfWeek>(choices: [System.DayOfWeek.Monday, (System.DayOfWeek)5], key: "day", label: "Day", defaultValue: System.DayOfWeek.Monday);
            (int)day
            """;
        var input = Assert.Single(ScriptInputDeclarations.Preview(code).Parameters);
        Assert.Equal(new[] { "Monday", "Friday" }, input.Choices.Select(choice => choice.Label));
        Assert.Equal(5, await EvaluateAsync<int>(code, ScriptInputValidation.Resolve([input], new Dictionary<string, string> { ["day"] = "5" })));
    }

    [Fact]
    public void EmptyStringValuesAreAllowedWhenTheyHaveADisplayLabel()
    {
        var input = Assert.Single(ScriptInputDeclarations.Preview("Inputs.Choice(\"item\", \"\", [\"\", \"Sword\"], [\"None\", \"Sword\"]);").Parameters);
        Assert.Equal("", ScriptInputValidation.Resolve([input])["item"]);
        Assert.Equal("None", input.Choices[0].Label);
    }

    [Theory]
    [InlineData("Inputs.Choice(\"mode\", \"Missing\", new[] { \"Normal\", \"Fast\" })", "published choice")]
    [InlineData("Inputs.Choice(\"mode\", \"Normal\", new[] { \"Normal\", \"Normal\" })", "distinct")]
    [InlineData("Inputs.Choice(\"mode\", 1, new[] { 1, 1 })", "distinct")]
    [InlineData("Inputs.Choice(\"mode\", \"Normal\", new[] { \"Normal\" }, new[] { \"First\", \"Extra\" })", "exactly one")]
    [InlineData("Inputs.Choice(\"mode\", 1, new[] { 1 }, new[] { \"\" })", "labeled")]
    [InlineData("Inputs.Choice(\"mode\", \"\", new[] { \"\" })", "labeled")]
    [InlineData("Inputs.Choice(\"mode\", null, new[] { \"Normal\" })", "cannot be null")]
    [InlineData("Inputs.Choice(\"mode\", \"Normal\", new string[] { \"Normal\", null })", "cannot be null")]
    [InlineData("Inputs.Choice<int>(\"mode\", 1, new int[] {})", "between 1 and 256")]
    [InlineData("Inputs.Choice(\"mode\", 1m, new[] { 1m, 2m })", "integer, float and double")]
    [InlineData("Inputs.Choice(\"mode\", true, new[] { true, false })", "integer, float and double")]
    [InlineData("Inputs.Choice(\"mode\", 1, GetChoices())", "literals")]
    [InlineData("Inputs.Choice(\"mode\", game.Mode, new[] { 1, 2 })", "Invalid input declaration")]
    [InlineData("Inputs.Choice(\"mode\", 1, new[] { 1, GetOption() })", "literals")]
    [InlineData("Inputs.Choice<int>(\"mode\", 1, [1, .. choices])", "literals")]
    [InlineData("Inputs.Choice(\"mode\", 1, new int[2])", "literals")]
    [InlineData("Inputs.Choice(\"mode\", 1, new int[2] { 1, 2 })", "literals")]
    public void InvalidChoiceSettingsFailBeforeExecution(string expression, string reason)
    {
        var error = Assert.Throws<ScriptInputDeclarationException>(() => ScriptInputDeclarations.Preview("\nvar choice = " + expression + ";"));
        Assert.Contains(reason, error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(2, error.Line);
    }

    [Fact]
    public void ChoiceListsAreBoundedAndToggleSidesMustAgreeOnValuesOrderAndLabels()
    {
        string many = "Inputs.Choice(\"id\", 0, new[] { " + string.Join(", ", Enumerable.Range(0, 257)) + " });";
        Assert.Throws<ScriptInputDeclarationException>(() => ScriptInputDeclarations.Preview(many));
        const string code = "Inputs.Choice(\"id\", 1, new[] { 1, 2 }, new[] { \"First\", \"Second\" });";
        Assert.Single(ScriptInputDeclarations.Preview(code, code).Parameters);
        foreach (string changed in new[] { code.Replace("1, 2", "1, 3"), code.Replace("1, 2", "2, 1"), code.Replace("Second", "Other") })
            Assert.Throws<ArgumentException>(() => ScriptInputDeclarations.Preview(code, changed));
    }

    [Fact]
    public void TextChoiceContractsCannotMasqueradeAsNumericInputsAndComposerUsesStrings()
    {
        var input = Assert.Single(ScriptInputDeclarations.Preview("Inputs.Choice(\"mode\", \"Normal\", new[] { \"Normal\", \"Fast\" });").Parameters);
        Assert.Throws<ArgumentException>(() => ScriptInputValidation.ValidateDefinitions([input with { Kind = TrainerParameterKind.Number }]));
        Assert.Throws<ArgumentException>(() => ScriptInputValidation.ValidateDefinitions([input with { Minimum = "0" }]));
        var action = new VisualActionDefinition { OnSteps = [new() { Kind = ActionStepKind.Log, Value = new() { Kind = ActionOperandKind.Parameter, Value = "mode" } }] };
        var control = ActionComposerGenerator.GenerateControl("Choice", action, [input]);
        Assert.Contains("Inputs.Get<string>(\"mode\")", control.Script);
    }

    private static Task<T> EvaluateAsync<T>(string code, IReadOnlyDictionary<string, string> values) => CSharpScript.EvaluateAsync<T>(code,
        ScriptOptions.Default.AddReferences(typeof(ScriptInputs).Assembly, typeof(ScriptInputDeclarationTests.InputGlobals).Assembly),
        new ScriptInputDeclarationTests.InputGlobals(values), typeof(ScriptInputDeclarationTests.InputGlobals));
}
