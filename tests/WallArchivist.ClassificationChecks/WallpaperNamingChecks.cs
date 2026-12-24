using WallArchivist.Classification;
using WallArchivist.Services;

internal static class WallpaperNamingChecks
{
    internal static void Run(string profile, FavoritesService favorites, string project, Action<bool, string> check)
    {
        var wallpaper = new WallpaperInfo { ProjectJsonPath = project, Title = "雨夜", Alias = "Kept title" };
        var work = new ClassificationTag(new(FacetKind.Work, "waves"), "鸣潮", "");
        var character = new ClassificationTag(new(FacetKind.Character, "waves/shore"), "鸣潮 › 守岸人", "", NameInWork: "守岸人");
        var rule = new WallpaperNamingRule(WallpaperNamingMode.Prefix, [FacetKind.Character, FacetKind.Work],
            " · ", RequireAllKinds: true, Overwrite: false);
        check(rule.Preview([wallpaper], _ => [work, character]) is { Preserved: 1, Changes.Count: 0 },
            "Existing names are protected by default");

        rule = rule with { Overwrite = true };
        var preview = rule.Preview([wallpaper, wallpaper], _ => [work, character]);
        check(preview.Changes is [{ Before: "Kept title", After: "守岸人 · 鸣潮 · 雨夜" }],
            "The prefix uses ordered tags and the original name and deduplicates wallpaper paths");
        check(rule.Preview([wallpaper], _ => [work]) is { MissingTags: 1, Changes.Count: 0 },
            "Requiring all kinds skips missing tags");
        var replace = rule with { Mode = WallpaperNamingMode.Replace, RequireAllKinds = false };
        check(replace.Preview([wallpaper], _ => [work]).Changes is [{ After: "鸣潮" }],
            "Replacement can use only the available tags");

        string metadataPath = Path.Combine(profile, "metadata.json");
        var change = preview.Changes.Single();
        var saved = favorites.SetDisplayNames(new Dictionary<string, (string?, string?)>
        {
            [project] = (change.Previous, change.Name)
        });
        check(saved[project] is { Alias: "Kept title", CustomDisplayName: "守岸人 · 鸣潮 · 雨夜" },
            "Saving retains the original classification alias");
        wallpaper.DisplayNameOverride = saved[project].DisplayNameOverride;
        check(rule.Preview([wallpaper], _ => [work, character]) is { Unchanged: 1, Changes.Count: 0 },
            "Repeating a naming rule does not stack prefixes");

        favorites.SetR18(project, true);
        favorites.AddGroupToWallpaper(project, "Another");
        favorites.RemoveGroupFromWallpaper(project, "Another");
        check(favorites.GetAllMetadataMap()[project] is { CustomDisplayName: "守岸人 · 鸣潮 · 雨夜", RefinedRating: ArchiveRating.Adult, RatingSource: RatingSource.Manual }
            && favorites.IsR18(project)
            && favorites.GetGroups(project)?.SequenceEqual(["Keep"]) == true,
            "Other metadata edits preserve display names");

        string before = File.ReadAllText(metadataPath);
        try
        {
            favorites.SetDisplayNames(new Dictionary<string, (string?, string?)>
            {
                [Path.Combine(profile, "unused.json")] = (null, "new"),
                [project] = ("stale", "new")
            });
            throw new Exception("Accepted a stale naming preview.");
        }
        catch (InvalidOperationException)
        {
            check(File.ReadAllText(metadataPath) == before, "A stale preview cannot partially rename other wallpapers");
        }

        var restore = rule with { Mode = WallpaperNamingMode.Restore };
        var reset = restore.Preview([wallpaper], _ => []).Changes.Single();
        favorites.SetDisplayNames(new Dictionary<string, (string?, string?)> { [project] = (reset.Previous, reset.Name) });
        var reloaded = new FavoritesService().GetAllMetadataMap()[project];
        check(reloaded is { Alias: "Kept title", CustomDisplayName: null, RefinedRating: ArchiveRating.Adult, RatingSource: RatingSource.Manual }
            && File.ReadAllText(metadataPath + ".previous") == before,
            "Restoring the original title survives restart and leaves a metadata backup");

        // Smart deduplication and context-aware display prefix checks
        var echoWork = new ClassificationTag(new(FacetKind.Work, "echocalypse"), "绯色回响", "", ["绯色回响", "echocalypse"]);
        var nightingale = new ClassificationTag(new(FacetKind.Character, "echocalypse/nightingale"), "绯色回响 › 夜莺", "",
            ["夜莺", "nightingale"], NameInWork: "夜莺");
        var topicWork = new ClassificationTag(new(FacetKind.Work, "topic-anime-characters"), "题材 · 动漫人物", "");
        var phrolova = new ClassificationTag(new(FacetKind.Character, "waves/phrolova"), "鸣潮 › 弗洛洛", "",
            ["弗洛洛", "phrolova"], NameInWork: "弗洛洛");

        var dupTitleWallpaper = new WallpaperInfo { ProjectJsonPath = Path.Combine(profile, "dup.json"), Title = "夜莺_圣约奏章" };
        var singleCharRule = new WallpaperNamingRule(WallpaperNamingMode.Prefix, [FacetKind.Character], " · ", true, true);
        check(singleCharRule.Preview([dupTitleWallpaper], _ => [echoWork, nightingale]) is { Unchanged: 1, Changes.Count: 0 },
            "Batch prefix skips a character label already present inside the original title");
        var workAndCharRule = new WallpaperNamingRule(WallpaperNamingMode.Prefix, [FacetKind.Work, FacetKind.Character], " · ", true, true);
        check(workAndCharRule.Preview([dupTitleWallpaper], _ => [echoWork, nightingale]).Changes is [{ After: "绯色回响 · 夜莺_圣约奏章" }],
            "Batch prefix prepends only missing facets while keeping RequireAllKinds satisfied");

        var cleanWallpaper = new WallpaperInfo { ProjectJsonPath = Path.Combine(profile, "clean.json"), Title = "圣约奏章" };
        var defaults = WallpaperDisplayPrefixSettings.Default;
        var workFilter = new FacetKey[] { echoWork.Key };
        var charFilters = new FacetKey[] { echoWork.Key, nightingale.Key };
        check(defaults.FormatDisplayTitle(cleanWallpaper, [echoWork, nightingale], WallpaperDisplayContext.RootSingle, []) == "绯色回响 · 夜莺 · 圣约奏章",
            "Root singletons show work and character prefixes by default");
        check(defaults.FormatDisplayTitle(cleanWallpaper, [echoWork, nightingale], WallpaperDisplayContext.WorkSingle, workFilter) == "夜莺 · 圣约奏章",
            "Work-level singletons omit the parent work and show the character prefix");
        check(defaults.FormatDisplayTitle(cleanWallpaper, [echoWork, nightingale], WallpaperDisplayContext.InsideCharacterFolder, charFilters) == "圣约奏章",
            "Wallpapers inside a character folder show no automatic prefix by default");
        check(defaults.FormatDisplayTitle(cleanWallpaper, [echoWork, nightingale], WallpaperDisplayContext.FlatView, []) == "夜莺 · 圣约奏章",
            "Flat view defaults to the character prefix");
        check(defaults.FormatDisplayTitle(dupTitleWallpaper, [echoWork, nightingale], WallpaperDisplayContext.RootSingle, []) == "绯色回响 · 夜莺_圣约奏章"
            && defaults.FormatDisplayTitle(dupTitleWallpaper, [echoWork, nightingale], WallpaperDisplayContext.WorkSingle, workFilter) == "夜莺_圣约奏章",
            "Smart deduplication skips labels already contained in the title across contexts");

        var bracketed = defaults with { Format = WallpaperPrefixFormat.FullwidthBrackets };
        check(bracketed.FormatDisplayTitle(cleanWallpaper, [echoWork, nightingale], WallpaperDisplayContext.RootSingle, []) == "【绯色回响 · 夜莺】圣约奏章",
            "Fullwidth bracket prefix style formats cleanly");

        var englishWallpaper = new WallpaperInfo { ProjectJsonPath = Path.Combine(profile, "en.json"), Title = "Phrolova 4K" };
        check(defaults.FormatDisplayTitle(englishWallpaper, [phrolova], WallpaperDisplayContext.FlatView, []) == "Phrolova 4K"
            && (defaults with { SkipAliasMatches = false }).FormatDisplayTitle(englishWallpaper, [phrolova], WallpaperDisplayContext.FlatView, []) == "弗洛洛 · Phrolova 4K",
            "SkipAliasMatches defaults to true and can be turned off to require Chinese name matches");

        var miku = new ClassificationTag(new(FacetKind.Character, "vocaloid/miku"), "初音与 VOCALOID › 初音未来", "",
            ["初音未来", "初音", "miku", "雪ミク", "snow miku"], NameInWork: "初音未来");
        var vocaloidWork = new ClassificationTag(new(FacetKind.Work, "vocaloid"), "初音与 VOCALOID", "",
            ["初音", "vocaloid", "miku"]);
        var mikuShortWallpaper = new WallpaperInfo { ProjectJsonPath = Path.Combine(profile, "miku5k.json"), Title = "5k初音" };
        var mikuJapaneseWallpaper = new WallpaperInfo { ProjectJsonPath = Path.Combine(profile, "mikujp.json"), Title = "雪ミク2018" };
        check((defaults with { SkipAliasMatches = false }).FormatDisplayTitle(mikuShortWallpaper, [vocaloidWork, miku], WallpaperDisplayContext.WorkSingle, [vocaloidWork.Key]) == "5k初音"
            && defaults.FormatDisplayTitle(mikuJapaneseWallpaper, [vocaloidWork, miku], WallpaperDisplayContext.WorkSingle, [vocaloidWork.Key]) == "雪ミク2018",
            "Han aliases skip redundant prefixes even when SkipAliasMatches is off, and default SkipAliasMatches skips foreign aliases like 雪ミク");

        check(defaults.FormatDisplayTitle(cleanWallpaper, [echoWork, nightingale], WallpaperDisplayContext.WorkSingle, workFilter,
                uniformScopeTags: new HashSet<FacetKey> { nightingale.Key }) == "圣约奏章",
            "Uniform scope tags suppress redundant character prefixes in single-character flattened folders");

        var frieren = new ClassificationTag(new(FacetKind.Character, "frieren/frieren"), "葬送的芙莉莲 › 芙莉莲", "", ["芙莉莲"], NameInWork: "芙莉莲");
        var fern = new ClassificationTag(new(FacetKind.Character, "frieren/fern"), "葬送的芙莉莲 › 费伦", "", ["费伦"], NameInWork: "费伦");
        var frierenWork = new ClassificationTag(new(FacetKind.Work, "frieren"), "葬送的芙莉莲", "");
        check(defaults.FormatDisplayTitle(cleanWallpaper, [frierenWork, frieren], WallpaperDisplayContext.WorkSingle, [frierenWork.Key],
                folderNames: ["葬送的芙莉莲"]) == "圣约奏章"
            && defaults.FormatDisplayTitle(cleanWallpaper, [frierenWork, fern], WallpaperDisplayContext.WorkSingle, [frierenWork.Key],
                folderNames: ["葬送的芙莉莲"]) == "费伦 · 圣约奏章",
            "Eponymous parent folder names skip only matching character prefixes");

        check(defaults.FormatDisplayTitle(cleanWallpaper, [topicWork], WallpaperDisplayContext.RootSingle, []) == "圣约奏章",
            "Topic placeholder works are omitted from automatic prefixes by default");

        string legacySettingsJson = """{"groupings":{},"hiddenFolders":[],"covers":[],"displayPrefixes":{"mode":0}}""";
        var parsedLegacySettings = System.Text.Json.JsonSerializer.Deserialize<ClassificationDirectorySettings>(
            legacySettingsJson, ClassificationRules.JsonOptions)!;
        check(ClassificationStore.NormalizeDirectorySettings(parsedLegacySettings).DisplayPrefixes is { SkipUniformScopeTags: true, SkipAliasMatches: true },
            "Legacy directory settings enable SkipUniformScopeTags and SkipAliasMatches by default when absent");

        var dirStore = new ClassificationStore(profile, Path.Combine(profile, "default-rules.json"));
        var customPrefixes = defaults with
        {
            Mode = WallpaperDisplayPrefixMode.Uniform,
            UniformKinds = [FacetKind.Work, FacetKind.Character],
            Format = WallpaperPrefixFormat.AsciiBrackets,
            Separator = " / ",
            SkipAliasMatches = true
        };
        dirStore.SaveDirectorySettings(dirStore.ReadDirectorySettings() with { DisplayPrefixes = customPrefixes });
        var reloadedPrefixes = dirStore.ReadDirectorySettings().DisplayPrefixes;
        check(reloadedPrefixes.Mode == WallpaperDisplayPrefixMode.Uniform
            && reloadedPrefixes.UniformKinds.SequenceEqual([FacetKind.Work, FacetKind.Character])
            && reloadedPrefixes.Format == WallpaperPrefixFormat.AsciiBrackets
            && reloadedPrefixes.Separator == " / "
            && reloadedPrefixes.SkipAliasMatches,
            "Custom display prefix settings round-trip through classification.directory.json");

        // Disk size compact formatting (K/M integers, G with 1 decimal), measurement, and folder aggregation checks
        check(WallpaperDiskSize.FormatCompact(0) == ""
            && WallpaperDiskSize.FormatCompact(500) == "1K"
            && WallpaperDiskSize.FormatCompact(512L * 1024) == "512K"
            && WallpaperDiskSize.FormatCompact(1024L * 1024 - 100) == "1M"
            && WallpaperDiskSize.FormatCompact(48L * 1024 * 1024 + 350_000) == "48M"
            && WallpaperDiskSize.FormatCompact(1024L * 1024 * 1024 - 50_000) == "1.0G"
            && WallpaperDiskSize.FormatCompact((long)(1.5 * 1024 * 1024 * 1024)) == "1.5G",
            "Disk size formatting uses integer K/M and 1-decimal G with clean unit promotion");

        string sizeDir = Path.Combine(profile, "size-fixture");
        string sizeSubDir = Path.Combine(sizeDir, "assets");
        Directory.CreateDirectory(sizeSubDir);
        string sizeProject = Path.Combine(sizeDir, "project.json");
        string sizeAsset = Path.Combine(sizeSubDir, "video.bin");
        try
        {
            File.WriteAllBytes(sizeProject, new byte[1024]);
            File.WriteAllBytes(sizeAsset, new byte[2048]);
            check(WallpaperDiskSize.MeasureWallpaperBytes(sizeProject) == 3072,
                "Disk size measurement sums all files recursively inside a wallpaper folder");

            var diskSortRule = new GallerySortRule(GallerySortField.DiskSize, true);
            dirStore.SaveDirectorySettings(dirStore.ReadDirectorySettings() with { SortRules = [diskSortRule] });
            check(dirStore.ReadDirectorySettings().SortRules.SequenceEqual([diskSortRule]),
                "DiskSize sort rule persists through classification.directory.json");

            var sizeRules = ClassificationRules.Parse("""{"version":1,"works":[{"id":"w","name":"W"}]}""");
            var sizeIndex = new ClassificationIndex(
                [new("k1", "1", "W one", null, "Video", [], [], null, null),
                 new("k2", "2", "W two", null, "Video", [], [], null, null)], sizeRules);
            var opt = sizeIndex.Options(FacetKind.Work, ["k1", "k2"], [],
                diskSizeFor: key => key == "k1" ? 10_000_000L : 25_000_000L).Single();
            check(opt.TotalBytes == 35_000_000L,
                "Folder FacetOption sums disk sizes across all wallpapers in the folder");

            // Scan cache hit & invalidation check
            string cacheDir = Path.Combine(sizeDir, "cache-profile");
            Directory.CreateDirectory(cacheDir);
            File.WriteAllText(sizeProject, """{"title":"CachedTitle","type":"video"}""");
            var scanCache = WallpaperScanCache.Load(cacheDir);
            var scanner = new WallpaperEngineService(new SteamLibraryService());
            var firstPass = scanner.ScanWallpapers(profile, scanCache: scanCache)
                .Single(w => string.Equals(w.ProjectJsonPath, sizeProject, StringComparison.OrdinalIgnoreCase));
            scanCache.SaveIfDirty();
            check(firstPass.Title == "CachedTitle" && firstPass.CachedDiskBytes >= 2048
                && File.Exists(Path.Combine(cacheDir, "workshop.scan-cache.json")),
                "Scan cache records parsed project metadata and recursive folder bytes");

            var reloadedCache = WallpaperScanCache.Load(cacheDir);
            var secondPass = scanner.ScanWallpapers(profile, scanCache: reloadedCache)
                .Single(w => string.Equals(w.ProjectJsonPath, sizeProject, StringComparison.OrdinalIgnoreCase));
            check(secondPass.Title == "CachedTitle" && secondPass.CachedDiskBytes == firstPass.CachedDiskBytes,
                "Reloaded scan cache serves unchanged wallpaper metadata and disk bytes");

            File.WriteAllText(sizeProject, """{"title":"UpdatedLongerTitle","type":"scene"}""");
            var thirdPass = scanner.ScanWallpapers(profile, scanCache: reloadedCache)
                .Single(w => string.Equals(w.ProjectJsonPath, sizeProject, StringComparison.OrdinalIgnoreCase));
            check(thirdPass.Title == "UpdatedLongerTitle" && thirdPass.WallpaperType == "scene",
                "Scan cache invalidates cleanly when project.json changes");

            // Category rename & merge rule mutation checks
            var mutRules = ClassificationRules.Parse("""
            {
              "version": 1,
              "works": [
                {
                  "id": "echo",
                  "name": "绯色回响",
                  "characters": [
                    { "id": "visual-horn", "name": "紫发白角精灵", "matchTitle": false },
                    { "id": "real-a", "name": "旧名A", "aliases": ["OldA"], "matchTitle": false }
                  ]
                },
                {
                  "id": "echo-dup",
                  "name": "绯色旧名",
                  "characters": [
                    { "id": "extra", "name": "新角色", "matchTitle": false }
                  ]
                }
              ],
              "items": {
                "101": { "workIds": ["echo"], "characters": [{ "workId": "echo", "characterId": "visual-horn", "evidence": "ev1" }] },
                "102": { "workIds": ["echo-dup"], "workEvidence": { "echo-dup": "wev" }, "characters": [{ "workId": "echo-dup", "characterId": "extra" }] }
              }
            }
            """);
            var renamed = mutRules.RenameCategory(new(FacetKind.Character, "echo/visual-horn"), "正式角色名", keepOldNameAsAlias: false);
            var renamedChar = renamed.Works!.Single(w => w.Id == "echo").Characters!.Single(c => c.Id == "visual-horn");
            check(renamedChar.Name == "正式角色名" && (renamedChar.Aliases is null || !renamedChar.Aliases.Contains("紫发白角精灵")),
                "Renaming a visual-cluster character updates its name without keeping placeholder alias when unchecked");

            var mergedChar = renamed.MergeCategory(new(FacetKind.Character, "echo/visual-horn"), new(FacetKind.Character, "echo/real-a"), keepSourceNameAsAlias: true);
            var mergedTarget = mergedChar.Works!.Single(w => w.Id == "echo").Characters!.Single(c => c.Id == "real-a");
            check(mergedChar.Works!.Single(w => w.Id == "echo").Characters!.Length == 1
                && mergedTarget.Aliases?.Contains("正式角色名") == true
                && mergedChar.Items!["101"].Characters!.Single().CharacterId == "real-a",
                "Merging two characters merges aliases, removes source rule, and rewrites item references");

            var mergedWork = mergedChar.MergeCategory(new(FacetKind.Work, "echo-dup"), new(FacetKind.Work, "echo"), keepSourceNameAsAlias: true);
            check(mergedWork.Works!.Length == 1
                && mergedWork.Works![0].Aliases?.Contains("绯色旧名") == true
                && mergedWork.Works![0].Characters!.Any(c => c.Id == "extra")
                && mergedWork.Items!["102"].WorkIds!.SequenceEqual(["echo"])
                && mergedWork.Items!["102"].WorkEvidence!["echo"] == "wev"
                && mergedWork.Items!["102"].Characters!.Single() is { WorkId: "echo", CharacterId: "extra" },
                "Merging two works transfers characters, aliases, workIds, workEvidence, and item references cleanly");

            // All 14 active FacetKind values round-trip safely while deprecated Mood is stripped
            var allKinds = Enum.GetValues<FacetKind>();
            var activeKinds = allKinds.Where(ClassificationFolderPath.IsActiveFacetKind).ToArray();
            var allKindsSettings = WallpaperDisplayPrefixSettings.Normalize(defaults with
            {
                Mode = WallpaperDisplayPrefixMode.Uniform,
                UniformKinds = allKinds
            });
            check(allKinds.Length == 15
                && activeKinds.Length == 14
                && !allKindsSettings.UniformKinds.Contains(FacetKind.Mood)
                && allKindsSettings.UniformKinds.SequenceEqual(activeKinds),
                "WallpaperDisplayPrefixSettings preserves all 14 active FacetKind values and strips deprecated Mood");
        }
        finally
        {
            if (Directory.Exists(sizeDir)) Directory.Delete(sizeDir, recursive: true);
        }
    }
}
