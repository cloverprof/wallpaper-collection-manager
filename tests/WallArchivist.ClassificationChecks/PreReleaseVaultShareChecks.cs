using System.IO.Compression;
using System.Text;
using System.Text.Json;
using WallArchivist.Classification;
using WallArchivist.Services;

namespace WallArchivist.ClassificationChecks;

internal static class PreReleaseVaultShareChecks
{
    public static void Run(Action<bool, string> check)
    {
        string repoRoot = LocateRepoRoot();
        var root = Directory.CreateTempSubdirectory("wallarchivist-prerelease-vault-share-");
        try
        {
            CheckA1SharePackFourTier(repoRoot, check);
            CheckA2VisualStyleIndexVaultMerge(root.FullName, check);
            CheckA3AndA13SourceGuards(repoRoot, check);
            CheckA4VaultAppearanceArtworkAndRollback(root.FullName, check);
            CheckA5MetadataFieldLevelMerge(root.FullName, check);
            CheckA10SetRefinedRatingBatchFailureTransparency(root.FullName, repoRoot, check);
            CheckA11SearchRatingAliases(check);
            CheckA12MoodRejectedAndNoEmptyStub(check);
            CheckA13LibraryBackupAndWorkshopPresetGuard(root.FullName, check);
            CheckA14ScreenshotCoordinatorBoundedCaches(check);
            CheckA15BuiltInScenePresetClearsArtworkId(repoRoot, check);
            CheckA21NamingAndFullImportRatingNotice(repoRoot, check);
            CheckB7HygieneAndBoundedFifoCache(repoRoot, check);
        }
        finally
        {
            try { ClearReadOnlyRecursive(root); root.Delete(recursive: true); } catch { }
        }
    }

    private static string LocateRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "WallArchivist", "WallArchivist.csproj")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new DirectoryNotFoundException("Could not locate repo root.");
    }

    private static void ClearReadOnlyRecursive(DirectoryInfo dir)
    {
        foreach (var file in dir.EnumerateFiles("*", SearchOption.AllDirectories))
        {
            try { file.Attributes = FileAttributes.Normal; } catch { }
        }
    }

    private static void CheckA1SharePackFourTier(string repoRoot, Action<bool, string> check)
    {
        var rules = ClassificationRules.Parse("""{ "version": 1 }""");
        var wSafe = new WallpaperInfo { WorkshopId = "4100000001", Title = "Safe WP", ProjectJsonPath = @"X:\ws\1\project.json", ProjectRating = WallpaperContentRating.Everyone };
        var wMild = new WallpaperInfo { WorkshopId = "4100000002", Title = "Mild WP", ProjectJsonPath = @"X:\ws\2\project.json", ProjectRating = WallpaperContentRating.Questionable };
        var wNsfw = new WallpaperInfo { WorkshopId = "4100000003", Title = "NSFW WP", ProjectJsonPath = @"X:\ws\3\project.json", ProjectRating = WallpaperContentRating.Mature, RefinedRating = ArchiveRating.Nsfw, RatingSource = RatingSource.Manual };
        var wAdult = new WallpaperInfo { WorkshopId = "4100000004", Title = "Adult WP", ProjectJsonPath = @"X:\ws\4\project.json", ProjectRating = WallpaperContentRating.Mature };
        var wUnk = new WallpaperInfo { WorkshopId = "4100000005", Title = "Unknown WP", ProjectJsonPath = @"X:\ws\5\project.json", ProjectRating = WallpaperContentRating.Unknown };

        var pack = WallpaperSharePack.Create("4-Tier", null, [wSafe, wMild, wNsfw, wAdult, wUnk], rules, null, _ => 1024, false, false, null);
        check(pack.Items.Single(i => i.WorkshopId == "4100000003").Rating == "Nsfw"
              && pack.Items.Single(i => i.WorkshopId == "4100000004").Rating == "Mature",
            "A1: WallpaperSharePack.Create emits distinct Nsfw and Mature codes");

        var reparsed = WallpaperSharePack.Parse(pack.ToJson());
        check(reparsed.Items.Single(i => i.WorkshopId == "4100000003").Rating == "Nsfw"
              && WallpaperSharePack.ParseArchiveRating(reparsed.Items.Single(i => i.WorkshopId == "4100000003").Rating) == ArchiveRating.Nsfw
              && WallpaperSharePack.ParseArchiveRating(reparsed.Items.Single(i => i.WorkshopId == "4100000004").Rating) == ArchiveRating.Adult,
            "A1: WallpaperSharePack.Parse round-trips Nsfw without collapsing it into Mature");

        var nsfwOnly = reparsed.SummarizeWorkGroups(new HashSet<ulong>(), WallpaperRatingFilter.Nsfw);
        var matureOnly = reparsed.SummarizeWorkGroups(new HashSet<ulong>(), WallpaperRatingFilter.Mature);
        check(nsfwOnly.SelectMany(g => g.WorkshopIds).SequenceEqual([4100000003UL])
              && matureOnly.SelectMany(g => g.WorkshopIds).SequenceEqual([4100000004UL]),
            "A1: SummarizeWorkGroups separates Nsfw and Mature filters accurately");

        // Backward compatibility with legacy 3-tier share pack JSON
        const string legacyJson = """
        {
          "format": "wallarchivist-share-pack-v1",
          "version": 1,
          "title": "Legacy",
          "items": [
            { "workshopId": "4100000010", "title": "G", "rating": "Everyone", "sizeBytes": 1 },
            { "workshopId": "4100000011", "title": "PG", "rating": "Questionable", "sizeBytes": 1 },
            { "workshopId": "4100000012", "title": "R18", "rating": "Mature", "sizeBytes": 1 }
          ]
        }
        """;
        var legacy = WallpaperSharePack.Parse(legacyJson);
        check(legacy.Items.Length == 3
              && WallpaperSharePack.ParseArchiveRating(legacy.Items[0].Rating) == ArchiveRating.Safe
              && WallpaperSharePack.ParseArchiveRating(legacy.Items[1].Rating) == ArchiveRating.Mild
              && WallpaperSharePack.ParseArchiveRating(legacy.Items[2].Rating) == ArchiveRating.Adult,
            "A1: Legacy 3-tier share packs remain fully readable");

        string dialogsCs = File.ReadAllText(Path.Combine(repoRoot, "WallArchivist", "Views", "WallpaperShareDialogs.cs"));
        check(dialogsCs.Contains("_rateNsfw", StringComparison.Ordinal)
              && dialogsCs.Contains("WallpaperRatingFilter.Nsfw", StringComparison.Ordinal)
              && dialogsCs.Contains("EffectiveArchiveRating", StringComparison.Ordinal)
              && dialogsCs.Contains("ParseArchiveRating", StringComparison.Ordinal)
              && !dialogsCs.Contains("大众级（G）", StringComparison.Ordinal)
              && !dialogsCs.Contains("家长指导级（PG-13）", StringComparison.Ordinal)
              && !dialogsCs.Contains("限制级／成人级（R-18）", StringComparison.Ordinal),
            "A1: WallpaperShareDialogs uses 4-tier ArchiveRating/Nsfw filtering with zero legacy rating tooltips");
    }

    private static void CheckA2VisualStyleIndexVaultMerge(string root, Action<bool, string> check)
    {
        string pcA = Path.Combine(root, "a2-pcA");
        string pcB = Path.Combine(root, "a2-pcB");
        Directory.CreateDirectory(pcA);
        Directory.CreateDirectory(pcB);

        var idxA = new VisualStyleIndex(pcA);
        idxA.UpsertBatch([
            new KeyValuePair<string, VisualStyleEntry>("workshop:1", new VisualStyleEntry
            {
                ColorTones = ["blue"], Brightness = "dark", Complexity = "minimal", StyleScales = ["anime-fresh"],
                PreviewWriteTicks = 100, PreviewLength = 10, AnalyzerVersion = 2, HasSemantic = true
            }),
            new KeyValuePair<string, VisualStyleEntry>("workshop:2", new VisualStyleEntry
            {
                ColorTones = ["orange"], Brightness = "bright", Complexity = "intricate", StyleScales = ["scifi-mecha"],
                PreviewWriteTicks = 200, PreviewLength = 20, AnalyzerVersion = 2, HasSemantic = true
            })
        ]);
        idxA.ApplyVisualOverrides([
            new KeyValuePair<string, ItemVisualPatch>("workshop:1", new ItemVisualPatch(ColorTones: ["purple"], Lock: true))
        ]);

        var idxB = new VisualStyleIndex(pcB);
        idxB.UpsertBatch([
            new KeyValuePair<string, VisualStyleEntry>("workshop:1", new VisualStyleEntry
            {
                ColorTones = ["pink"], Brightness = "balanced", Complexity = "moderate", StyleScales = ["chinese-ink"],
                PreviewWriteTicks = 300, PreviewLength = 30, AnalyzerVersion = 2, HasSemantic = true
            }),
            new KeyValuePair<string, VisualStyleEntry>("workshop:3", new VisualStyleEntry
            {
                ColorTones = ["monochrome"], Brightness = "dark", Complexity = "minimal", StyleScales = ["minimal-abstract"],
                PreviewWriteTicks = 150, PreviewLength = 15, AnalyzerVersion = 2, HasSemantic = true
            })
        ]);
        idxB.ApplyVisualOverrides([
            new KeyValuePair<string, ItemVisualPatch>("workshop:1", new ItemVisualPatch(StyleScales: ["chinese-ink"], Lock: true))
        ]);

        using var vault = new PersonalDataVaultService(pcB, Path.Combine(root, "a2-auto"));
        string zipB = Path.Combine(root, "a2-pcB" + PersonalDataVaultService.BackupExtension);
        vault.ExportBackupPackage(pcB, zipB);
        vault.ImportBackupPackage(zipB, pcA, VaultImportMode.Merge);

        var merged = new VisualStyleIndex(pcA);
        check(merged.TryGet("workshop:1", out var e1)
              && e1.ColorTones.SequenceEqual(["purple"])
              && e1.IsLocked(VisualStyleFieldLock.ColorTones)
              && e1.StyleScales.SequenceEqual(["chinese-ink"])
              && e1.IsLocked(VisualStyleFieldLock.StyleScales)
              && e1.Brightness == "balanced"
              && merged.TryGet("workshop:2", out _)
              && merged.TryGet("workshop:3", out _),
            "A2: Vault Merge merges visual-style-index.json preserving locks from both PCs, newer unlocked scans, and unique entries");
    }

    private static void CheckA3AndA13SourceGuards(string repoRoot, Action<bool, string> check)
    {
        string backupVm = File.ReadAllText(Path.Combine(repoRoot, "WallArchivist", "ViewModels", "MainViewModel.Backup.cs"));
        check(backupVm.Contains("_visualStyleIndex.Reload()", StringComparison.Ordinal)
              && backupVm.Contains("ReleaseArtworkCache()", StringComparison.Ordinal)
              && backupVm.Contains("theme.Draft = null", StringComparison.Ordinal)
              && backupVm.Contains("theme.Followed = null", StringComparison.Ordinal)
              && backupVm.Contains("theme.FollowedWallpaperKey = null", StringComparison.Ordinal)
              && backupVm.Contains("theme.DesktopPalette = null", StringComparison.Ordinal)
              && backupVm.Contains("ActivePresetId = null", StringComparison.Ordinal)
              && backupVm.Contains("WorkshopFilterPresetsStore.NotifyExternalFileChanged", StringComparison.Ordinal),
            "A3/A13: MainViewModel.Backup reloads _visualStyleIndex, clears ThemeService caches, clears stale ActivePresetId, and notifies WorkshopFilterPresetsStore");

        string mainPageBackup = File.ReadAllText(Path.Combine(repoRoot, "WallArchivist", "Views", "MainPage.Backup.cs"));
        string statsVault = File.ReadAllText(Path.Combine(repoRoot, "WallArchivist", "Views", "MainPage.StatsAndVault.cs"));
        string biliPresets = File.ReadAllText(Path.Combine(repoRoot, "WallArchivist", "Views", "BilibiliHarvestWindow.Presets.cs"));
        check(mainPageBackup.Contains("ApplyThemeResources()", StringComparison.Ordinal)
              && mainPageBackup.Contains("ReloadPresetsFromDisk()", StringComparison.Ordinal)
              && statsVault.Contains("ReloadPresetsFromDisk()", StringComparison.Ordinal)
              && biliPresets.Contains("internal void ReloadPresetsFromDisk()", StringComparison.Ordinal),
            "A13: MainPage.Backup and StatsAndVault refresh theme resources and reload BilibiliHarvestWindow presets");
    }

    private static void CheckA4VaultAppearanceArtworkAndRollback(string root, Action<bool, string> check)
    {
        string src = Path.Combine(root, "a4-src");
        string dst = Path.Combine(root, "a4-dst");
        Directory.CreateDirectory(src);
        Directory.CreateDirectory(dst);

        string artId = Guid.NewGuid().ToString("N");
        byte[] fakePng = [137, 80, 78, 71, 13, 10, 26, 10, 1, 2, 3, 4];
        Directory.CreateDirectory(ThemePresetStore.ArtworkDirectoryPath(src));
        File.WriteAllBytes(ThemePresetStore.PresetArtworkPath(src, artId), fakePng);
        // Active personal theme artwork NOT saved in theme-presets.json
        new AppearanceSettings { Scene = SceneTheme.CustomId, ArtworkId = artId, ArtworkTint = "#112233" }.Save(src);

        using var vault = new PersonalDataVaultService(src, Path.Combine(root, "a4-auto"));
        string zipPath = Path.Combine(root, "a4" + PersonalDataVaultService.BackupExtension);
        var manifest = vault.ExportBackupPackage(src, zipPath);
        check(manifest.Files.Any(f => string.Equals(f.RelativePath, $"theme-presets/{artId}.png", StringComparison.OrdinalIgnoreCase)),
            "A4: Vault export collects personal appearance.json ArtworkId even when not referenced by theme-presets.json");

        vault.ImportBackupPackage(zipPath, dst, VaultImportMode.Replace);
        check(File.Exists(ThemePresetStore.PresetArtworkPath(dst, artId)),
            "A4: Vault Replace restores unsaved personal appearance artwork");

        string vaultCs = File.ReadAllText(Path.Combine(LocateRepoRoot(), "WallArchivist", "Services", "PersonalDataVaultService.cs"));
        int rollbackStart = vaultCs.IndexOf("TryRestoreFromRollbackArchive", StringComparison.Ordinal);
        int rollbackEnd = rollbackStart >= 0 ? vaultCs.IndexOf("internal void RequestDebouncedAutoBackup", rollbackStart, StringComparison.Ordinal) : -1;
        string rollbackBody = rollbackStart >= 0 && rollbackEnd > rollbackStart ? vaultCs[rollbackStart..rollbackEnd] : "";
        check(rollbackBody.Contains("CleanupStalePresetArtwork(targetProfile, restoredSet)", StringComparison.Ordinal),
            "A4: TryRestoreFromRollbackArchive cleans up extra theme-presets/*.png left by failed Replace");
    }

    private static void CheckA5MetadataFieldLevelMerge(string root, Action<bool, string> check)
    {
        string pcA = Path.Combine(root, "a5-pcA");
        string pcB = Path.Combine(root, "a5-pcB");
        Directory.CreateDirectory(pcA);
        Directory.CreateDirectory(pcB);

        const string k1 = "workshop:5100000001";
        const string k2 = "workshop:5100000002";
        const string k3 = "workshop:5100000003";

        // Local k1 has Alias + Groups, missing RefinedRating; k2 has manual Mild; k3 explicitly cleared display name ("")
        File.WriteAllText(Path.Combine(pcA, "metadata.json"), $$"""
        {
          "{{k1}}": { "Alias": "LocalAlias", "IsR18": false, "Groups": ["Desk"] },
          "{{k2}}": { "Alias": "Local2", "IsR18": false, "RefinedRating": "Mild", "RatingSource": "Manual" },
          "{{k3}}": { "Alias": "OldLegacy", "DisplayNameOverride": "", "IsR18": false }
        }
        """, new UTF8Encoding(false));

        // Imported k1 has RefinedRating=Nsfw + RatingSource=Manual; k2 has Adult (should NOT overwrite local Mild); k3 has Alias + Groups
        File.WriteAllText(Path.Combine(pcB, "metadata.json"), $$"""
        {
          "{{k1}}": { "Alias": "ImportedAlias", "IsR18": false, "RefinedRating": "Nsfw", "RatingSource": "Manual", "Groups": ["Other"] },
          "{{k2}}": { "Alias": "Imp2", "IsR18": false, "RefinedRating": "Adult", "RatingSource": "AiPatch" },
          "{{k3}}": { "Alias": "Imp3", "DisplayNameOverride": "ShouldNotOverride", "IsR18": false, "Groups": ["ImportedGroup"] }
        }
        """, new UTF8Encoding(false));

        using var vault = new PersonalDataVaultService(pcB, Path.Combine(root, "a5-auto"));
        string zipB = Path.Combine(root, "a5" + PersonalDataVaultService.BackupExtension);
        vault.ExportBackupPackage(pcB, zipB);
        vault.ImportBackupPackage(zipB, pcA, VaultImportMode.Merge);

        var fav = new FavoritesService(pcA);
        var map = fav.GetAllMetadataMap();
        check(map[k1].Alias == "LocalAlias"
              && map[k1].Groups?.SequenceEqual(["Desk"]) == true
              && map[k1].RefinedRating == ArchiveRating.Nsfw
              && map[k1].RatingSource == RatingSource.Manual,
            "A5: Vault Merge preserves local Alias/Groups while filling missing RefinedRating and RatingSource");
        check(map[k2].RefinedRating == ArchiveRating.Mild
              && map[k2].RatingSource == RatingSource.Manual,
            "A5: Vault Merge preserves local RefinedRating when both sides have one");
        check(map[k3].DisplayNameOverride == ""
              && map[k3].Groups?.SequenceEqual(["ImportedGroup"]) == true,
            "A5: Vault Merge preserves explicit empty DisplayNameOverride while filling missing Groups");
    }

    private static void CheckA10SetRefinedRatingBatchFailureTransparency(string root, string repoRoot, Action<bool, string> check)
    {
        string dir = Path.Combine(root, "a10");
        Directory.CreateDirectory(dir);
        string metaPath = Path.Combine(dir, "metadata.json");
        File.WriteAllText(metaPath, "{}", new UTF8Encoding(false));
        File.SetAttributes(metaPath, FileAttributes.ReadOnly);

        var svc = new FavoritesService(dir);
        bool threw = false;
        int eventsFired = 0;
        svc.DataChanged += (_, _) => eventsFired++;
        try
        {
            svc.SetRefinedRatingBatch([("workshop:6100000001", ArchiveRating.Nsfw, RatingSource.Manual)]);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            threw = true;
        }
        finally
        {
            try { File.SetAttributes(metaPath, FileAttributes.Normal); } catch { }
        }
        check(threw && eventsFired == 0,
            "A10: FavoritesService.SetRefinedRatingBatch propagates write failures without firing DataChanged");

        string vmCs = File.ReadAllText(Path.Combine(repoRoot, "WallArchivist", "ViewModels", "MainViewModel.cs"));
        int setIdx = vmCs.IndexOf("internal int SetWallpapersArchiveRating(", StringComparison.Ordinal);
        int undoIdx = setIdx >= 0 ? vmCs.IndexOf("UndoManager.Push(desc", setIdx, StringComparison.Ordinal) : -1;
        int applyIdx = setIdx >= 0 ? vmCs.IndexOf("ApplyPersistedRatingChanges(changes, snapshot", setIdx, StringComparison.Ordinal) : -1;
        check(applyIdx > setIdx && undoIdx > applyIdx,
            "A10: MainViewModel persists rating changes before mutating memory or pushing Undo");
    }

    private static void CheckA11SearchRatingAliases(Action<bool, string> check)
    {
        check(WallpaperContentRatings.ParseArchiveRatingAlias("r15") == ArchiveRating.Mild
              && WallpaperContentRatings.ParseArchiveRatingAlias("r-15") == ArchiveRating.Mild,
            "A11: ParseArchiveRatingAlias supports r15 and r-15");

        var wpSafe = new WallpaperInfo { Title = "Safe", ProjectRating = WallpaperContentRating.Everyone };
        var wpMild = new WallpaperInfo { Title = "Mild", ProjectRating = WallpaperContentRating.Questionable };
        var wpNsfw = new WallpaperInfo { Title = "Nsfw", ProjectRating = WallpaperContentRating.Mature, RefinedRating = ArchiveRating.Nsfw, RatingSource = RatingSource.Manual };
        var wpAdult = new WallpaperInfo { Title = "Adult", ProjectRating = WallpaperContentRating.Mature };

        static bool Match(string q, WallpaperInfo wp) =>
            WallpaperSearchQuery.Parse(q).Matches(new WallpaperSearchContext(wp, null, [], s => s, false, false, false, 0));

        check(!Match("-adult", wpAdult) && Match("-adult", wpSafe)
              && !Match("-mild", wpMild) && Match("-mild", wpSafe)
              && !Match("-safe", wpSafe) && Match("-safe", wpMild)
              && !Match("-g", wpSafe) && Match("-g", wpMild)
              && !Match("-everyone", wpSafe) && Match("-everyone", wpNsfw)
              && !Match("-r-18", wpAdult) && Match("-r-18", wpNsfw)
              && !Match("-pg-13", wpMild) && Match("-pg-13", wpSafe),
            "A11: Negated shorthand rating filters exclude all documented aliases");

        check(Match("is:r-18", wpAdult) && !Match("is:r-18", wpNsfw)
              && Match("is:限制级", wpAdult)
              && Match("is:pg13", wpMild)
              && Match("is:pg-13", wpMild)
              && Match("is:questionable", wpMild),
            "A11: is: state queries recognize r-18, 限制级, pg13, pg-13, and questionable");
    }

    private static void CheckA12MoodRejectedAndNoEmptyStub(Action<bool, string> check)
    {
        var baseRules = ClassificationRules.Parse("""{ "version": 1 }""");
        bool patchRejectedMoods = false;
        try { _ = baseRules.MergeWithPatch("""{"version":1,"items":{"123456":{"visual":{"moods":["chill"]}}}}"""); }
        catch (InvalidDataException) { patchRejectedMoods = true; }

        bool patchRejectedMood = false;
        try { _ = baseRules.MergeWithPatch("""{"version":1,"items":{"123456":{"visual":{"mood":"calm"}}}}"""); }
        catch (InvalidDataException) { patchRejectedMood = true; }

        bool parseRejectedMoods = false;
        try { _ = ClassificationRules.Parse("""{"version":1,"items":{"123456":{"visual":{"moods":["chill"]}}}}"""); }
        catch (InvalidDataException) { parseRejectedMoods = true; }

        check(patchRejectedMoods && patchRejectedMood && parseRejectedMoods,
            "A12: ClassificationRules rejects removed mood and moods fields in both patch and full payloads");

        var (mergedEmpty, summaryEmpty) = baseRules.MergeWithPatch("""{"version":1,"items":{"123456":{"visual":{}}}}""");
        check((mergedEmpty.Items is null || !mergedEmpty.Items.ContainsKey("123456"))
              && summaryEmpty.UpsertedItems == 0
              && summaryEmpty.VisualOverrides == 0,
            "A12: Empty visual patch never writes an empty {} stub or inflates UpsertedItems");
    }

    private static void CheckA13LibraryBackupAndWorkshopPresetGuard(string root, Action<bool, string> check)
    {
        string profileA = Path.Combine(root, "a13-libA");
        string profileB = Path.Combine(root, "a13-libB");
        Directory.CreateDirectory(profileA);
        Directory.CreateDirectory(profileB);

        string artId = Guid.NewGuid().ToString("N");
        byte[] fakePng = [137, 80, 78, 71, 13, 10, 26, 10, 7, 8, 9];
        Directory.CreateDirectory(ThemePresetStore.ArtworkDirectoryPath(profileA));
        File.WriteAllBytes(ThemePresetStore.PresetArtworkPath(profileA, artId), fakePng);
        new AppearanceSettings { Scene = SceneTheme.CustomId, ArtworkId = artId, ArtworkTint = "#224466", Mode = ThemePreference.Dark }.Save(profileA);

        var storeA = new LibraryBackupStore(profileA);
        string backupPath = Path.Combine(root, "a13-backup.json");
        storeA.Export(backupPath, """{"version":1}""");
        var read = LibraryBackupStore.Read(backupPath);
        check(read.Files.ContainsKey(AppearanceSettings.FileName)
              && read.PresetArtworkBase64?.ContainsKey($"theme-presets/{artId}.png") == true,
            "A13: LibraryBackupStore captures appearance.json and referenced personal artwork");

        var storeB = new LibraryBackupStore(profileB);
        storeB.Restore(read, """{"version":1}""", []);
        var restoredAppearance = AppearanceSettings.Read(profileB);
        check(restoredAppearance.Personal
              && string.Equals(restoredAppearance.ArtworkId, artId, StringComparison.OrdinalIgnoreCase)
              && File.Exists(ThemePresetStore.PresetArtworkPath(profileB, artId)),
            "A13: LibraryBackupStore restores appearance.json and personal artwork into target profile");

        // WorkshopFilterPresetsStore close-time overwrite protection after external Vault restore
        string wsDir = Path.Combine(root, "a13-ws");
        Directory.CreateDirectory(wsDir);
        var openWindowStore = new WorkshopFilterPresetsStore(wsDir);
        openWindowStore.UpsertPreset("OldPreset", new WorkshopSearchQuery());
        var otherStore = new WorkshopFilterPresetsStore(wsDir);
        otherStore.Load();
        otherStore.DeletePreset("OldPreset");
        otherStore.UpsertPreset("RestoredPreset", new WorkshopSearchQuery());
        WorkshopFilterPresetsStore.NotifyExternalFileChanged(Path.Combine(wsDir, WorkshopFilterPresetsStore.FileName));

        openWindowStore.SaveLastBrowseState(WorkshopBrowseSort.TopRated, [], [], false, activePresetId: "stale-id");
        var finalDoc = new WorkshopFilterPresetsStore(wsDir).Load();
        check(finalDoc.Presets.Any(p => p.Name == "RestoredPreset")
              && finalDoc.Presets.All(p => p.Name != "OldPreset")
              && finalDoc.ActivePresetId is null,
            "A13: WorkshopFilterPresetsStore.SaveLastBrowseState reloads restored presets after external change without overwriting");
    }

    private sealed class StubPreviewGateway : IWorkshopSearchGateway
    {
        public Task<IReadOnlyDictionary<string, IReadOnlyList<WorkshopRemoteItem>>> BatchSearchGroupedAsync(IReadOnlyList<string> queries, int maxPerQuery, WorkshopSearchSort sort, string? requiredTypeTag, WallpaperRatingFilter ratingFilter, IProgress<string>? progress, CancellationToken ct) =>
            Task.FromResult<IReadOnlyDictionary<string, IReadOnlyList<WorkshopRemoteItem>>>(new Dictionary<string, IReadOnlyList<WorkshopRemoteItem>>());
        public Task<WorkshopSearchPage> SearchAsync(string query, WorkshopSearchSort sort, string? requiredTypeTag, WallpaperRatingFilter ratingFilter, uint page, CancellationToken ct) =>
            Task.FromResult(new WorkshopSearchPage([], 0, 1));
        public Task<WorkshopDetailsLookupResult> QueryByIdsAsync(IReadOnlyList<ulong> ids, bool expandCollections, IProgress<string>? progress, CancellationToken ct) =>
            Task.FromResult(new WorkshopDetailsLookupResult(
                ids.Select(id => new WorkshopRemoteItem(
                    Id: id,
                    Title: $"Item {id}",
                    CleanDescription: "",
                    OwnerSteamId: 0,
                    CreatedUnix: 0,
                    UpdatedUnix: 0,
                    FileSizeBytes: 100,
                    VotesUp: 0,
                    VotesDown: 0,
                    Score: 0,
                    Subscriptions: 0,
                    Favorites: 0,
                    Tags: [],
                    PreviewUrl: $"https://example.com/{id}.jpg",
                    Rating: WallpaperContentRating.Everyone,
                    WallpaperType: "scene",
                    Resolution: null,
                    SourceHint: null,
                    IsSubscribedOnSteam: false,
                    IsInstalledOnSteam: false)).ToArray(),
                [], 0));
        public Task<byte[]?> DownloadPreviewBytesAsync(string previewUrl, CancellationToken ct) =>
            Task.FromResult<byte[]?>([1, 2, 3, 4]);
        public Task<DecodedImageBuffer?> DecodeImageBytesAsync(byte[] encodedBytes, CancellationToken ct) =>
            Task.FromResult<DecodedImageBuffer?>(null);
        public Task<WorkshopSubscribeResult> SubscribeAsync(IReadOnlyList<ulong> ids, bool expandCollections, bool triggerDownload, IProgress<int>? progress, CancellationToken ct) =>
            Task.FromResult(new WorkshopSubscribeResult(new HashSet<ulong>(), new HashSet<ulong>(), new HashSet<ulong>(), new HashSet<ulong>(), new HashSet<ulong>()));
        public bool IsLocallyInstalled(ulong workshopId) => false;
        public string? GetCachedAuthorName(ulong ownerSteamId) => null;
    }

    private static void CheckA14ScreenshotCoordinatorBoundedCaches(Action<bool, string> check)
    {
        var bgra = new byte[32 * 32 * 4];
        for (int y = 0; y < 32; y++)
        {
            for (int x = 0; x < 32; x++)
            {
                int o = (y * 32 + x) * 4;
                bgra[o] = (byte)(x * 8);
                bgra[o + 1] = (byte)(y * 8);
                bgra[o + 2] = (byte)((x + y) * 4);
                bgra[o + 3] = 255;
            }
        }
        var profile = ScreenshotVisualScorer.CreateProfile(bgra, 32, 32);
        check(profile is not null, "A14: Synthetic 32x32 gradient produces valid CoverVisualProfile");

        var coordinator = new ScreenshotImportCoordinator(new StubPreviewGateway());
        for (int i = 1; i <= 95; i++)
        {
            ulong id = 7000000000UL + (ulong)i;
            var card = new ScreenshotSourceCard
            {
                Key = $"c{i}",
                BatchNumber = 1,
                CardIndexInBatch = i,
                SourceLabel = "test",
                CoverRect = new PixelRect(0, 0, 32, 32),
                IsTruncated = false,
                CoverWidth = 32,
                CoverHeight = 32,
                CoverBgra = bgra,
                CoverProfile = profile,
                Analysis = ScreenshotTitleCleaner.Analyze($"https://steamcommunity.com/sharedfiles/filedetails/?id={id}"),
                EditableQuery = id.ToString()
            };
            coordinator.SearchSingleCardAsync(card, WorkshopSearchSort.Relevance, null, WallpaperRatingFilter.All, 3, CancellationToken.None).GetAwaiter().GetResult();
        }

        bool oldestEvicted = !coordinator.TryGetCachedPreviewBytes(7000000001UL, out _);
        bool newestCached = coordinator.TryGetCachedPreviewBytes(7000000095UL, out _);
        coordinator.ClearAll();
        bool clearedNewest = !coordinator.TryGetCachedPreviewBytes(7000000095UL, out _);
        check(oldestEvicted && newestCached && clearedNewest,
            "A14: ScreenshotImportCoordinator bounds _previewBytesCache and ClearAll clears cached previews");
    }

    private static void CheckA15BuiltInScenePresetClearsArtworkId(string repoRoot, Action<bool, string> check)
    {
        string artId = Guid.NewGuid().ToString("N");
        var normalizedPreset = new ThemePresetSettings { Scene = "city", ArtworkId = artId }.Normalize();
        string themePresetsCs = File.ReadAllText(Path.Combine(repoRoot, "WallArchivist", "Services", "ThemeService.Presets.cs"));
        check(normalizedPreset.ArtworkId is null
              && themePresetsCs.Contains("ArtworkId = null", StringComparison.Ordinal),
            "A15: Built-in scene settings and normalized presets clear stale ArtworkId");
    }

    private static void CheckA21NamingAndFullImportRatingNotice(string repoRoot, Action<bool, string> check)
    {
        var diff = new ClassificationImpactDiff([], 0, [], 0, 0, 0, [], StrippedRatingOverrides: 3);
        string summary = diff.FormatReadableSummary();
        check(summary.Contains("3", StringComparison.Ordinal),
            "A21: ClassificationImpactDiff.FormatReadableSummary surfaces stripped rating overrides");

        string namingCs = File.ReadAllText(Path.Combine(repoRoot, "WallArchivist", "Views", "WallpaperNamingDialog.cs"));
        string classVmCs = File.ReadAllText(Path.Combine(repoRoot, "WallArchivist", "ViewModels", "MainViewModel.Classification.cs"));
        check(namingCs.Contains("new(FacetKind.Rating)", StringComparison.Ordinal)
              && classVmCs.Contains("LastImportStrippedRatingOverrides", StringComparison.Ordinal)
              && classVmCs.Contains("StrippedRatingOverrides = strippedRatingOverrides", StringComparison.Ordinal),
            "A21: WallpaperNamingDialog supports FacetKind.Rating and MainViewModel.Classification surfaces stripped rating overrides");
    }

    private static void CheckB7HygieneAndBoundedFifoCache(string repoRoot, Action<bool, string> check)
    {
        // BoundedFifoCache direct FIFO semantics & bounds checks
        bool invalidCapRejected = false;
        try { _ = new BoundedFifoCache<string, int>(0); }
        catch (ArgumentOutOfRangeException) { invalidCapRejected = true; }

        var cache = new BoundedFifoCache<string, int>(2, StringComparer.OrdinalIgnoreCase);
        cache.Set("a", 1);
        cache.Set("b", 2);
        cache.Set("A", 10); // overwrite preserves FIFO order
        cache.Set("c", 3);  // evicts "a", keeps "b" and "c"
        bool fifoOk = invalidCapRejected
            && !cache.ContainsKey("a")
            && cache.TryGetValue("b", out int bv) && bv == 2
            && cache.TryGetValue("c", out int cv) && cv == 3;
        cache.Clear();
        check(fifoOk && !cache.ContainsKey("b") && !cache.ContainsKey("c"),
            "B7: BoundedFifoCache enforces FIFO eviction, case-insensitive overwrite order, and Clear()");

        // DesktopGlass.Stop unsubscribes _watch.Tick cleanly
        string desktopGlassCs = File.ReadAllText(Path.Combine(repoRoot, "WallArchivist", "Services", "DesktopGlass.cs"));
        check(desktopGlassCs.Contains("_watch.Tick += OnWatchTick;", StringComparison.Ordinal)
              && desktopGlassCs.Contains("_watch.Tick -= OnWatchTick;", StringComparison.Ordinal)
              && desktopGlassCs.Contains("internal void Stop(bool failed = false)", StringComparison.Ordinal)
              && desktopGlassCs.Contains("StopWatch();", StringComparison.Ordinal)
              && !desktopGlassCs.Contains("_watch.Tick += (_, _) => Check();", StringComparison.Ordinal),
            "B7: DesktopGlass.Stop unsubscribes named _watch.Tick handler via StopWatch()");

        // Dead fields removed, Dispose() used, duplicate DisableBorder removed
        string biliCs = File.ReadAllText(Path.Combine(repoRoot, "WallArchivist", "Views", "BilibiliHarvestWindow.xaml.cs"));
        string statsCs = File.ReadAllText(Path.Combine(repoRoot, "WallArchivist", "Views", "UsageStatsWindow.cs"));
        string deckCs = File.ReadAllText(Path.Combine(repoRoot, "WallArchivist", "Views", "RandomPickDeckWindow.xaml.cs"));
        string inputCs = File.ReadAllText(Path.Combine(repoRoot, "WallArchivist", "Views", "InputDialog.xaml.cs"));
        string toastCs = File.ReadAllText(Path.Combine(repoRoot, "WallArchivist", "Views", "ToastNotificationWindow.xaml.cs"));
        check(!biliCs.Contains("_whiteBrush", StringComparison.Ordinal)
              && !statsCs.Contains("_pillDarkBgBrush", StringComparison.Ordinal)
              && !statsCs.Contains("_pillWhiteFgBrush", StringComparison.Ordinal)
              && deckCs.Contains("_textShadowHelper?.Dispose()", StringComparison.Ordinal)
              && !inputCs.Contains("WindowChrome.DisableBorder(this)", StringComparison.Ordinal)
              && !toastCs.Contains("WindowChrome.DisableBorder(this)", StringComparison.Ordinal),
            "B7: Unused brushes removed, RandomPickDeck disposes TextShadowHelper, and duplicate DisableBorder calls removed");

        // All 9 target Flyout sites go through UiFlyouts.Decorate
        (string RelPath, int ExpectedCount)[] decoratedFlyoutFiles =
        [
            ("WallArchivist/Views/MainPage.Appearance.cs", 1),
            ("WallArchivist/Views/BilibiliHarvestWindow.FilterBar.cs", 1),
            ("WallArchivist/Views/MainPage.PersonalTheme.cs", 1),
            ("WallArchivist/Views/MainPage.Shortcuts.cs", 1),
            ("WallArchivist/Views/WallpaperConfigPanel.Controls.cs", 2),
            ("WallArchivist/Views/WallpaperConfigPanel.cs", 1),
            ("WallArchivist/Views/WallpaperConfigPanel.StudioV2.cs", 1),
            ("WallArchivist/Views/WorkshopSubscribeDialog.Screenshot.cs", 1),
        ];
        bool allDecorated = true;
        foreach (var (rel, expected) in decoratedFlyoutFiles)
        {
            string src = File.ReadAllText(Path.Combine(repoRoot, rel.Replace('/', Path.DirectorySeparatorChar)));
            int totalNew = src.Split("new Flyout", StringSplitOptions.None).Length - 1;
            int totalDecorated = src.Split("UiFlyouts.Decorate(new Flyout", StringSplitOptions.None).Length - 1;
            if (totalNew != expected || totalDecorated != expected)
                allDecorated = false;
        }
        check(allDecorated, "B7: All 9 target Flyout creation sites are wrapped with UiFlyouts.Decorate()");

        // B6 batch tag toasts use inline Undo button bound to UndoManager.PeekToken + MatchesTop
        string batchActionsCs = File.ReadAllText(Path.Combine(repoRoot, "WallArchivist", "Views", "MainPage.BatchActions.cs"));
        int inlineCalls = batchActionsCs.Split("ShowBatchUndoToast(", StringSplitOptions.None).Length - 1;
        check(inlineCalls >= 4 // 1 declaration + 3 call sites
              && batchActionsCs.Contains("ViewModel.UndoManager.PeekToken", StringComparison.Ordinal)
              && batchActionsCs.Contains("ViewModel.UndoManager.MatchesTop(token)", StringComparison.Ordinal)
              && batchActionsCs.Contains("PerformUndo();", StringComparison.Ordinal),
            "B6: All 3 batch tag toasts expose inline Undo action guarded by PeekToken/MatchesTop");
    }
}
