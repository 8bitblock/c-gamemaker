using System.Reflection;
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
    public Task NativeRecoveryLoadsTypeDetailsLazilyAndNeverUsesFieldOffsetsAsAddresses() => UiThread.Run(async () =>
    {
        var binary = NativeFixture(); var catalog = NativeMetadata(binary); int details = 0; NativeDraftSelection? drafted = null;
        var window = NativeWindow(binary, catalog);
        NativeProperty(window, "RecoverType", (Func<Il2CppRecoverySnapshot, int, CancellationToken, Task<Il2CppRecoveredType>>)((_, index, _) => { details++; Assert.Equal(7, index); return Task.FromResult(NativeType()); }));
        NativeProperty(window, "SelectDraft", (Func<NativeDraftSelection, Task>)(selected => { drafted = selected; return Task.CompletedTask; }));
        try
        {
            await window.LoadBinaryAsync(binary.Path); await window.LoadMetadataAsync(catalog.MetadataPath, catalog.Catalog.UnityVersion); Assert.Equal(0, details);
            NativeField<ListBox>(window, "types").SelectedIndex = 0; Assert.Equal(1, details);
            NativeField<ListBox>(window, "fields").SelectedIndex = 0;
            NativeButton(window, "Use selected field name/type").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal("coins", NativeField<TextBox>(window, "draftName").Text); Assert.Equal(ValueKind.Float64, NativeField<ComboBox>(window, "draftType").SelectedItem);
            Assert.Equal("", NativeField<TextBox>(window, "draftRva").Text);
            Assert.Contains("not a module RVA", NativeField<TextBox>(window, "details").Text);
            NativeField<Button>(window, "createControl").RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); Assert.Null(drafted);
            Assert.Contains("explicit RVA", NativeField<TextBlock>(window, "status").Text);
            NativeField<TextBox>(window, "draftRva").Text = "0x2010";
            NativeField<Button>(window, "createControl").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.NotNull(drafted); Assert.Equal(ControlKind.Watch, drafted.Control.Kind); Assert.Equal(0x2010, drafted.Control.Recipe.Offset);
            Assert.Equal(AddressKind.ModuleOffset, drafted.Control.Recipe.Kind); Assert.Equal(binary.Module, drafted.Control.Recipe.Module);
            Assert.True(NativeField<TextEditor>(window, "code").IsReadOnly);
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task NativeRecoveryReadonlyFieldContextAllowsWatchButRejectsSetAndHelper() => UiThread.Run(async () =>
    {
        var binary = NativeFixture(); var catalog = NativeMetadata(binary); var window = NativeWindow(binary, catalog); int drafts = 0;
        NativeProperty(window, "RecoverType", (Func<Il2CppRecoverySnapshot, int, CancellationToken, Task<Il2CppRecoveredType>>)((_, _, _) => Task.FromResult(NativeType(readOnly: true))));
        NativeProperty(window, "SelectDraft", (Func<NativeDraftSelection, Task>)(_ => { drafts++; return Task.CompletedTask; }));
        try
        {
            await window.LoadBinaryAsync(binary.Path); await window.LoadMetadataAsync(catalog.MetadataPath, catalog.Catalog.UnityVersion);
            NativeField<ListBox>(window, "types").SelectedIndex = 0; NativeField<ListBox>(window, "fields").SelectedIndex = 0;
            NativeButton(window, "Use selected field name/type").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            NativeField<TextBox>(window, "draftRva").Text = "0x2000"; NativeField<ComboBox>(window, "draftAction").SelectedIndex = 1;
            NativeField<Button>(window, "createControl").RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); Assert.Equal(0, drafts);
            Assert.Contains("Watch only", NativeField<TextBlock>(window, "status").Text);
            NativeField<ComboBox>(window, "draftAction").SelectedIndex = 0;
            NativeField<Button>(window, "createControl").RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); Assert.Equal(1, drafts);
            NativeField<Button>(window, "createHelper").RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); Assert.Equal(1, drafts);
            NativeButton(window, "Clear field context").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            NativeField<Button>(window, "createHelper").RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); Assert.Equal(2, drafts);
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task NativeRecoveryManualPointerDraftKeepsRootAndEverySignedOffset() => UiThread.Run(async () =>
    {
        var binary = NativeFixture(); var window = NativeWindow(binary, NativeMetadata(binary)); NativeDraftSelection? drafted = null;
        NativeProperty(window, "SelectDraft", (Func<NativeDraftSelection, Task>)(selected => { drafted = selected; return Task.CompletedTask; }));
        try
        {
            await window.LoadBinaryAsync(binary.Path);
            NativeField<ComboBox>(window, "recipeKind").SelectedItem = AddressKind.PointerChain;
            NativeField<TextBox>(window, "draftRva").Text = "8192"; NativeField<TextBox>(window, "pointerOffsets").Text = "0x18, -0x8, 16";
            NativeField<Button>(window, "createControl").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.NotNull(drafted); Assert.Equal(8192, drafted.Control.Recipe.Offset); Assert.Equal(new long[] { 24, -8, 16 }, drafted.Control.Recipe.PointerOffsets);
            Assert.Equal(AddressKind.PointerChain, drafted.Control.Recipe.Kind); Assert.Null(drafted.Control.Recipe.SessionId); Assert.Null(drafted.Control.UpdateCompatibility);
        }
        finally { window.Close(); }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task NativeRecoveryMetadataReloadPreservesCopiedReadonlyOrConstantFieldContext(bool literal) => UiThread.Run(async () =>
    {
        var binary = NativeFixture(); var catalog = NativeMetadata(binary); var window = NativeWindow(binary, catalog); int drafted = 0;
        var type = NativeType(); type = type with { Fields = type.Fields.Select(field => field with { IsReadOnly = !literal, IsLiteral = literal }).ToArray() };
        NativeProperty(window, "RecoverType", (Func<Il2CppRecoverySnapshot, int, CancellationToken, Task<Il2CppRecoveredType>>)((_, _, _) => Task.FromResult(type)));
        NativeProperty(window, "SelectDraft", (Func<NativeDraftSelection, Task>)(_ => { drafted++; return Task.CompletedTask; }));
        try
        {
            await window.LoadBinaryAsync(binary.Path); await window.LoadMetadataAsync(catalog.MetadataPath, catalog.Catalog.UnityVersion);
            NativeField<ListBox>(window, "types").SelectedIndex = 0; NativeField<ListBox>(window, "fields").SelectedIndex = 0;
            NativeButton(window, "Use selected field name/type").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            NativeField<TextBox>(window, "draftRva").Text = "0x2000";
            NativeField<TextBox>(window, "unityVersion").Text = "2022.3.1f1";
            NativeField<ComboBox>(window, "draftAction").SelectedIndex = 1;
            NativeField<Button>(window, "createControl").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(0, drafted); Assert.Contains("Watch only", NativeField<TextBlock>(window, "status").Text);
            await window.LoadMetadataAsync(catalog.MetadataPath, catalog.Catalog.UnityVersion);
            NativeField<Button>(window, "createHelper").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(0, drafted); Assert.Contains("Watch only", NativeField<TextBlock>(window, "status").Text);
            NativeButton(window, "Clear field context").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            NativeField<Button>(window, "createHelper").RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); Assert.Equal(1, drafted);
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task NativeRecoveryOpeningAnotherBinaryRequiresFreshAddressAndPointerOffsets() => UiThread.Run(async () =>
    {
        var first = NativeFixture(); var second = first with { Path = @"C:\Fixture\Other.dll", Module = "Other.dll", Sha256 = new string('C', 64) };
        var window = NativeWindow(first, NativeMetadata(first)); int drafted = 0;
        NativeProperty(window, "LoadBinary", (Func<string, CancellationToken, Task<NativeBinarySnapshot>>)((path, _) => Task.FromResult(path == first.Path ? first : second)));
        NativeProperty(window, "SelectDraft", (Func<NativeDraftSelection, Task>)(_ => { drafted++; return Task.CompletedTask; }));
        try
        {
            await window.LoadBinaryAsync(first.Path);
            NativeField<ComboBox>(window, "recipeKind").SelectedItem = AddressKind.PointerChain;
            NativeField<TextBox>(window, "draftRva").Text = "0x2000"; NativeField<TextBox>(window, "pointerOffsets").Text = "0x18, -8";
            NativeField<TextBox>(window, "disassemblyRva").Text = "0x1000";
            await window.LoadBinaryAsync(second.Path);
            Assert.Equal(second.Path, NativeField<TextBox>(window, "binaryPath").Text);
            Assert.Equal("", NativeField<TextBox>(window, "draftRva").Text); Assert.Equal("", NativeField<TextBox>(window, "pointerOffsets").Text);
            Assert.Equal("", NativeField<TextBox>(window, "disassemblyRva").Text);
            NativeField<Button>(window, "createControl").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(0, drafted); Assert.Contains("explicit RVA", NativeField<TextBlock>(window, "status").Text);
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task NativeRecoverySearchCancelsLateDisassemblyAndKeepsDraftAddressEmpty() => UiThread.Run(async () =>
    {
        var binary = NativeFixture(); var window = NativeWindow(binary, NativeMetadata(binary));
        var pending = new TaskCompletionSource<NativeDisassembly>(TaskCreationOptions.RunContinuationsAsynchronously); CancellationToken cancellation = default;
        NativeProperty(window, "Disassemble", (Func<NativeBinarySnapshot, uint, int, CancellationToken, Task<NativeDisassembly>>)((_, _, _, token) => { cancellation = token; return pending.Task; }));
        try
        {
            await window.LoadBinaryAsync(binary.Path); NativeField<ListBox>(window, "functions").SelectedIndex = 0;
            Assert.Equal("", NativeField<TextBox>(window, "draftRva").Text);
            NativeField<TextBox>(window, "search").Text = "No such function"; Assert.True(cancellation.IsCancellationRequested);
            pending.SetResult(new("old code", binary.Path, binary.Module, binary.Sha256, 0x1000, [])); await Task.Delay(20);
            Assert.Equal("", NativeField<TextEditor>(window, "code").Text); Assert.False(NativeField<Button>(window, "export").IsEnabled);
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task NativeRecoveryVersionChangesInvalidatePendingMetadataCatalog() => UiThread.Run(async () =>
    {
        var binary = NativeFixture(); var catalog = NativeMetadata(binary); var window = NativeWindow(binary, catalog);
        var pending = new TaskCompletionSource<Il2CppRecoverySnapshot>(TaskCreationOptions.RunContinuationsAsynchronously); CancellationToken cancellation = default;
        NativeProperty(window, "LoadMetadata", (Func<string, string, string, CancellationToken, Task<Il2CppRecoverySnapshot>>)((_, _, _, token) => { cancellation = token; return pending.Task; }));
        try
        {
            await window.LoadBinaryAsync(binary.Path); var work = window.LoadMetadataAsync(catalog.MetadataPath, catalog.Catalog.UnityVersion);
            NativeField<TextBox>(window, "unityVersion").Text = "2022.3.1f1"; Assert.True(cancellation.IsCancellationRequested);
            pending.SetResult(catalog); await work;
            Assert.Empty(NativeField<ListBox>(window, "types").Items); Assert.Equal("2022.3.1f1", NativeField<TextBox>(window, "unityVersion").Text);
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task NativeRecoveryTypeSearchRejectsLateLayouts() => UiThread.Run(async () =>
    {
        var binary = NativeFixture(); var catalog = NativeMetadata(binary); var window = NativeWindow(binary, catalog);
        var pending = new TaskCompletionSource<Il2CppRecoveredType>(TaskCreationOptions.RunContinuationsAsynchronously);
        NativeProperty(window, "RecoverType", (Func<Il2CppRecoverySnapshot, int, CancellationToken, Task<Il2CppRecoveredType>>)((_, _, _) => pending.Task));
        try
        {
            await window.LoadBinaryAsync(binary.Path); await window.LoadMetadataAsync(catalog.MetadataPath, catalog.Catalog.UnityVersion);
            NativeField<ListBox>(window, "types").SelectedIndex = 0; NativeField<TextBox>(window, "search").Text = "Missing type";
            pending.SetResult(NativeType()); await Task.Delay(20);
            Assert.Empty(NativeField<ListBox>(window, "fields").Items); Assert.Equal("", NativeField<TextEditor>(window, "code").Text); Assert.False(NativeField<Button>(window, "export").IsEnabled);
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task NativeRecoveryFilteringAwayACompletedTypeDoesNotRestoreOrphanedMembers() => UiThread.Run(async () =>
    {
        var binary = NativeFixture(); var catalog = NativeMetadata(binary); var window = NativeWindow(binary, catalog);
        try
        {
            await window.LoadBinaryAsync(binary.Path); await window.LoadMetadataAsync(catalog.MetadataPath, catalog.Catalog.UnityVersion);
            NativeField<ListBox>(window, "types").SelectedIndex = 0; Assert.Single(NativeField<ListBox>(window, "fields").Items);
            NativeField<TextBox>(window, "search").Text = "Missing type"; NativeField<TextBox>(window, "search").Text = "";
            Assert.Null(NativeField<ListBox>(window, "types").SelectedItem);
            Assert.Empty(NativeField<ListBox>(window, "fields").Items); Assert.Empty(NativeField<ListBox>(window, "methods").Items);
            Assert.Equal("", NativeField<TextEditor>(window, "code").Text); Assert.False(NativeField<Button>(window, "export").IsEnabled);
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task NativeRecoveryDraftEditsDuringVerificationCannotCommitTheOldRecipe() => UiThread.Run(async () =>
    {
        var binary = NativeFixture(); var window = NativeWindow(binary, NativeMetadata(binary)); int selected = 0;
        var pending = new TaskCompletionSource<NativeDataTarget>(TaskCreationOptions.RunContinuationsAsynchronously);
        NativeProperty(window, "ValidateDraft", (Func<NativeBinarySnapshot, TrainerControl, bool, CancellationToken, Task<NativeDataTarget>>)((_, _, _, _) => pending.Task));
        NativeProperty(window, "SelectDraft", (Func<NativeDraftSelection, Task>)(_ => { selected++; return Task.CompletedTask; }));
        try
        {
            await window.LoadBinaryAsync(binary.Path); NativeField<TextBox>(window, "draftRva").Text = "0x2000";
            NativeField<Button>(window, "createControl").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            NativeField<TextBox>(window, "draftRva").Text = "0x2010"; NativeField<TextBox>(window, "draftName").Text = "New choice";
            pending.SetResult(new(binary.Module, binary.Sha256, 0x2000, 4, ".data", true, true, "00000000")); await Task.Delay(20);
            Assert.Equal(0, selected); Assert.Null(window.DraftSelection); Assert.Contains("inputs changed", NativeField<TextBlock>(window, "status").Text);
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task NativeRecoveryEntryPointsPreserveTheOpenDraftWithoutExecutingAnything() => WithWindow((window, _, _, _) =>
    {
        ((TextBox)window.FindName("ControlValue")).Text = "incomplete value"; string before = (string)Call(window, "EditorSignature")!; int opened = 0;
        SetProperty(window, "UnsavedChangesPrompt", (Func<MessageBoxResult>)(() => throw new Exception("Native browsing must preserve the editor.")));
        SetProperty(window, "NativeRecoveryDialog", (Func<NativeRecoveryWindow, bool?>)(browser => { opened++; browser.Close(); return null; }));
        foreach (string name in new[] { "NativeRecoveryProjectButton", "NativeRecoveryControlButton", "NativeRecoveryScriptButton", "NativeRecoveryDebuggerButton" })
        {
            var button = (Button)window.FindName(name); Assert.Equal(Visibility.Visible, button.Visibility); Assert.Equal("Native / IL2CPP recovery", button.Content);
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        }
        Assert.Equal(4, opened); Assert.Equal(before, (string)Call(window, "EditorSignature")!); return Task.CompletedTask;
    });

    [Fact]
    public Task NativeMemoryDraftRechecksAfterPendingEditsAndStaysUnsaved() => WithWindow(async (window, store, a, _) =>
    {
        ((TextBox)window.FindName("ControlName")).Text = "unfinished prior draft"; int verified = 0;
        SetProperty(window, "UnsavedChangesPrompt", (Func<MessageBoxResult>)(() => MessageBoxResult.No));
        SetProperty(window, "VerifyNativeDraft", (Func<NativeDraftSelection, string, Task>)((_, executable) => { Assert.Equal(a.ExecutablePath, executable); verified++; return Task.CompletedTask; }));
        var selected = new NativeDraftSelection(NativeFixture(), null, new() { Name = "Explicit native value", Kind = ControlKind.Watch, Recipe = new() { Kind = AddressKind.ModuleOffset, Module = "GameAssembly.dll", Offset = 0x2000 } }, false);
        await CallAsync(window, "ApplyNativeDraftAsync", a.Id, selected);
        Assert.Equal(2, verified); Assert.Equal("Explicit native value", ((TextBox)window.FindName("ControlName")).Text);
        Assert.NotEqual(a.Controls[0].Id, Get<TrainerControl>(window, "editingControl").Id); Assert.True(Get<bool>(window, "editorBusy") == false);
        Assert.Single((await store.LoadAsync()).Profiles.Single(profile => profile.Id == a.Id).Controls);
    });

    [Fact]
    public Task NativeHelperDraftIsSeededWithoutSavingOrReadingAProcess() => WithWindow(async (window, store, a, _) =>
    {
        int verified = 0; bool opened = false;
        SetProperty(window, "VerifyNativeDraft", (Func<NativeDraftSelection, string, Task>)((_, _) => { verified++; return Task.CompletedTask; }));
        SetProperty(window, "HelperBuilderDialog", (Func<TrainerHelperBuilderWindow, bool?>)(builder =>
        {
            opened = true;
            var definition = (TrainerHelperDefinition)typeof(TrainerHelperBuilderWindow).GetMethod("ReadDefinition", Hidden)!.Invoke(builder, null)!;
            Assert.Equal("NativeValues", definition.ClassName); var field = Assert.Single(definition.Fields);
            Assert.Equal("ExplicitValue", field.Name); Assert.Equal(0x2000, field.Recipe.Offset); return null;
        }));
        var selected = new NativeDraftSelection(NativeFixture(), null, new() { Name = "ExplicitValue", Kind = ControlKind.Watch, Recipe = new() { Kind = AddressKind.ModuleOffset, Module = "GameAssembly.dll", Offset = 0x2000 } }, true);
        await CallAsync(window, "ApplyNativeDraftAsync", a.Id, selected);
        Assert.True(opened); Assert.Equal(2, verified); Assert.Empty((await store.LoadAsync()).Profiles.Single(profile => profile.Id == a.Id).Helpers);
    });

    private static NativeRecoveryWindow NativeWindow(NativeBinarySnapshot binary, Il2CppRecoverySnapshot catalog)
    {
        var window = new NativeRecoveryWindow("Fixture", "");
        NativeProperty(window, "LoadBinary", (Func<string, CancellationToken, Task<NativeBinarySnapshot>>)((_, _) => Task.FromResult(binary)));
        NativeProperty(window, "LoadMetadata", (Func<string, string, string, CancellationToken, Task<Il2CppRecoverySnapshot>>)((_, _, _, _) => Task.FromResult(catalog)));
        NativeProperty(window, "RecoverType", (Func<Il2CppRecoverySnapshot, int, CancellationToken, Task<Il2CppRecoveredType>>)((_, _, _) => Task.FromResult(NativeType())));
        NativeProperty(window, "VerifyMetadata", (Func<Il2CppRecoverySnapshot, CancellationToken, Task>)((_, _) => Task.CompletedTask));
        NativeProperty(window, "ValidateDraft", (Func<NativeBinarySnapshot, TrainerControl, bool, CancellationToken, Task<NativeDataTarget>>)((loaded, control, _, _) =>
            Task.FromResult(new NativeDataTarget(loaded.Module, loaded.Sha256, (uint)control.Recipe.Offset, 8, ".data", true, true, "0000000000000000"))));
        return window;
    }
    private static NativeBinarySnapshot NativeFixture() => new(@"C:\Fixture\GameAssembly.dll", "GameAssembly.dll", new string('A', 64), NativeArchitecture.X64,
        0x180000000, 0x4000, 0x1000, [new(".text", 0x1000, 0x100, 0x200, 0x100, true, false, true), new(".data", 0x2000, 0x100, 0x400, 0x100, true, true, false)],
        [], [], [new("ExampleFunction", 0x1000, 32, "fixture")], [], []);
    private static Il2CppRecoverySnapshot NativeMetadata(NativeBinarySnapshot binary) => new(binary.Path, @"C:\Fixture\global-metadata.dat",
        new(binary.Sha256, new string('B', 64), "6000.0.55f1", 39, [new(0, "Game")], [new(7, 0, "Game", "Player", "Game.Player")], []));
    private static Il2CppRecoveredType NativeType(bool readOnly = false) => new(7, "Game.Player", "Game",
        [new(1, "coins", "System.Double", 40, false, readOnly, false, ValueKind.Float64)], [new(2, "ReadCoins", "double ReadCoins()", 0x06000001, 0x1000)], []);
    private static T NativeField<T>(NativeRecoveryWindow window, string name) => (T)typeof(NativeRecoveryWindow).GetField(name, Hidden)!.GetValue(window)!;
    private static void NativeProperty(NativeRecoveryWindow window, string name, object value) => typeof(NativeRecoveryWindow).GetProperty(name, Hidden)!.SetValue(window, value);
    private static Button NativeButton(NativeRecoveryWindow window, string label) => NativeLogical(window).OfType<Button>().Single(button => Equals(button.Content, label));
    private static IEnumerable<DependencyObject> NativeLogical(DependencyObject item)
    {
        yield return item;
        foreach (object child in LogicalTreeHelper.GetChildren(item)) if (child is DependencyObject dependency)
            foreach (var descendant in NativeLogical(dependency)) yield return descendant;
    }
}
