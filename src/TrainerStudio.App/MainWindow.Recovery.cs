using System.IO;
using System.Windows;
using TrainerStudio.App.Services;

namespace TrainerStudio.App;

public partial class MainWindow
{
    internal Func<string, ManagedDiscoveryOptions?, CancellationToken, Task<ManagedGameCatalog>> RecoveryDiscover { get; set; } =
        (path, options, cancellation) => ManagedGameDiscovery.DiscoverAsync(path, cancellation, options);
    internal Func<ManagedGameCatalog, string, RecoveryHelperSelection?>? RecoveryDialog { get; set; }

    private async void RecoverAssembly_Click(object sender, RoutedEventArgs e) => await Run(OpenAssemblyRecoveryAsync);

    private async Task OpenAssemblyRecoveryAsync()
    {
        if (editorBusy || closing) return;
        var profile = RequireProfile(); Guid owner = profile.Id;
        if (editorProfileId is { } editorOwner && editorOwner != owner)
            throw new InvalidOperationException("The open editor belongs to another project. Reopen the intended project before recovering its code.");
        RecoveryHelperSelection? selected;
        SetEditorBusy(true);
        try
        {
            // Browsing reconstructed source does not replace or save the open
            // control draft. Only the later helper action enters that workflow.
            ManagedGameCatalog catalog;
            try { catalog = await RecoveryDiscover(profile.ExecutablePath, null, CancellationToken.None); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            { catalog = new([], [], [], ["The game's assembly inventory is unavailable: " + error.GetBaseException().Message + " Open a local .NET assembly to browse its recovered code."], false); }
            if (selectedProfile?.Id != owner) throw new InvalidOperationException("The selected project changed while discovering assemblies. Open recovery again.");
            if (RecoveryDialog is not null) selected = RecoveryDialog(catalog, profile.DisplayName);
            else
            {
                var browser = new ManagedAssemblyRecoveryWindow(profile.DisplayName, catalog.Assemblies, catalog.Warnings) { Owner = this };
                browser.ShowDialog(); selected = browser.HelperSelection;
            }
        }
        finally { SetEditorBusy(false); }
        if (selected is not null) await CreateHelperFromRecoveredTypeAsync(owner, selected);
    }

    private async Task CreateHelperFromRecoveredTypeAsync(Guid owner, RecoveryHelperSelection selected)
    {
        if (selectedProfile?.Id != owner) throw new InvalidOperationException("The selected project changed. Recover the type in its intended game project.");
        var profile = RequireProfile();
        SetEditorBusy(true);
        ManagedGameCatalog focused;
        try
        {
            var gameCatalog = await RecoveryDiscover(profile.ExecutablePath, null, CancellationToken.None);
            var module = await RecoveryHelperBinding.ResolveAsync(selected.Assembly, selected.Type, gameCatalog);
            focused = await RecoveryDiscover(profile.ExecutablePath,
                new ManagedDiscoveryOptions { TargetTypeFilter = selected.Type.FullName, TargetModuleFilter = module.Module }, CancellationToken.None);
            // Recheck both files after discovery; a changed assembly must never
            // hand old field identities to the helper generator.
            await RecoveryHelperBinding.ResolveAsync(selected.Assembly, selected.Type, focused);
            if (selectedProfile?.Id != owner || !string.Equals(selectedProfile.ExecutablePath, profile.ExecutablePath, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("The project changed while finding helper fields. Open recovery again.");
            if (focused.Candidates.Count == 0 && focused.Collections.Count == 0)
                focused = focused with { Warnings = new[] { "No reachable numeric, Boolean, enum, or collection fields were found for this selected type. Recovered code does not identify a live object automatically; choose another type or inspect its static roots." }.Concat(focused.Warnings).ToArray() };
        }
        finally { SetEditorBusy(false); }
        await CreateHelperCoreAsync(true, focused, async () =>
        {
            if (selectedProfile?.Id != owner || !string.Equals(selectedProfile.ExecutablePath, profile.ExecutablePath, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("The helper's selected game changed. Recover the intended module again.");
            await RecoveryHelperBinding.ResolveAsync(selected.Assembly, selected.Type, focused);
        });
    }
}
