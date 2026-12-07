using TrainerStudio.Core;
using Xunit;

namespace TrainerStudio.AppTests;

public sealed class ScriptInputTests
{
    [Theory]
    [InlineData(ValueKind.Int32, "01", "1")]
    [InlineData(ValueKind.Float64, "1.50", "1.5")]
    public void ChoiceCanonicalizationSurvivesRepeatedBrokerValidation(ValueKind kind, string stored, string expected)
    {
        var input = new TrainerParameter { Kind = TrainerParameterKind.Choice, ValueKind = kind, DefaultValue = stored,
            Choices = [new() { Label = "Choice", Value = stored }] };
        var first = ScriptInputValidation.Resolve([input]);
        Assert.Equal(expected, first["amount"]);
        Assert.Equal(expected, ScriptInputValidation.Resolve([input], first)["amount"]);
        input.Choices.Add(new() { Label = "Duplicate spelling", Value = expected });
        Assert.Throws<ArgumentException>(() => ScriptInputValidation.ValidateDefinitions([input]));
    }

    [Theory]
    [InlineData("10000000.5")]
    [InlineData("1000000000000.5")]
    [InlineData("1000000000000000.5")]
    public void LargeFloatingInputsCannotBypassTheirStep(string value)
    {
        var input = new TrainerParameter { ValueKind = ValueKind.Float64, Step = "1" };
        Assert.Throws<ArgumentException>(() => ScriptInputValidation.Resolve([input], new Dictionary<string, string> { ["amount"] = value }));
        Assert.Equal("1000000000000", ScriptInputValidation.Resolve([input], new Dictionary<string, string> { ["amount"] = "1000000000000" })["amount"]);
    }

    [Fact]
    public void EveryPublishedChoiceMustSatisfyItsOwnBounds()
    {
        var input = new TrainerParameter { Kind = TrainerParameterKind.Choice, Maximum = "10", DefaultValue = "1",
            Choices = [new() { Label = "Valid", Value = "1" }, new() { Label = "Unreachable", Value = "20" }] };
        Assert.Throws<ArgumentException>(() => ScriptInputValidation.ValidateDefinitions([input]));
    }

    [Fact]
    public void UnsignedInputsKeepEveryBitAndSnapshotsDoNotFollowEdits()
    {
        var input = new TrainerParameter { ValueKind = ValueKind.UInt64, DefaultValue = ulong.MaxValue.ToString(), Minimum = "0", Maximum = ulong.MaxValue.ToString(), Step = "1" };
        var resolved = ScriptInputValidation.Resolve([input]);
        var values = new ScriptInputs(resolved);
        resolved["amount"] = "0";
        Assert.Equal(ulong.MaxValue, values.Get<ulong>("amount"));
        Assert.Throws<OverflowException>(() => ScriptInputValidation.Resolve([input], new Dictionary<string, string> { ["amount"] = "18446744073709551616" }));
        Assert.Throws<ArgumentException>(() => ScriptInputValidation.Resolve([input], new Dictionary<string, string> { ["wrong"] = "1" }));
    }

    [Theory]
    [InlineData("11")]
    [InlineData("-1")]
    [InlineData("3")]
    [InlineData("NaN")]
    [InlineData("Infinity")]
    public void InvalidNumbersCannotStartAControl(string value)
    {
        var input = new TrainerParameter { ValueKind = ValueKind.Float64, DefaultValue = "2", Minimum = "0", Maximum = "10", Step = "2" };
        Assert.ThrowsAny<Exception>(() => ScriptInputValidation.Resolve([input], new Dictionary<string, string> { ["amount"] = value }));
    }

    [Fact]
    public void BooleansChoicesAndIdentifiersAreData()
    {
        var definitions = new List<TrainerParameter>
        {
            new() { Key = "enabled", Kind = TrainerParameterKind.Boolean, DefaultValue = "1" },
            new() { Key = "mode", Kind = TrainerParameterKind.Choice, DefaultValue = "2", Choices = [new() { Label = "Normal", Value = "2" }, new() { Label = "Fast", Value = "4" }] },
            new() { Key = "item", Kind = TrainerParameterKind.Identifier, DefaultValue = "\"; throw new Exception(); //" }
        };
        var inputs = new ScriptInputs(ScriptInputValidation.Resolve(definitions));
        Assert.True(inputs.Get<bool>("enabled")); Assert.Equal(2, inputs.Get<int>("mode"));
        Assert.Contains("throw", inputs.Get<string>("item"));
        Assert.Throws<ArgumentException>(() => ScriptInputValidation.Resolve(definitions, new Dictionary<string, string> { ["mode"] = "5" }));
    }

    [Fact]
    public void InputConstraintsArePartOfGeneratedCompatibility()
    {
        var field = new TrainerHelperField { Name = "Health", Managed = new() { Module = "Game.dll", TypeName = "Game.State", StaticField = "Health", StaticFieldType = "System.Int32", ValueKind = ValueKind.Int32 } };
        var control = new TrainerControl { Kind = ControlKind.Script, Script = "Log(Inputs.Get<int>(\"amount\"));", Parameters = [new() { DefaultValue = "5", Maximum = "10" }] };
        control.UpdateCompatibility = TrainerCompatibility.Create(control, [field]);
        Assert.True(TrainerCompatibility.CanRevalidate(control));
        control.Parameters[0].Maximum = "100";
        Assert.False(TrainerCompatibility.CanRevalidate(control));
        control.Parameters.Clear();
        Assert.False(TrainerCompatibility.CanRevalidate(control));
    }
}
