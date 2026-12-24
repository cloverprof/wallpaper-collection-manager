using System.IO.Compression;
using System.Text;
using System.Text.Json;
using WallArchivist.Services;

namespace WallArchivist.ClassificationChecks;

internal static class ThemePresetChecks
{
    public static void Run(Action<bool, string> check)
    {
        var root = Directory.CreateTempSubdirectory("wallarchivist-theme-presets-");
        try
        {
            CheckRemovedThemesFallback(root.FullName, check);
            CheckMultiplePresetsSameWallpaperAndCrud(root.FullName, check);
            CheckArtworkRefCounting(root.FullName, check);
            CheckApplyPreservesCardLayoutAndSystemSettings(root.FullName, check);
            CheckDirtyDetection(check);
            CheckVaultAndLibraryBackup(root.FullName, check);
            CheckSeasonsAssetRemoved(check);
            CheckWaveERegressionGuards(root.FullName, check);
        }
        finally
        {
            try { root.Delete(recursive: true); } catch { }
        }
    }

    private static void CheckRemovedThemesFallback(string root, Action<bool, string> check)
    {
        string dir = Path.Combine(root, "fallback");
        Directory.CreateDirectory(dir);
        string[] removed = ["winter", "noel", "sakura", "gothic"];
        string[] kept = ["mono", "city", "camp", "prism", "gilt"];

        check(SceneTheme.All.Select(t => t.Id).SequenceEqual(kept),
            "Exactly the five intended built-in themes remain");

        foreach (string oldId in removed)
        {
            File.WriteAllText(Path.Combine(dir, AppearanceSettings.FileName), $$"""{"scene":"{{oldId}}","mode":"Dark"}""");
            var loaded = AppearanceSettings.Read(dir);
            check(loaded.Scene == SceneTheme.DefaultId && loaded.Mode == ThemePreference.Dark,
                $"Removed legacy theme '{oldId}' falls back smoothly to 'city' preserving mode");
        }
    }

    private static void CheckMultiplePresetsSameWallpaperAndCrud(string root, Action<bool, string> check)
    {
        string dir = Path.Combine(root, "crud");
        Directory.CreateDirectory(dir);
        string artId = Guid.NewGuid().ToString("N");
        byte[] fakePng = [137, 80, 78, 71, 13, 10, 26, 10, 1, 2, 3, 4];

        var store = new ThemePresetStore(dir);
        var baseDark = AppearanceSettings.CreateFreshInstallDefault(glassModuleAvailable: true) with
        {
            Scene = SceneTheme.CustomId,
            ArtworkId = artId,
            ArtworkTint = "#223344",
            ArtworkAccent = "#6699FF",
            Mode = ThemePreference.Dark,
            Finish = WindowFinish.Glass,
            Surface = 32,
            Tint = 48,
            Frost = 22,
            Refraction = 75,
            RealtimeGlass = true,
            Saturation = 70,
            FreezeBehind = false,
            RailSurface = 28,
            RailArtworkOpacity = 55,
            CompactHeader = true,
            TextReadability = TextReadabilityMode.AlwaysShadow
        };
        var baseLight = baseDark with
        {
            Mode = ThemePreference.Light,
            Finish = WindowFinish.Acrylic,
            Accent = "#CC4477",
            Surface = 76,
            Frost = 60,
            RealtimeGlass = false,
            CompactHeader = false,
            TextReadability = TextReadabilityMode.Auto
        };

        var p1 = store.Create("夜雾玻璃", baseDark, "workshop:999", fakePng);
        var p2 = store.Create("日光磨砂", baseLight, "workshop:999");

        check(p1.Id != p2.Id
              && store.Count == 2
              && string.Equals(p1.Settings.ArtworkId, p2.Settings.ArtworkId, StringComparison.OrdinalIgnoreCase)
              && store.CountArtworkReferences(artId) == 2,
            "Two differently named presets share one wallpaper/ArtworkId independently with refCount=2");

        // Reload from disk and verify every glass/rail/readability/CompactHeader field persisted.
        var reloaded = new ThemePresetStore(dir);
        var r1 = reloaded.Get(p1.Id);
        var r2 = reloaded.Get(p2.Id);
        check(r1 is not null && r2 is not null
              && r1.Name == "夜雾玻璃" && r2.Name == "日光磨砂"
              && r1.Settings.Matches(baseDark)
              && r2.Settings.Matches(baseLight),
            "Reloaded presets preserve full glass, rail, accent, readability, and CompactHeader fields");

        // Rename, duplicate, overwrite
        var renamed = reloaded.Rename(p1.Id, "深夜通透");
        check(renamed?.Name == "深夜通透" && reloaded.Get(p2.Id)?.Name == "日光磨砂",
            "Renaming preset 1 does not affect preset 2 sharing the same wallpaper");

        var dup = reloaded.Duplicate(p2.Id, "日光磨砂 Copy");
        check(dup is not null && dup.Id != p2.Id && reloaded.CountArtworkReferences(artId) == 3,
            "Duplicating preset increments ArtworkId refCount to 3 without deleting art");

        var updated = reloaded.UpdateFromAppearance(p1.Id, baseDark with { Frost = 11, Saturation = 88 });
        check(updated is not null && updated.Settings.Frost == 11 && updated.Settings.Saturation == 88
              && reloaded.Get(p2.Id)?.Settings.Frost == 60,
            "Overwriting preset 1 updates only preset 1 and leaves preset 2 intact");
    }

    private static void CheckArtworkRefCounting(string root, Action<bool, string> check)
    {
        string dir = Path.Combine(root, "refcount");
        Directory.CreateDirectory(dir);
        string artA = Guid.NewGuid().ToString("N");
        string artB = Guid.NewGuid().ToString("N");
        byte[] pngA = [137, 80, 78, 71, 13, 10, 26, 10, 9, 9];
        byte[] pngB = [137, 80, 78, 71, 13, 10, 26, 10, 8, 8];

        var activeA = new AppearanceSettings { Scene = SceneTheme.CustomId, ArtworkId = artA, ArtworkTint = "#112233" };
        activeA.Save(dir);
        File.WriteAllBytes(AppearanceSettings.LegacyArtworkPath(dir, artA), pngA);

        var store = new ThemePresetStore(dir);
        var p1 = store.Create("预设 A1", activeA);
        var p2 = store.Duplicate(p1.Id, "预设 A2")!;
        string presetArtAPath = ThemePresetStore.PresetArtworkPath(dir, artA);
        check(File.Exists(presetArtAPath)
              && AppearanceSettings.ArtworkPath(dir, artA) == presetArtAPath
              && store.CountArtworkReferences(artA) == 2,
            "Saving a preset materializes artwork in theme-presets/{id}.png and AppearanceSettings resolves it");

        // Switch appearance.json to artB and trigger reference-counted cleanup of artA.
        var activeB = new AppearanceSettings { Scene = SceneTheme.CustomId, ArtworkId = artB, ArtworkTint = "#334455" };
        activeB.Save(dir);
        File.WriteAllBytes(AppearanceSettings.LegacyArtworkPath(dir, artB), pngB);
        bool deletedWhileReferenced = ThemePresetStore.TryDeleteUnreferencedArtwork(dir, artA, preserveArtworkId: artB);
        check(!deletedWhileReferenced && File.Exists(presetArtAPath),
            "Switching appearance away from artA never deletes artA while presets still reference it");

        // Delete p1 -> refCount 2 -> 1 -> MUST KEEP file.
        store.Delete(p1.Id, activePersistedArtworkId: artB);
        check(store.CountArtworkReferences(artA) == 1 && File.Exists(presetArtAPath),
            "Deleting one of two presets sharing artA keeps theme-presets/{artA}.png intact");

        // Delete p2 -> refCount 1 -> 0 and not active -> MUST DELETE file.
        store.Delete(p2.Id, activePersistedArtworkId: artB);
        check(store.CountArtworkReferences(artA) == 0 && !File.Exists(presetArtAPath),
            "Deleting the last preset referencing artA (when inactive) safely deletes the PNG");

        // Deleting last preset whose ArtworkId IS still active in appearance.json MUST preserve file.
        var pB = store.Create("预设 B", activeB);
        string presetArtBPath = ThemePresetStore.PresetArtworkPath(dir, artB);
        store.Delete(pB.Id, activePersistedArtworkId: artB);
        check(File.Exists(presetArtBPath),
            "Deleting a preset whose ArtworkId is still active in appearance.json preserves the file");

        // Corrupt theme-presets.json fails safe (refuses to delete artwork).
        File.WriteAllText(Path.Combine(dir, ThemePresetStore.FileName), "{corrupt");
        string backup = Path.Combine(dir, ThemePresetStore.FileName + ".previous");
        if (File.Exists(backup)) File.Delete(backup);
        check(ThemePresetStore.IsArtworkReferencedInProfile(dir, artB),
            "Corrupt theme-presets.json fails safe by treating artwork as referenced");
    }

    private static void CheckApplyPreservesCardLayoutAndSystemSettings(string root, Action<bool, string> check)
    {
        var current = new AppearanceSettings
        {
            Scene = "city",
            Mode = ThemePreference.Dark,
            Finish = WindowFinish.Solid,
            // Card layout settings that MUST survive preset apply:
            FillPreviews = false,
            CardAspectRatio = CardAspectRatio.FourThree,
            CardInfoLayout = CardInfoLayout.Overlay,
            CardLayoutUserSet = true,
            CardDensity = CardDensity.Large,
            CardTitleLines = 1,
            CardShowTypeBadge = false,
            CardShowSizeBadge = true,
            CardShowRatingBadge = false,
            // System / behavior settings that MUST survive preset apply:
            LowMemory = true,
            AutoCheckUpdates = false,
            CloseBehavior = CloseBehavior.MinimizeToTray,
            UiSoundsEnabled = true,
            UiSoundPack = UiSoundPackIds.Dewdrop,
            UiSoundVolume = 0.81,
            UiSoundCustomFolder = @"C:\AudioPack",
            Icon = new IconCrop(Guid.NewGuid().ToString("N"), 150, 10, -10),
            AutoBackupEnabled = false,
            ExtraBackupFolder = @"D:\CloudBackup",
            ThemeCacheLimitMb = 500,
            RotateCovers = false,
            RotateMature = true,
            RotateUnknown = true,
            IntervalSeconds = 45
        };

        var presetSource = new AppearanceSettings
        {
            Scene = "prism",
            Mode = ThemePreference.Light,
            Finish = WindowFinish.Glass,
            Surface = 25,
            Tint = 60,
            Frost = 40,
            Refraction = 82,
            RealtimeGlass = true,
            Saturation = 77,
            FreezeBehind = false,
            Accent = "#2266DD",
            Background = "#EEF3FC",
            TextReadability = TextReadabilityMode.AlwaysShadow,
            RailVisible = false,
            RailFollowWindowMaterial = false,
            RailTranslucent = false,
            RailSurface = 15,
            RailArtworkOpacity = 70,
            CompactHeader = true,
            FollowWallpaper = false,
            SmartFaceFraming = false,
            // Different card/system values on source that MUST NOT bleed through:
            CardAspectRatio = CardAspectRatio.Widescreen,
            CardInfoLayout = CardInfoLayout.Footer,
            LowMemory = false,
            AutoCheckUpdates = true,
            CloseBehavior = CloseBehavior.Exit,
            UiSoundsEnabled = false
        };

        var preset = new ThemePreset
        {
            Name = "晶透浅色",
            Settings = ThemePresetSettings.FromAppearance(presetSource)
        };
        var applied = (preset.Settings.ApplyTo(current) with { ActivePresetId = preset.Id }).Normalize();

        check(applied is
              {
                  Scene: "prism",
                  Mode: ThemePreference.Light,
                  Finish: WindowFinish.Glass,
                  Surface: 25,
                  Tint: 60,
                  Frost: 40,
                  Refraction: 82,
                  RealtimeGlass: true,
                  Saturation: 77,
                  FreezeBehind: false,
                  Accent: "2266DD",
                  Background: "EEF3FC",
                  TextReadability: TextReadabilityMode.AlwaysShadow,
                  RailVisible: false,
                  RailFollowWindowMaterial: false,
                  RailTranslucent: false,
                  RailSurface: 15,
                  RailArtworkOpacity: 70,
                  CompactHeader: true,
                  FollowWallpaper: false,
                  SmartFaceFraming: false
              } && applied.ActivePresetId == preset.Id,
            "Applying a preset restores all theme, glass, accent, readability, rail, and CompactHeader fields");

        check(applied is
              {
                  FillPreviews: false,
                  CardAspectRatio: CardAspectRatio.FourThree,
                  CardInfoLayout: CardInfoLayout.Overlay,
                  CardLayoutUserSet: true,
                  CardDensity: CardDensity.Large,
                  CardTitleLines: 1,
                  CardShowTypeBadge: false,
                  CardShowSizeBadge: true,
                  CardShowRatingBadge: false,
                  LowMemory: true,
                  AutoCheckUpdates: false,
                  CloseBehavior: CloseBehavior.MinimizeToTray,
                  UiSoundsEnabled: true,
                  UiSoundPack: UiSoundPackIds.Dewdrop,
                  AutoBackupEnabled: false,
                  ExtraBackupFolder: @"D:\CloudBackup",
                  ThemeCacheLimitMb: 500,
                  RotateCovers: false,
                  RotateMature: true,
                  RotateUnknown: true,
                  IntervalSeconds: 45
              } && Math.Abs(applied.UiSoundVolume - 0.81) < 1e-6 && applied.Icon == current.Icon,
            "Applying a preset leaves card layout and all system/behavior settings completely untouched");
    }

    private static void CheckDirtyDetection(Action<bool, string> check)
    {
        var baseline = AppearanceSettings.CreateFreshInstallDefault(glassModuleAvailable: true) with
        {
            Finish = WindowFinish.Glass,
            Surface = 40,
            Tint = 50,
            Frost = 30,
            Refraction = 65,
            RealtimeGlass = false,
            Saturation = 60,
            FreezeBehind = true
        };
        var saved = ThemePresetSettings.FromAppearance(baseline);

        check(saved.Matches(baseline), "Unchanged settings match saved preset");
        check(saved.Matches(baseline with { CardDensity = CardDensity.Compact, LowMemory = true, UiSoundsEnabled = true }),
            "Card layout and system changes do not mark theme preset dirty");
        check(!saved.Matches(baseline with { Surface = 41 }), "Surface change marks preset dirty");
        check(!saved.Matches(baseline with { Tint = 51 }), "Tint change marks preset dirty");
        check(!saved.Matches(baseline with { Frost = 31 }), "Frost change marks preset dirty");
        check(!saved.Matches(baseline with { Refraction = 66 }), "Refraction change marks preset dirty");
        check(!saved.Matches(baseline with { RealtimeGlass = true }), "RealtimeGlass change marks preset dirty");
        check(!saved.Matches(baseline with { Saturation = 61 }), "Saturation change marks preset dirty");
        check(!saved.Matches(baseline with { FreezeBehind = false }), "FreezeBehind change marks preset dirty");
        check(!saved.Matches(baseline with { CompactHeader = true }), "CompactHeader change marks preset dirty");
        check(!saved.Matches(baseline with { RailSurface = 77 }), "RailSurface change marks preset dirty");
    }

    private static void CheckVaultAndLibraryBackup(string root, Action<bool, string> check)
    {
        string profileA = Path.Combine(root, "vault-a");
        string profileB = Path.Combine(root, "vault-b");
        string autoDir = Path.Combine(root, "vault-auto");
        Directory.CreateDirectory(profileA);
        Directory.CreateDirectory(profileB);

        string artA = Guid.NewGuid().ToString("N");
        string artOrphan = Guid.NewGuid().ToString("N");
        byte[] pngA = [137, 80, 78, 71, 13, 10, 26, 10, 42, 43];
        var storeA = new ThemePresetStore(profileA);
        var presetA = storeA.Create("主屏蓝", new AppearanceSettings
        {
            Scene = SceneTheme.CustomId,
            ArtworkId = artA,
            ArtworkTint = "#224466",
            Finish = WindowFinish.Glass
        }, "workshop:123", pngA);
        // Drop an unreferenced PNG into theme-presets/ to verify export skips orphans.
        File.WriteAllBytes(ThemePresetStore.PresetArtworkPath(profileA, artOrphan), [1, 2, 3]);

        string artB = Guid.NewGuid().ToString("N");
        byte[] pngB = [137, 80, 78, 71, 13, 10, 26, 10, 52, 53];
        var storeB = new ThemePresetStore(profileB);
        var presetB = storeB.Create("副屏暖", new AppearanceSettings
        {
            Scene = SceneTheme.CustomId,
            ArtworkId = artB,
            ArtworkTint = "#664422",
            Finish = WindowFinish.Acrylic
        }, "workshop:123", pngB);

        using var vault = new PersonalDataVaultService(profileA, autoDir);
        string zipA = Path.Combine(root, "a" + PersonalDataVaultService.BackupExtension);
        var manifest = vault.ExportBackupPackage(profileA, zipA);
        check(manifest.Summary.ThemePresetCount == 1
              && manifest.Files.Any(f => f.RelativePath == ThemePresetStore.FileName)
              && manifest.Files.Any(f => f.RelativePath == $"{ThemePresetStore.ArtworkPathPrefix}{artA}.png")
              && manifest.Files.All(f => !f.RelativePath.Contains(artOrphan, StringComparison.OrdinalIgnoreCase)),
            "Vault export includes theme-presets.json and referenced preset artwork while skipping orphans");

        // Merge A into B: both presets and both artwork PNGs must survive.
        vault.ImportBackupPackage(zipA, profileB, VaultImportMode.Merge);
        var mergedStore = new ThemePresetStore(profileB);
        check(mergedStore.Count == 2
              && mergedStore.Get(presetA.Id) is not null
              && mergedStore.Get(presetB.Id) is not null
              && File.Exists(ThemePresetStore.PresetArtworkPath(profileB, artA))
              && File.Exists(ThemePresetStore.PresetArtworkPath(profileB, artB)),
            "Vault Smart Merge unions theme presets and preset artwork from both PCs");

        // Security checks: invalid filenames under payload/theme-presets/ rejected.
        string badZip = Path.Combine(root, "bad-preset-entry.zip");
        using (var z = ZipFile.Open(badZip, ZipArchiveMode.Create))
        {
            var e = z.CreateEntry("payload/theme-presets/not-a-hex-id.png");
            using var s = e.Open();
            s.Write([1, 2, 3, 4]);
        }
        check(!vault.TryInspectBackupPackage(badZip, out _, out _)
              && !PersonalDataVaultService.IsCuratedPayloadFile("theme-presets/../../evil.png")
              && !PersonalDataVaultService.IsCuratedPayloadFile("theme-presets/sub/abc.png")
              && PersonalDataVaultService.IsCuratedPayloadFile($"theme-presets/{artA}.png"),
            "Vault strictly validates theme-presets/{32-hex}.png and rejects unsafe/non-hex names");

        // LibraryBackupStore JSON round-trip & summary.
        var libBackup = new LibraryBackupStore(profileA);
        string backupPath = Path.Combine(root, "lib-backup.json");
        libBackup.Export(backupPath, """{"version":1,"works":[],"characters":[],"scenery":[]}""");
        var parsed = LibraryBackupStore.Read(backupPath);
        check(parsed.Files.ContainsKey(ThemePresetStore.FileName)
              && LibraryBackupStore.Summarize(parsed).Contains("1"),
            "LibraryBackupStore includes and summarizes theme-presets.json");

        // Backward compatibility: older backup without theme-presets.json still loads cleanly.
        var olderFiles = new Dictionary<string, JsonElement>(parsed.Files);
        olderFiles.Remove(ThemePresetStore.FileName);
        string olderPath = Path.Combine(root, "lib-backup-old.json");
        LibraryBackupStore.Write(olderPath, parsed with { Files = olderFiles });
        var loadedOld = LibraryBackupStore.Read(olderPath);
        check(loadedOld.Files.ContainsKey(ThemePresetStore.FileName),
            "LibraryBackupStore remains backward-compatible with older backups missing theme-presets.json");
    }

    private static void CheckSeasonsAssetRemoved(Action<bool, string> check)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "WallArchivist", "WallArchivist.csproj")))
            dir = dir.Parent;
        check(dir is not null, "Locate repo root for theme asset check");
        string themesDir = Path.Combine(dir!.FullName, "WallArchivist", "Assets", "Themes");
        var pngs = Directory.GetFiles(themesDir, "*.png");
        check(!File.Exists(Path.Combine(themesDir, "Seasons.png")) && pngs.Length == 16,
            $"Seasons.png is removed and exactly 16 theme PNGs remain (actual={pngs.Length})");
    }

    private static void CheckWaveERegressionGuards(string root, Action<bool, string> check)
    {
        string dir = Path.Combine(root, "wavee-guards");
        Directory.CreateDirectory(dir);
        byte[] samplePng = [137, 80, 78, 71, 13, 10, 26, 10, 7, 8, 9];
        var store = new ThemePresetStore(dir);

        // 1. UpdateFromAppearance on missing Guid must NOT leave an orphan PNG.
        string missingArtId = Guid.NewGuid().ToString("N");
        var missingUpdate = store.UpdateFromAppearance(
            Guid.NewGuid(),
            new AppearanceSettings { Scene = SceneTheme.CustomId, ArtworkId = missingArtId },
            "workshop:1",
            samplePng);
        check(missingUpdate is null && !File.Exists(ThemePresetStore.PresetArtworkPath(dir, missingArtId)),
            "Wave E: UpdateFromAppearance for nonexistent preset returns null without leaving orphan PNG");

        // 2. Case-insensitive duplicate name rejection in Create (and zero orphan PNG left behind).
        var first = store.Create("Night Fog", new AppearanceSettings { Scene = "city" });
        string dupArtId = Guid.NewGuid().ToString("N");
        bool dupCreateRejected = false;
        try
        {
            store.Create("night fog", new AppearanceSettings { Scene = SceneTheme.CustomId, ArtworkId = dupArtId }, "workshop:2", samplePng);
        }
        catch (InvalidOperationException)
        {
            dupCreateRejected = true;
        }
        check(dupCreateRejected && store.Count == 1 && !File.Exists(ThemePresetStore.PresetArtworkPath(dir, dupArtId)),
            "Wave E: Create rejects case-insensitive duplicate name without writing orphan PNG");

        // 3. Rename rejects collision with another preset (case-insensitive) and allows case-only self rename.
        var second = store.Create("Day Mist", new AppearanceSettings { Scene = "mono" });
        bool dupRenameRejected = false;
        try { store.Rename(second.Id, "NIGHT FOG"); }
        catch (InvalidOperationException) { dupRenameRejected = true; }
        var selfRenamed = store.Rename(first.Id, "night fog");
        check(dupRenameRejected
              && store.Get(second.Id)?.Name == "Day Mist"
              && selfRenamed?.Name == "night fog",
            "Wave E: Rename rejects colliding preset name and permits case-only self rename");

        // 4. Duplicate with auto-name deduplicates repeatedly; explicit collision throws.
        var dup1 = store.Duplicate(second.Id);
        var dup2 = store.Duplicate(second.Id);
        bool explicitDupRejected = false;
        try { store.Duplicate(second.Id, "day mist"); }
        catch (InvalidOperationException) { explicitDupRejected = true; }
        check(dup1 is not null && dup2 is not null
              && !string.Equals(dup1.Name, dup2.Name, StringComparison.OrdinalIgnoreCase)
              && explicitDupRejected,
            "Wave E: Duplicate auto-deduplicates repeated copies and rejects explicit name collision");

        // 5. Create at MaxPresets rejects BEFORE persisting orphan PNG.
        for (int i = store.Count; i < ThemePresetStore.MaxPresets; i++)
            store.Create($"Fill {i}", new AppearanceSettings { Scene = "camp" });
        string overflowArtId = Guid.NewGuid().ToString("N");
        bool overflowRejected = false;
        try
        {
            store.Create("Overflow Preset", new AppearanceSettings { Scene = SceneTheme.CustomId, ArtworkId = overflowArtId }, "workshop:3", samplePng);
        }
        catch (InvalidOperationException)
        {
            overflowRejected = true;
        }
        check(overflowRejected
              && store.Count == ThemePresetStore.MaxPresets
              && !File.Exists(ThemePresetStore.PresetArtworkPath(dir, overflowArtId)),
            "Wave E: Create at MaxPresets throws without writing orphan PNG");

        // 6. Reload() picks up restored theme-presets.json, fires Changed, and prevents stale overwrite.
        string reloadDir = Path.Combine(root, "wavee-reload");
        Directory.CreateDirectory(reloadDir);
        var liveStore = new ThemePresetStore(reloadDir);
        liveStore.Create("Stale Memory", new AppearanceSettings { Scene = "city" });
        int changedCount = 0;
        liveStore.Changed += (_, _) => changedCount++;

        var restoredWriter = new ThemePresetStore(reloadDir);
        var staleId = restoredWriter.List().Single().Id;
        restoredWriter.Delete(staleId);
        var restoredPreset = restoredWriter.Create("From Backup", new AppearanceSettings { Scene = "prism" });

        liveStore.Reload();
        var addedAfterReload = liveStore.Create("After Reload", new AppearanceSettings { Scene = "gilt" });
        var diskAfter = new ThemePresetStore(reloadDir);
        check(changedCount >= 1
              && diskAfter.Get(staleId) is null
              && diskAfter.Get(restoredPreset.Id)?.Name == "From Backup"
              && diskAfter.Get(addedAfterReload.Id)?.Name == "After Reload",
            "Wave E: Reload() syncs restored presets, raises Changed, and prevents stale memory overwrite");
    }
}
