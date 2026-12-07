using System.IO;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using TrainerStudio.App.Services;
using TrainerStudio.Core;

namespace TrainerStudio.App;

public partial class MainWindow
{
    private DebuggerPreferencesStore? debuggerPreferencesStore;
    private DebuggerPreferences debuggerPreferences = new();
    private Guid? debuggerProjectId;
    private bool debuggerPreferencesWritable = true;
    private long debuggerProjectVersion, sourceLoadVersion;
    private RpcClient? debuggerWorkspaceWorker;
    private readonly DebuggerViewLifetime debuggerView = new();
    private readonly Dictionary<int, Guid> savedBreakpointIds = [];
    private Task debuggerPreferenceSave = Task.CompletedTask;

    private void InitializeDebuggerWorkspace()
    {
        debuggerPreferencesStore = new(store.Root);
        ContinueDebugButton.ToolTip = "Continue (F5)";
        PauseDebugButton.ToolTip = "Pause (F6)";
        StepIntoButton.ToolTip = "Step into (F11)";
        StepOverButton.ToolTip = "Step over (F10)";
        StepOutButton.ToolTip = "Step out (Shift+F11)";
        SourceEditor.ToolTip = "F9 toggles a saved breakpoint at the cursor line.";
        WatchExpression.ToolTip = "Evaluate and save a local, field path, or array element. Saved watches refresh at each stop.";
        PreviewKeyDown += async (_, e) =>
        {
            if (Pages.SelectedIndex != 3 || e.IsRepeat) return;
            var modifiers = Keyboard.Modifiers;
            Func<Task>? action = e.Key switch
            {
                Key.F5 when modifiers == ModifierKeys.None && session.DebugState.Status == "Stopped" => ContinueDebuggerAsync,
                Key.F6 when modifiers == ModifierKeys.None && session.DebugState.Status == "Running" => session.PauseAsync,
                Key.F9 when modifiers == ModifierKeys.None && sourcePath is not null => () => ToggleSourceBreakpointAsync(SourceEditor.TextArea.Caret.Line),
                Key.F10 when modifiers == ModifierKeys.None && session.DebugState.Status == "Stopped" && debugCapabilities.Stepping => () => StepDebuggerAsync("over"),
                Key.F11 when modifiers == ModifierKeys.None && session.DebugState.Status == "Stopped" && debugCapabilities.Stepping => () => StepDebuggerAsync("into"),
                Key.F11 when modifiers == ModifierKeys.Shift && session.DebugState.Status == "Stopped" && debugCapabilities.Stepping => () => StepDebuggerAsync("out"),
                _ => null
            };
            if (action is null) return;
            e.Handled = true;
            await Run(action);
        };
    }

    private async Task SwitchDebuggerProjectAsync(GameProfile profile)
    {
        if (debuggerProjectId == profile.Id) return;
        long version = ++debuggerProjectVersion;
        debuggerProjectId = profile.Id;
        debuggerWorkspaceWorker = null;
        debuggerPreferences = new();
        debuggerPreferencesWritable = true;
        ClearDebugInspection();
        sourcePath = null; SourceEditor.Text = ""; SourceLabel.Text = "Open matching original source to set breakpoints.";
        ModuleGrid.ItemsSource = null; BreakOnThrown.IsChecked = false; WatchExpression.Text = "";
        ShowSavedBreakpoints();
        try
        {
            var preferences = await (debuggerPreferencesStore ??= new(store.Root)).LoadAsync(profile.Id);
            if (version != debuggerProjectVersion) return;
            debuggerPreferences = preferences;
            BreakOnThrown.IsChecked = preferences.BreakOnThrown;
            WatchExpression.Text = preferences.Watches.FirstOrDefault() ?? "";
            ShowSavedBreakpoints();
        }
        catch (Exception ex)
        {
            if (version != debuggerProjectVersion) return;
            debuggerPreferencesWritable = false;
            Notify(ex.Message + " Saving debugger preferences is disabled for this project until its file is repaired.");
        }
    }

    private Task SaveDebuggerPreferencesAsync()
    {
        if (!debuggerPreferencesWritable) throw new InvalidOperationException("Debugger preferences cannot be saved because their existing file could not be read.");
        if (debuggerProjectId is not Guid projectId) throw new InvalidOperationException("Select a project before saving debugger preferences.");
        debuggerPreferenceSave = (debuggerPreferencesStore ??= new(store.Root)).SaveAsync(projectId, debuggerPreferences);
        return debuggerPreferenceSave;
    }

    private Task FlushDebuggerPreferencesAsync() => debuggerPreferenceSave;
    private bool IsDebuggerWorkspaceCurrent(RpcClient worker, long projectVersion) => ReferenceEquals(session.Debugger, worker)
        && ReferenceEquals(debuggerWorkspaceWorker, worker) && projectVersion == debuggerProjectVersion && worker.IsAlive;
    private bool HasDebuggerWorkspace => debuggerWorkspaceWorker is { } worker && IsDebuggerWorkspaceCurrent(worker, debuggerProjectVersion)
        && session.DebugState.Status is "Running" or "Stopped";
    private bool IsDebugReadCurrent(RpcClient worker, long projectVersion, long version, DebugState state) =>
        IsDebuggerWorkspaceCurrent(worker, projectVersion) && debuggerView.IsCurrent(version, state, session.DebugState);

    private void ShowSavedBreakpoints()
    {
        savedBreakpointIds.Clear(); breakpoints.Clear();
        int pendingId = -1;
        foreach (var definition in debuggerPreferences.Breakpoints)
        {
            savedBreakpointIds[pendingId] = definition.Id;
            breakpoints.Add(new(pendingId--, definition.Path, definition.Line, false,
                definition.IsMethod ? $"Saved method 0x{definition.MethodToken:X8}; attach to bind" : "Saved; attach to bind"));
        }
    }

    private async Task RestoreDebuggerPreferencesAsync(RpcClient worker, long projectVersion)
    {
        if (!IsDebuggerWorkspaceCurrent(worker, projectVersion)) return;
        ShowSavedBreakpoints();
        foreach (var definition in debuggerPreferences.Breakpoints.ToArray())
        {
            if (!IsDebuggerWorkspaceCurrent(worker, projectVersion)) return;
            await BindSavedBreakpointAsync(definition, worker, projectVersion);
        }
    }

    private async Task BindSavedBreakpointAsync(SavedDebugBreakpoint definition, RpcClient worker, long projectVersion)
    {
        try
        {
            if (!IsDebuggerWorkspaceCurrent(worker, projectVersion) || !debuggerPreferences.Breakpoints.Any(b => b.Id == definition.Id)) return;
            if (definition.IsMethod)
            {
                string currentHash = await DebugModuleHashAsync(definition.Path);
                if (!IsDebuggerWorkspaceCurrent(worker, projectVersion)) return;
                if (string.IsNullOrEmpty(definition.ModuleSha256) || !string.Equals(currentHash, definition.ModuleSha256, StringComparison.Ordinal))
                {
                    UpdateSavedBreakpointStatus(definition.Id, "Module changed or missing; choose this method again before binding.");
                    return;
                }
            }
            var breakpoint = definition.IsMethod
                ? await worker.InvokeAsync<DebugBreakpoint>("debug.breakpoints.method", new DebugMethodBreakpointRequest(definition.Path, definition.MethodToken, definition.IlOffset))
                : await worker.InvokeAsync<DebugBreakpoint>("debug.breakpoints.set", new DebugBreakpointRequest(definition.Path, definition.Line));
            if (!IsDebuggerWorkspaceCurrent(worker, projectVersion)) return;
            if (!debuggerPreferences.Breakpoints.Any(b => b.Id == definition.Id))
            {
                await worker.InvokeAsync<OperationResult>("debug.breakpoints.remove", new DebugRemoveBreakpointRequest(breakpoint.Id));
                return;
            }
            RemoveSavedBreakpointRow(definition.Id);
            savedBreakpointIds[breakpoint.Id] = definition.Id;
            UpsertBreakpoint(breakpoint);
        }
        catch (Exception ex)
        {
            if (IsDebuggerWorkspaceCurrent(worker, projectVersion)) UpdateSavedBreakpointStatus(definition.Id, "Not bound: " + ex.GetBaseException().Message);
        }
    }

    private void RemoveSavedBreakpointRow(Guid definitionId)
    {
        foreach (var pair in savedBreakpointIds.Where(p => p.Value == definitionId).ToArray())
        {
            var row = breakpoints.FirstOrDefault(b => b.Id == pair.Key);
            if (row is not null) breakpoints.Remove(row);
            savedBreakpointIds.Remove(pair.Key);
        }
    }

    private void UpdateSavedBreakpointStatus(Guid definitionId, string status)
    {
        var row = breakpoints.FirstOrDefault(b => savedBreakpointIds.GetValueOrDefault(b.Id) == definitionId);
        if (row is not null) breakpoints[breakpoints.IndexOf(row)] = row with { Bound = false, Message = status };
    }

    private async Task AddSourceBreakpointAsync(int line)
    {
        if (sourcePath is null) throw new InvalidOperationException("Open an original source file first.");
        if (line < 1 || line > SourceEditor.Document.LineCount) throw new ArgumentException("Enter an existing source line.");
        var profile = RequireProfile(); await SwitchDebuggerProjectAsync(profile);
        if (sourcePath is null) throw new InvalidOperationException("Open an original source file first.");
        string path = Path.GetFullPath(sourcePath);
        var definition = debuggerPreferences.Breakpoints.FirstOrDefault(b => !b.IsMethod && b.Line == line && string.Equals(b.Path, path, StringComparison.OrdinalIgnoreCase));
        if (definition is not null) { Notify("A breakpoint is already saved on this line."); return; }
        definition = new() { Path = path, Line = line };
        debuggerPreferences.Breakpoints.Add(definition);
        AddPendingBreakpointRow(definition);
        long projectVersion = debuggerProjectVersion;
        await SaveDebuggerPreferencesAsync();
        if (projectVersion != debuggerProjectVersion) return;
        if (HasDebuggerWorkspace) await BindSavedBreakpointAsync(definition, debuggerWorkspaceWorker!, projectVersion);
        Notify("Source breakpoint saved.");
    }

    private void AddPendingBreakpointRow(SavedDebugBreakpoint definition)
    {
        int id = Math.Min(-1, savedBreakpointIds.Keys.DefaultIfEmpty(0).Min() - 1);
        savedBreakpointIds[id] = definition.Id;
        breakpoints.Add(new(id, definition.Path, definition.Line, false, "Saved; attach to bind"));
    }

    private async Task ToggleSourceBreakpointAsync(int line)
    {
        var definition = debuggerPreferences.Breakpoints.FirstOrDefault(b => !b.IsMethod && b.Line == line && string.Equals(b.Path, sourcePath, StringComparison.OrdinalIgnoreCase));
        if (definition is null) await AddSourceBreakpointAsync(line);
        else await RemoveSavedBreakpointAsync(definition.Id);
    }

    private async Task RemoveSavedBreakpointAsync(Guid id)
    {
        long projectVersion = debuggerProjectVersion;
        if (HasDebuggerWorkspace)
            foreach (var runtimeId in savedBreakpointIds.Where(p => p.Value == id && p.Key > 0).Select(p => p.Key).ToArray())
            {
                await debuggerWorkspaceWorker!.InvokeAsync<OperationResult>("debug.breakpoints.remove", new DebugRemoveBreakpointRequest(runtimeId));
                if (projectVersion != debuggerProjectVersion) return;
            }
        debuggerPreferences.Breakpoints.RemoveAll(b => b.Id == id);
        RemoveSavedBreakpointRow(id);
        await SaveDebuggerPreferencesAsync();
    }

    private static async Task<string> DebugModuleHashAsync(string path)
    {
        if (!File.Exists(path)) return "";
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream));
    }

    private async Task AddMethodBreakpointAsync(DebugMethod method, RpcClient worker, long projectVersion)
    {
        string hash = await DebugModuleHashAsync(method.ModulePath);
        if (!IsDebuggerWorkspaceCurrent(worker, projectVersion)) return;
        if (string.IsNullOrEmpty(hash)) throw new InvalidOperationException("A matching local module is required to save a method breakpoint.");
        var definition = debuggerPreferences.Breakpoints.FirstOrDefault(b => b.IsMethod && b.MethodToken == method.Token && string.Equals(b.Path, method.ModulePath, StringComparison.OrdinalIgnoreCase));
        if (definition is not null) await RemoveSavedBreakpointAsync(definition.Id);
        if (!IsDebuggerWorkspaceCurrent(worker, projectVersion)) return;
        definition = new() { Path = method.ModulePath, MethodToken = method.Token, ModuleSha256 = hash };
        debuggerPreferences.Breakpoints.Add(definition); AddPendingBreakpointRow(definition);
        await SaveDebuggerPreferencesAsync();
        if (IsDebuggerWorkspaceCurrent(worker, projectVersion)) await BindSavedBreakpointAsync(definition, worker, projectVersion);
    }

    private async void ManageWatches_Click(object sender, RoutedEventArgs e) => await Run(async () =>
    {
        await SwitchDebuggerProjectAsync(RequireProfile());
        var projectVersion = debuggerProjectVersion;
        var window = new Window { Title = "Saved watches", Owner = this, Width = 590, Height = 430, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        var panel = new DockPanel { Margin = new Thickness(20) };
        var help = new TextBlock { Text = "One local, field path, or array element per line. Watches refresh when you select a paused frame.", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 12) };
        DockPanel.SetDock(help, Dock.Top); panel.Children.Add(help);
        var buttons = new WrapPanel(); DockPanel.SetDock(buttons, Dock.Bottom); panel.Children.Add(buttons);
        var save = new Button { Content = "Save watches", IsDefault = true }; var cancel = new Button { Content = "Cancel", IsCancel = true };
        buttons.Children.Add(save); buttons.Children.Add(cancel);
        var editor = new TextBox { Text = string.Join(Environment.NewLine, debuggerPreferences.Watches), AcceptsReturn = true, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        panel.Children.Add(editor); window.Content = panel;
        save.Click += (_, _) => window.DialogResult = true;
        if (window.ShowDialog() != true || projectVersion != debuggerProjectVersion) return;
        debuggerPreferences.Watches = editor.Text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct(StringComparer.Ordinal).ToList();
        await SaveDebuggerPreferencesAsync();
        if (projectVersion != debuggerProjectVersion) return;
        WatchExpression.Text = debuggerPreferences.Watches.FirstOrDefault() ?? "";
        await RefreshSelectedFrameAsync();
    });
}
