using System.Windows;
using TrainerStudio.App.Services;
using TrainerStudio.Core;

namespace TrainerStudio.App;

public partial class MainWindow
{
    private Guid? scanModuleSession, activeScanId;
    private sealed record ScanModuleChoice(string Name, MemoryModule? Module);
    private void ResetScanModules()
    {
        scanModuleSession = null; activeScanId = null;
        ScanModule.ItemsSource = new[] { new ScanModuleChoice("All memory", null) }; ScanModule.SelectedIndex = 0;
    }
    private async void RefreshScanModules_Click(object sender, RoutedEventArgs e) => await Run(RefreshScanModulesAsync);
    private async Task RefreshScanModulesAsync()
    {
        var worker = session.RequireTrainer();
        var modules = await worker.InvokeAsync<MemoryModules>("memory.modules");
        if (session.MemoryState?.SessionId != modules.SessionId) return;
        scanModuleSession = modules.SessionId;
        ScanModule.ItemsSource = new[] { new ScanModuleChoice("All memory", null) }
            .Concat(modules.Items.OrderBy(m => m.Name).Select(m => new ScanModuleChoice(m.Name, m))).ToArray();
        ScanModule.SelectedIndex = 0;
    }
    private ScanRequest ReadScanOptions()
    {
        var module = (ScanModule.SelectedItem as ScanModuleChoice)?.Module;
        if (module is not null && scanModuleSession != session.MemoryState?.SessionId) throw new InvalidOperationException("The module list belongs to an earlier process. Refresh modules.");
        return ScanOptions.Create((ValueKind)ScanType.SelectedItem, (ScanComparison)ScanComparisonBox.SelectedItem, ScanValue.Text,
            ScanStartAddress.Text, ScanEndAddress.Text, ScanResultLimit.Text, AlignedScan.IsChecked == true, WritableScan.IsChecked == true, module);
    }
}
