using WallArchivist.Classification;
using WallArchivist.Services;

namespace WallArchivist.ClassificationChecks;

internal static class W22FxAndVaultRoundTripChecks
{
    public static void Run(Action<bool, string> check)
    {
        CheckWallpaperFxStoreAmadeusAndRecovery(check);
        CheckWallpaperConfigStoreRoundTripAndRecovery(check);
        CheckPersonalDataVaultFullRoundTrip(check);
        CheckW22UiPolishGuards(check);
        Console.WriteLine("W22 Fx, ConfigStore & Vault round-trip checks passed.");
    }

    private static void CheckWallpaperFxStoreAmadeusAndRecovery(Action<bool, string> check)
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "wa-w22-fx-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            const string wpKey = @"D:\Steam\steamapps\workshop\content\431960\90001\project.json";
            var store = new WallpaperFxStore(tempDir);

            var amadeus = new WallpaperFxProfile
            {
                Enabled = true,
                Temperature = -12,
                ScanlineStrength = 64,
                ScanlineDensity = 2.5,
                ScanlineOrientation = ScanlineOrientation.Vertical,
                ScanlineColorHex = "#38BDF8",
                ScanlineFlicker = 42,
                ScanlineFlickerSpeed = 165
            };
            store.SetProfile(wpKey, amadeus);
            store.SaveCustomRecipe(new CustomFxRecipe
            {
                Id = "amadeus-v1",
                Name = "Amadeus Vertical Cyan",
                FxProfile = amadeus.CloneNormalized()
            });

            // Reload fresh from disk & verify all 4 Amadeus fields survive
            var reloaded = new WallpaperFxStore(tempDir);
            var loaded = reloaded.GetProfile(wpKey);
            check(loaded.Enabled
                && loaded.ScanlineOrientation == ScanlineOrientation.Vertical
                && string.Equals(loaded.ScanlineColorHex, "#38BDF8", StringComparison.OrdinalIgnoreCase)
                && Math.Abs(loaded.ScanlineFlicker - 42) < 0.01
                && Math.Abs(loaded.ScanlineFlickerSpeed - 165) < 0.01
                && loaded.HasAnimation,
                "W22 Fx: WallpaperFxStore round-trips all W3.7 Amadeus scanline fields & HasAnimation");

            // Second write populates wallpaper-fx.json.previous
            store.SetProfile(wpKey, new WallpaperFxProfile { Enabled = true, ScanlineStrength = 10 });
            string primary = Path.Combine(tempDir, WallpaperFxStore.FileName);
            string backup = primary + ".previous";
            check(File.Exists(backup), "W22 Fx: Second save creates wallpaper-fx.json.previous");

            // Corrupt primary (truncated JSON) -> recovers Amadeus vertical profile from .previous
            File.WriteAllText(primary, "{\"version\":1,\"profilesByWallpaper\":{\"broken");
            var recovered = new WallpaperFxStore(tempDir);
            var recProfile = recovered.GetProfile(wpKey);
            check(recProfile.ScanlineOrientation == ScanlineOrientation.Vertical
                && string.Equals(recProfile.ScanlineColorHex, "#38BDF8", StringComparison.OrdinalIgnoreCase)
                && Math.Abs(recProfile.ScanlineFlicker - 42) < 0.01,
                "W22 Fx: Truncated wallpaper-fx.json recovers Amadeus profile from .previous");

            // Double corruption -> degrades cleanly to default profile without throwing
            File.WriteAllBytes(primary, []);
            File.WriteAllText(backup, "{corrupt");
            var emptyFallback = new WallpaperFxStore(tempDir);
            check(emptyFallback.Count == 0 && !emptyFallback.GetProfile(wpKey).Enabled,
                "W22 Fx: Double corruption degrades cleanly to default profile");
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static void CheckWallpaperConfigStoreRoundTripAndRecovery(Action<bool, string> check)
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "wa-w22-wpconfig-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var store = new WallpaperConfigStore(tempDir);
            store.SavePreferences(new WallpaperConfigWindowPreferences
            {
                DisplayMode = WallpaperConfigDisplayMode.Sidebar,
                Opacity = 0.68,
                SidebarWidth = 396,
                AlwaysOnTop = false
            });

            var reloaded = new WallpaperConfigStore(tempDir);
            var prefs = reloaded.GetPreferences();
            check(prefs.DisplayMode == WallpaperConfigDisplayMode.Sidebar
                && Math.Abs(prefs.SurfaceOpacity - 0.68) < 0.001
                && prefs.SidebarWidth == 396
                && !prefs.AlwaysOnTop,
                "W22 ConfigStore: WallpaperConfigStore round-trips preferences cleanly");

            // Second write populates wallpaper-config.json.previous
            store.SavePreferences(new WallpaperConfigWindowPreferences
            {
                DisplayMode = WallpaperConfigDisplayMode.Floating,
                Opacity = 0.90,
                SidebarWidth = 360
            });
            string primary = Path.Combine(tempDir, "wallpaper-config.json");
            string backup = primary + ".previous";
            check(File.Exists(backup), "W22 ConfigStore: Second save creates wallpaper-config.json.previous");

            // Corrupt primary -> recovers Sidebar / 0.68 from .previous
            File.WriteAllText(primary, "{truncated");
            var recovered = new WallpaperConfigStore(tempDir).GetPreferences();
            check(recovered.DisplayMode == WallpaperConfigDisplayMode.Sidebar
                && Math.Abs(recovered.SurfaceOpacity - 0.68) < 0.001
                && recovered.SidebarWidth == 396,
                "W22 ConfigStore: Corrupted wallpaper-config.json recovers cleanly from .previous");

            // Double corruption -> safe defaults without throwing
            File.WriteAllBytes(primary, []);
            File.WriteAllBytes(backup, []);
            var fallback = new WallpaperConfigStore(tempDir).GetPreferences();
            check(fallback.DisplayMode == WallpaperConfigDisplayMode.Floating
                && Math.Abs(fallback.SurfaceOpacity - 0.78) < 0.001,
                "W22 ConfigStore: Double corruption falls back to safe default preferences");
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static void CheckPersonalDataVaultFullRoundTrip(Action<bool, string> check)
    {
        string root = Path.Combine(Path.GetTempPath(), "wa-w22-vault-" + Guid.NewGuid().ToString("N"));
        string srcProfile = Path.Combine(root, "src");
        string dstProfile = Path.Combine(root, "dst");
        string autoDir = Path.Combine(root, "auto");
        Directory.CreateDirectory(srcProfile);
        Directory.CreateDirectory(dstProfile);
        Directory.CreateDirectory(autoDir);
        try
        {
            const string wpKey = @"D:\Steam\steamapps\workshop\content\431960\77777\project.json";

            // Seed Amadeus FX + ConfigStore + WallpaperSets + forbidden local-only files in srcProfile
            var srcFx = new WallpaperFxStore(srcProfile);
            srcFx.SetProfile(wpKey, new WallpaperFxProfile
            {
                Enabled = true,
                ScanlineStrength = 55,
                ScanlineOrientation = ScanlineOrientation.Grid,
                ScanlineColorHex = "#F59E0B",
                ScanlineFlicker = 30,
                ScanlineFlickerSpeed = 140
            });
            var srcCfg = new WallpaperConfigStore(srcProfile);
            srcCfg.SavePreferences(new WallpaperConfigWindowPreferences
            {
                DisplayMode = WallpaperConfigDisplayMode.Sidebar,
                Opacity = 0.72,
                SidebarWidth = 384
            });
            var srcSets = new WallpaperSetStore(srcProfile);
            Guid folderId = srcSets.CreateFolder(null, "Vault Exported Set");
            srcSets.AddWallpapers(folderId, [new WallpaperSetItem("workshop:77777", "Amadeus Grid")]);

            // Machine-local secrets/paths that MUST NEVER be exported
            File.WriteAllText(Path.Combine(srcProfile, "bilibili-session.local.dat"), "secret-dpapi-blob");
            File.WriteAllText(Path.Combine(srcProfile, SteamLibraryService.CustomSteamPathsFileName), "[\"D:\\\\PortableSteam\"]");

            string zipPath = Path.Combine(root, "w22-migration" + PersonalDataVaultService.BackupExtension);
            using var vault = new PersonalDataVaultService(srcProfile, autoDir);
            var manifest = vault.ExportBackupPackage(srcProfile, zipPath, machineTag: "W22-TEST");
            var exportedPaths = manifest.Files
                .Select(f => f.RelativePath)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            check(File.Exists(zipPath)
                && exportedPaths.Contains(WallpaperFxStore.FileName)
                && exportedPaths.Contains("wallpaper-config.json")
                && exportedPaths.Contains(WallpaperSetStore.FileName)
                && !exportedPaths.Contains("bilibili-session.local.dat")
                && !exportedPaths.Contains(SteamLibraryService.CustomSteamPathsFileName),
                "W22 Vault: Export includes FX/Config/Sets and strictly excludes DPAPI session & machine-local Steam paths");

            var importResult = vault.ImportBackupPackage(zipPath, dstProfile, VaultImportMode.Replace);
            check(importResult.FilesWritten >= 3 && File.Exists(importResult.RollbackBackupPath),
                "W22 Vault: Import into clean temp profile writes curated files and creates rollback snapshot");

            var dstFx = new WallpaperFxStore(dstProfile).GetProfile(wpKey);
            var dstCfg = new WallpaperConfigStore(dstProfile).GetPreferences();
            var dstSets = new WallpaperSetStore(dstProfile);
            dstSets.Load();
            check(dstFx.Enabled
                && dstFx.ScanlineOrientation == ScanlineOrientation.Grid
                && string.Equals(dstFx.ScanlineColorHex, "#F59E0B", StringComparison.OrdinalIgnoreCase)
                && Math.Abs(dstFx.ScanlineFlicker - 30) < 0.01
                && dstCfg.DisplayMode == WallpaperConfigDisplayMode.Sidebar
                && dstCfg.SidebarWidth == 384
                && dstSets.Find(folderId)?.Wallpapers.Length == 1
                && !File.Exists(Path.Combine(dstProfile, "bilibili-session.local.dat"))
                && !File.Exists(Path.Combine(dstProfile, SteamLibraryService.CustomSteamPathsFileName)),
                "W22 Vault: Round-trip preserves Amadeus FX, ConfigStore & Sets while keeping secrets/local paths excluded");
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    private static void CheckW22UiPolishGuards(Action<bool, string> check)
    {
        string? repoRoot = FindRepoRoot();
        check(repoRoot is not null, "W22: Located repo root for UI polish guards");
        if (repoRoot is null) return;

        string viewsDir = Path.Combine(repoRoot, "WallArchivist", "Views");
        string wsCs = File.ReadAllText(Path.Combine(viewsDir, "WorkshopBrowserWindow.xaml.cs"));
        check(wsCs.Contains("(\"Ctrl + F, /\",", StringComparison.Ordinal)
            && !wsCs.Contains("(\"Ctrl + F / /\",", StringComparison.Ordinal)
            && wsCs.Contains("_statusBarGlazeBrush", StringComparison.Ordinal)
            && wsCs.Contains("ExploreStatusBar.Background = _statusBarGlazeBrush;", StringComparison.Ordinal),
            "W22A #1/#3: WorkshopBrowserWindow uses Ctrl + F, / keycap and protective status-bar glass glaze");

        string updaterCs = File.ReadAllText(Path.Combine(viewsDir, "MainPage.Updater.cs"));
        check(updaterCs.Contains("点击“检查更新”查看 GitHub 最新版本。", StringComparison.Ordinal)
            && !updaterCs.Contains("点击「检查更新」查看 GitHub 最新版本。", StringComparison.Ordinal)
            && updaterCs.Contains("HyperlinkButtonForegroundPointerOver", StringComparison.Ordinal),
            "W22A #2: About+Updater replaces corner brackets with standard quotes and lifts link readability");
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
