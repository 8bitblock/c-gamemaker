using System.Windows;
using System.Windows.Controls;
using TrainerStudio.Core;

namespace TrainerStudio.App;

public partial class MainWindow
{
    private async void FindPointerPaths_Click(object sender, RoutedEventArgs e) => await Run(async () =>
    {
        if (ScanGrid.SelectedItem is not ScanRow row) throw new InvalidOperationException("Select a scan result first.");
        if (!ProfileAttached || row.SessionId != session.MemoryState?.SessionId) throw new InvalidOperationException("Attach this project and select a result from its current scan.");
        if (!await PrepareProjectActionAsync()) return;
        // Final resolve/read calls must finish before another control can be edited.
        SetEditorBusy(true);
        try
        {
            var profileId = RequireProfile().Id; var worker = session.RequireTrainer();
            bool Current() => selectedProfile?.Id == profileId && session.MemoryState?.SessionId == row.SessionId && ReferenceEquals(worker, session.Trainer) && ProfileAttached;
            var window = new PointerPathWindow(worker, row.SessionId, row.Address, Clone(RequireProfile().PointerCandidates), Current,
                async recipes =>
                {
                    if (!Current()) throw new InvalidOperationException("The attachment changed. Search again.");
                    var profile = Clone(RequireProfile()); profile.PointerCandidates = recipes.Select(Clone).ToList(); await CommitProfileAsync(profile);
                }) { Owner = this };
            window.ShowDialog();
            if (window.SelectedRecipe is not { } recipe) return;
            if (!Current()) throw new InvalidOperationException("The attachment changed. Recheck the candidate against a fresh scan result.");
            var resolved = await worker.InvokeAsync<ResolvedAddress>("memory.resolve", new ResolveRequest(recipe));
            if (resolved.Address != window.TargetAddress || resolved.SessionId != row.SessionId) throw new InvalidOperationException("The candidate no longer reaches the selected value. Rescan it before use.");
            var read = await worker.InvokeAsync<MemoryValue>("memory.read", new MemoryReadRequest(resolved.Address, row.ValueKind, row.SessionId));
            if (!Current()) throw new InvalidOperationException("The attachment changed during the final read.");
            ResetControlEditor(new TrainerControl { Name = "Value " + (RequireProfile().Controls.Count + 1), ValueKind = row.ValueKind, Value = read.Value, Recipe = Clone(recipe) });
            editorBaseline = ""; EditorChanged(); ((TabControl)ScriptTab.Parent).SelectedIndex = 1;
            Notify("Created a control draft from a matching path. Test it in-game and after restart, then use Helper builder to name and generate its methods.");
        }
        finally { SetEditorBusy(false); }
    });
}
