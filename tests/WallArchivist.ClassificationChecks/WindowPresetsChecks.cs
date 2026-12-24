using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using WallArchivist.Classification;
using WallArchivist.Services;

namespace WallArchivist.ClassificationChecks;

internal static class WindowPresetsChecks
{
    public static void Run(Action<bool, string> check)
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"wallarchivist-presets-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            RunPresetBarModelChecks(check);
            RunBilibiliPresetChecks(tempRoot, check);
            RunWorkshopPresetAndGuardChecks(tempRoot, check);
            RunNamingPresetChecks(tempRoot, check);
            RunHdExportPreferenceChecks(tempRoot, check);
            RunConfigRenamePresetChecks(tempRoot, check);
            RunVaultCoverageAndMergeChecks(tempRoot, check);
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    private static void RunPresetBarModelChecks(Action<bool, string> check)
    {
        var state = new PresetBarState();
        var items = new[]
        {
            new PresetBarItem("builtin:balanced", "均衡默认", IsLocked: true),
            new PresetBarItem("user-1", "我的模板", IsLocked: false)
        };

        // Unsaved
        state.Update(items, null, isDirty: true);
        var unsavedMenu = state.ComputeMenuState();
        check(state.GetDisplayName("未保存") == "未保存"
              && !state.IsDirty
              && unsavedMenu.ShowSave && unsavedMenu.CanSave
              && !unsavedMenu.ShowRename && !unsavedMenu.ShowOverwrite && !unsavedMenu.ShowDelete,
            "PresetBarState unsaved shows Save only and ignores dirty flag");

        // Built-in locked
        state.Update(items, "builtin:balanced", isDirty: false);
        var lockedMenu = state.ComputeMenuState();
        check(state.IsActiveLocked
              && !lockedMenu.ShowSave && lockedMenu.ShowSaveAs
              && !lockedMenu.ShowRename && !lockedMenu.ShowOverwrite && !lockedMenu.ShowDelete,
            "PresetBarState locked built-in hides Save/Rename/Overwrite/Delete and allows SaveAs only");

        // User preset clean vs dirty
        state.Update(items, "user-1", isDirty: false);
        var cleanMenu = state.ComputeMenuState();
        check(state.GetDisplayName("未保存") == "我的模板"
              && cleanMenu.ShowSave && !cleanMenu.CanSave
              && cleanMenu.ShowSaveAs && cleanMenu.ShowRename && cleanMenu.ShowOverwrite && cleanMenu.ShowDelete,
            "PresetBarState clean user preset enables Rename/Overwrite/Delete and disables Save");

        state.Update(items, "user-1", isDirty: true);
        var dirtyMenu = state.ComputeMenuState();
        check(state.GetDisplayName("未保存") == "我的模板 •" && dirtyMenu.CanSave,
            "PresetBarState dirty user preset shows dot indicator and enables Save");

        // Name validation
        check(PresetBarState.ValidateName("   \r\n", items) is not null
              && PresetBarState.ValidateName("均衡默认", items) is not null
              && PresetBarState.ValidateName("我的模板", items) is not null
              && PresetBarState.ValidateName("我的模板", items, excludeId: "user-1") is null
              && PresetBarState.ValidateName("新模板", items) is null,
            "PresetBarState.ValidateName rejects blank/duplicates and permits self on rename");
    }

    private static void RunBilibiliPresetChecks(string tempRoot, Action<bool, string> check)
    {
        string dir = Path.Combine(tempRoot, "bili");
        var store = new BilibiliCandidatePreferencesStore(dir);
        var t0 = new DateTimeOffset(2026, 12, 24, 8, 0, 0, TimeSpan.Zero);

        var prefs = BilibiliCandidatePreferences.Default with
        {
            DisplayLimit = 8,
            AutoCleanupOnSelect = false,
            LastScanOptions = new BilibiliRememberedScanOptions(false, [101, 202, 101, -5], 300, EnableCoverOcr: false)
        };
        var customPolicy = prefs.EffectiveHighConfidence with { MinVisualPercent = 82, MinResolutionHeight = 2160, AllowedTypes = ["video"] };
        prefs = prefs.WithUpdatedPolicy(BilibiliHarvestBucket.HighConfidence, customPolicy);
        prefs = BilibiliCandidatePresetCatalog.UpsertUserPreset(prefs, "夜间4K视频", BilibiliHarvestBucket.HighConfidence, t0, out var created);

        var barItems = BilibiliCandidatePresetCatalog.ToPresetBarItems(prefs);
        check(barItems.Count == 5
              && barItems.Take(4).All(i => i.IsLocked)
              && !barItems[4].IsLocked && barItems[4].Name == "夜间4K视频",
            "Bilibili preset catalog keeps 4 locked built-ins followed by user presets");

        var (activeId, dirty0) = BilibiliCandidatePresetCatalog.ResolveActiveState(prefs, BilibiliHarvestBucket.HighConfidence);
        check(activeId == created.Id && !dirty0, "Bilibili newly saved user preset is active and clean");

        // Modifying policy marks active user preset dirty without losing custom presets or scan options
        var modified = prefs.WithUpdatedPolicy(BilibiliHarvestBucket.HighConfidence, customPolicy with { MinVisualPercent = 90 });
        var (_, dirty1) = BilibiliCandidatePresetCatalog.ResolveActiveState(modified, BilibiliHarvestBucket.HighConfidence);
        check(dirty1 && modified.EffectiveCustomPresets.Length == 1 && modified.LastScanOptions?.MaxVideosToScan == 300,
            "Bilibili policy edit marks preset dirty while preserving LastScanOptions");

        // Overwrite & Rename & Locked guards
        var overwritten = BilibiliCandidatePresetCatalog.OverwriteUserPreset(modified, created.Id, BilibiliHarvestBucket.HighConfidence, t0.AddMinutes(1));
        var (_, dirty2) = BilibiliCandidatePresetCatalog.ResolveActiveState(overwritten, BilibiliHarvestBucket.HighConfidence);
        check(!dirty2 && overwritten.EffectiveCustomPresets[0].Policy.MinVisualPercent == 90,
            "Bilibili OverwriteUserPreset updates policy and clears dirty flag");

        bool blockedRename = false;
        try { _ = BilibiliCandidatePresetCatalog.RenameUserPreset(overwritten, BilibiliCandidatePresetCatalog.BuiltInBalancedId, "Hack", t0); }
        catch (InvalidOperationException) { blockedRename = true; }
        check(blockedRename, "Bilibili built-in locked preset refuses rename");

        var renamed = BilibiliCandidatePresetCatalog.RenameUserPreset(overwritten, created.Id, "精选4K视频", t0.AddMinutes(2));
        store.Save(renamed);
        var loaded = store.Load();
        check(loaded.EffectiveCustomPresets.Length == 1
              && loaded.EffectiveCustomPresets[0].Name == "精选4K视频"
              && loaded.LastScanOptions is { IncludeWatchLater: false, MaxVideosToScan: 300, EnableCoverOcr: false }
              && loaded.LastScanOptions.FavoriteFolderIds!.SequenceEqual([101L, 202L]),
            "Bilibili preferences store round-trips custom presets and deduplicated LastScanOptions");

        var deleted = BilibiliCandidatePresetCatalog.DeleteUserPreset(loaded, created.Id);
        check(deleted.EffectiveCustomPresets.Length == 0 && deleted.ActivePresetId is null,
            "Bilibili DeleteUserPreset removes user preset and clears ActivePresetId");
    }

    private static void RunWorkshopPresetAndGuardChecks(string tempRoot, Action<bool, string> check)
    {
        string dir = Path.Combine(tempRoot, "workshop");
        var store = new WorkshopFilterPresetsStore(dir);
        _ = store.Load();

        // Save last browse state — must exclude keyword, R-18, and API key at type & JSON level
        store.SaveLastBrowseState(
            WorkshopBrowseSort.MostSubscribed,
            ["Anime", "Cyberpunk", "anime"],
            ["Horror", "Anime"],
            hideLocallyInstalled: true,
            activePresetId: null);

        string rawJson = File.ReadAllText(store.FilePath);
        check(!rawJson.Contains("searchText", StringComparison.OrdinalIgnoreCase)
              && !rawJson.Contains("apiKey", StringComparison.OrdinalIgnoreCase)
              && !rawJson.Contains("Mature", StringComparison.OrdinalIgnoreCase)
              && !rawJson.Contains("ratingFilter", StringComparison.OrdinalIgnoreCase),
            "Workshop LastBrowseState JSON never persists search keywords, ratings/R-18, or API keys");

        var reloaded = new WorkshopFilterPresetsStore(dir).Load();
        check(reloaded.LastBrowseState is { Sort: WorkshopBrowseSort.MostSubscribed, HideLocallyInstalled: true }
              && reloaded.LastBrowseState.RequiredTags!.SequenceEqual(["Anime", "Cyberpunk"])
              && reloaded.LastBrowseState.ExcludedTags!.SequenceEqual(["Horror"]),
            "Workshop LastBrowseState round-trips sort, tri-state tags without overlap, and HideLocallyInstalled");

        // Preset CRUD + unconditional R-18 / API key stripping on Save & Overwrite
        var unsafeQuery = new WorkshopSearchQuery
        {
            SearchText = "rain",
            RequiredTags = ["Anime"],
            RatingFilter = WallpaperRatingFilter.Everyone | WallpaperRatingFilter.Questionable | WallpaperRatingFilter.Mature,
            Sort = WorkshopBrowseSort.TopRated,
            ApiKeyOptions = new WorkshopApiKeyOptions(WorkshopApiKeyMode.UserProvidedOptional, "SECRET-STEAM-KEY-123456")
        };
        var saved = store.UpsertPreset("雨夜动漫", unsafeQuery, allowRememberQuestionable: true);
        var renamed = store.RenamePreset(saved.Id, "雨夜精选");
        var overwritten = store.OverwritePreset(saved.Id, unsafeQuery with { SearchText = "neon", Sort = WorkshopBrowseSort.MostRecent }, allowRememberQuestionable: true);

        string afterJson = File.ReadAllText(store.FilePath);
        check(renamed?.Name == "雨夜精选"
              && overwritten?.Query.SearchText == "neon"
              && overwritten.Query.Sort == WorkshopBrowseSort.MostRecent
              && (overwritten.Query.RatingFilter & WallpaperRatingFilter.Mature) == 0
              && !afterJson.Contains("SECRET-STEAM-KEY", StringComparison.Ordinal)
              && !afterJson.Contains("Mature", StringComparison.OrdinalIgnoreCase),
            "Workshop Rename/Overwrite works and strictly strips R-18 (Mature) and API keys");

        // Dirty equality ignores RatingFilter
        var a = WorkshopPersistedSearchQuery.FromSearchQuery(unsafeQuery, false);
        var b = WorkshopPersistedSearchQuery.FromSearchQuery(unsafeQuery with { RatingFilter = WallpaperRatingFilter.Mature }, false);
        var c = WorkshopPersistedSearchQuery.FromSearchQuery(unsafeQuery with { Sort = WorkshopBrowseSort.LastUpdated }, false);
        check(a.EqualsValue(b) && !a.EqualsValue(c),
            "WorkshopPersistedSearchQuery.EqualsValue ignores RatingFilter and detects sort changes");
    }

    private static void RunNamingPresetChecks(string tempRoot, Action<bool, string> check)
    {
        string dir = Path.Combine(tempRoot, "naming");
        var store = new WallpaperNamingPresetsStore(dir);
        _ = store.Load();

        var rule1 = new WallpaperNamingPersistedRule(
            WallpaperNamingMode.Prefix, [FacetKind.Work, FacetKind.Character], " - ", RequireAllKinds: false, Overwrite: true, SkipTitleMatches: true);
        var created = store.UpsertPreset("作品角色前缀", rule1);
        store.SaveLastRule(rule1, created.Id);

        var renamed = store.RenamePreset(created.Id, "标准前缀");
        var rule2 = rule1 with { Separator = " / ", Mode = WallpaperNamingMode.Replace };
        var overwritten = store.OverwritePreset(created.Id, rule2);

        var loaded = new WallpaperNamingPresetsStore(dir).Load();
        check(renamed?.Name == "标准前缀"
              && overwritten is not null
              && loaded.Presets.Length == 1
              && loaded.ActivePresetId == created.Id
              && loaded.LastRule is { Mode: WallpaperNamingMode.Replace, Separator: " / ", Overwrite: true },
            "WallpaperNamingPresetsStore persists LastRule and supports full CRUD");

        check(store.DeletePreset(created.Id) && store.GetSnapshot().Presets.Length == 0 && store.GetSnapshot().ActivePresetId is null,
            "WallpaperNamingPresetsStore DeletePreset clears ActivePresetId");

        // Corrupt JSON safety
        File.WriteAllText(store.FilePath, "{broken", Encoding.UTF8);
        var recovered = store.Load();
        check(recovered.Presets.Length == 0 && recovered.LastRule is null,
            "WallpaperNamingPresetsStore recovers cleanly from corrupt JSON");
    }

    private static void RunHdExportPreferenceChecks(string tempRoot, Action<bool, string> check)
    {
        string dir = Path.Combine(tempRoot, "export");
        var store = new WallpaperHdExportPreferencesStore(dir);
        store.Save(new WallpaperHdExportPreferences
        {
            LastExportDirectory = @"D:\Exports\Walls",
            LastUnpackDirectory = @"D:\Exports\Pkg",
            ImageFormat = ExportImageFormat.Webp,
            ResolutionPreset = ExportResolutionPreset.Uhd4k,
            CustomWidth = 3840,
            CustomHeight = 2160,
            ConvertTexToPng = false,
            UnpackFilter = "Visual"
        });

        var loaded = new WallpaperHdExportPreferencesStore(dir).Load();
        check(loaded.LastExportDirectory == @"D:\Exports\Walls"
              && loaded.LastUnpackDirectory == @"D:\Exports\Pkg"
              && loaded.ImageFormat == ExportImageFormat.Webp
              && loaded.ResolutionPreset == ExportResolutionPreset.Uhd4k
              && loaded.CustomWidth == 3840 && loaded.CustomHeight == 2160
              && !loaded.ConvertTexToPng
              && loaded.UnpackFilter == "Visual",
            "WallpaperHdExportPreferencesStore round-trips all export and unpack preferences");

        // Normalization clamps invalid values safely
        File.WriteAllText(store.FilePath, """{"version":1,"unpackFilter":"Bogus","customWidth":-10,"customHeight":999999}""", Encoding.UTF8);
        var norm = store.Load();
        check(norm.UnpackFilter == "All" && norm.CustomWidth == 2560 && norm.CustomHeight == 1440,
            "WallpaperHdExportPreferencesStore normalizes invalid filter and out-of-range dimensions");
    }

    private static void RunConfigRenamePresetChecks(string tempRoot, Action<bool, string> check)
    {
        string dir = Path.Combine(tempRoot, "wpconfig");
        var store = new WallpaperConfigStore(dir);
        var props = new Dictionary<string, JsonNode?> { ["brightness"] = JsonValue.Create(0.85) };
        store.SaveLocalPreset("workshop:12345", "暖色", props);
        store.SaveLocalPreset("workshop:12345", "冷色", props);

        bool dupBlocked = false;
        try { _ = store.RenameLocalPreset("workshop:12345", "暖色", "冷色"); }
        catch (InvalidOperationException) { dupBlocked = true; }

        bool ok = store.RenameLocalPreset("workshop:12345", "暖色", "日落暖色");
        var list = store.ListPresets("workshop:12345", null);
        check(dupBlocked
              && ok
              && !store.RenameLocalPreset("workshop:12345", "不存在", "新名")
              && list.Any(p => p.Name == "日落暖色")
              && !list.Any(p => p.Name == "暖色"),
            "WallpaperConfigStore.RenameLocalPreset renames safely and blocks duplicates/missing");
    }

    private static void RunVaultCoverageAndMergeChecks(string tempRoot, Action<bool, string> check)
    {
        check(PersonalDataVaultService.IsCuratedPayloadFile(BilibiliCandidatePreferencesStore.FileName)
              && PersonalDataVaultService.IsCuratedPayloadFile(WorkshopFilterPresetsStore.FileName)
              && PersonalDataVaultService.IsCuratedPayloadFile(WallpaperNamingPresetsStore.FileName)
              && PersonalDataVaultService.IsCuratedPayloadFile(WallpaperHdExportPreferencesStore.FileName),
            "PersonalDataVaultService curates all 4 window preset/preference stores");

        string pcA = Path.Combine(tempRoot, "vault-a");
        string pcB = Path.Combine(tempRoot, "vault-b");
        Directory.CreateDirectory(pcA);
        Directory.CreateDirectory(pcB);
        var t1 = new DateTimeOffset(2026, 12, 24, 1, 0, 0, TimeSpan.Zero);
        var t2 = t1.AddHours(1);

        // Seed PC A with RememberQuestionable=false + favorites so vault has meaningful data
        File.WriteAllText(Path.Combine(pcA, "favorites.json"), """["workshop:1"]""");
        var wsA = new WorkshopFilterPresetsStore(pcA);
        _ = wsA.Load();
        wsA.UpsertPreset("PC-A", new WorkshopSearchQuery { SearchText = "sky", RatingFilter = WallpaperRatingFilter.Everyone });

        // Seed PC B with RememberQuestionable=true + injected Mature (R-18) preset + all other stores
        File.WriteAllText(Path.Combine(pcB, "favorites.json"), """["workshop:2"]""");
        File.WriteAllText(Path.Combine(pcB, WorkshopFilterPresetsStore.FileName), """
        {
          "schemaVersion": 1,
          "rememberQuestionable": true,
          "presets": [
            { "id": "b1", "name": "PC-B", "query": { "searchText": "night", "ratingFilter": 7, "sort": 2 }, "updatedUtc": "2026-12-24T02:00:00Z" }
          ],
          "recentSearches": [
            { "text": "aurora", "mode": 0, "usedUtc": "2026-12-24T02:00:00Z" }
          ]
        }
        """, Encoding.UTF8);

        var biliB = BilibiliCandidatePresetCatalog.UpsertUserPreset(
            BilibiliCandidatePreferences.Default, "B站模板", BilibiliHarvestBucket.HighConfidence, t2, out _);
        new BilibiliCandidatePreferencesStore(pcB).Save(biliB);
        new WallpaperNamingPresetsStore(pcB).UpsertPreset("改名模板", WallpaperNamingPersistedRule.Default with { Separator = " | " });
        new WallpaperHdExportPreferencesStore(pcB).Save(new WallpaperHdExportPreferences { LastExportDirectory = @"E:\Out" });

        using var vault = new PersonalDataVaultService(pcA, Path.Combine(tempRoot, "auto"));
        string zipPath = Path.Combine(tempRoot, "pcB" + PersonalDataVaultService.BackupExtension);
        var manifest = vault.ExportBackupPackage(pcB, zipPath);
        check(manifest.Files.Any(f => f.RelativePath == WorkshopFilterPresetsStore.FileName)
              && manifest.Files.Any(f => f.RelativePath == BilibiliCandidatePreferencesStore.FileName)
              && manifest.Files.Any(f => f.RelativePath == WallpaperNamingPresetsStore.FileName)
              && manifest.Files.Any(f => f.RelativePath == WallpaperHdExportPreferencesStore.FileName),
            "Vault export includes all 4 window preset/preference files");

        _ = vault.ImportBackupPackage(zipPath, pcA, VaultImportMode.Merge);
        var mergedWs = new WorkshopFilterPresetsStore(pcA).Load();
        var mergedBili = new BilibiliCandidatePreferencesStore(pcA).Load();
        var mergedNaming = new WallpaperNamingPresetsStore(pcA).Load();
        var mergedExport = new WallpaperHdExportPreferencesStore(pcA).Load();

        check(!mergedWs.RememberQuestionable
              && mergedWs.Presets.Length == 2
              && mergedWs.Presets.All(p => (p.Query.RatingFilter & (WallpaperRatingFilter.Mature | WallpaperRatingFilter.Questionable)) == 0)
              && mergedWs.RecentSearches.Any(h => h.Text == "aurora")
              && mergedBili.EffectiveCustomPresets.Any(p => p.Name == "B站模板")
              && mergedNaming.Presets.Any(p => p.Name == "改名模板")
              && mergedExport.LastExportDirectory == @"E:\Out",
            "Vault Smart Merge unions all window presets and fails closed stripping R-18/PG-13");
    }
}
