using System.Windows.Controls;
using TrainerStudio.App;
using TrainerStudio.Core;
using Xunit;

namespace TrainerStudio.AppTests;

public sealed partial class EditorWorkflowTests
{
    [Fact]
    public Task TextChoicePanelKeepsNumericLookingStringsDistinct() => UiThread.Run(() =>
    {
        var definition = new TrainerParameter { Key = "mode", Label = "Mode", Kind = TrainerParameterKind.Choice, TextChoices = true,
            DefaultValue = "1", Choices = [new() { Label = "Padded", Value = "01" }, new() { Label = "Exact", Value = "1" }] };
        var panel = new ScriptInputPanel([definition]);
        var box = Assert.Single(panel.Children.OfType<ComboBox>());
        Assert.Equal(1, box.SelectedIndex); Assert.Equal("1", panel.Read()["mode"]);
        box.SelectedIndex = 0;
        Assert.Equal("01", panel.Read()["mode"]);
        return Task.CompletedTask;
    });

    [Theory]
    [InlineData("True", true)]
    [InlineData(" TRUE ", true)]
    [InlineData(" 1 ", true)]
    [InlineData("False", false)]
    [InlineData(" FALSE ", false)]
    [InlineData(" 0 ", false)]
    public Task InputPanelBooleanDefaultsAndPreparedValuesFollowCoreNormalization(string value, bool expected) => UiThread.Run(() =>
    {
        var definition = new TrainerParameter { Key = "enabled", Kind = TrainerParameterKind.Boolean, DefaultValue = value };
        var panel = new ScriptInputPanel([definition]);
        var box = Assert.Single(panel.Children.OfType<CheckBox>());
        Assert.Equal(expected, box.IsChecked);
        Assert.Equal(expected ? "true" : "false", panel.Read()[definition.Key]);

        definition.DefaultValue = expected ? "false" : "true";
        var prepared = new ScriptInputPanel([definition], new Dictionary<string, string> { [definition.Key] = value });
        var preparedBox = Assert.Single(prepared.Children.OfType<CheckBox>());
        Assert.Equal(expected, preparedBox.IsChecked);
        preparedBox.IsChecked = !expected;
        Assert.Equal(expected ? "false" : "true", prepared.Read()[definition.Key]);
        return Task.CompletedTask;
    });

    [Theory]
    [InlineData(ValueKind.Int32, "1", "01", "2")]
    [InlineData(ValueKind.UInt64, "18446744073709551615", "018446744073709551615", "18446744073709551614")]
    [InlineData(ValueKind.Int64, "9223372036854775807", "09223372036854775807", "9223372036854775806")]
    [InlineData(ValueKind.Float32, "0.10000000149011612", "0.1", "0.2")]
    [InlineData(ValueKind.Float64, "1,000.50", "1000.5", "1000.6")]
    [InlineData(ValueKind.Float64, "-0", "-0.0", "0")]
    public Task InputPanelChoicesSelectCanonicalDefaultWithoutLosingOriginalWireValue(ValueKind kind, string initial, string choiceValue, string otherValue) => UiThread.Run(() =>
    {
        var selected = new TrainerParameterChoice { Label = "Intended option", Value = choiceValue };
        var other = new TrainerParameterChoice { Label = "Adjacent option", Value = otherValue };
        var definition = new TrainerParameter { Key = "mode", Kind = TrainerParameterKind.Choice, ValueKind = kind, DefaultValue = initial, Choices = [other, selected] };
        ScriptInputValidation.ValidateDefinitions([definition]);
        var panel = new ScriptInputPanel([definition]);
        var combo = Assert.Single(panel.Children.OfType<ComboBox>());
        Assert.Same(selected, combo.SelectedItem);
        Assert.Equal(choiceValue, panel.Capture()[definition.Key]);
        Assert.Equal(ScriptInputValidation.Normalize(definition, initial), panel.Read()[definition.Key]);
        Assert.Equal(initial, definition.DefaultValue);

        definition.DefaultValue = otherValue;
        var prepared = new ScriptInputPanel([definition], new Dictionary<string, string> { [definition.Key] = initial });
        var preparedCombo = Assert.Single(prepared.Children.OfType<ComboBox>());
        Assert.Same(selected, preparedCombo.SelectedItem);
        preparedCombo.SelectedItem = other;
        Assert.Equal(otherValue, prepared.Capture()[definition.Key]);
        Assert.Equal(ScriptInputValidation.Normalize(definition, otherValue), prepared.Read()[definition.Key]);
        return Task.CompletedTask;
    });

    [Fact]
    public Task InputPanelSliderInitialValueUsesDeclaredTypeAndConfiguredRange() => UiThread.Run(() =>
    {
        var definition = new TrainerParameter { ValueKind = ValueKind.Float32, DefaultValue = "250.0000001", Minimum = "200", Maximum = "500", Step = "5", UseSlider = true };
        var panel = new ScriptInputPanel([definition]);
        var slider = Assert.Single(panel.Children.OfType<Slider>());
        Assert.Equal(250, slider.Value);
        Assert.Contains(panel.Children.OfType<TextBlock>(), label => label.Text == "250");
        Assert.Equal("250", panel.Read()[definition.Key]);
        slider.Value = 300;
        Assert.Equal("300", panel.Read()[definition.Key]);
        return Task.CompletedTask;
    });

    [Fact]
    public Task InputPanelPreservesIncompletePreparedNumericEntryForCorrection() => UiThread.Run(() =>
    {
        var definition = new TrainerParameter { ValueKind = ValueKind.Float64 };
        var panel = new ScriptInputPanel([definition], new Dictionary<string, string> { [definition.Key] = "1e" });
        var box = Assert.Single(panel.Children.OfType<TextBox>());
        Assert.Equal("1e", box.Text);
        Assert.Throws<FormatException>(() => panel.Read());
        box.Text = "1e2";
        Assert.Equal("100", panel.Read()[definition.Key]);
        return Task.CompletedTask;
    });
}
