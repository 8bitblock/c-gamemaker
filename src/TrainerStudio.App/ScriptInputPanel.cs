using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using TrainerStudio.Core;

namespace TrainerStudio.App;

/// <summary>Preparing values here never executes a trainer operation.</summary>
public sealed class ScriptInputPanel : StackPanel
{
    private readonly IReadOnlyList<TrainerParameter> definitions;
    private readonly Dictionary<string, Func<string>> readers = new(StringComparer.Ordinal);
    public ScriptInputPanel(IReadOnlyList<TrainerParameter> definitions, IReadOnlyDictionary<string, string>? prepared = null)
    {
        this.definitions = definitions;
        foreach (var input in definitions)
        {
            string initial = prepared is not null && prepared.TryGetValue(input.Key, out var prior) ? prior : input.DefaultValue;
            Children.Add(new TextBlock { Text = input.Label, Margin = new Thickness(0, 8, 0, 3) });
            if (input.Kind == TrainerParameterKind.Boolean)
            {
                var box = new CheckBox { Content = input.Label, IsChecked = ScriptInputValidation.Normalize(input, initial) == "true" };
                Children.Add(box); readers[input.Key] = () => box.IsChecked == true ? "true" : "false";
            }
            else if (input.Kind == TrainerParameterKind.Choice)
            {
                string normalized = ScriptInputValidation.Normalize(input, initial);
                // Numeric choices match their declared type; text choices match
                // exactly. Preserve the option's original wire string either way.
                var selected = input.Choices.First(choice => ScriptInputValidation.Normalize(input, choice.Value) == normalized);
                var choices = new ComboBox { ItemsSource = input.Choices, DisplayMemberPath = "Label", SelectedValuePath = "Value", SelectedItem = selected, MinWidth = 160, HorizontalAlignment = HorizontalAlignment.Left };
                Children.Add(choices); readers[input.Key] = () => choices.SelectedValue as string ?? input.DefaultValue;
            }
            else if (input.UseSlider)
            {
                initial = ScriptInputValidation.Normalize(input, initial);
                var slider = new Slider { Minimum = double.Parse(input.Minimum, CultureInfo.InvariantCulture), Maximum = double.Parse(input.Maximum, CultureInfo.InvariantCulture), TickFrequency = double.Parse(input.Step, CultureInfo.InvariantCulture), IsSnapToTickEnabled = true, Width = 260, HorizontalAlignment = HorizontalAlignment.Left, Value = double.Parse(initial, CultureInfo.InvariantCulture) };
                var label = new TextBlock { Text = initial };
                slider.ValueChanged += (_, _) => label.Text = slider.Value.ToString(CultureInfo.InvariantCulture);
                Children.Add(slider); Children.Add(label); readers[input.Key] = () => slider.Value.ToString(CultureInfo.InvariantCulture);
            }
            else
            {
                var box = new TextBox { Text = initial, MinWidth = 160, MaxWidth = 320, HorizontalAlignment = HorizontalAlignment.Left, ToolTip = input.Kind == TrainerParameterKind.Identifier ? "Identifier passed as text" : "Numeric input" };
                Children.Add(box); readers[input.Key] = () => box.Text;
            }
        }
        if (definitions.Count > 0) Children.Add(new TextBlock { Text = "Inputs apply on activation. Hotkeys use saved defaults.", FontSize = 11, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 5, 0, 3) });
    }
    public Dictionary<string, string> Capture() => readers.ToDictionary(pair => pair.Key, pair => pair.Value(), StringComparer.Ordinal);
    public Dictionary<string, string> Read() => ScriptInputValidation.Resolve(definitions, Capture());
}
