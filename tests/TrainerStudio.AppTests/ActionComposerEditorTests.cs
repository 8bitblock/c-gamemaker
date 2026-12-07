using System.IO;
using System.Windows;
using System.Windows.Controls;
using TrainerStudio.App;
using TrainerStudio.App.Services;
using TrainerStudio.Core;
using Xunit;

namespace TrainerStudio.AppTests;

public sealed partial class EditorWorkflowTests
{
    [Fact]
    public Task ComposerInputSelectionSurvivesEditsThenAddingAndDeletingInputs() => UiThread.Run(() =>
    {
        var window = new ActionComposerWindow(new GameProfile(), new TrainerControl { Name = "Inputs", Parameters = [new() { Key = "first", Label = "First" }] }, "30", (_, _, _, _) => { });
        try
        {
            var model = (List<TrainerParameter>)typeof(ActionComposerWindow).GetField("parameters", Hidden)!.GetValue(window)!;
            var list = (ListBox)typeof(ActionComposerWindow).GetField("inputList", Hidden)!.GetValue(window)!;
            var form = (StackPanel)typeof(ActionComposerWindow).GetField("inputForm", Hidden)!.GetValue(window)!;
            ManifestTextbox(form, "Display label").Text = "Edited first";
            ManifestTextbox(form, "Default value").Text = "7";
            var second = new TrainerParameter { Key = "second", Label = "Second", DefaultValue = "2" }; model.Add(second);
            var refresh = typeof(ActionComposerWindow).GetMethod("RefreshInputs", Hidden)!;
            refresh.Invoke(window, [second]);
            Assert.Equal("second", ManifestTextbox(form, "Key (used by steps)").Text);
            ManifestTextbox(form, "Default value").Text = "99";
            Assert.Equal("7", model[0].DefaultValue); Assert.Equal("99", second.DefaultValue);
            list.SelectedIndex = 0;
            Assert.Equal("first", ManifestTextbox(form, "Key (used by steps)").Text);
            model.RemoveAt(0); refresh.Invoke(window, [null]);
            Assert.Equal("second", ManifestTextbox(form, "Key (used by steps)").Text);
            Assert.Equal("99", ManifestTextbox(form, "Default value").Text);
        }
        finally { window.Close(); }
        return Task.CompletedTask;
    });

    [Fact]
    public Task ComposerStepSelectionDoesNotKeepAnEditedDeletedStep() => UiThread.Run(() =>
    {
        var window = new ActionComposerWindow(new GameProfile(), new TrainerControl { Name = "Steps", ActionDefinition = new() { OnSteps = [new() { Kind = ActionStepKind.Log }, new() { Kind = ActionStepKind.Log }] } }, "30", (_, _, _, _) => { });
        try
        {
            var model = (VisualActionDefinition)typeof(ActionComposerWindow).GetField("definition", Hidden)!.GetValue(window)!;
            var list = (ListBox)typeof(ActionComposerWindow).GetField("steps", Hidden)!.GetValue(window)!;
            var removed = model.OnSteps[0]; removed.Value.Value = "edited";
            model.OnSteps.RemoveAt(0);
            typeof(ActionComposerWindow).GetMethod("RefreshSteps", Hidden)!.Invoke(window, [null]);
            var selected = list.SelectedItem;
            Assert.Same(model.OnSteps[0], selected.GetType().GetProperty("Step")!.GetValue(selected));
            Assert.NotSame(removed, selected.GetType().GetProperty("Step")!.GetValue(selected));
        }
        finally { window.Close(); }
        return Task.CompletedTask;
    });

    [Fact]
    public Task ComposerUsesTheSelectedAdaptersDeclaredResultType() => UiThread.Run(() =>
    {
        var adapter = new AdapterDefinition { Name = "Typed adapter", Commands = [new() { Id = "inspect", Name = "Inspect", Results = [new() { Key = "count", Label = "Count", Kind = AdapterArgumentKind.Integer, NumericType = ValueKind.UInt64 }] }] };
        var profile = new GameProfile { DisplayName = "Fixture", Adapters = [adapter] };
        var control = new TrainerControl { Name = "Typed action", Kind = ControlKind.Script, ActionDefinition = new() { OnSteps = [new() { Kind = ActionStepKind.AdapterCommand, AdapterId = adapter.Id, CommandId = "inspect", ResultName = "count", AdapterResultKey = "count", ValueKind = ValueKind.Int32 }] } };
        var window = new ActionComposerWindow(profile, control, "30", (_, _, _, _) => { });
        try
        {
            var generated = (TrainerControl)typeof(ActionComposerWindow).GetMethod("Generate", Hidden)!.Invoke(window, null)!;
            Assert.Equal(ValueKind.UInt64, generated.ActionDefinition!.OnSteps[0].ValueKind);
            Assert.Contains("ulong __value", generated.Script);
        }
        finally { window.Close(); }
        return Task.CompletedTask;
    });

    [Fact]
    public Task IncompleteActionCanReopenWithoutSaveDiscardOrLosingCustomSource() => WithWindow(async (window, store, a, _) =>
    {
        var action = ActionComposerGenerator.GenerateControl("Composed", new() { OnSteps = [new() { Kind = ActionStepKind.Delay, Value = ActionOperand.Literal("1") }] });
        Call(window, "ResetControlEditor", action);
        var editor = Get<TrainerControl>(window, "editingControl"); editor.ActionDefinition!.OnSteps[0].Value.Value = "unfinished";
        ((TextBox)window.FindName("ControlTimeout")).Text = "3.";
        ((ICSharpCode.AvalonEdit.TextEditor)window.FindName("ScriptEditor")).Text = "Log(\"unsaved custom\");";
        bool opened = false;
        SetProperty(window, "UnsavedChangesPrompt", new Func<MessageBoxResult>(() => throw new InvalidOperationException("Reopening must not request a save.")));
        SetProperty(window, "ActionComposerDialog", new Func<ActionComposerWindow, bool?>(composer =>
        {
            opened = true;
            var definition = (VisualActionDefinition)typeof(ActionComposerWindow).GetField("definition", Hidden)!.GetValue(composer)!;
            Assert.Equal("unfinished", definition.OnSteps[0].Value.Value); Assert.True(definition.CustomCode);
            var deadline = (TextBox)typeof(ActionComposerWindow).GetField("timeout", Hidden)!.GetValue(composer)!;
            Assert.Equal("3.", deadline.Text); composer.Close(); return null;
        }));
        await CallAsync(window, "OpenActionComposerAsync");
        Assert.True(opened); Assert.Equal("Log(\"unsaved custom\");", ((ICSharpCode.AvalonEdit.TextEditor)window.FindName("ScriptEditor")).Text);
        Assert.Equal("unfinished", Get<TrainerControl>(window, "editingControl").ActionDefinition!.OnSteps[0].Value.Value);
    });

    [Fact]
    public Task VisualStepsAndRawInputsRecoverTogetherBeforeGeneration() => WithWindow(async (window, store, a, _) =>
    {
        var action = ActionComposerGenerator.GenerateControl("Composed", new() { OnSteps = [new() { Kind = ActionStepKind.Log, Value = ActionOperand.Literal("ready") }] },
            [new() { Key = "amount", Label = "Amount", DefaultValue = "1" }]);
        Call(window, "ResetControlEditor", action);
        var editor = Get<TrainerControl>(window, "editingControl");
        editor.ActionDefinition!.OnSteps[0].Kind = ActionStepKind.Delay;
        editor.ActionDefinition.OnSteps[0].Value.Value = "unfinished";
        editor.Parameters[0].DefaultValue = "1e";
        ((TextBox)window.FindName("ControlTimeout")).Text = "3.";
        await CallAsync(window, "FlushControlDraftAsync");
        var draft = await new ControlDraftStore(store.Root).LoadAsync(a.Id);
        Assert.Contains("unfinished", draft!.Fields["VisualActionDefinition"]); Assert.Contains("1e", draft.Fields["ActionParameters"]);
        Call(window, "ResetControlEditor", a.Controls[0]);
        SetProperty(window, "DraftRecoveryPrompt", new Func<ControlDraft, bool>(_ => true));
        await CallAsync(window, "RecoverControlDraftAsync", a);
        var recovered = Get<TrainerControl>(window, "editingControl");
        Assert.Equal("unfinished", recovered.ActionDefinition!.OnSteps[0].Value.Value);
        Assert.Equal("1e", recovered.Parameters[0].DefaultValue); Assert.Equal("3.", ((TextBox)window.FindName("ControlTimeout")).Text);
        recovered.ActionDefinition.OnSteps[0].Value.Value = "1"; recovered.Parameters[0].DefaultValue = "5";
        ((TextBox)window.FindName("ControlTimeout")).Text = "45";
        await CallAsync(window, "SaveControlCoreAsync");
        var saved = (await store.LoadAsync()).Profiles.Single(p => p.Id == a.Id).Controls.Single(c => c.Id == action.Id);
        Assert.Equal(45, saved.TimeoutSeconds); Assert.Contains("await Delay", saved.Script); Assert.Equal("5", saved.Parameters[0].DefaultValue);
        Assert.True(ActionComposerGenerator.MatchesGeneratedSource(saved));
    });

    [Fact]
    public Task ScriptsIgnoreHiddenMemoryAndSliderFieldsAndSaveTheirDeadline() => WithWindow(async (window, store, a, _) =>
    {
        ((ComboBox)window.FindName("ControlKindBox")).SelectedItem = ControlKind.Script;
        ((TextBox)window.FindName("RecipeAddress")).Text = "unfinished address";
        ((TextBox)window.FindName("RecipeOffsets")).Text = "incomplete";
        ((TextBox)window.FindName("ControlMin")).Text = "not a slider";
        ((TextBox)window.FindName("ControlInterval")).Text = "bad interval";
        ((TextBox)window.FindName("ControlTimeout")).Text = "61";
        await CallAsync(window, "SaveControlCoreAsync");
        var saved = Assert.Single((await store.LoadAsync()).Profiles.Single(p => p.Id == a.Id).Controls);
        Assert.Equal(ControlKind.Script, saved.Kind); Assert.Equal(61, saved.TimeoutSeconds);
        Assert.Equal(Visibility.Collapsed, ((FrameworkElement)window.FindName("AddressRecipePanel")).Visibility);
        Assert.Equal(Visibility.Collapsed, ((FrameworkElement)window.FindName("RecipeStatus")).Visibility);
    });

    [Fact]
    public Task CustomSourceRetainsItsVisualSnapshotUntilExplicitRegeneration() => WithWindow(async (window, store, a, _) =>
    {
        var action = ActionComposerGenerator.GenerateControl("Composed", new() { OnSteps = [new() { Kind = ActionStepKind.Log, Value = ActionOperand.Literal("visual") }] });
        Call(window, "ResetControlEditor", action);
        ((ICSharpCode.AvalonEdit.TextEditor)window.FindName("ScriptEditor")).Text = "Log(\"custom\");";
        await CallAsync(window, "SaveControlCoreAsync");
        var saved = (await store.LoadAsync()).Profiles.Single(p => p.Id == a.Id).Controls.Single(c => c.Id == action.Id);
        Assert.True(saved.ActionDefinition!.CustomCode); Assert.Equal("visual", saved.ActionDefinition.OnSteps[0].Value.Value);
        Assert.Equal("Log(\"custom\");", saved.Script);
        var restored = ActionComposerGenerator.GenerateControl(saved.Name, saved.ActionDefinition, saved.Parameters, saved.TimeoutSeconds, saved);
        Assert.False(restored.ActionDefinition!.CustomCode); Assert.Contains("visual", restored.Script);
    });
}

public sealed class ActionTemplateStoreTests
{
    [Fact]
    public void SavedTemplatesKeepTheirInputsAndRequireExplicitCurrentProjectBindings()
    {
        string root = Path.Combine(Path.GetTempPath(), "TrainerStudio.ActionTemplates." + Guid.NewGuid().ToString("N"));
        try
        {
            var original = new TrainerHelperField { Name = "Health", Recipe = new() { Kind = AddressKind.ModuleOffset, Module = "first.dll", Offset = 16 } };
            var control = ActionComposerGenerator.GenerateControl("Refill", new() { Fields = [original], OnSteps = [new() { Kind = ActionStepKind.Set, FieldId = original.Id, Value = new() { Kind = ActionOperandKind.Parameter, Value = "amount" } }] },
                [new() { Key = "amount", Label = "Amount", DefaultValue = "100", Minimum = "0", Maximum = "200" }], 55);
            var store = new ActionTemplateStore(root); store.Save(control);
            var loaded = Assert.Single(store.Load()); Assert.Equal("100", Assert.Single(loaded.Parameters).DefaultValue); Assert.Equal(55, loaded.TimeoutSeconds);
            Assert.Throws<ArgumentException>(() => ActionTemplateStore.Bind(loaded, new Dictionary<Guid, TrainerHelperField>()));
            var current = original with { Id = Guid.NewGuid(), Recipe = new() { Kind = AddressKind.ModuleOffset, Module = "second.dll", Offset = 32 } };
            var bound = ActionTemplateStore.Bind(loaded, new Dictionary<Guid, TrainerHelperField> { [original.Id] = current });
            Assert.Equal(current.Id, Assert.Single(bound.OnSteps).FieldId); Assert.Equal("second.dll", Assert.Single(bound.Fields).Recipe.Module);
            Assert.Equal("first.dll", loaded.Definition.Fields[0].Recipe.Module); Assert.NotEqual(loaded.Definition.OnSteps[0].Id, bound.OnSteps[0].Id);
            Assert.Equal("", bound.GeneratedScriptSha256);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }
}
