using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using TrainerStudio.App.Services;
using TrainerStudio.Core;

namespace TrainerStudio.App;

public partial class MainWindow
{
    private async void ReadinessReport_Click(object sender, RoutedEventArgs e) => await Run(() => ShowPublicationReportAsync(false));
    private async Task ShowPublicationReportAsync(bool validateImmediately)
    {
        var profile = Clone(RequireProfile());
        PublishedTrainerSnapshot? snapshot = null;
        try { snapshot = await publishedTrainers.LoadAsync(profile.Id); }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { }
        string? fingerprint = File.Exists(profile.ExecutablePath) ? await FingerprintAsync(profile.ExecutablePath) : null;
        var report = PublicationReadiness.Assess(profile, snapshot, fingerprint);
        var rows = new ObservableCollection<PublicationReadinessRow>(report.Controls);
        var window = new Window { Title = "Publication readiness · " + profile.DisplayName, Owner = this, Width = 1000, Height = 590, MinWidth = 760, MinHeight = 420, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        var dock = new DockPanel { Margin = new Thickness(24) };
        var header = new StackPanel(); DockPanel.SetDock(header, Dock.Top);
        header.Children.Add(new TextBlock { Text = report.BuildStatus, FontSize = 18, TextWrapping = TextWrapping.Wrap });
        header.Children.Add(new TextBlock { Text = report.Changes, Margin = new Thickness(0, 8, 0, 8) });
        header.Children.Add(new TextBlock { Text = report.CanPublish ? "Saved snapshot is publishable. Resolution alone does not prove a recipe represents the intended value." : report.Blocker ?? "Accept the current game build before publishing.", TextWrapping = TextWrapping.Wrap });
        if (EditorDirty) header.Children.Add(new TextBlock { Text = "This report covers saved controls. Your editor has unsaved changes.", Foreground = (System.Windows.Media.Brush)FindResource("WarningBrush"), Margin = new Thickness(0, 8, 0, 0) });
        var status = new TextBlock { Text = "Validation reads addresses or compiles scripts; it does not activate controls.", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 12) }; header.Children.Add(status); dock.Children.Add(header);
        var validate = new Button { Content = "Validate against attached process", HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 12, 0, 0) }; DockPanel.SetDock(validate, Dock.Bottom); dock.Children.Add(validate);
        var grid = new DataGrid { ItemsSource = rows };
        foreach (var (label, field, width) in new[] { ("Control", "Name", 170d), ("Changes", "Change", 90d), ("Publication", "Readiness", 220d), ("Live validation", "Validation", 350d) })
            grid.Columns.Add(new DataGridTextColumn { Header = label, Binding = new Binding(field), Width = width });
        dock.Children.Add(grid); window.Content = dock;
        bool validating = false, windowClosed = false; window.Closed += (_, _) => windowClosed = true;
        async Task Validate()
        {
            if (validating || windowClosed) return;
            validating = true; validate.IsEnabled = false;
            try
            {
                if (selectedProfile?.Id != profile.Id || !ProfileAttached) throw new InvalidOperationException("Attach this project's process in Maker before validating.");
                var worker = session.RequireTrainer(); var identity = session.MemoryState!.SessionId;
                int failures = 0;
                foreach (var control in profile.Controls)
                {
                    if (windowClosed) break;
                    if (session.MemoryState?.SessionId != identity || !ReferenceEquals(worker, session.Trainer)) throw new InvalidOperationException("Process session changed. Reattach and validate again.");
                    string result;
                    try
                    {
                        if (control.Kind is ControlKind.Script or ControlKind.ScriptToggle)
                        {
                            var compile = await worker.InvokeAsync<ScriptCompileResult>("script.compile", new ScriptCompileRequest(control.Script, ProjectFileStore.CreateContext(profile)));
                            var off = control.Kind == ControlKind.ScriptToggle ? await worker.InvokeAsync<ScriptCompileResult>("script.compile", new ScriptCompileRequest(control.DisableScript, ProjectFileStore.CreateContext(profile))) : null;
                            bool success = compile.Success && (off?.Success ?? true);
                            result = success ? control.Kind == ControlKind.ScriptToggle ? "On and Off compile; no code executed" : "Compiles; no code executed" :
                                "Compile errors: " + string.Join("; ", compile.Diagnostics.Concat(off?.Diagnostics ?? []).Select(d => d.Message));
                            if (!success) failures++;
                        }
                        else
                        {
                            var resolved = await worker.InvokeAsync<ResolvedAddress>("memory.resolve", new ResolveRequest(control.Recipe));
                            if (resolved.SessionId != identity) throw new InvalidOperationException("Process session changed.");
                            var value = await worker.InvokeAsync<MemoryValue>("memory.read", new MemoryReadRequest(resolved.Address, control.ValueKind, resolved.SessionId));
                            result = $"0x{resolved.Address:X} = {value.Value}; verify intended value";
                        }
                    }
                    catch (Exception ex) { failures++; result = ex.GetBaseException().Message; }
                    if (session.MemoryState?.SessionId != identity) throw new InvalidOperationException("Process session ended; validation results no longer describe a live process.");
                    int index = rows.ToList().FindIndex(r => r.ControlId == control.Id);
                    if (index >= 0) rows[index] = rows[index] with { Validation = result };
                }
                status.Text = $"Validation finished: {profile.Controls.Count - failures} succeeded, {failures} failed. Scripts were not executed.";
            }
            catch (Exception ex) { status.Text = ex.GetBaseException().Message; }
            finally { validating = false; validate.IsEnabled = true; }
        }
        validate.Click += async (_, _) => await Validate();
        if (validateImmediately) window.Loaded += async (_, _) => await Validate();
        window.ShowDialog();
    }
}
