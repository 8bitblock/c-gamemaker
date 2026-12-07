using Microsoft.Win32;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using TrainerStudio.App.Services;
using TrainerStudio.Core;

namespace TrainerStudio.App;

public partial class MainWindow
{
    private DebugCapabilities debugCapabilities = new();
    private async void DebugAttach_Click(object sender, RoutedEventArgs e) => await Run(async () =>
    {
        var target = await ChooseTargetAsync(); if (target is null) return;
        var profile = selectedProfile ?? CreateProfile(target.ExecutablePath);
        await SwitchDebuggerProjectAsync(profile);
        long projectVersion = debuggerProjectVersion;
        ShowPage(3); ClearDebugInspection(); debuggerWorkspaceWorker = null;
        await session.AttachDebuggerAsync(target, profile, new DebugExceptionRequest(debuggerPreferences.BreakOnThrown));
        if (projectVersion != debuggerProjectVersion) return;
        await InitializeAttachedDebuggerAsync(projectVersion);
        Notify("Debugger attached. Saved breakpoints and exception settings restored.");
    });
    private async void DebugLaunch_Click(object sender, RoutedEventArgs e) => await Run(async () =>
    {
        var profile = RequireProfile(); await SwitchDebuggerProjectAsync(profile);
        long projectVersion = debuggerProjectVersion;
        ShowPage(3); ClearDebugInspection(); debuggerWorkspaceWorker = null;
        await session.LaunchDebuggerAsync(profile, new DebugExceptionRequest(debuggerPreferences.BreakOnThrown));
        if (projectVersion != debuggerProjectVersion) return;
        await InitializeAttachedDebuggerAsync(projectVersion);
        Notify("Launched under the debugger. Saved breakpoints and exception settings restored.");
    });
    private async Task InitializeAttachedDebuggerAsync(long projectVersion)
    {
        var worker = session.RequireDebugger(); debuggerWorkspaceWorker = worker;
        var capabilities = await worker.InvokeAsync<DebugCapabilities>("debug.capabilities");
        if (!IsDebuggerWorkspaceCurrent(worker, projectVersion)) return;
        debugCapabilities = capabilities;
        await RestoreDebuggerPreferencesAsync(worker, projectVersion);
        if (!IsDebuggerWorkspaceCurrent(worker, projectVersion)) return;
        await RefreshModulesAsync();
        if (IsDebuggerWorkspaceCurrent(worker, projectVersion)) await UpdateDebugStateAsync(session.DebugState);
    }
    private async void PauseDebug_Click(object sender, RoutedEventArgs e) => await Run(session.PauseAsync);
    private async void ContinueDebug_Click(object sender, RoutedEventArgs e) => await Run(ContinueDebuggerAsync);
    private async Task ContinueDebuggerAsync() { ClearDebugInspection(); await session.ContinueAsync(); }
    private async void StepInto_Click(object sender, RoutedEventArgs e) => await Run(() => StepDebuggerAsync("into"));
    private async void StepOver_Click(object sender, RoutedEventArgs e) => await Run(() => StepDebuggerAsync("over"));
    private async void StepOut_Click(object sender, RoutedEventArgs e) => await Run(() => StepDebuggerAsync("out"));
    private async Task StepDebuggerAsync(string kind)
    {
        var threadId = (ThreadList.SelectedItem as DebugThread)?.Id;
        ClearDebugInspection();
        await session.RequireDebugger().InvokeAsync<OperationResult>("debug.step", new DebugStepRequest(kind, threadId));
    }
    private async void DetachDebug_Click(object sender, RoutedEventArgs e) => await Run(async () =>
    {
        ClearDebugInspection(); debuggerWorkspaceWorker = null;
        await session.DetachDebuggerAsync(); ShowSavedBreakpoints(); ModuleGrid.ItemsSource = null;
        DebugStateLabel.Text = "Detached"; Notify("Debugger detached; target left running.");
    });
    private void UpdateDebugButtons()
    {
        bool stopped = session.DebugState.Status == "Stopped", running = session.DebugState.Status == "Running";
        PauseDebugButton.IsEnabled = running; ContinueDebugButton.IsEnabled = stopped;
        StepIntoButton.IsEnabled = StepOverButton.IsEnabled = StepOutButton.IsEnabled = stopped && debugCapabilities.Stepping;
    }
    private async Task UpdateDebugStateAsync(DebugState state)
    {
        // A queued event can already belong to an older stop when the UI receives it.
        if (state != session.DebugState) return;
        DebugStateLabel.Text = state.Status + (string.IsNullOrWhiteSpace(state.Reason) ? "" : " · " + state.Reason);
        UpdateDebugButtons(); ClearDebugInspection();
        if (state.Status == "Stopped" && HasDebuggerWorkspace)
        {
            var worker = debuggerWorkspaceWorker!; long projectVersion = debuggerProjectVersion, version = debuggerView.Version;
            var threads = await worker.InvokeAsync<DebugThread[]>("debug.threads");
            if (!IsDebugReadCurrent(worker, projectVersion, version, state)) return;
            ThreadList.ItemsSource = threads;
            ThreadList.SelectedItem = threads.FirstOrDefault(x => x.Id == state.ThreadId) ?? threads.FirstOrDefault();
            await RefreshBreakpointsAsync();
        }
        if (state.Status is "Exited" or "Error" or "Detached")
        {
            debuggerWorkspaceWorker = null; ShowSavedBreakpoints(); ModuleGrid.ItemsSource = null;
            if (state.Status is "Exited" or "Error") Notify("Debugger: " + state.Reason);
        }
    }
    private void ClearDebugInspection()
    {
        debuggerView.Invalidate(); sourceLoadVersion++;
        ThreadList.ItemsSource = null; FrameGrid.ItemsSource = null; debugValues.Clear(); SourceEditor.Select(0, 0);
    }
    private async void ThreadList_Changed(object sender, SelectionChangedEventArgs e) => await Run(async () =>
    {
        if (ThreadList.SelectedItem is not DebugThread thread || !HasDebuggerWorkspace || session.DebugState.Status != "Stopped") return;
        var worker = debuggerWorkspaceWorker!; var state = session.DebugState;
        long projectVersion = debuggerProjectVersion, version = debuggerView.Invalidate();
        FrameGrid.ItemsSource = null; debugValues.Clear();
        var frames = await worker.InvokeAsync<DebugFrame[]>("debug.stack", new DebugStackRequest(thread.Id));
        if (!IsDebugReadCurrent(worker, projectVersion, version, state) || !ReferenceEquals(ThreadList.SelectedItem, thread)) return;
        FrameGrid.ItemsSource = frames; FrameGrid.SelectedItem = frames.FirstOrDefault(f => f.SourceVerified) ?? frames.FirstOrDefault();
    });
    private async void FrameGrid_Changed(object sender, SelectionChangedEventArgs e) => await Run(RefreshSelectedFrameAsync);
    private async Task RefreshSelectedFrameAsync()
    {
        if (FrameGrid.SelectedItem is not DebugFrame frame || !HasDebuggerWorkspace || session.DebugState.Status != "Stopped") return;
        var worker = debuggerWorkspaceWorker!; var state = session.DebugState;
        long projectVersion = debuggerProjectVersion, version = debuggerView.Invalidate();
        bool Current() => IsDebugReadCurrent(worker, projectVersion, version, state) && ReferenceEquals(FrameGrid.SelectedItem, frame);
        debugValues.Clear();
        sourcePath = null; SourceEditor.Clear(); SourceLabel.Text = "Loading paused frame…";
        var values = await worker.InvokeAsync<DebugValue[]>("debug.locals", new DebugLocalsRequest(frame.Id));
        if (!Current()) return;
        foreach (var value in values) debugValues.AddRoot(value);
        foreach (var expression in debuggerPreferences.Watches.ToArray())
        {
            DebugValue value;
            try { value = await worker.InvokeAsync<DebugValue>("debug.evaluate", new DebugEvaluateRequest(frame.Id, expression)); }
            catch (Exception ex) { value = new(expression, "", ex.GetBaseException().Message, Available: false); }
            if (!Current()) return;
            debugValues.AddRoot(value with { Name = "Watch: " + expression });
        }
        if (frame.SourceVerified && frame.SourcePath is not null && File.Exists(frame.SourcePath))
        {
            bool verified = await LoadSourceAsync(frame.SourcePath, Current, frame.SourceChecksum);
            if (!Current() || !verified) return;
            int line = Math.Clamp(frame.Line ?? 1, 1, SourceEditor.Document.LineCount);
            var documentLine = SourceEditor.Document.GetLineByNumber(line);
            SourceEditor.Select(documentLine.Offset, documentLine.Length); SourceEditor.ScrollToLine(line); BreakpointLine.Text = line.ToString();
        }
        else
        {
            sourcePath = null;
            SourceEditor.Text = $"// Original source is unavailable or its checksum does not match.\n// Module: {frame.Module}\n// Method: {frame.Method}\n// Metadata token: 0x{frame.MethodToken:X8}\n// IL offset: 0x{frame.IlOffset:X}\n\n// Set the matching source root in the game profile and reattach.\n// Optimized-away variables are shown as unavailable.\n";
            SourceLabel.Text = "Method metadata · original source unavailable";
        }
    }
    private async Task<bool> LoadSourceAsync(string path, Func<bool>? current = null, string? checksum = null)
    {
        long loadVersion = ++sourceLoadVersion, projectVersion = debuggerProjectVersion;
        var document = await DebugSourceFile.ReadAsync(path, checksum);
        if (loadVersion != sourceLoadVersion || projectVersion != debuggerProjectVersion || current?.Invoke() == false) return false;
        SourceEditor.Text = document.Text; sourcePath = path;
        string status = document.Verified ? "checksum verified" : checksum is null ? "reference source" : "changed on disk · reference source";
        SourceLabel.Text = Path.GetFileName(path) + " · " + status; SourceLabel.ToolTip = path;
        return document.Verified;
    }
    private async void OpenSource_Click(object sender, RoutedEventArgs e) => await Run(async () =>
    {
        var picker = new OpenFileDialog { Title = "Open original source", Filter = "C# source|*.cs|All files|*.*", InitialDirectory = selectedProfile?.SourceRoot };
        if (picker.ShowDialog(this) == true) { debuggerView.Invalidate(); await LoadSourceAsync(picker.FileName); }
    });
    private async void SetBreakpoint_Click(object sender, RoutedEventArgs e) => await Run(async () =>
    {
        if (!int.TryParse(BreakpointLine.Text, out int line)) throw new ArgumentException("Enter an existing source line.");
        await AddSourceBreakpointAsync(line);
    });
    private void UpsertBreakpoint(DebugBreakpoint breakpoint)
    {
        if (!HasDebuggerWorkspace || !savedBreakpointIds.ContainsKey(breakpoint.Id)) return;
        var previous = breakpoints.FirstOrDefault(x => x.Id == breakpoint.Id);
        if (previous is not null) breakpoints[breakpoints.IndexOf(previous)] = breakpoint; else breakpoints.Add(breakpoint);
    }
    private async Task RefreshBreakpointsAsync()
    {
        if (!HasDebuggerWorkspace) return;
        var worker = debuggerWorkspaceWorker!; long projectVersion = debuggerProjectVersion;
        var items = await worker.InvokeAsync<DebugBreakpoint[]>("debug.breakpoints.list");
        if (!IsDebuggerWorkspaceCurrent(worker, projectVersion)) return;
        foreach (var item in items) UpsertBreakpoint(item);
    }
    private async void RemoveBreakpoint_Click(object sender, RoutedEventArgs e) => await Run(async () =>
    {
        if (BreakpointGrid.SelectedItem is DebugBreakpoint breakpoint && savedBreakpointIds.TryGetValue(breakpoint.Id, out var id)) await RemoveSavedBreakpointAsync(id);
    });
    private async void Exceptions_Changed(object sender, RoutedEventArgs e) => await Run(async () =>
    {
        debuggerPreferences.BreakOnThrown = BreakOnThrown.IsChecked == true;
        long projectVersion = debuggerProjectVersion;
        await SaveDebuggerPreferencesAsync();
        if (projectVersion == debuggerProjectVersion && HasDebuggerWorkspace)
            await debuggerWorkspaceWorker!.InvokeAsync<OperationResult>("debug.exceptions", new DebugExceptionRequest(debuggerPreferences.BreakOnThrown));
    });
    private async void EvaluateWatch_Click(object sender, RoutedEventArgs e) => await Run(async () =>
    {
        string expression = WatchExpression.Text.Trim();
        if (expression.Length == 0) throw new ArgumentException("Enter a watch expression.");
        await SwitchDebuggerProjectAsync(RequireProfile());
        long projectVersion = debuggerProjectVersion;
        if (!debuggerPreferences.Watches.Contains(expression, StringComparer.Ordinal)) debuggerPreferences.Watches.Add(expression);
        await SaveDebuggerPreferencesAsync();
        if (projectVersion != debuggerProjectVersion) return;
        if (FrameGrid.SelectedItem is not DebugFrame || session.DebugState.Status != "Stopped") { Notify("Watch saved; pause and select a stack frame to evaluate it."); return; }
        await RefreshSelectedFrameAsync();
    });
    private async void ExpandValue_Click(object sender, RoutedEventArgs e) => await Run(async () =>
    {
        if (!HasDebuggerWorkspace || session.DebugState.Status != "Stopped" || ValueGrid.SelectedItem is not DebuggerValueRow row || row.Request is not { } request)
            throw new InvalidOperationException("Pause and select an unexpanded object, array, or Load more row.");
        var worker = debuggerWorkspaceWorker!; var state = session.DebugState;
        long projectVersion = debuggerProjectVersion, version = debuggerView.Version;
        var children = await worker.InvokeAsync<DebugValue[]>("debug.children", request);
        if (!IsDebugReadCurrent(worker, projectVersion, version, state)) return;
        debugValues.ShowChildren(row, children);
    });
    private async Task RefreshModulesAsync()
    {
        if (!HasDebuggerWorkspace) return;
        var worker = debuggerWorkspaceWorker!; long projectVersion = debuggerProjectVersion;
        var modules = await worker.InvokeAsync<DebugModule[]>("debug.modules");
        if (IsDebuggerWorkspaceCurrent(worker, projectVersion)) ModuleGrid.ItemsSource = modules;
    }
    private async void RefreshModules_Click(object sender, RoutedEventArgs e) => await Run(RefreshModulesAsync);
    private async void BrowseMethods_Click(object sender, RoutedEventArgs e) => await Run(async () =>
    {
        if (!HasDebuggerWorkspace || ModuleGrid.SelectedItem is not DebugModule module) throw new InvalidOperationException("Select a module in the attached debugger first.");
        var worker = debuggerWorkspaceWorker!; long projectVersion = debuggerProjectVersion;
        var window = new Window { Title = "Methods · " + module.Name, Owner = this, Width = 900, Height = 590, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        var panel = new DockPanel { Margin = new Thickness(20) };
        var search = new TextBox { ToolTip = "Filter type or method name" }; DockPanel.SetDock(search, Dock.Top); panel.Children.Add(search);
        var buttons = new WrapPanel(); DockPanel.SetDock(buttons, Dock.Bottom); panel.Children.Add(buttons);
        var previous = new Button { Content = "← Previous" }; var next = new Button { Content = "Next →" }; var set = new Button { Content = "Set method breakpoint", Style = (Style)FindResource("PrimaryButton") };
        buttons.Children.Add(previous); buttons.Children.Add(next); buttons.Children.Add(set);
        var list = new DataGrid(); list.Columns.Add(new DataGridTextColumn { Header = "Method", Binding = new System.Windows.Data.Binding("Name"), Width = new DataGridLength(1, DataGridLengthUnitType.Star) }); list.Columns.Add(new DataGridTextColumn { Header = "Metadata token", Binding = new System.Windows.Data.Binding("Token") { StringFormat = "0x{0:X8}" }, Width = 130 });
        panel.Children.Add(list); window.Content = panel; int offset = 0, generation = 0; bool windowClosed = false;
        window.Closed += (_, _) => { windowClosed = true; generation++; };
        async Task Refresh()
        {
            int requested = ++generation; string filter = search.Text;
            var items = await worker.InvokeAsync<DebugMethod[]>("debug.methods", new DebugMethodsRequest(module.Path, filter, offset));
            if (requested == generation && !windowClosed && IsDebuggerWorkspaceCurrent(worker, projectVersion)) { list.ItemsSource = items; next.IsEnabled = items.Length == 200; previous.IsEnabled = offset > 0; }
        }
        search.TextChanged += async (_, _) => await Run(async () => { offset = 0; await Refresh(); });
        previous.Click += async (_, _) => await Run(async () => { offset = Math.Max(0, offset - 200); await Refresh(); });
        next.Click += async (_, _) => await Run(async () => { offset += 200; await Refresh(); });
        set.Click += async (_, _) => await Run(async () =>
        {
            if (!IsDebuggerWorkspaceCurrent(worker, projectVersion)) throw new InvalidOperationException("The debugger target changed. Reopen the module list.");
            if (list.SelectedItem is not DebugMethod method || !method.HasBody) throw new InvalidOperationException("Choose a method with an executable body.");
            await AddMethodBreakpointAsync(method, worker, projectVersion);
            Notify("Method breakpoint saved."); window.Close();
        });
        await Refresh(); if (IsDebuggerWorkspaceCurrent(worker, projectVersion)) window.ShowDialog();
    });
}
