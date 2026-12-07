using System.Windows;
using System.Windows.Controls;
using ICSharpCode.AvalonEdit;
using TrainerStudio.App;
using TrainerStudio.App.Services;
using TrainerStudio.Core;
using Xunit;

namespace TrainerStudio.AppTests;

public sealed partial class EditorWorkflowTests
{
    [Fact]
    public Task ScriptInputEditorOffersOnlyRunAndToggleAndPreservesLegacyControls() => WithWindow((window, _, a, _) =>
    {
        var kinds = (ComboBox)window.FindName("ControlKindBox");
        Assert.Equal(new[] { ControlKind.Script, ControlKind.ScriptToggle }, kinds.Items.Cast<ControlKind>());
        Assert.Equal(Visibility.Collapsed, kinds.Visibility);
        var legacy = (TrainerControl)Call(window, "ReadControlEditor")!;
        Assert.Equal(a.Controls[0].Kind, legacy.Kind);
        Assert.Equal(a.Controls[0].Recipe.Kind, legacy.Recipe.Kind);
        Assert.Equal(a.Controls[0].Recipe.Address, legacy.Recipe.Address);
        Call(window, "ResetControlEditor", (object?)null);
        Assert.Equal(ControlKind.Script, kinds.SelectedItem);
        Assert.Equal(Visibility.Visible, kinds.Visibility);
        Assert.Equal(Visibility.Collapsed, ((FrameworkElement)window.FindName("AddressRecipePanel")).Visibility);
        return Task.CompletedTask;
    });

    [Fact]
    public Task ScriptInputButtonsInsertDistinctDeclarationsAfterImportsAndKeepLogic() => WithWindow((window, _, _, _) =>
    {
        Call(window, "ResetControlEditor", new TrainerControl { Kind = ControlKind.Script,
            Script = "#r \"fixture.dll\"\nusing System;\nLog(\"keep this logic\");\n" });
        var editor = (TextEditor)window.FindName("ScriptEditor");
        Call(window, "InsertScriptInput_Click", new Button { Tag = "text" }, new RoutedEventArgs());
        Call(window, "InsertScriptInput_Click", new Button { Tag = "text" }, new RoutedEventArgs());
        Call(window, "InsertScriptInput_Click", new Button { Tag = "slider" }, new RoutedEventArgs());
        Call(window, "InsertScriptInput_Click", new Button { Tag = "toggle" }, new RoutedEventArgs());
        Call(window, "InsertScriptInput_Click", new Button { Tag = "choice" }, new RoutedEventArgs());
        Assert.StartsWith("#r \"fixture.dll\"\nusing System;\n", editor.Text);
        Assert.Contains("var text = Inputs.Text(\"text\", \"\", label: \"Text\");", editor.Text);
        Assert.Contains("var text2 = Inputs.Text(\"text2\", \"\", label: \"Text\");", editor.Text);
        Assert.Contains("var range = Inputs.Slider(\"range\", 15, 0, 100, 1, label: \"Range\");", editor.Text);
        Assert.Contains("var enabled = Inputs.Toggle(\"enabled\", true, label: \"Enabled\");", editor.Text);
        Assert.Contains("var mode = Inputs.Choice(\"mode\", \"Normal\", new[] { \"Normal\", \"Fast\" }, label: \"Mode\");", editor.Text);
        Assert.EndsWith("Log(\"keep this logic\");\n", editor.Text);
        var control = (TrainerControl)Call(window, "ReadControlEditor")!;
        Assert.Equal(5, control.Parameters.Count);
        Assert.True(Assert.Single(control.Parameters, input => input.Kind == TrainerParameterKind.Choice).TextChoices);
        Assert.True(control.ScriptDefinesInputs);
        Assert.Single(control.Parameters, input => input.UseSlider);
        return Task.CompletedTask;
    });

    [Fact]
    public Task ScriptInputPreviewKeepsPreparedValuesAndRemovesDeletedDeclarationsOnSave() => WithWindow(async (window, store, a, _) =>
    {
        var action = new TrainerControl { Name = "Script inputs", Kind = ControlKind.Script,
            Script = "var amount = Inputs.Slider(\"amount\", 15, 0, 100, 1);\nLog(amount);" };
        Call(window, "ResetControlEditor", action);
        var host = (StackPanel)window.FindName("ScriptInputsHost");
        var first = Assert.IsType<ScriptInputPanel>(Assert.Single(host.Children.Cast<UIElement>()));
        Assert.Single(first.Children.OfType<Slider>()).Value = 40;
        var editor = (TextEditor)window.FindName("ScriptEditor");
        editor.Text += "\n// more logic";
        Call(window, "RefreshEditorScriptInputs");
        Assert.Same(first, Assert.Single(host.Children.Cast<UIElement>()));
        Assert.Equal("40", first.Read()["amount"]);
        editor.Text = "var amount = Inputs.Slider(\"amount\", 20, 0, 100, 1);\nLog(amount);";
        Call(window, "RefreshEditorScriptInputs");
        var changedDefault = Assert.IsType<ScriptInputPanel>(Assert.Single(host.Children.Cast<UIElement>()));
        Assert.Equal("20", changedDefault.Read()["amount"]);
        editor.Text = "var amount = Inputs.Slider(\"amount\", 5, 0, 10, 1);\nLog(amount);";
        Call(window, "RefreshEditorScriptInputs");
        var changed = Assert.IsType<ScriptInputPanel>(Assert.Single(host.Children.Cast<UIElement>()));
        Assert.Equal("5", changed.Read()["amount"]);
        await CallAsync(window, "SaveControlCoreAsync");
        var saved = (await store.LoadAsync()).Profiles.Single(p => p.Id == a.Id).Controls.Single(c => c.Id == action.Id);
        Assert.Equal("5", Assert.Single(saved.Parameters).DefaultValue);
        editor.Text = "Log(\"inputs removed\");";
        Call(window, "RefreshEditorScriptInputs");
        Assert.Empty(host.Children.Cast<UIElement>());
        await CallAsync(window, "SaveControlCoreAsync");
        saved = (await store.LoadAsync()).Profiles.Single(p => p.Id == a.Id).Controls.Single(c => c.Id == action.Id);
        Assert.Empty(saved.Parameters);
        Assert.True(saved.ScriptDefinesInputs);
    });

    [Fact]
    public Task InvalidScriptInputDeclarationClearsItsOldPreview() => WithWindow((window, _, _, _) =>
    {
        Call(window, "ResetControlEditor", new TrainerControl { Kind = ControlKind.Script,
            Script = "var amount = Inputs.Slider(\"amount\", 15, 0, 100, 1);" });
        var host = (StackPanel)window.FindName("ScriptInputsHost");
        Assert.Single(host.Children.Cast<UIElement>());
        ((TextEditor)window.FindName("ScriptEditor")).Text = "var amount = Inputs.Slider(\"amount\", 15, 100, 0, 1);";
        Call(window, "RefreshEditorScriptInputs");
        Assert.Empty(host.Children.Cast<UIElement>());
        Assert.NotEmpty(((TextBlock)window.FindName("ScriptInputStatus")).Text);
        return Task.CompletedTask;
    });

    [Fact]
    public Task ScriptInputEditorRunUsesPreparedInputSnapshot() => WithWindow(async (window, _, a, _) =>
    {
        await using var target = await TestTarget.StartAsync();
        await using var session = Get<SessionCoordinator>(window, "session");
        await AttachToggleFixtureAsync(window, a, target, session);
        Call(window, "ResetControlEditor", a.Controls[0] with { Kind = ControlKind.Script,
            Script = $"var amount = Inputs.Slider(\"amount\", 15, 0, 100, 1);\nWrite<int>({target.Address}UL, amount);" });
        var host = (StackPanel)window.FindName("ScriptInputsHost");
        var panel = Assert.IsType<ScriptInputPanel>(Assert.Single(host.Children.Cast<UIElement>()));
        Assert.Single(panel.Children.OfType<Slider>()).Value = 42;
        await CallAsync(window, "RunEditorScriptAsync");
        await WaitForToggleAsync(async () => await target.CommandAsync("read") == "42");
    });
}
