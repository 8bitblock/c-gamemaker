using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using TrainerStudio.Core;

namespace TrainerStudio.App;

public sealed partial class AdapterWorkspaceWindow
{
    private readonly ComboBox sampleCommands = new() { DisplayMemberPath = nameof(AdapterCommandDefinition.Name) };
    private readonly StackPanel sampleArguments = new();
    private readonly TextBox sampleResult = new() { IsReadOnly = true, TextWrapping = TextWrapping.Wrap };
    private readonly ObservableCollection<string> sampleEntityIds = [];
    private readonly Dictionary<string, Func<string>> sampleValues = [];
    private Guid? commandSession;

    private UIElement CreateSampleCommandPanel()
    {
        var form = new StackPanel { Margin = new Thickness(12) };
        form.Children.Add(new TextBlock { Text = "Launch an owned sample to test its compiled commands. Browse a page of sample entities to use their IDs in text arguments.", TextWrapping = TextWrapping.Wrap });
        ManifestAdd(form, "Command from running sample", sampleCommands);
        sampleCommands.SelectionChanged += (_, _) => ShowSampleArguments();
        form.Children.Add(sampleArguments);
        form.Children.Add(Button("Run command on sample", RunSampleCommandAsync));
        ManifestAdd(form, "Command result", sampleResult);
        return new ScrollViewer { Content = form, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    }

    private void BindSampleCommands()
    {
        var active = sample?.Adapter.Id == current?.Id ? sample : null;
        if (commandSession == active?.SessionId) return;
        commandSession = active?.SessionId;
        sampleEntityIds.Clear();
        sampleResult.Clear();
        sampleCommands.ItemsSource = active?.Adapter.Commands;
        sampleCommands.SelectedIndex = sampleCommands.Items.Count == 0 ? -1 : 0;
    }

    private void ShowSampleArguments()
    {
        sampleArguments.Children.Clear();
        sampleValues.Clear();
        if (sampleCommands.SelectedItem is not AdapterCommandDefinition command) return;
        sampleArguments.Children.Add(new TextBlock { Text = command.Description, TextWrapping = TextWrapping.Wrap });
        foreach (var argument in command.Arguments)
        {
            string label = $"{argument.Label} ({argument.NumericType?.ToString() ?? argument.Kind.ToString()})";
            if (argument.Minimum.Length > 0) label += $" · min {argument.Minimum}";
            if (argument.Maximum.Length > 0) label += $" · max {argument.Maximum}";
            if (argument.Kind == AdapterArgumentKind.Text)
            {
                var box = new ComboBox { IsEditable = true, ItemsSource = sampleEntityIds, Text = argument.DefaultValue, IsTextSearchEnabled = false };
                sampleValues[argument.Key] = () => box.Text;
                ManifestAdd(sampleArguments, label, box);
            }
            else if (argument.Kind is AdapterArgumentKind.Boolean or AdapterArgumentKind.Choice)
            {
                List<string> choices = argument.Kind == AdapterArgumentKind.Boolean ? ["false", "true"] : argument.Choices;
                string initial = argument.DefaultValue.Length == 0 ? choices[0] : AdapterValidation.Normalize(argument, argument.DefaultValue);
                var box = new ComboBox { ItemsSource = choices, SelectedItem = initial };
                sampleValues[argument.Key] = () => (string)box.SelectedItem;
                ManifestAdd(sampleArguments, label, box);
            }
            else
            {
                var box = new TextBox { Text = argument.DefaultValue };
                sampleValues[argument.Key] = () => box.Text;
                ManifestAdd(sampleArguments, label, box);
            }
        }
    }

    private async Task RunSampleCommandAsync()
    {
        if (sample?.IsAlive != true || sample.SessionId != commandSession || sample.Adapter.Id != current?.Id || sampleCommands.SelectedItem is not AdapterCommandDefinition command)
            throw new InvalidOperationException("Launch this adapter's owned sample and select a command.");
        var arguments = sampleValues.ToDictionary(pair => pair.Key, pair => pair.Value());
        SetAdapterBusy(true); build = new();
        try
        {
            var result = await sample.CallAsync(command.Id, arguments, build.Token);
            sampleResult.Text = string.Join(Environment.NewLine, new[] { result.Message }.Concat(result.Values.Select(pair => $"{pair.Key} = {pair.Value}")));
            status.Text = $"{command.Name} · {(result.Success ? "completed" : "failed")} on the owned sample.";
        }
        finally { SetAdapterBusy(false); build.Dispose(); build = null; }
    }
}
