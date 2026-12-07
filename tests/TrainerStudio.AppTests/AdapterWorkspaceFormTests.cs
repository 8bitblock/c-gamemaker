using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using ICSharpCode.AvalonEdit;
using TrainerStudio.App;
using TrainerStudio.Core;
using Xunit;

namespace TrainerStudio.AppTests;

public sealed partial class EditorWorkflowTests
{
    [Fact]
    public Task AdapterCatalogFormsEditTypedArgumentsAndKeepAdvancedJsonSynchronized() => WithAdapterWindow(async (window, saved) =>
    {
        var form = AdapterField<StackPanel>(window, "commandForm");
        ManifestTextbox(form, "Display name").Text = "Read target state";
        ManifestTextbox(form, "Description").Text = "Read the currently selected target.";
        form.Children.OfType<CheckBox>().Single().IsChecked = true;
        var add = form.Children.OfType<WrapPanel>().Single().Children.OfType<Button>().Single(b => Equals(b.Content, "＋ Argument"));
        add.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var arguments = AdapterField<StackPanel>(window, "argumentForm");
        ManifestTextbox(arguments, "Argument key").Text = "amount";
        ManifestTextbox(arguments, "Display label").Text = "Amount";
        ManifestTextbox(arguments, "Default value").Text = "25";
        ManifestTextbox(arguments, "Minimum (optional)").Text = "0";
        ManifestTextbox(arguments, "Maximum (optional)").Text = "100";
        var text = AdapterField<TextEditor>(window, "commands");
        var commands = JsonSerializer.Deserialize<List<AdapterCommandDefinition>>(text.Text, JsonDefaults.Options)!;
        var command = Assert.Single(commands); var argument = Assert.Single(command.Arguments);
        Assert.Equal("Read target state", command.Name); Assert.True(command.Mutates);
        Assert.Equal(AdapterArgumentKind.Integer, argument.Kind); Assert.Equal("amount", argument.Key); Assert.Equal("25", argument.DefaultValue); Assert.Equal("100", argument.Maximum);
        await (Task)AdapterInvoke(window, "SaveAsync")!;
        Assert.Equal("25", Assert.Single(Assert.Single(saved).Commands[0].Arguments).DefaultValue);
    });

    [Fact]
    public Task AdapterCatalogPreservesIncompleteNumbersAndInvalidJsonThenRecoversForms() => WithAdapterWindow((window, _) =>
    {
        var commands = AdapterField<TextEditor>(window, "commands");
        commands.Text = "[{\"id\":\"move\",\"name\":\"Move\",\"mutates\":true,\"arguments\":[{\"key\":\"x\",\"label\":\"X\",\"kind\":\"Number\",\"defaultValue\":\"0\"}]}]";
        var form = AdapterField<StackPanel>(window, "argumentForm");
        ManifestTextbox(form, "Minimum (optional)").Text = "-";
        var data = JsonSerializer.Deserialize<List<AdapterCommandDefinition>>(commands.Text, JsonDefaults.Options)!;
        Assert.Equal("-", data[0].Arguments[0].Minimum);
        data[0].Arguments[0].Minimum = "-100";
        string recover = JsonSerializer.Serialize(data, JsonDefaults.Options);
        commands.Text = "[{";
        Assert.Equal("[{", commands.Text); Assert.False(AdapterField<Grid>(window, "manifestForm").IsEnabled);
        commands.Text = recover;
        Assert.True(AdapterField<Grid>(window, "manifestForm").IsEnabled);
        Assert.Equal("-100", JsonSerializer.Deserialize<List<AdapterCommandDefinition>>(commands.Text, JsonDefaults.Options)![0].Arguments[0].Minimum);
        var refreshed = AdapterField<List<AdapterCommandDefinition>>(window, "manifestCommands");
        Assert.Equal("-100", refreshed[0].Arguments[0].Minimum);
        var selectedCommand = AdapterField<ListBox>(window, "commandList").SelectedItem;
        var selectedArgument = AdapterField<ListBox>(window, "argumentList").SelectedItem;
        Assert.Same(refreshed[0], selectedCommand.GetType().GetProperty("Value")!.GetValue(selectedCommand));
        Assert.Same(refreshed[0].Arguments[0], selectedArgument.GetType().GetProperty("Value")!.GetValue(selectedArgument));
        Assert.Equal("-100", ManifestTextbox(AdapterField<StackPanel>(window, "argumentForm"), "Minimum (optional)").Text);
        return Task.CompletedTask;
    });

    [Fact]
    public Task AdapterReturnedValueFormsDeclareExactNumericTypesForTheComposer() => WithAdapterWindow((window, _) =>
    {
        AdapterField<ComboBox>(window, "manifestFieldMode").SelectedIndex = 1;
        AdapterField<Button>(window, "addManifestField").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var form = AdapterField<StackPanel>(window, "argumentForm");
        ManifestTextbox(form, "Result key").Text = "count";
        ManifestTextbox(form, "Display label").Text = "Count";
        ManifestControl<ComboBox>(form, "Numeric result type").SelectedItem = ValueKind.UInt64;
        var commands = JsonSerializer.Deserialize<List<AdapterCommandDefinition>>(AdapterField<TextEditor>(window, "commands").Text, JsonDefaults.Options)!;
        var result = Assert.Single(Assert.Single(commands).Results);
        Assert.Equal("count", result.Key); Assert.Equal(AdapterArgumentKind.Integer, result.Kind); Assert.Equal(ValueKind.UInt64, result.NumericType);
        Assert.Empty(Assert.Single(commands).Arguments);
        return Task.CompletedTask;
    });

    [Fact]
    public Task AdapterSourceTreePreservesEditsAcrossFilesAndCreatesNestedSourceFiles() => WithAdapterWindow((window, _) =>
    {
        var editor = AdapterField<TextEditor>(window, "editor"); editor.Text = "// updated original";
        var nodes = AdapterField<Dictionary<string, TreeViewItem>>(window, "sourceNodes");
        Assert.Contains("Actions/Inventory.cs", nodes.Keys);
        nodes["Actions/Inventory.cs"].IsSelected = true;
        Assert.Equal("// inventory", editor.Text);
        nodes["GameAdapter.cs"].IsSelected = true;
        Assert.Equal("// updated original", editor.Text);
        var path = AdapterField<TextBox>(window, "sourcePath"); path.Text = "Actions/Resources/Add.cs";
        AdapterInvoke(window, "AddSourceFile"); editor.Text = "// new action";
        path.Text = "Actions/Resources/Refill.cs"; AdapterInvoke(window, "RenameSourceFile");
        var captured = (AdapterDefinition)AdapterInvoke(window, "Capture")!;
        Assert.Contains(captured.Sources, source => source.Name == "Actions/Resources/Refill.cs" && source.Content == "// new action");
        Assert.DoesNotContain(captured.Sources, source => source.Name == "Actions/Resources/Add.cs");
        Assert.Contains(captured.Sources, source => source.Name == "GameAdapter.cs" && source.Content == "// updated original");
        path.Text = "../escape.cs";
        var error = Assert.Throws<TargetInvocationException>(() => AdapterInvoke(window, "AddSourceFile"));
        Assert.IsType<ArgumentException>(error.InnerException);
        return Task.CompletedTask;
    });

    [Fact]
    public Task DelayedEntityPageCannotReplaceTheNewlySelectedCollection()
    {
        var pending = new TaskCompletionSource<AdapterCallResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        AdapterCallResult Page(string id) => new(true, id, new Dictionary<string,string>(),
            Entities: [new(id, id, new Dictionary<string,string>())]);
        return WithAdapterWindow(async (window, _) =>
        {
            var asset = new System.IO.FileInfo(typeof(AdapterDefinition).Assembly.Location);
            var adapter = AdapterField<AdapterDefinition>(window, "current");
            adapter.AssetRoot = asset.DirectoryName!;
            adapter.EntryPoint = asset.Name;
            adapter.Assets = [new(asset.Name, await BuildFingerprint.ComputeAsync(asset.FullName))];
            adapter.BuiltSourceSha256 = AdapterValidation.SourceHash(adapter);
            var oldPage = (Task)AdapterInvoke(window, "InspectAsync", "$browse")!;
            AdapterField<TextBox>(window, "collection").Text = "items";
            await (Task)AdapterInvoke(window, "InspectAsync", "$browse")!;
            pending.SetResult(Page("old-player"));
            await oldPage;
            Assert.Contains("current-item", Assert.Single(AdapterField<ListBox>(window, "entities").Items.Cast<string>()));
        }, (_, request) => request.Arguments!["collection"] == "items" ? Task.FromResult(Page("current-item")) : pending.Task);
    }

    private static Task WithAdapterWindow(Func<AdapterWorkspaceWindow, List<AdapterDefinition>, Task> test,
        Func<AdapterDefinition, AdapterCallRequest, Task<AdapterCallResult>>? inspect = null) => UiThread.Run(async () =>
    {
        var profile = new GameProfile { DisplayName = "Adapter fixture", ExecutablePath = @"C:\Missing\Fixture.exe", Adapters = [new() { Name = "Fixture adapter", Sources = [new("GameAdapter.cs", "// original"), new("Actions/Inventory.cs", "// inventory")], Commands = [new() { Id = "inspect", Name = "Inspect" }] }] };
        var saved = new List<AdapterDefinition>();
        var window = new AdapterWorkspaceWindow(profile, System.IO.Path.GetTempPath(), definition => { saved.Add(definition); return Task.CompletedTask; }, inspect ?? ((_, _) => throw new InvalidOperationException("Editing a form must not contact the game.")));
        try { await test(window, saved); }
        finally { typeof(AdapterWorkspaceWindow).GetField("closingApproved", Hidden)!.SetValue(window, true); window.Close(); }
    });
    private static T AdapterField<T>(AdapterWorkspaceWindow window, string name) => (T)typeof(AdapterWorkspaceWindow).GetField(name, Hidden)!.GetValue(window)!;
    private static object? AdapterInvoke(AdapterWorkspaceWindow window, string method, params object?[] arguments) => typeof(AdapterWorkspaceWindow).GetMethod(method, Hidden)!.Invoke(window, arguments);
    private static TextBox ManifestTextbox(Panel panel, string label) => ManifestControl<TextBox>(panel, label);
    private static T ManifestControl<T>(Panel panel, string label) where T : UIElement
    {
        for (int i = 0; i < panel.Children.Count - 1; i++)
            if (panel.Children[i] is TextBlock block && block.Text == label) return (T)panel.Children[i + 1];
        throw new InvalidOperationException("No form field: " + label);
    }
}
