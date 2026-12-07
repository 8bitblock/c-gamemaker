using System.IO;
using System.Windows;
using System.Windows.Controls;
using TrainerStudio.App.Services;

namespace TrainerStudio.App;

public partial class MainWindow
{
    internal Func<NativeRecoveryWindow, bool?>? NativeRecoveryDialog { get; set; }
    internal Func<NativeDraftSelection, string, Task>? VerifyNativeDraft { get; set; }
    private async void NativeRecovery_Click(object sender, RoutedEventArgs e) => await Run(OpenNativeRecoveryAsync);

    private async Task OpenNativeRecoveryAsync()
    {
        if (editorBusy || closing) return;
        var profile = RequireProfile(); Guid owner = profile.Id;
        if (editorProfileId is { } editorOwner && editorOwner != owner) throw new InvalidOperationException("Reopen the intended project before recovering its native code.");
        NativeDraftSelection? selected;
        SetEditorBusy(true);
        try
        {
            string il2cpp = Path.Combine(Path.GetDirectoryName(profile.ExecutablePath) ?? "", "GameAssembly.dll");
            var browser = new NativeRecoveryWindow(profile.DisplayName, File.Exists(il2cpp) ? il2cpp : profile.ExecutablePath) { Owner = IsLoaded ? this : null };
            if (NativeRecoveryDialog is { } dialog) dialog(browser); else browser.ShowDialog();
            selected = browser.DraftSelection;
        }
        finally { SetEditorBusy(false); }
        if (selected is not null) await ApplyNativeDraftAsync(owner, selected);
    }

    private async Task ApplyNativeDraftAsync(Guid owner, NativeDraftSelection selected)
    {
        if (selectedProfile?.Id != owner) throw new InvalidOperationException("The selected project changed. Create the native draft in its intended game project.");
        string executable = RequireProfile().ExecutablePath;
        async Task Verify()
        {
            if (selectedProfile?.Id != owner || !string.Equals(selectedProfile.ExecutablePath, executable, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("The selected game changed. Open native recovery again.");
            if (VerifyNativeDraft is { } verify) await verify(selected, executable);
            else
            {
                await NativeRecoveryBinding.ResolveAsync(executable, selected.Binary);
                await NativeRecoveryBinding.ValidateRecipeAsync(selected.Binary, selected.Control, selected.OpenHelper);
                if (selected.Metadata is { } metadata)
                {
                    if (!metadata.Catalog.BinarySha256.Equals(selected.Binary.Sha256, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException("The selected metadata belongs to a different native binary.");
                    await Il2CppRecovery.VerifyAsync(metadata);
                }
            }
            if (selectedProfile?.Id != owner || !string.Equals(selectedProfile.ExecutablePath, executable, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("The selected game changed during native module verification.");
        }
        SetEditorBusy(true);
        try { await Verify(); }
        finally { SetEditorBusy(false); }
        if (selected.OpenHelper) { await OpenHelperBuilderAsync(selected.Control, Verify); return; }
        if (!await PrepareProjectActionAsync()) return;
        SetEditorBusy(true);
        try
        {
            await Verify();
            var draft = Clone(selected.Control); draft.Id = Guid.NewGuid(); draft.Hotkey = ""; draft.UpdateCompatibility = null;
            ResetControlEditor(draft); editorBaseline = ""; EditorChanged(); await TryFlushControlDraftAsync();
            ShowPage(2); ((TabControl)ScriptTab.Parent).SelectedIndex = 1;
            Notify("Created a memory control draft from your explicit address recipe. No process was read or changed. Save and verify the target separately before activation.");
        }
        finally { SetEditorBusy(false); }
    }
}
