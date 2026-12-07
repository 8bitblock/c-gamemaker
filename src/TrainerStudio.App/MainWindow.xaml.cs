using Microsoft.Win32;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using TrainerStudio.App.Services;
using TrainerStudio.Core;

namespace TrainerStudio.App;

public partial class MainWindow : Window
{
    private readonly ProfileStore store;
    private readonly SessionCoordinator session = new();
    private ProfileDocument library = new();
    private GameProfile? selectedProfile;
    private IReadOnlyList<ProcessEntry> processes = [];
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(3) };
    private readonly StringBuilder log = new();
    private bool refreshing, closing, closed, libraryWritable = true;
    private TextBox? activityBox;
    private readonly Dictionary<Guid, ControlState> controlStates = [];
    private readonly Dictionary<Guid, TextBlock> controlStatusLabels = [];
    private HotkeyService? hotkeys;
    private string? currentFingerprint;
    private int scanOffset;
    private TrainerControl? editingControl;
    private string? sourcePath;
    private readonly ObservableCollection<DebugBreakpoint> breakpoints = [];
    private readonly DebuggerValueRows debugValues = [];

    private readonly TaskCompletionSource libraryReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public MainWindow() : this(new ProfileStore()) { }
    public MainWindow(ProfileStore profileStore)
    {
        store = profileStore;
        publishedTrainers = new(store.Root);
        InitializeComponent();
        SourceInitialized += (_, _) => { int dark = 1; _ = DwmSetWindowAttribute(new System.Windows.Interop.WindowInteropHelper(this).Handle, 20, ref dark, sizeof(int)); };
        ScanType.ItemsSource = Enum.GetValues<ValueKind>(); ScanType.SelectedItem = ValueKind.Int32;
        ScanComparisonBox.ItemsSource = Enum.GetValues<ScanComparison>(); ScanComparisonBox.SelectedItem = ScanComparison.Exact;
        ControlKindBox.ItemsSource = new[] { ControlKind.Script, ControlKind.ScriptToggle }; ControlKindBox.SelectedItem = ControlKind.Script;
        ControlValueType.ItemsSource = Enum.GetValues<ValueKind>(); ControlValueType.SelectedItem = ValueKind.Int32;
        RecipeKind.ItemsSource = Enum.GetValues<AddressKind>(); RecipeKind.SelectedItem = AddressKind.Absolute;
        ScriptEditor.Text = "// Scripts run only when you press Run.\nLog(\"Connected to Trainer Maker\");\n// int value = Read<int>(0x1234);\n// Write(0x1234, value + 1);\n";
        BreakpointGrid.ItemsSource = breakpoints; ValueGrid.ItemsSource = debugValues;
        session.Log += message => Dispatcher.BeginInvoke(() => Notify(message));
        session.EventReceived += (name, data) => Dispatcher.BeginInvoke(() => OnWorkerEvent(name, data));
        timer.Tick += async (_, _) => await RefreshProcessesAsync();
        InitializeControlWorkspace();
        InitializeScriptEditor();
        ResetScanModules();
        InitializeDebuggerWorkspace();
        UpdateDebugButtons();
    }
    [System.Runtime.InteropServices.DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        SetEditorBusy(true);
        hotkeys = new(this, id => { var control = selectedProfile?.Controls.FirstOrDefault(c => c.Id == id); if (control is not null) _ = Run(() => ActivateControlAsync(control)); });
        try
        {
            bool firstRun = !File.Exists(store.FilePath);
            library = await store.LoadAsync();
            if (firstRun && ProcessCatalog.FindBarotrauma() is { } barotrauma)
            {
                var profile = CreateProfile(barotrauma); profile.ExpectedSha256 = await FingerprintAsync(barotrauma);
                profile.SourceRoot = WorkerLocator.CandidateRoots().Select(root => Path.Combine(root, "artifacts", "barotrauma-source")).FirstOrDefault(Directory.Exists) ?? "";
                library.Profiles.Add(profile); await store.SaveAsync(library);
            }
        }
        catch (Exception ex) { libraryWritable = false; Notify(ex.Message + " Project saving is disabled for this session to preserve the file."); }
        await RefreshProcessesAsync(); RenderLibrary();
        SetEditorBusy(false);
        libraryReady.TrySetResult();
        await OpenRequestedProjectAsync();
        timer.Start();
    }
    private async void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (closed) return;
        e.Cancel = true;
        if (closing || editorBusy) return;
        SetEditorBusy(true);
        try
        {
            if (!await ConfirmPendingEditorAsync()) return;
            await FlushDebuggerPreferencesAsync();
        }
        catch (Exception ex) { Notify(ex.Message); return; }
        finally { SetEditorBusy(false); }
        closing = true; SetEditorBusy(true); timer.Stop(); hotkeys?.Dispose();
        draftTimer.Stop();
        try { await session.DisposeAsync(); } catch (Exception ex) { Notify(ex.Message); }
        closed = true; _ = Dispatcher.BeginInvoke(Close);
    }
    private async Task Run(Func<Task> action, string? success = null)
    {
        try { await action(); if (success is not null) Notify(success); }
        catch (Exception ex) { Notify(ex.GetBaseException().Message); }
        UpdateTargetLabels();
    }
    private void Notify(string message)
    {
        if (!Dispatcher.CheckAccess()) { Dispatcher.BeginInvoke(() => Notify(message)); return; }
        StatusText.Text = message;
        log.AppendLine($"{DateTime.Now:HH:mm:ss}  {message}");
        if (log.Length > 60000) log.Remove(0, log.Length - 50000);
        if (activityBox is not null) { activityBox.Text = log.ToString(); activityBox.ScrollToEnd(); }
    }
    private async Task SaveLibraryAsync()
    {
        if (!libraryWritable) throw new InvalidOperationException("Project saving is disabled because the existing file could not be read. Resolve the reported project storage error before saving.");
        await store.SaveAsync(library);
    }
    private static GameProfile CreateProfile(string path) => new() { DisplayName = Path.GetFileNameWithoutExtension(path), ExecutablePath = path, LaunchExecutablePath = path, WorkingDirectory = Path.GetDirectoryName(path) ?? "" };
    private static Task<string> FingerprintAsync(string path) => BuildFingerprint.ComputeAsync(path);
    private async Task RefreshProcessesAsync()
    {
        if (refreshing || closing) return;
        refreshing = true;
        try
        {
            string RecognizedState(IReadOnlyList<ProcessEntry> entries) => string.Join(';', library.Profiles.Select(profile => profile.Id + ":" + string.Join(',', entries.Where(p => ProcessCatalog.Matches(profile, p)).Select(p => p.ProcessId + ":" + p.StartTimeUtcTicks))));
            var previous = RecognizedState(processes);
            processes = await Task.Run(ProcessCatalog.Read);
            if (previous != RecognizedState(processes)) RenderLibrary();
            if (selectedProfile is not null) UpdateProfileRunning();
            UpdateTargetLabels();
        }
        catch (Exception ex) { Notify(ex.Message); }
        finally { refreshing = false; }
    }
    private void ShowPage(int index)
    {
        Pages.SelectedIndex = index;
        foreach (var button in new[] { LibraryNav, WorkshopNav, DebuggerNav }) { button.Background = Brushes.Transparent; button.Foreground = (Brush)FindResource("MutedBrush"); }
        var active = index < 2 ? LibraryNav : index == 2 ? WorkshopNav : DebuggerNav;
        active.Background = (Brush)FindResource("SelectionBrush"); active.Foreground = (Brush)FindResource("AccentBrush");
    }
    private void Library_Click(object sender, RoutedEventArgs e) => ShowPage(0);
    private void Workshop_Click(object sender, RoutedEventArgs e) { if (selectedProfile is null) { Notify("Select a project before editing controls or scripts."); ShowPage(0); return; } ShowPage(2); }
    private void Debugger_Click(object sender, RoutedEventArgs e) => ShowPage(3);
    private void LibrarySearch_Changed(object sender, TextChangedEventArgs e) { if (IsLoaded) RenderLibrary(); }
    private static SolidColorBrush Brush(string hex) => (SolidColorBrush)new BrushConverter().ConvertFromString(hex)!;
    private void RenderLibrary()
    {
        LibraryTiles.Children.Clear();
        var profiles = library.Profiles.Where(p => (!p.Archived || ShowArchived.IsChecked == true) && p.DisplayName.Contains(LibrarySearch.Text.Trim(), StringComparison.OrdinalIgnoreCase)).ToArray();
        LibraryEmpty.Visibility = profiles.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        LibraryEmpty.Text = string.IsNullOrWhiteSpace(LibrarySearch.Text)
            ? "Create a project for a game or app to start building."
            : "No matching projects. Try another search.";
        foreach (var profile in profiles)
        {
            var stack = new StackPanel { HorizontalAlignment = HorizontalAlignment.Stretch };
            var icon = ProcessCatalog.Icon(string.IsNullOrWhiteSpace(profile.IconPath) ? profile.ExecutablePath : profile.IconPath);
            UIElement artwork = icon is not null ? new Image { Source = icon, Width = 56, Height = 56 } : new TextBlock { Text = string.IsNullOrWhiteSpace(profile.DisplayName) ? "?" : profile.DisplayName[..1].ToUpperInvariant(), FontSize = 30, Foreground = (Brush)FindResource("AccentBrush"), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            stack.Children.Add(new Border { Width = 72, Height = 72, Child = artwork, Margin = new Thickness(0, 0, 0, 18) });
            stack.Children.Add(new TextBlock { Text = profile.DisplayName, FontWeight = FontWeights.SemiBold, FontSize = 16, TextAlignment = TextAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = profile.DisplayName });
            bool running = processes.Any(p => ProcessCatalog.Matches(profile, p));
            stack.Children.Add(new TextBlock { Text = profile.Archived ? "Archived" : running ? "● Running" : $"{profile.Controls.Count} controls", Foreground = (Brush)FindResource(running && !profile.Archived ? "SuccessBrush" : "MutedBrush"), FontSize = 12, TextAlignment = TextAlignment.Center, Margin = new Thickness(0, 7, 0, 0) });
            var tile = new Button { MinHeight = 208, HorizontalContentAlignment = HorizontalAlignment.Stretch, Padding = new Thickness(24), Margin = new Thickness(0, 0, 12, 12), Content = stack, ToolTip = profile.ExecutablePath, Style = (Style)FindResource("IconTile") };
            System.Windows.Automation.AutomationProperties.SetName(tile, profile.DisplayName);
            tile.Click += async (_, _) => await Run(() => SelectProfileAsync(profile));
            LibraryTiles.Children.Add(tile);
        }
    }
    private async Task SelectProfileAsync(GameProfile profile)
    {
        if (editorBusy || closing) return;
        SetEditorBusy(true);
        try
        {
            bool changed = selectedProfile?.Id != profile.Id;
            if (changed && !await ConfirmPendingEditorAsync()) return;
            if (changed)
            {
                await session.DetachAsync(); ResetControlStates(); hotkeys?.Clear(); ClearScanResults();
                await SwitchDebuggerProjectAsync(profile);
            }
            selectedProfile = library.Profiles.FirstOrDefault(p => p.Id == profile.Id) ?? profile;
            currentFingerprint = File.Exists(selectedProfile.ExecutablePath) ? await FingerprintAsync(selectedProfile.ExecutablePath) : null;
            ProfileTitle.Text = selectedProfile.DisplayName; ProfilePath.Text = selectedProfile.ExecutablePath; SidebarProfile.Text = selectedProfile.DisplayName;
            ArchiveProjectButton.Content = selectedProfile.Archived ? "Restore project" : "Archive project";
            ProfileIcon.Source = ProcessCatalog.Icon(string.IsNullOrWhiteSpace(selectedProfile.IconPath) ? selectedProfile.ExecutablePath : selectedProfile.IconPath);
            if (changed) { RefreshControlList(); ResetControlEditor(); await RecoverControlDraftAsync(selectedProfile); }
            UpdateProfileRunning(); RenderControls(); RegisterHotkeys(); ShowPage(1);
            await RefreshPublicationStatusAsync(selectedProfile);
        }
        finally { SetEditorBusy(false); }
    }
    public async Task OpenProjectRequestAsync(Guid? id)
    {
        await libraryReady.Task;
        while (editorBusy && !closing) await Task.Delay(50);
        if (closing) return;
        if (id is null) { Activate(); return; }
        var profile = library.Profiles.FirstOrDefault(p => p.Id == id);
        if (profile is null) { Notify("The requested project is not in this library."); return; }
        await Run(() => SelectProfileAsync(profile));
    }
    private void FindArmaData_Click(object sender, RoutedEventArgs e)
    {
        if (selectedProfile is { } profile)
            new EnfusionDataWindow(profile.ExecutablePath) { Owner = this }.ShowDialog();
    }
    private void UpdateProfileRunning()
    {
        if (selectedProfile is null) return;
        ArmaProjectSearch.Visibility = ArmaControlSearch.Visibility = ArmaScriptSearch.Visibility =
            string.Equals(System.IO.Path.GetFileName(selectedProfile.ExecutablePath), EnfusionNativeBuild.Module, StringComparison.OrdinalIgnoreCase)
                ? Visibility.Visible : Visibility.Collapsed;
        int count = processes.Count(p => ProcessCatalog.Matches(selectedProfile, p));
        ProfileRunning.Text = count == 0 ? "Not running" : count == 1 ? "● Running · ready to attach" : $"● {count} running instances · choose one to attach";
        ProfileBuild.Text = currentFingerprint is null ? "Executable not found. Open project settings to choose its new location." : selectedProfile.ExpectedSha256 == currentFingerprint ? "Saved build recognized. Activate controls here to test them before publishing." : selectedProfile.ExpectedSha256 is { Length: 64 } && selectedProfile.Controls.Any(TrainerCompatibility.CanRevalidate)
            ? "Game build changed. Eligible generated actions check their named fields or signatures and values on activation; other controls require review and build acceptance."
            : "This build has changed or has not been accepted. Validate your address recipes before accepting the current build.";
    }
    private void UpdateTargetLabels()
    {
        var target = session.Target;
        TargetLabel.Text = target is null ? session.DebugState.ProcessId is int pid ? $"Debugging PID {pid}" : "No process attached" : $"{target.Name} · PID {target.ProcessId}";
        TargetDetail.Text = target is null ? "Choose a project or attach a process" : $"{target.Architecture} · {session.DebugState.Status} · {(session.MemoryState?.Attached == true ? "Memory attached" : "Memory detached")}";
        UpdateDebugButtons();
    }
    private async void AddGame_Click(object sender, RoutedEventArgs e) => await Run(async () =>
    {
        var dialog = new OpenFileDialog { Title = "Choose the game or app for this project", Filter = "Applications (*.exe)|*.exe|All files|*.*" };
        if (dialog.ShowDialog(this) != true) return;
        await AddProfileAsync(dialog.FileName);
    });
    private async void AddProcess_Click(object sender, RoutedEventArgs e) => await Run(async () =>
    {
        await RefreshProcessesAsync(); var process = Dialogs.PickProcess(this, processes);
        if (process is not null) await AddProfileAsync(process.ExecutablePath);
    });
    private async Task AddProfileAsync(string path)
    {
        if (!await PrepareProjectActionAsync()) return;
        var existing = library.Profiles.FirstOrDefault(x => string.Equals(x.ExecutablePath, path, StringComparison.OrdinalIgnoreCase));
        if (existing is not null) { await SelectProfileAsync(existing); return; }
        var profile = CreateProfile(path);
        if (!Dialogs.EditProfile(this, profile, store)) return;
        SetEditorBusy(true);
        try { profile.ExpectedSha256 = await FingerprintAsync(profile.ExecutablePath); await CommitProfileAsync(profile); RenderLibrary(); }
        finally { SetEditorBusy(false); }
        await SelectProfileAsync(profile);
    }
    private async void EditProfile_Click(object sender, RoutedEventArgs e) => await Run(async () =>
    {
        if (selectedProfile is null) return;
        if (!await PrepareProjectActionAsync()) return;
        var edited = Clone(selectedProfile);
        if (!Dialogs.EditProfile(this, edited, store)) return;
        await ApplyProfileEditsAsync(edited);
    });
    private async Task ApplyProfileEditsAsync(GameProfile edited)
    {
        var original = RequireProfile();
        if (edited.Id != original.Id) throw new InvalidOperationException("The edited project is no longer selected.");
        bool targetChanged = !string.Equals(Path.GetFullPath(original.ExecutablePath), Path.GetFullPath(edited.ExecutablePath), StringComparison.OrdinalIgnoreCase);
        SetEditorBusy(true);
        try
        {
            if (targetChanged)
            {
                // A project keeps its ID when its executable changes. Stop the old
                // target before saving the new path, including scripts and freezes.
                try { await session.DetachAsync(); }
                finally
                {
                    ResetControlStates(); hotkeys?.Clear(); ClearScanResults(); RenderControls();
                    debuggerProjectVersion++; debuggerWorkspaceWorker = null; ClearDebugInspection();
                    sourcePath = null; SourceEditor.Text = ""; SourceLabel.Text = "Open matching original source to set breakpoints."; SourceLabel.ToolTip = null;
                    ModuleGrid.ItemsSource = null; ShowSavedBreakpoints(); DebugStateLabel.Text = session.DebugState.Status;
                    UpdateTargetLabels();
                }
            }
            await CommitProfileAsync(edited); RenderLibrary();
        }
        finally { SetEditorBusy(false); }
        await SelectProfileAsync(edited);
    }
    private async Task<ProcessEntry?> ChooseTargetAsync()
    {
        await RefreshProcessesAsync();
        var matches = selectedProfile is null ? processes : processes.Where(p => ProcessCatalog.Matches(selectedProfile, p)).ToList();
        if (selectedProfile is not null && matches.Count == 1) return matches[0];
        if (selectedProfile is not null && matches.Count == 0) { Notify("This game is not running. Launch it first, or select another profile."); return null; }
        return Dialogs.PickProcess(this, matches);
    }
    private async void Attach_Click(object sender, RoutedEventArgs e) => await Run(async () =>
    {
        var process = await ChooseTargetAsync(); if (process is null) return;
        if (selectedProfile is null) { await AddProfileAsync(process.ExecutablePath); if (selectedProfile is null) return; }
        currentFingerprint = await FingerprintAsync(selectedProfile.ExecutablePath); UpdateProfileRunning();
        await session.AttachMemoryAsync(process); ResetControlStates(); ClearScanResults(); await RefreshScanModulesAsync(); RenderControls(); RegisterHotkeys(); Notify($"Attached to {process.Name}. Trainer controls are off.");
    });
    private async void Launch_Click(object sender, RoutedEventArgs e) => await Run(async () =>
    {
        var profile = RequireProfile();
        Process.Start(await AdapterLaunch.CreateStartInfoAsync(profile));
        Notify("Launched. Attach when the game is ready.");
    });
    private async void Detach_Click(object sender, RoutedEventArgs e) => await Run(async () => { await session.DetachAsync(); ResetControlStates(); ClearScanResults(); hotkeys?.Clear(); RenderControls(); Notify("Detached. All trainer controls stopped."); });
    private GameProfile RequireProfile() => selectedProfile ?? throw new InvalidOperationException("Select or create a project first.");
    private bool ProfileAttached => selectedProfile is not null && session.Target is not null && ProcessCatalog.Matches(selectedProfile, session.Target) && session.MemoryState?.Attached == true;
    private void Activity_Click(object sender, RoutedEventArgs e)
    {
        var text = new TextBox { Text = log.ToString(), IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Margin = new Thickness(16), FontFamily = new FontFamily("Consolas"), FontSize = 12 };
        var window = new Window { Title = "Trainer Maker · Activity", Owner = this, Width = 850, Height = 480, Content = text, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        activityBox = text; window.Closed += (_, _) => activityBox = null; window.Show();
    }
    private async void OnWorkerEvent(string name, JsonElement data)
    {
        try
        {
            switch (name)
            {
                case "scan.progress":
                    var progress = data.Deserialize<ScanProgress>(JsonDefaults.Options)!;
                    if (activeScanId is not null && progress.ScanId != activeScanId) break;
                    ScanProgressLabel.Text = $"{progress.State} · {progress.ResultCount:N0} results · {progress.BytesScanned / 1048576d:N1} MB{(progress.Truncated ? " · Result cap reached. Restrict the module/address range or raise the limit, then run a new first scan; refining cannot recover excluded addresses." : "")}";
                    if (progress.Error is not null) Notify(progress.Error);
                    if (!string.Equals(progress.State, "Running", StringComparison.OrdinalIgnoreCase)) await RefreshResultsAsync();
                    break;
                case "control.state":
                    var control = data.Deserialize<ControlState>(JsonDefaults.Options)!;
                    // Numeric control.disable acknowledgments do not describe an
                    // On/Off script's effects. Only its matching script completion does.
                    if (selectedProfile?.Controls.Any(item => item.Id == control.ControlId && item.Kind == ControlKind.ScriptToggle) == true) break;
                    if (control.Revision > 0 && controlStates.TryGetValue(control.ControlId, out var currentControl) && currentControl.Revision > control.Revision) break;
                    control = MergeNumericControlState(control);
                    if (controlStatusLabels.TryGetValue(control.ControlId, out var label)) label.Text = control.Error ?? (control.Enabled ? "● Active" : "Off") + (control.Value is not null ? " · " + control.Value : "");
                    if (control.Error is not null) Notify(control.Error);
                    break;
                case "script.log":
                    ScriptOutput.AppendText(data.Deserialize<ScriptLog>(JsonDefaults.Options)!.Message + Environment.NewLine); if (ScriptOutput.Text.Length > 100000) ScriptOutput.Text = ScriptOutput.Text[^80000..]; ScriptOutput.ScrollToEnd(); break;
                case "script.state":
                    var script = data.Deserialize<ScriptStatus>(JsonDefaults.Options)!; ScriptStateLabel.Text = script.State + (script.Error is null ? "" : ": " + script.Error); CompleteMakerToggle(script); break;
                case "session.exited":
                    ResetControlStates(); ClearScanResults(); hotkeys?.Clear(); RenderControls(); Notify("Target exited. Addresses and active controls were cleared."); break;
                case "debug.state": await UpdateDebugStateAsync(data.Deserialize<DebugState>(JsonDefaults.Options)!); break;
                case "debug.breakpoint":
                    var breakpoint = data.Deserialize<DebugBreakpoint>(JsonDefaults.Options)!; UpsertBreakpoint(breakpoint); break;
                case "worker.disconnected": ResetControlStates(); ClearScanResults(); hotkeys?.Clear(); RenderControls(); if (data.ValueKind == JsonValueKind.String && data.GetString() == "debug") { ClearDebugInspection(); UpdateDebugButtons(); } break;
                default: Notify(name + ": " + data.ToString()); break;
            }
            UpdateTargetLabels();
        }
        catch (Exception ex) { Notify(ex.GetBaseException().Message); }
    }
}
