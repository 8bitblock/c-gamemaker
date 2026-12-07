using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using ICSharpCode.AvalonEdit;
using TrainerStudio.App;
using TrainerStudio.App.Services;
using Xunit;

namespace TrainerStudio.AppTests;

public sealed partial class EditorWorkflowTests
{
    [Fact]
    public Task RecoveryBrowserSelectsOneTypeOrMethodAndExportsReconstructedEvidence() => UiThread.Run(async () =>
    {
        var assembly = RecoveryFixture(); var calls = new List<(int Token, RecoveryLanguage Language)>();
        var window = new ManagedAssemblyRecoveryWindow("Fixture", []);
        RecoveryProperty(window, "LoadAssembly", (Func<string, CancellationToken, Task<RecoveryAssembly>>)((_, _) => Task.FromResult(assembly)));
        RecoveryProperty(window, "Recover", (Func<RecoveryAssembly, int, RecoveryLanguage, CancellationToken, Task<RecoveryDocument>>)((loaded, token, language, _) =>
        {
            calls.Add((token, language)); return Task.FromResult(RecoveryText(loaded, token, language));
        }));
        RecoveryDocument? exported = null;
        RecoveryProperty(window, "ExportDocument", (Func<RecoveryDocument, Task>)(document => { exported = document; return Task.CompletedTask; }));
        try
        {
            await window.OpenAssemblyAsync(assembly.Path);
            Assert.Empty(calls);
            var types = RecoveryField<ListBox>(window, "types"); var methods = RecoveryField<ListBox>(window, "methods");
            types.SelectedIndex = 0;
            Assert.Equal((assembly.Types[0].MetadataToken, RecoveryLanguage.CSharp), calls.Single());
            var editor = RecoveryField<TextEditor>(window, "code"); Assert.True(editor.IsReadOnly);
            methods.SelectedIndex = 0;
            Assert.Equal((assembly.Types[0].Methods[0].MetadataToken, RecoveryLanguage.CSharp), calls[^1]);
            RecoveryField<ComboBox>(window, "language").SelectedIndex = 1;
            Assert.Equal((assembly.Types[0].Methods[0].MetadataToken, RecoveryLanguage.IL), calls[^1]);
            Assert.Equal("IL selected token 100663297", editor.Text);
            var export = RecoveryField<Button>(window, "export"); Assert.True(export.IsEnabled); export.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.NotNull(exported); Assert.Equal(RecoveryLanguage.IL, exported.Language);
            string text = (string)typeof(ManagedAssemblyRecoveryWindow).GetMethod("ExportText", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, [exported])!;
            Assert.Contains("Reconstructed source", text); Assert.Contains(assembly.Path, text); Assert.Contains(assembly.Sha256, text);
            Assert.Contains("not verified original source", text); Assert.EndsWith(editor.Text, text);
            Assert.True(RecoveryField<Button>(window, "helper").IsEnabled);
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task RecoveryDeselectingATypeClearsCompletedCodeAndExport() => UiThread.Run(async () =>
    {
        var assembly = RecoveryFixture(); var window = new ManagedAssemblyRecoveryWindow("Fixture", []);
        RecoveryProperty(window, "LoadAssembly", (Func<string, CancellationToken, Task<RecoveryAssembly>>)((_, _) => Task.FromResult(assembly)));
        RecoveryProperty(window, "Recover", (Func<RecoveryAssembly, int, RecoveryLanguage, CancellationToken, Task<RecoveryDocument>>)((loaded, token, language, _) => Task.FromResult(RecoveryText(loaded, token, language))));
        try
        {
            await window.OpenAssemblyAsync(assembly.Path);
            var types = RecoveryField<ListBox>(window, "types"); types.SelectedIndex = 0;
            Assert.True(RecoveryField<Button>(window, "export").IsEnabled);
            types.SelectedIndex = -1;
            Assert.Equal("", RecoveryField<TextEditor>(window, "code").Text);
            Assert.False(RecoveryField<Button>(window, "export").IsEnabled); Assert.False(RecoveryField<Button>(window, "helper").IsEnabled);
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task RecoverySearchInvalidatesAnInFlightTypeAndRejectsItsLateDocument() => UiThread.Run(async () =>
    {
        var assembly = RecoveryFixture(); var pending = new TaskCompletionSource<RecoveryDocument>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken requested = default;
        var window = new ManagedAssemblyRecoveryWindow("Fixture", []);
        RecoveryProperty(window, "LoadAssembly", (Func<string, CancellationToken, Task<RecoveryAssembly>>)((_, _) => Task.FromResult(assembly)));
        RecoveryProperty(window, "Recover", (Func<RecoveryAssembly, int, RecoveryLanguage, CancellationToken, Task<RecoveryDocument>>)((_, _, _, cancellation) => { requested = cancellation; return pending.Task; }));
        try
        {
            await window.OpenAssemblyAsync(assembly.Path);
            RecoveryField<ListBox>(window, "types").SelectedIndex = 0;
            RecoveryField<TextBox>(window, "search").Text = "MissingType";
            Assert.True(requested.IsCancellationRequested);
            pending.SetResult(RecoveryText(assembly, assembly.Types[0].MetadataToken, RecoveryLanguage.CSharp));
            await Task.Delay(20);
            Assert.Equal("", RecoveryField<TextEditor>(window, "code").Text);
            Assert.Null(RecoveryField<ListBox>(window, "types").SelectedItem);
            Assert.False(RecoveryField<Button>(window, "export").IsEnabled); Assert.False(RecoveryField<Button>(window, "helper").IsEnabled);
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task RecoveryFilteringAMethodReplacesItsDocumentWithTheSelectedWholeType() => UiThread.Run(async () =>
    {
        var assembly = RecoveryFixture(); var pending = new TaskCompletionSource<RecoveryDocument>(TaskCreationOptions.RunContinuationsAsynchronously);
        var window = new ManagedAssemblyRecoveryWindow("Fixture", []);
        RecoveryProperty(window, "LoadAssembly", (Func<string, CancellationToken, Task<RecoveryAssembly>>)((_, _) => Task.FromResult(assembly)));
        RecoveryProperty(window, "Recover", (Func<RecoveryAssembly, int, RecoveryLanguage, CancellationToken, Task<RecoveryDocument>>)((loaded, token, language, _) =>
            token == assembly.Types[0].Methods[0].MetadataToken ? pending.Task : Task.FromResult(RecoveryText(loaded, token, language))));
        try
        {
            await window.OpenAssemblyAsync(assembly.Path);
            RecoveryField<ListBox>(window, "types").SelectedIndex = 0;
            RecoveryField<ListBox>(window, "methods").SelectedIndex = 0;
            RecoveryField<TextBox>(window, "search").Text = "OtherMethod";
            pending.SetResult(RecoveryText(assembly, assembly.Types[0].Methods[0].MetadataToken, RecoveryLanguage.CSharp));
            await Task.Delay(20);
            Assert.Null(RecoveryField<ListBox>(window, "methods").SelectedItem);
            Assert.Equal("CSharp selected token 33554433", RecoveryField<TextEditor>(window, "code").Text);
            Assert.True(RecoveryField<Button>(window, "export").IsEnabled);
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task RecoveryAssemblySwitchAndCancelIgnoreLateBackendCompletions() => UiThread.Run(async () =>
    {
        var first = RecoveryFixture(); var second = RecoveryFixture() with { Path = @"C:\Fixture\Other.dll", Module = "Other.dll", AssemblyName = "Other" };
        var delayedLoad = new TaskCompletionSource<RecoveryAssembly>(TaskCreationOptions.RunContinuationsAsynchronously);
        var delayedText = new TaskCompletionSource<RecoveryDocument>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken pendingToken = default;
        var window = new ManagedAssemblyRecoveryWindow("Fixture", []);
        RecoveryProperty(window, "LoadAssembly", (Func<string, CancellationToken, Task<RecoveryAssembly>>)((path, _) => path == first.Path ? delayedLoad.Task : Task.FromResult(second)));
        RecoveryProperty(window, "Recover", (Func<RecoveryAssembly, int, RecoveryLanguage, CancellationToken, Task<RecoveryDocument>>)((_, _, _, cancellation) => { pendingToken = cancellation; return delayedText.Task; }));
        try
        {
            var firstLoad = window.OpenAssemblyAsync(first.Path); await window.OpenAssemblyAsync(second.Path);
            delayedLoad.SetResult(first); await firstLoad;
            Assert.Same(second, RecoveryField<RecoveryAssembly>(window, "loadedAssembly"));
            RecoveryField<ListBox>(window, "types").SelectedIndex = 0;
            RecoveryField<Button>(window, "cancel").RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); Assert.True(pendingToken.IsCancellationRequested);
            delayedText.SetResult(RecoveryText(second, second.Types[0].MetadataToken, RecoveryLanguage.CSharp)); await Task.Delay(20);
            Assert.Equal("", RecoveryField<TextEditor>(window, "code").Text); Assert.False(RecoveryField<Button>(window, "export").IsEnabled);
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task RecoveryEntryPointsKeepIncompleteDraftAndOriginalDebuggerSource() => WithWindow(async (window, store, a, _) =>
    {
        ((TextBox)window.FindName("ControlValue")).Text = "unfinished input";
        ((TextEditor)window.FindName("ScriptEditor")).Text = "unfinished script (";
        ((TextEditor)window.FindName("SourceEditor")).Text = "original debugger source";
        string before = (string)Call(window, "EditorSignature")!; int opened = 0;
        SetProperty(window, "UnsavedChangesPrompt", (Func<MessageBoxResult>)(() => throw new Exception("Viewing recovered code must keep the open draft.")));
        SetProperty(window, "RecoveryDiscover", (Func<string, ManagedDiscoveryOptions?, CancellationToken, Task<ManagedGameCatalog>>)((path, options, _) =>
        { Assert.Equal(a.ExecutablePath, path); Assert.Null(options); return Task.FromResult(new ManagedGameCatalog([], [], [], [], false)); }));
        SetProperty(window, "RecoveryDialog", (Func<ManagedGameCatalog, string, RecoveryHelperSelection?>)((_, name) => { Assert.Equal("A", name); opened++; return null; }));
        foreach (string name in new[] { "RecoverProjectButton", "RecoverControlButton", "RecoverScriptButton", "RecoverDebuggerButton" })
        {
            var button = (Button)window.FindName(name); Assert.Equal("Recover C# / IL", button.Content); Assert.Equal(Visibility.Visible, button.Visibility);
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        }
        Assert.Equal(4, opened); Assert.Equal(before, (string)Call(window, "EditorSignature")!);
        Assert.Equal("original debugger source", ((TextEditor)window.FindName("SourceEditor")).Text);
        Assert.Single((await store.LoadAsync()).Profiles.Single(profile => profile.Id == a.Id).Controls);
    });

    [Fact]
    public Task RecoveryEntryPointRejectsAProjectChangeDuringDiscovery() => WithWindow(async (window, _, _, b) =>
    {
        var pending = new TaskCompletionSource<ManagedGameCatalog>(TaskCreationOptions.RunContinuationsAsynchronously); int opened = 0;
        SetProperty(window, "RecoveryDiscover", (Func<string, ManagedDiscoveryOptions?, CancellationToken, Task<ManagedGameCatalog>>)((_, _, _) => pending.Task));
        SetProperty(window, "RecoveryDialog", (Func<ManagedGameCatalog, string, RecoveryHelperSelection?>)((_, _) => { opened++; return null; }));
        var work = CallAsync(window, "OpenAssemblyRecoveryAsync"); Set(window, "selectedProfile", b);
        pending.SetResult(new([], [], [], [], false));
        await Assert.ThrowsAsync<InvalidOperationException>(() => work); Assert.Equal(0, opened); Assert.False(Get<bool>(window, "editorBusy"));
    });

    private static RecoveryAssembly RecoveryFixture() => new(@"C:\Fixture\Game.dll", "Game.dll", "Game", new string('A', 64), Guid.NewGuid(),
        [new(0x02000001, "Game.Player", [new(0x06000001, "ReadValue", "ReadValue() : int", true), new(0x06000002, "OtherMethod", "OtherMethod() : void", true)]),
            new(0x02000002, "Game.OtherType", [])], []);
    private static RecoveryDocument RecoveryText(RecoveryAssembly assembly, int token, RecoveryLanguage language) =>
        new(language + " selected token " + token, language, assembly.Path, assembly.Sha256, "Game.Player", token >= 0x06000000 ? "ReadValue" : "", []);
    private static T RecoveryField<T>(ManagedAssemblyRecoveryWindow window, string name) => (T)typeof(ManagedAssemblyRecoveryWindow).GetField(name, Hidden)!.GetValue(window)!;
    private static void RecoveryProperty(ManagedAssemblyRecoveryWindow window, string name, object value) => typeof(ManagedAssemblyRecoveryWindow).GetProperty(name, Hidden)!.SetValue(window, value);
}
