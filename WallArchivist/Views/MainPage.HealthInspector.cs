using System.IO;
using System.Threading;
using System.Threading.Tasks;
using WallArchivist.Classification;
using WallArchivist.Services;

namespace WallArchivist.Views;

public sealed partial class MainPage
{
    private void LibraryHealth_Click(object sender, RoutedEventArgs e)
    {
        if (_batchOperationRunning || _editingClassification || ViewModel.IsLoading) return;
        OpenUsageStatsWindow(UsageStatsTab.Health);
    }

    private Task<LibraryHealthReport> ScanLibraryHealthReportAsync(
        IProgress<LibraryHealthScanProgress>? progress,
        CancellationToken cancellationToken)
    {
        var wallpapers = ViewModel.WallpaperSetLibrary.ToArray();
        var steam = App.Current.Services.GetService(typeof(ISteamLibraryService)) as ISteamLibraryService;
        string? engineExe = WallpaperEngineExecutable();
        var manualOverrides = ViewModel.ManualOverridesSnapshot();
        var diskSizes = ViewModel.DiskSizesSnapshot();

        return Task.Run(() =>
        {
            var roots = (steam?.GetAllSteamLibraryPaths() ?? [])
                .Select(lib => Path.Combine(lib, "steamapps", "workshop", "content", "431960"))
                .Where(Directory.Exists)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            return LibraryHealthScanner.Scan(
                wallpapers, roots, LocalDataPaths.ProfileDirectory,
                manualOverrides, diskSizes, engineExe, cancellationToken, progress);
        }, cancellationToken);
    }

    private static string HealthTypeLabel(string type) => UsageStatsWindow.HealthTypeLabel(type);
}
