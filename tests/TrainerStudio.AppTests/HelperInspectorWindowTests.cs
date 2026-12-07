using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using TrainerStudio.App;
using TrainerStudio.App.Services;
using Xunit;

namespace TrainerStudio.AppTests;

public sealed partial class EditorWorkflowTests
{
    [Fact]
    public Task HelperInspectorSelectsDetailsAndCopiesTheExactMetadata() => UiThread.Run(async () =>
    {
        var entries = new[]
        {
            new HelperMemberIndexEntry("Game.Player", "Health", "System.Int32", true, "", "Game.dll", 0x04000001, "Field", "int game.Player.Health { get; set; }"),
            new HelperMemberIndexEntry("Game.Player", "UnsafeAction", "void UnsafeAction(void* value)", false, "Pointer parameters are unsupported.", "Game.dll", 0x06000001, "Method")
        };
        string artifactId = new('a', 64);
        var window = new HelperMemberIndexWindow((_, _, _, _, _, _) => Task.FromResult(new HelperMemberIndexPage(2, 0, 100, entries)), artifactId);
        var copied = new List<string>();
        typeof(HelperMemberIndexWindow).GetProperty("CopyText", Hidden)!.SetValue(window, (Action<string>)copied.Add);
        try
        {
            await SearchInspector(window);
            var grid = InspectorField<DataGrid>(window, "members"); Assert.Equal(0, grid.SelectedIndex);
            Assert.Equal("int game.Player.Health { get; set; }", InspectorField<TextBox>(window, "signature").Text);
            Assert.Contains("System.Int32", InspectorField<TextBlock>(window, "gameSignature").Text);
            InspectorClick(window, "copyReference"); InspectorClick(window, "copySignature");
            Assert.Equal(new[] { "#r \"trainer-helper:" + artifactId + "\"", "int game.Player.Health { get; set; }" }, copied);
            copied.Clear();
            grid.SelectedIndex = 1;
            Assert.Equal("UnsafeAction", InspectorField<TextBlock>(window, "detailTitle").Text);
            Assert.Equal("Game.Player", InspectorField<TextBox>(window, "declaringType").Text);
            Assert.Equal("Game.dll", InspectorField<TextBox>(window, "module").Text);
            Assert.Equal("0x06000001", InspectorField<TextBox>(window, "token").Text);
            Assert.Equal("Unavailable\nPointer parameters are unsupported.", InspectorField<TextBox>(window, "limitation").Text);
            InspectorClick(window, "copyName"); InspectorClick(window, "copySignature");
            Assert.Equal(new[] { "UnsafeAction", "void UnsafeAction(void* value)" }, copied);
            grid.SelectedIndex = -1;
            Assert.Equal("", InspectorField<TextBox>(window, "signature").Text);
            Assert.False(InspectorField<Button>(window, "copyName").IsEnabled);
            Assert.False(InspectorField<Button>(window, "inspectType").IsEnabled);
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task HelperInspectorCopiesAnSdkPathOrATypeAliasOnlyForSupportedMembers() => UiThread.Run(async () =>
    {
        var entries = new HelperMemberIndexEntry[]
        {
            new("Source.bzUPlayer", "field2", "float field2", true, "", "Game.dll", 0x04000001, "Field",
                "float game.Player.Health { get; }", "Health", "game.Player.Health", null, "DemoSdk.Player", ["game.Types.World.local.health"]),
            new("Source.bzUPlayer", "method3", "void method3()", true, "", "Game.dll", 0x06000002, "Method",
                "void DemoSdk.Player.Heal()", "Heal", ReceiverType: "DemoSdk.Player", HelperType: "DemoSdk.Player"),
            new("Game.exe", "bzUPlayer", "ASCII string", false, "Literal text", Kind: "NativeString")
        };
        var window = new HelperMemberIndexWindow((_, _, _, _, _, _) => Task.FromResult(new HelperMemberIndexPage(3, 0, 100, entries)));
        var copied = new List<string>();
        typeof(HelperMemberIndexWindow).GetProperty("CopyText", Hidden)!.SetValue(window, (Action<string>)copied.Add);
        try
        {
            await SearchInspector(window);
            var grid = InspectorField<DataGrid>(window, "members"); var alias = InspectorField<TextBox>(window, "aliasName");
            Assert.Equal("game.Player.Health", InspectorField<TextBlock>(window, "detailTitle").Text);
            Assert.Contains("Source.bzUPlayer.field2", InspectorField<TextBlock>(window, "gameSignature").Text);
            Assert.Contains("game.Types.World.local.health", InspectorField<TextBlock>(window, "accessDetails").Text);
            InspectorClick(window, "copyPath");
            alias.Text = "class"; Assert.False(InspectorField<Button>(window, "copyAlias").IsEnabled);
            alias.Text = "Player"; InspectorClick(window, "copyAlias");
            grid.SelectedIndex = 1; Assert.Equal(Visibility.Collapsed, InspectorField<Button>(window, "copyPath").Visibility);
            Assert.Contains("instance of DemoSdk.Player", InspectorField<TextBlock>(window, "accessDetails").Text);
            InspectorClick(window, "copyReceiver");
            Assert.Equal(new[] { "game.Player.Health", "using Player = global::DemoSdk.Player;", "DemoSdk.Player" }, copied);
            grid.SelectedIndex = 2;
            Assert.Equal(Visibility.Collapsed, InspectorField<StackPanel>(window, "aliasPanel").Visibility);
            Assert.Equal(Visibility.Collapsed, InspectorField<Button>(window, "copyReceiver").Visibility);
            Assert.Equal("Copy game name", InspectorField<Button>(window, "copyName").Content);
        }
        finally { window.Close(); }
    });

    [Theory]
    [InlineData("Godot", "Script", "Player", "res://Player.gd.remap", "game.Resources.Scripts.Player", ".ResourcePath", "Copy C# path")]
    [InlineData("GameMaker", "Object", "obj_player", "data.win/OBJT/7", "game.Resources.Objects.obj_player", ".RequireId()", "Copy C# ID")]
    public Task ProjectHelperInspectorDefaultsToResourcesAndCopiesExactValues(string engine, string resourceKind, string name,
        string location, string resourceAccess, string suffix, string copyLabel) => UiThread.Run(async () =>
    {
        string legacyLookup = $"game.Project.Find(\"{name}\", kind: \"{resourceKind}\")";
        var entries = new HelperMemberIndexEntry[]
        {
            new(engine + " " + resourceKind, name, location, true, "Offline project resource.", Kind: "ProjectResource",
                HelperSignature: resourceAccess, HelperName: resourceAccess, HelperType: "TrainerStudio.Core.EngineProjectEntry"),
            new(engine + " " + resourceKind, name, location, true, "Older lookup.", Kind: "ProjectResource",
                HelperSignature: legacyLookup, HelperType: "TrainerStudio.Core.EngineProjectEntry")
        };
        var kinds = new List<string>();
        var window = new HelperMemberIndexWindow((_, _, kind, _, _, _) =>
        {
            kinds.Add(kind);
            return Task.FromResult(new HelperMemberIndexPage(2, 0, 100, entries));
        }, projectEngine: engine);
        var copied = new List<string>();
        typeof(HelperMemberIndexWindow).GetProperty("CopyText", Hidden)!.SetValue(window, (Action<string>)copied.Add);
        try
        {
            await SearchInspector(window);
            Assert.Equal("ProjectResource", Assert.Single(kinds));
            Assert.Equal("ProjectResource", InspectorField<ComboBox>(window, "kind").SelectedItem);
            Assert.Equal("Resource lookup", InspectorField<TextBlock>(window, "signatureLabel").Text);
            Assert.Contains("Packaged location\n" + location, InspectorField<TextBlock>(window, "gameSignature").Text);
            Assert.Contains(resourceAccess + suffix, InspectorField<TextBlock>(window, "accessDetails").Text);
            Assert.Equal("Copy resource lookup", InspectorField<Button>(window, "copySignature").Content);
            Assert.Equal(copyLabel, InspectorField<Button>(window, "copyResourceValue").Content);
            Assert.Equal(Visibility.Visible, InspectorField<Button>(window, "copyResourceValue").Visibility);
            Assert.Equal(Visibility.Collapsed, InspectorField<StackPanel>(window, "aliasPanel").Visibility);
            Assert.Contains("Available offline", InspectorField<TextBox>(window, "limitation").Text);
            InspectorClick(window, "copyResourceValue");
            Assert.Contains("after declaring game", InspectorField<TextBlock>(window, "status").Text);
            InspectorClick(window, "copyName"); InspectorClick(window, "copySignature");
            Assert.Equal(new[] { resourceAccess + suffix, name, resourceAccess }, copied);

            // A saved Find expression returns a list, so it must not receive a path or ID suffix.
            InspectorField<DataGrid>(window, "members").SelectedIndex = 1;
            Assert.Equal(Visibility.Collapsed, InspectorField<Button>(window, "copyResourceValue").Visibility);
            InspectorClick(window, "copyResourceValue"); Assert.Equal(3, copied.Count);
            InspectorClick(window, "copySignature"); Assert.Equal(legacyLookup, copied[^1]);
            InspectorField<TextBox>(window, "query").Text = "changed";
            Assert.Equal(Visibility.Collapsed, InspectorField<Button>(window, "copyResourceValue").Visibility);
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task HelperInspectorFiltersAndTypeDrilldownResetPagination() => UiThread.Run(async () =>
    {
        var calls = new List<(string Query, int Offset, string Kind, bool? Available, string Type)>();
        var window = new HelperMemberIndexWindow((query, offset, kind, available, type, _) =>
        {
            calls.Add((query, offset, kind, available, type));
            return Task.FromResult(new HelperMemberIndexPage(201, offset, 100,
                [new("Game.Player", "Health", "int Health", true, "", "Game.dll", 0x04000001, "Field")]));
        });
        try
        {
            await SearchInspector(window); InspectorClick(window, "next");
            Assert.Equal(100, calls[^1].Offset);
            InspectorField<ComboBox>(window, "kind").SelectedIndex = 1;
            InspectorField<ComboBox>(window, "availability").SelectedIndex = 1;
            InspectorField<TextBox>(window, "query").Text = "health player";
            await SearchInspector(window);
            Assert.Equal(("health player", 0, "Field", (bool?)true, ""), calls[^1]);
            InspectorClick(window, "next"); InspectorClick(window, "inspectType");
            Assert.Equal(("health player", 0, "Field", (bool?)true, "Game.Player"), calls[^1]);
            Assert.Equal(Visibility.Visible, InspectorField<Button>(window, "clearType").Visibility);
            Assert.False(InspectorField<Button>(window, "inspectType").IsEnabled);
            InspectorClick(window, "clearType");
            Assert.Equal("", calls[^1].Type); Assert.Equal(0, calls[^1].Offset);
            Assert.Equal(Visibility.Collapsed, InspectorField<Button>(window, "clearType").Visibility);
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task HelperInspectorInvalidatesRequestsAsSoonAsSearchChanges() => UiThread.Run(async () =>
    {
        var oldResult = new TaskCompletionSource<HelperMemberIndexPage>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken oldCancellation = default;
        var window = new HelperMemberIndexWindow((query, _, _, _, _, cancellation) =>
        {
            if (query.Length == 0) { oldCancellation = cancellation; return oldResult.Task; }
            return Task.FromResult(new HelperMemberIndexPage(0, 0, 100, []));
        });
        try
        {
            var loading = SearchInspector(window);
            InspectorField<TextBox>(window, "query").Text = "new query";
            Assert.True(oldCancellation.IsCancellationRequested);
            oldResult.SetResult(new(1, 0, 100, [new("Old.Type", "OldMember", "int OldMember", true, "")]));
            await loading;
            Assert.Empty(InspectorField<DataGrid>(window, "members").Items);
            Assert.Equal("", InspectorField<TextBox>(window, "signature").Text);
            Assert.False(InspectorField<Button>(window, "copyName").IsEnabled);
            await SearchInspector(window);
            Assert.Contains("No matching members", InspectorField<TextBlock>(window, "status").Text);
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task HelperInspectorCloseCancelsAndRejectsLateResults() => UiThread.Run(async () =>
    {
        var pending = new TaskCompletionSource<HelperMemberIndexPage>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken cancellation = default;
        var window = new HelperMemberIndexWindow((_, _, _, _, _, token) => { cancellation = token; return pending.Task; });
        var loading = SearchInspector(window);
        window.Close(); Assert.True(cancellation.IsCancellationRequested);
        pending.SetResult(new(1, 0, 100, [new("Game.Player", "Health", "int Health", true, "")]));
        await loading;
        Assert.Empty(InspectorField<DataGrid>(window, "members").Items);
        Assert.False(InspectorField<Button>(window, "copyName").IsEnabled);
    });

    private static T InspectorField<T>(HelperMemberIndexWindow window, string name) =>
        (T)typeof(HelperMemberIndexWindow).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(window)!;
    private static Task SearchInspector(HelperMemberIndexWindow window) =>
        (Task)typeof(HelperMemberIndexWindow).GetMethod("SearchAsync", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(window, [true])!;
    private static void InspectorClick(HelperMemberIndexWindow window, string name) =>
        InspectorField<Button>(window, name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
}
