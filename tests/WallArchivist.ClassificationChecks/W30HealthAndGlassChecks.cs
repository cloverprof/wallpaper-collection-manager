using System.Text;
using WallArchivist.Classification;
using WallArchivist.Services;

namespace WallArchivist.ClassificationChecks;

internal static class W30HealthAndGlassChecks
{
    public static void Run(Action<bool, string> check)
    {
        CheckParallelHealthScannerAndProgress(check);
        CheckHealthScanLifecycleAndDarkGlassGuards(check);
        Console.WriteLine("W30 parallel health scanner & dark-glass readability checks passed.");
    }

    private sealed class SyncProgressCollector : IProgress<LibraryHealthScanProgress>
    {
        private readonly object _gate = new();
        public List<LibraryHealthScanProgress> Reports { get; } = [];
        public void Report(LibraryHealthScanProgress value)
        {
            lock (_gate) Reports.Add(value);
        }
    }

    private static void CheckParallelHealthScannerAndProgress(Action<bool, string> check)
    {
        var tempRoot = Directory.CreateTempSubdirectory("wallarchivist-w30-health-");
        try
        {
            var wsRoot = tempRoot.CreateSubdirectory("workshop");
            var profileDir = tempRoot.CreateSubdirectory("profile");

            // 1. Valid BOM-prefixed project.json with nested asset subdirectory (exercises MeasureWallpaperBytesFast)
            var validDir = wsRoot.CreateSubdirectory("100001");
            string validProj = Path.Combine(validDir.FullName, "project.json");
            byte[] bomJson = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes("""{"title":"Valid BOM","type":"scene"}""")).ToArray();
            File.WriteAllBytes(validProj, bomJson);
            string previewPath = Path.Combine(validDir.FullName, "preview.jpg");
            File.WriteAllBytes(previewPath, new byte[1200]);
            var nestedDir = validDir.CreateSubdirectory("materials");
            File.WriteAllBytes(Path.Combine(nestedDir.FullName, "tex.bin"), new byte[4096]);
            long expectedValidBytes = bomJson.Length + 1200 + 4096;

            // 2. Missing project.json
            wsRoot.CreateSubdirectory("100002");

            // 3. Empty 0-byte project.json
            var emptyDir = wsRoot.CreateSubdirectory("100003");
            File.WriteAllBytes(Path.Combine(emptyDir.FullName, "project.json"), []);

            // 4. Non-object root JSON array
            var arrayDir = wsRoot.CreateSubdirectory("100004");
            File.WriteAllText(Path.Combine(arrayDir.FullName, "project.json"), "[1, 2, 3]");

            // 5. Corrupt truncated JSON
            var corruptDir = wsRoot.CreateSubdirectory("100005");
            File.WriteAllText(Path.Combine(corruptDir.FullName, "project.json"), "{\"title\":");

            // 6. Parallel batch of 30 additional valid folders
            var loaded = new List<WallpaperInfo>
            {
                new()
                {
                    WorkshopId = "100001",
                    Title = "Valid BOM",
                    WallpaperType = "scene",
                    ProjectJsonPath = validProj,
                    PreviewPath = previewPath,
                    CachedDiskBytes = 0
                }
            };

            long expectedTotalBytes = expectedValidBytes;
            for (int i = 0; i < 30; i++)
            {
                string id = (200000 + i).ToString();
                var d = wsRoot.CreateSubdirectory(id);
                string pj = Path.Combine(d.FullName, "project.json");
                byte[] pjBytes = Encoding.UTF8.GetBytes($$"""{"title":"Batch {{i}}","type":"video"}""");
                File.WriteAllBytes(pj, pjBytes);
                string pv = Path.Combine(d.FullName, "preview.jpg");
                File.WriteAllBytes(pv, new byte[256]);
                expectedTotalBytes += pjBytes.Length + 256;
                loaded.Add(new WallpaperInfo
                {
                    WorkshopId = id,
                    Title = $"Batch {i}",
                    WallpaperType = "video",
                    ProjectJsonPath = pj,
                    PreviewPath = i == 0 ? Path.Combine(d.FullName, "missing-preview.jpg") : pv,
                    CachedDiskBytes = 0
                });
            }

            var collector = new SyncProgressCollector();
            var report = LibraryHealthScanner.Scan(
                loaded,
                [wsRoot.FullName],
                profileDir.FullName,
                new Dictionary<string, WallpaperTagOverrides>(),
                new Dictionary<string, long>(),
                wallpaperEngineExe: null,
                cancellation: CancellationToken.None,
                progress: collector);

            check(report.TotalWallpapers == 31 && report.WorkshopRootCount == 1,
                $"W30 Health: Parallel scan counts all 31 wallpapers & 1 root (got {report.TotalWallpapers}, {report.WorkshopRootCount})");
            check(report.CorruptProjects.Length == 4,
                $"W30 Health: Parallel Utf8JsonReader detects all 4 corrupt/missing/empty/non-object folders & accepts BOM JSON (got {report.CorruptProjects.Length})");
            check(report.MissingPreviews.Length == 1,
                $"W30 Health: Parallel preview check detects missing preview accurately (got {report.MissingPreviews.Length})");
            check(report.TotalLibraryBytes == expectedTotalBytes,
                $"W30 Health: Fast FileSystemEnumerable disk measurement matches exact recursive byte sum ({report.TotalLibraryBytes} == {expectedTotalBytes})");

            int expectedTotalSteps = 35 + 31; // 35 dirs + 31 loaded wallpapers
            bool progressValid = collector.Reports.Count >= 2
                && collector.Reports[0].Total == expectedTotalSteps
                && collector.Reports[^1].Completed == expectedTotalSteps
                && collector.Reports[^1].Total == expectedTotalSteps;
            bool monotonic = true;
            for (int i = 1; i < collector.Reports.Count; i++)
            {
                if (collector.Reports[i].Completed < collector.Reports[i - 1].Completed)
                {
                    monotonic = false;
                    break;
                }
            }
            check(progressValid && monotonic,
                $"W30 Health: Progress reports monotonically reach {expectedTotalSteps}/{expectedTotalSteps} (count={collector.Reports.Count})");
        }
        finally
        {
            try { tempRoot.Delete(recursive: true); } catch { }
        }
    }

    private static void CheckHealthScanLifecycleAndDarkGlassGuards(Action<bool, string> check)
    {
        string? repoRoot = FindRepoRoot();
        check(repoRoot is not null, "W30: Located repository root for static lifecycle & dark-glass guards");
        if (repoRoot is null) return;

        string usageCs = File.ReadAllText(Path.Combine(repoRoot, "WallArchivist", "Views", "UsageStatsWindow.cs"));
        check(usageCs.Contains("if (_activeTab != UsageStatsTab.Health)", StringComparison.Ordinal)
            && usageCs.Contains("_statusBarGlazeBrush", StringComparison.Ordinal)
            && usageCs.Contains("0x34", StringComparison.Ordinal),
            "W30 UsageStats: RenderActiveTab guards CancelHealthScan on Health tab and applies 0x34 dark-glass footer glaze");

        string usageHealthCs = File.ReadAllText(Path.Combine(repoRoot, "WallArchivist", "Views", "UsageStatsWindow.Health.cs"));
        check(usageHealthCs.Contains("_healthScanning = false;", StringComparison.Ordinal)
            && usageHealthCs.Contains("LibraryHealthScanProgress", StringComparison.Ordinal)
            && usageHealthCs.Contains("正在只读扫描壁纸库与本地配置 ({p.Completed:N0} / {p.Total:N0})…", StringComparison.Ordinal),
            "W30 UsageStats.Health: CancelHealthScan resets scanning flag and wires live progress text");

        string wsCs = File.ReadAllText(Path.Combine(repoRoot, "WallArchivist", "Views", "WorkshopBrowserWindow.xaml.cs"));
        string wsFiltersCs = File.ReadAllText(Path.Combine(repoRoot, "WallArchivist", "Views", "WorkshopBrowserWindow.Filters.cs"));
        check(wsCs.Contains("_localFilterBadgeBgBrush", StringComparison.Ordinal)
            && wsCs.Contains("0x3C", StringComparison.Ordinal)
            && wsFiltersCs.Contains("_localFilterBadgeBgBrush", StringComparison.Ordinal)
            && wsFiltersCs.Contains("_localFilterBadgeFgBrush", StringComparison.Ordinal),
            "W30 Workshop: Local filter badge uses 0x3C dark-glass glaze + high-contrast foreground in dark live-glass");

        string deckXaml = File.ReadAllText(Path.Combine(repoRoot, "WallArchivist", "Views", "RandomPickDeckWindow.xaml"));
        string deckCs = File.ReadAllText(Path.Combine(repoRoot, "WallArchivist", "Views", "RandomPickDeckWindow.xaml.cs"));
        check(deckXaml.Contains("x:Name=\"FooterStatusBar\"", StringComparison.Ordinal)
            && deckCs.Contains("_footerGlazeBrush", StringComparison.Ordinal)
            && deckCs.Contains("0x32", StringComparison.Ordinal),
            "W30 RandomPickDeck: Bottom footer strip applies 0x32 dark-glass glaze in dark live-glass");
    }

    private static string? FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "WallArchivist", "WallArchivist.csproj")))
                return dir.FullName;
            dir = dir.Parent;
        }
        return null;
    }
}
