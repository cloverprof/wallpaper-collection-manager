using System.Text.Json;
using System.Text.RegularExpressions;
using WallArchivist.Classification;
using WallArchivist.Services;

namespace WallArchivist.ClassificationChecks;

internal static class TagOrganizerChecks
{
    public static void Run(Action<bool, string> check)
    {
        CheckDimensionsAndCycling(check);
        CheckTriStateSemantics(check);
        CheckPendingRemovalAndDimensionSwitch(check);
        CheckBrushModeAndMatureDowngradeSession(check);
        CheckEscapeAndShortcutResolution(check);
        CheckNarrowWindowBreakpoints(check);
        CheckFormattingAndOklchAccent(check);
        CheckStandardVocabularyAlignment(check);
        CheckCustomTagNormalizationRoundTrip(check);
        CheckVisualStyleLockAndUndoRoundTrip(check);
        CheckManualSetIsolationAndTriStateHelper(check);
        CheckUiTextBilingualCoverage(check);
        CheckOrganizerRefreshUndoAndSweepGuards(check);
    }

    private static void CheckDimensionsAndCycling(Action<bool, string> check)
    {
        check(TagOrganizerTaxonomy.AllDimensions.Length == 7,
            "Tag organizer exposes 7 dimensions (including ObjectElement)");
        check(!TagOrganizerTaxonomy.IsMultiValue(TagOrganizerDimension.Rating),
            "Rating dimension is single-value replace");
        check(TagOrganizerTaxonomy.IsMultiValue(TagOrganizerDimension.Style)
            && TagOrganizerTaxonomy.IsMultiValue(TagOrganizerDimension.WorkCharacter)
            && TagOrganizerTaxonomy.IsMultiValue(TagOrganizerDimension.Scenery)
            && TagOrganizerTaxonomy.IsMultiValue(TagOrganizerDimension.ObjectElement)
            && TagOrganizerTaxonomy.IsMultiValue(TagOrganizerDimension.CustomTag)
            && TagOrganizerTaxonomy.IsMultiValue(TagOrganizerDimension.WallpaperSet),
            "Style, WorkCharacter, Scenery, ObjectElement, CustomTag, and WallpaperSet are multi-value dimensions");
        check(TagOrganizerTaxonomy.Cycle(TagOrganizerDimension.Rating, -1) == TagOrganizerDimension.WallpaperSet
            && TagOrganizerTaxonomy.Cycle(TagOrganizerDimension.WallpaperSet, 1) == TagOrganizerDimension.Rating
            && TagOrganizerTaxonomy.Cycle(TagOrganizerDimension.Style, 1) == TagOrganizerDimension.WorkCharacter
            && TagOrganizerTaxonomy.Cycle(TagOrganizerDimension.Scenery, 1) == TagOrganizerDimension.ObjectElement
            && TagOrganizerTaxonomy.Cycle(TagOrganizerDimension.ObjectElement, 1) == TagOrganizerDimension.CustomTag,
            "Dimension cycling wraps cleanly in both directions including ObjectElement");
        check(TagOrganizerTaxonomy.RatingValues().Length == 4
            && TagOrganizerTaxonomy.RatingValues()[0].Rating == ArchiveRating.Safe
            && TagOrganizerTaxonomy.RatingValues()[1].Rating == ArchiveRating.Mild
            && TagOrganizerTaxonomy.RatingValues()[2].Rating == ArchiveRating.Nsfw
            && TagOrganizerTaxonomy.RatingValues()[3].Rating == ArchiveRating.Adult,
            "Rating quick buttons cover all 4 ArchiveRating tiers in order");
    }

    private static void CheckTriStateSemantics(Action<bool, string> check)
    {
        check(TagOrganizerState.ComputeTriState(0, 5) == TagOrganizerChipTriState.None
            && TagOrganizerState.ComputeTriState(0, 0) == TagOrganizerChipTriState.None
            && TagOrganizerState.ComputeTriState(2, 5) == TagOrganizerChipTriState.Some
            && TagOrganizerState.ComputeTriState(5, 5) == TagOrganizerChipTriState.All,
            "Gmail-style tri-state computes None, Some, and All accurately");
        check(TagOrganizerState.ShouldAddOnClick(TagOrganizerChipTriState.None)
            && TagOrganizerState.ShouldAddOnClick(TagOrganizerChipTriState.Some)
            && !TagOrganizerState.ShouldAddOnClick(TagOrganizerChipTriState.All),
            "Tri-state click removes only when all selected items have the value, otherwise adds");
        check(TagOrganizerState.TriStatePrefix(TagOrganizerChipTriState.All) == "✓ "
            && TagOrganizerState.TriStatePrefix(TagOrganizerChipTriState.Some) == "– "
            && TagOrganizerState.TriStatePrefix(TagOrganizerChipTriState.None) == "",
            "Tri-state visual prefix matches spec");
    }

    private static void CheckPendingRemovalAndDimensionSwitch(Action<bool, string> check)
    {
        var state = new TagOrganizerState();
        state.Enter(TagOrganizerDimension.Rating, TagOrganizerMode.MultiSelect);
        state.RecordModified("workshop:1", stillMatchesFilter: false, newValueLabel: "全年龄");
        state.RecordModified("workshop:2", stillMatchesFilter: true, newValueLabel: "R-18");

        check(state.PendingRemovalCount == 1
            && state.IsPendingRemoval("workshop:1", out var lbl) && lbl == "全年龄"
            && !state.IsPendingRemoval("workshop:2", out _)
            && state.IsModified("workshop:1") && state.IsModified("workshop:2"),
            "Out-of-filter edits stay in pending removal while matching edits stay only modified");

        state.SetDimension(TagOrganizerDimension.Style);
        state.CycleDimension(1);
        check(state.PendingRemovalCount == 1
            && state.IsPendingRemoval("workshop:1", out var stillLbl) && stillLbl == "全年龄",
            "Switching dimension preserves pending-removal placeholders (no grid jump)");

        state.RecordModified("workshop:1", stillMatchesFilter: true, newValueLabel: "R-18");
        check(state.PendingRemovalCount == 0 && !state.IsPendingRemoval("workshop:1", out _),
            "Re-editing an item back into the current filter clears its pending-removal marker");

        state.RecordModified("workshop:3", stillMatchesFilter: false, newValueLabel: "全年龄");
        state.ClearPendingRemovals();
        check(state.PendingRemovalCount == 0 && state.IsModified("workshop:3"),
            "Explicit refresh clears pending removals while preserving modified highlight");

        // Undo round-trip: downgrade R-18 -> Mild marks pending removal, undo back to R-18 clears it cleanly.
        state.Enter(TagOrganizerDimension.Rating, TagOrganizerMode.MultiSelect);
        state.RecordModified("workshop:r18", stillMatchesFilter: false, newValueLabel: "轻度", wasRemoved: false, dimension: TagOrganizerDimension.Rating);
        check(state.IsPendingRemoval("workshop:r18", out var downgradedLabel, out bool downgradedRemoved)
            && downgradedLabel == "轻度" && !downgradedRemoved,
            "Downgrading out of R-18 filter records pending-removal state");
        state.SyncPendingRemoval("workshop:r18", stillMatchesFilter: true, newValueLabel: "R-18", dimension: TagOrganizerDimension.Rating);
        check(state.PendingRemovalCount == 0 && !state.IsPendingRemoval("workshop:r18", out _),
            "Undo back into R-18 filter clears pending-removal state immediately");

        // Cross-dimension undo still out of scope keeps original dimension's label and WasRemoved flag.
        state.SetDimension(TagOrganizerDimension.Scenery);
        state.RecordModified("workshop:rain", stillMatchesFilter: false, newValueLabel: "雨景", wasRemoved: true, dimension: TagOrganizerDimension.Scenery);
        state.SetDimension(TagOrganizerDimension.Style);
        state.SyncPendingRemoval("workshop:rain", stillMatchesFilter: false, newValueLabel: "厚涂插画", dimension: TagOrganizerDimension.Style);
        check(state.IsPendingRemoval("workshop:rain", out var crossDimLbl, out bool crossDimRemoved)
            && crossDimLbl == "雨景" && crossDimRemoved,
            "Cross-dimension undo while still out of scope preserves original pending-removal label and WasRemoved flag");

        // Same-dimension undo while still out of scope preserves WasRemoved when wasRemoved is omitted.
        state.SetDimension(TagOrganizerDimension.Scenery);
        state.SyncPendingRemoval("workshop:rain", stillMatchesFilter: false, newValueLabel: "雨景", dimension: TagOrganizerDimension.Scenery);
        check(state.IsPendingRemoval("workshop:rain", out var sameDimLbl, out bool sameDimRemoved)
            && sameDimLbl == "雨景" && sameDimRemoved,
            "Same-dimension undo while still out of scope preserves WasRemoved flag when omitted");
    }

    private static void CheckBrushModeAndMatureDowngradeSession(Action<bool, string> check)
    {
        var state = new TagOrganizerState();
        state.Enter(TagOrganizerDimension.Rating, TagOrganizerMode.Brush);
        check(!state.BrushMatureDowngradeConfirmed, "Brush Mature downgrade prompt starts unconfirmed");

        state.BrushMatureDowngradeConfirmed = true;
        state.SetDimension(TagOrganizerDimension.Style);
        state.SetDimension(TagOrganizerDimension.Rating);
        check(state.BrushMatureDowngradeConfirmed,
            "Brush Mature downgrade confirmation persists across dimension switches in one session");

        state.Exit();
        check(!state.BrushMatureDowngradeConfirmed && !state.IsActive,
            "Exiting organizer resets session Mature downgrade confirmation");

        state.Enter(TagOrganizerDimension.Rating, TagOrganizerMode.Brush);
        check(!state.BrushMatureDowngradeConfirmed,
            "Re-entering organizer asks again on the first Mature downgrade in brush mode");
    }

    private static void CheckEscapeAndShortcutResolution(Action<bool, string> check)
    {
        var state = new TagOrganizerState();
        state.Enter(TagOrganizerDimension.Style, TagOrganizerMode.Brush);
        var values = Enumerable.Range(1, 10)
            .Select(i => new TagOrganizerValue(TagOrganizerDimension.Style, $"s{i}", $"画风{i}", StyleId: $"s{i}"))
            .ToArray();

        check(TagOrganizerState.ResolveShortcutValue(1, values)?.Id == "s1"
            && TagOrganizerState.ResolveShortcutValue(9, values)?.Id == "s9"
            && TagOrganizerState.ResolveShortcutValue(0, values) is null
            && TagOrganizerState.ResolveShortcutValue(10, values) is null,
            "Numeric shortcuts 1-9 map strictly left-to-right across uncollapsed values");

        state.ActiveBrushTarget = values[2];
        state.SetDimension(TagOrganizerDimension.CustomTag);
        check(state.ActiveBrushTarget is null, "Brush target is tracked per dimension");
        state.SetDimension(TagOrganizerDimension.Style);
        check(state.ActiveBrushTarget?.Id == "s3", "Returning to dimension restores its brush target");

        var firstEsc = state.HandleEscape();
        check(firstEsc == TagOrganizerEscapeAction.ExitBrushToMultiSelect
            && state.IsActive && state.Mode == TagOrganizerMode.MultiSelect,
            "First Escape in brush mode returns to multi-select");

        var secondEsc = state.HandleEscape();
        check(secondEsc == TagOrganizerEscapeAction.ExitOrganizer && !state.IsActive,
            "Second Escape in multi-select exits organizer mode");

        var wcState = new TagOrganizerState();
        wcState.Enter(TagOrganizerDimension.WorkCharacter);
        for (int i = 1; i <= 8; i++)
            wcState.AddRecent(TagOrganizerDimension.WorkCharacter, new(TagOrganizerDimension.WorkCharacter, $"c{i}", $"角色{i}"));
        check(wcState.GetRecentValues(TagOrganizerDimension.WorkCharacter).Count == 6
            && wcState.GetRecentValues(TagOrganizerDimension.WorkCharacter)[0].Id == "c8",
            "Work/Character recent list caps at 6 and keeps most recent first");
    }

    private static void CheckNarrowWindowBreakpoints(Action<bool, string> check)
    {
        check(TagOrganizerLayout.ShouldCollapseDimensions(859)
            && !TagOrganizerLayout.ShouldCollapseDimensions(860)
            && !TagOrganizerLayout.ShouldCollapseDimensions(0)
            && TagOrganizerLayout.ShouldCollapseDimensions(1019, isEnglish: true)
            && !TagOrganizerLayout.ShouldCollapseDimensions(1020, isEnglish: true),
            "Dimensions collapse into dropdown strictly below 860 DIP (ZH) / 1020 DIP (EN) for 7 dimensions");
        check(TagOrganizerLayout.ShouldHideStatusText(559)
            && !TagOrganizerLayout.ShouldHideStatusText(560)
            && !TagOrganizerLayout.ShouldHideStatusText(0),
            "Status text hides strictly below 560 DIP");

        double[] widths = [80, 80, 80, 80, 80];
        check(TagOrganizerLayout.ComputeVisibleChipCount(500, widths, moreButtonWidth: 60) == 5,
            "All chips stay visible when width fits");
        int narrowVisible = TagOrganizerLayout.ComputeVisibleChipCount(260, widths, moreButtonWidth: 60);
        check(narrowVisible == 2,
            $"Narrow width collapses chips from the right (got {narrowVisible})");
    }

    private static void CheckFormattingAndOklchAccent(Action<bool, string> check)
    {
        check(TagOrganizerState.FormatDimensionMeta(TagOrganizerDimension.Rating, ["全年龄"]) == "全年龄",
            "Rating metadata shows 全年龄 explicitly");
        check(TagOrganizerState.FormatDimensionMeta(TagOrganizerDimension.Style, []) == "—",
            "Empty dimension metadata displays em dash");
        check(TagOrganizerState.FormatDimensionMeta(TagOrganizerDimension.CustomTag, ["雨天", "校服", "樱花春", "双人"]) == "雨天 · 校服 +2",
            "Multi-value metadata displays first 2 values plus +N");
        check(TagOrganizerState.FormatBrushHoverMeta("轻度") == "→ 轻度",
            "Brush hover preview formats with leading arrow");
        check(TagOrganizerState.FormatPendingRemovalMeta("全年龄").Contains("全年龄")
            && TagOrganizerState.FormatPendingRemovalMeta("全年龄").Contains("已改为")
            && TagOrganizerState.FormatPendingRemovalMeta("全年龄").Contains("稍后移出"),
            "Pending-removal metadata for replace/add communicates 已改为 and deferred removal");
        check(TagOrganizerState.FormatPendingRemovalMeta("雨景", wasRemoved: true).Contains("雨景")
            && TagOrganizerState.FormatPendingRemovalMeta("雨景", wasRemoved: true).Contains("已移除")
            && TagOrganizerState.FormatPendingRemovalMeta("雨景", wasRemoved: true).Contains("稍后移出"),
            "Pending-removal metadata for removal communicates 已移除 and deferred removal");

        var removeState = new TagOrganizerState();
        removeState.Enter(TagOrganizerDimension.Scenery, TagOrganizerMode.MultiSelect);
        removeState.RecordModified("workshop:9", stillMatchesFilter: false, newValueLabel: "雨景", wasRemoved: true);
        check(removeState.IsPendingRemoval("workshop:9", out var remLbl, out bool remFlag)
            && remLbl == "雨景" && remFlag,
            "PendingRemoval tracks wasRemoved flag for removed multi-value tags");

        var darkAccent = TagOrganizerState.ComputeReadableAccent(new RgbColor(0x3B, 0x82, 0xF6), isLightSurface: false);
        var darkOklch = OklchColorMath.RgbToOklch(darkAccent);
        check(darkOklch.L >= 0.855 && darkOklch.L <= 0.935,
            $"Dark-surface organizer accent hits OKLCH L 0.86-0.93 range (got {darkOklch.L:0.000})");

        var lightAccent = TagOrganizerState.ComputeReadableAccent(new RgbColor(0x3B, 0x82, 0xF6), isLightSurface: true);
        var lightOklch = OklchColorMath.RgbToOklch(lightAccent);
        check(lightOklch.L >= 0.37 && lightOklch.L <= 0.52,
            $"Light-surface organizer accent hits readable dark-ink range (got {lightOklch.L:0.000})");
    }

    private static void CheckStandardVocabularyAlignment(Action<bool, string> check)
    {
        check(TagOrganizerTaxonomy.StandardCustomTagGroups.Length == 4,
            "Standard custom tag dropdown contains exactly the 4 groups confirmed in #507");
        check(!TagOrganizerTaxonomy.StandardCustomTagGroups
                .SelectMany(g => g.Tags)
                .Any(t => t.Contains("水印") || t.Contains("角标")),
            "Standard custom tag dropdown excludes deprecated watermark/badge guesses");
        check(TagOrganizerTaxonomy.StyleGroups
                .SelectMany(g => g.StyleIds)
                .Distinct(StringComparer.Ordinal)
                .Count() == VisualStyleTaxonomy.StyleScales.Length,
            "Style groups cover every VisualStyleTaxonomy.StyleScales entry without omission");
    }

    private static void CheckCustomTagNormalizationRoundTrip(Action<bool, string> check)
    {
        var rules = ClassificationRules.Parse("""
        {
          "version": 1,
          "works": [],
          "scenery": [],
          "items": {
            "501": { "customTags": ["R-18", "Blue Sky"] }
          }
        }
        """);
        var index = new ClassificationIndex(
            [new ClassificationInput("p501", "501", "Test", null, "scene", [], [], null, null)],
            rules);

        var r18Val = TagOrganizerTaxonomy.CreateCustomTagValue("R-18");
        var blueSkyVal = TagOrganizerTaxonomy.CreateCustomTagValue("Blue Sky");
        var tags = index.GetTags("p501").ToArray();
        check(r18Val.FacetKey is { } r18Key && tags.Any(t => t.Key == r18Key),
            "Normalized custom tag R-18 matches ClassificationIndex FacetKey exactly");
        check(blueSkyVal.FacetKey is { } bsKey && tags.Any(t => t.Key == bsKey),
            "Normalized custom tag Blue Sky matches ClassificationIndex FacetKey exactly");
        check(r18Val.Id == TextKey.Normalize("R-18") && blueSkyVal.Id == TextKey.Normalize("Blue Sky"),
            "CreateCustomTagValue uses TextKey.Normalize for FacetKey.Id and value Id");

        // Removing via normalized key leaves zero duplicate/orphan entries
        var edits = WallpaperTagOverrides.FromSelection(
            index.GetAutomaticTags("p501"),
            null,
            tags.Where(t => t.Key != r18Val.FacetKey));
        index.ApplyTagOverrides("p501", edits);
        check(!index.GetTags("p501").Any(t => t.Key == r18Val.FacetKey)
            && index.GetTags("p501").Any(t => t.Key == blueSkyVal.FacetKey),
            "Removing normalized custom tag R-18 removes it cleanly without leaving duplicates");
    }

    private static void CheckVisualStyleLockAndUndoRoundTrip(Action<bool, string> check)
    {
        var temp = Directory.CreateTempSubdirectory("wallarchivist-tag-org-");
        try
        {
            var styleIndex = new VisualStyleIndex(temp.FullName);
            const string key = "workshop:9001";
            var scannedInitial = new VisualStyleEntry
            {
                ColorTones = ["blue"],
                Brightness = "dark",
                Complexity = "moderate",
                StyleScales = ["photorealistic"],
                AnalyzerVersion = VisualStyleIndex.CurrentAnalyzerVersion,
                HasSemantic = true
            };
            styleIndex.UpsertBatch([new(key, scannedInitial)], save: true);
            styleIndex.TryGet(key, out var beforeEdit);

            // Simulate organizer style lock override
            styleIndex.ApplyVisualOverrides([new(key, new ItemVisualPatch(StyleScales: ["anime-fresh"], Lock: true))], save: true);
            check(styleIndex.TryGet(key, out var afterEdit)
                && afterEdit.StyleScales.SequenceEqual(["anime-fresh"])
                && afterEdit.IsLocked(VisualStyleFieldLock.StyleScales)
                && afterEdit.ColorTones.SequenceEqual(["blue"]),
                "Organizer style edit locks StyleScales while keeping pixel facets intact");

            // Rescan must not overwrite locked StyleScales
            var rescan = scannedInitial with { ColorTones = ["red"], StyleScales = ["dark-gothic"] };
            styleIndex.UpsertBatch([new(key, rescan)], save: true);
            check(styleIndex.TryGet(key, out var afterRescan)
                && afterRescan.StyleScales.SequenceEqual(["anime-fresh"])
                && afterRescan.ColorTones.SequenceEqual(["red"])
                && afterRescan.IsLocked(VisualStyleFieldLock.StyleScales),
                "Small-model rescan preserves locked StyleScales while refreshing unlocked pixel tones");

            // ClassificationIndex live update reflects locked style immediately
            var rules = new ClassificationRules(1, [], [], []);
            var clsIndex = new ClassificationIndex(
                [new ClassificationInput("p1", "9001", "Test", null, "scene", [], [], null, null)],
                rules,
                styleIndex.Snapshot());
            check(clsIndex.GetTags("p1").Any(t => t.Key == new FacetKey(FacetKind.StyleScale, "anime-fresh")),
                "ClassificationIndex indexes organizer StyleScale");

            // Undo round-trip restores exact pre-edit VisualStyleEntry (unlocked photorealistic)
            var undo = new LibraryUndoManager();
            undo.Push("style undo", () =>
            {
                styleIndex.RestoreEntries([new(key, beforeEdit)], save: true);
                styleIndex.TryGet(key, out var restored);
                clsIndex.UpdateVisualStyleTags("p1", restored);
            });
            check(undo.TryUndo(out _), "Undo manager executes style rollback");
            check(styleIndex.TryGet(key, out var restoredEntry)
                && restoredEntry.StyleScales.SequenceEqual(["photorealistic"])
                && !restoredEntry.IsLocked(VisualStyleFieldLock.StyleScales)
                && clsIndex.GetTags("p1").Any(t => t.Key == new FacetKey(FacetKind.StyleScale, "photorealistic"))
                && !clsIndex.GetTags("p1").Any(t => t.Key == new FacetKey(FacetKind.StyleScale, "anime-fresh")),
                "Undo restores exact VisualStyleEntry, lock state, and live ClassificationIndex tags");

            // Also verify undo when wallpaper had no prior visual index entry
            const string unindexedKey = "workshop:9002";
            styleIndex.ApplyVisualOverrides([new(unindexedKey, new ItemVisualPatch(StyleScales: ["urban-city"], Lock: true))], save: true);
            check(styleIndex.TryGet(unindexedKey, out _), "Organizer creates visual entry for unscanned wallpaper");
            styleIndex.RestoreEntries([new(unindexedKey, null)], save: true);
            check(!styleIndex.TryGet(unindexedKey, out _), "Undo removes newly created visual entry when absent before edit");
        }
        finally
        {
            if (temp.Exists) temp.Delete(recursive: true);
        }
    }

    private static void CheckManualSetIsolationAndTriStateHelper(Action<bool, string> check)
    {
        var temp = Directory.CreateTempSubdirectory("wallarchivist-tag-org-sets-");
        try
        {
            var store = new WallpaperSetStore(temp.FullName);
            Guid manualId = store.CreateFolder(null, "精选桌面");
            store.CreateSmartSet("最近动态", new SmartSetQuery([], new(), [], "", false, false, WallpaperRatingFilter.All, false, false, false, false, null, null));
            check(store.ManualFolders.Count() == 1 && store.ManualFolders.Single().Id == manualId,
                "ManualFolders excludes smart sets so organizer never targets smart sets");

            var undo = new LibraryUndoManager();
            var item = new WallpaperSetItem("workshop:1", "Wall 1");
            store.AddWallpapers(manualId, [item]);
            undo.Push("add to set", () => store.RemoveWallpapers(manualId, [item.Key]));
            check(store.Find(manualId)?.Wallpapers.Length == 1, "Manual set received item");
            undo.TryUndo(out _);
            check(store.Find(manualId)?.Wallpapers.Length == 0, "Undo removes item from manual wallpaper set");
        }
        finally
        {
            if (temp.Exists) temp.Delete(recursive: true);
        }
    }

    private static void CheckUiTextBilingualCoverage(Action<bool, string> check)
    {
        var dir = CheckTestHelpers.FindRepoDirectory("WallArchivist", "Assets", "UiText.json");
        check(dir is not null, "Locate UiText.json for TagOrganizer localization check");
        if (dir is null) return;

        string jsonPath = Path.Combine(dir.FullName, "WallArchivist", "Assets", "UiText.json");
        using var doc = JsonDocument.Parse(File.ReadAllText(jsonPath));
        var resources = doc.RootElement.GetProperty("Resources");
        var english = doc.RootElement.GetProperty("English");

        check(resources.TryGetProperty("Text_TagOrganizer", out var resVal)
            && english.TryGetProperty(resVal.GetString() ?? "", out var engVal)
            && !string.IsNullOrWhiteSpace(engVal.GetString()),
            "UiText.json contains paired Chinese/English Text_TagOrganizer resource");

        foreach (var group in TagOrganizerTaxonomy.StandardCustomTagGroups)
        {
            check(english.TryGetProperty(group.GroupName, out var gVal) && !string.IsNullOrWhiteSpace(gVal.GetString()),
                $"UiText.json translates standard tag group '{group.GroupName}'");
        }
        foreach (var (groupName, _) in TagOrganizerTaxonomy.StyleGroups)
        {
            check(english.TryGetProperty(groupName, out var sVal) && !string.IsNullOrWhiteSpace(sVal.GetString()),
                $"UiText.json translates style group '{groupName}'");
        }

        // Verify organizer source files keep <1,000 lines and zero bare MenuFlyout / AsRandomAccessStream violations
        foreach (string rel in new[]
        {
            "Services/TagOrganizerState.cs",
            "ViewModels/MainViewModel.TagOrganizer.cs",
            "Views/MainPage.TagOrganizer.cs",
            "Views/MainPage.TagOrganizer.Actions.cs"
        })
        {
            string full = Path.Combine(dir.FullName, "WallArchivist", rel.Replace('/', Path.DirectorySeparatorChar));
            string src = File.ReadAllText(full);
            int lineCount = src.Split('\n').Length;
            check(lineCount < 1000, $"{rel} stays under 1,000 lines (actual {lineCount})");
            check(!Regex.IsMatch(src, @"\bnew\s+MenuFlyout\s*[({]"), $"{rel} contains zero bare new MenuFlyout()");
            check(!src.Contains(".AsRandomAccessStream(", StringComparison.Ordinal), $"{rel} contains zero .AsRandomAccessStream(");
        }
    }

    private static void CheckOrganizerRefreshUndoAndSweepGuards(Action<bool, string> check)
    {
        var undo = new LibraryUndoManager();
        undo.Push("style", () => { });
        undo.Push("hide", () => { }, UndoEffects.GridStructure);
        undo.Push("set", () => { }, UndoEffects.WallpaperSets);
        check(undo.TryUndo(out var d1, out var e1) && d1 == "set" && e1 == UndoEffects.WallpaperSets,
            "LibraryUndoManager surfaces WallpaperSets undo effect");
        check(undo.TryUndo(out var d2, out var e2) && d2 == "hide" && e2 == UndoEffects.GridStructure,
            "LibraryUndoManager surfaces GridStructure undo effect");
        check(undo.TryUndo(out var d3, out var e3) && d3 == "style" && e3 == UndoEffects.None,
            "LibraryUndoManager defaults to UndoEffects.None");

        var dir = CheckTestHelpers.FindRepoDirectory("WallArchivist", "Assets", "UiText.json");
        if (dir is null) return;

        string root = Path.Combine(dir.FullName, "WallArchivist");
        string orgCs = File.ReadAllText(Path.Combine(root, "Views", "MainPage.TagOrganizer.cs"));
        string orgActions = File.ReadAllText(Path.Combine(root, "Views", "MainPage.TagOrganizer.Actions.cs"));
        string orgVm = File.ReadAllText(Path.Combine(root, "ViewModels", "MainViewModel.TagOrganizer.cs"));
        string shellCs = File.ReadAllText(Path.Combine(root, "Views", "MainPage.Shell.cs"));
        string classCs = File.ReadAllText(Path.Combine(root, "Views", "MainPage.Classification.cs"));
        string reviewCs = File.ReadAllText(Path.Combine(root, "Views", "MainPage.ClassificationReview.cs"));
        string deckCs = File.ReadAllText(Path.Combine(root, "Views", "RandomPickDeckWindow.xaml.cs"));
        string stateCs = File.ReadAllText(Path.Combine(root, "Services", "TagOrganizerState.cs"));

        // A7: FilterWallpapers runs on Refresh/Exit/Escape and Style undo; WallpaperSet refreshes sidebar
        check(orgCs.Split("ViewModel.FilterWallpapers(forceNotify: true);").Length - 1 >= 3
            && !orgVm.Contains("if (refreshFilter) FilterWallpapers(forceNotify: true);\r\n            });", StringComparison.Ordinal)
            && !orgVm.Contains("if (refreshFilter) FilterWallpapers(forceNotify: true);\n            });", StringComparison.Ordinal)
            && orgActions.Contains("_wallpaperSetsView?.ReloadFromDisk();", StringComparison.Ordinal)
            && orgActions.Contains("RefreshPinnedSavedViews(force: true);", StringComparison.Ordinal),
            "A7: TagOrganizer refreshes filter on refresh/exit/escape/style-undo and reloads wallpaper sets");

        // A8: PerformUndo refreshes grid during TagOrganizer for GridStructure effects and reloads sets for WallpaperSets
        check(shellCs.Contains("TryUndo(out string description, out var effects)", StringComparison.Ordinal)
            && shellCs.Contains("UndoEffects.GridStructure) != 0", StringComparison.Ordinal)
            && shellCs.Contains("UndoEffects.WallpaperSets) != 0", StringComparison.Ordinal),
            "A8: PerformUndo refreshes grid and wallpaper sets appropriately while TagOrganizer is active");

        // A9: Classification grouping / show wallpapers / show topic works clear pending removals
        check(classCs.Split("_tagOrganizer.ClearPendingRemovals()").Length - 1 >= 5,
            "A9: Classification view switches clear pending organizer removals");

        // A18 & A19: Remove old mood wording/dead keys and ensure community error EN translations exist
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "Assets", "UiText.json")));
        var en = doc.RootElement.GetProperty("English");
        check(deckCs.Contains("色调与画风", StringComparison.Ordinal)
            && !deckCs.Contains("色调氛围", StringComparison.Ordinal)
            && stateCs.Contains("题材与场景", StringComparison.Ordinal)
            && !stateCs.Contains("题材与氛围", StringComparison.Ordinal)
            && !en.TryGetProperty("扫描视觉色调与氛围", out _)
            && !en.TryGetProperty("扫描视觉色调与氛围…", out _)
            && en.TryGetProperty("无法连接社区分类库更新源：{0}", out _)
            && en.TryGetProperty("无法从剪贴板链接下载社区分类包：{0}", out _),
            "A18/A19: Mood copy cleaned, dead UiText keys removed, and community update errors translated");

        // A21 #1: Batch confirm skips RatingSuggestion entries accurately and alerts when all skipped
        check(reviewCs.Contains("ViewModel.RatingSuggestionOf(w) is not null", StringComparison.Ordinal)
            && reviewCs.Contains("if (confirmable == 0)", StringComparison.Ordinal),
            "A21 #1: Pending review batch confirm reports skipped rating suggestions accurately");

        // B5: MainPage Ctrl+Shift+G Public Mode boss key matches WorkshopBrowserWindow
        string shortcutsCs = File.ReadAllText(Path.Combine(root, "Views", "MainPage.Shortcuts.cs"));
        string ratingCs = File.ReadAllText(Path.Combine(root, "Views", "MainPage.RatingFilters.cs"));
        check(shellCs.Contains("_publicModeShortcut = new() { Key = VirtualKey.G, Modifiers = VirtualKeyModifiers.Control | VirtualKeyModifiers.Shift };", StringComparison.Ordinal)
            && shellCs.Contains("_publicModeShortcut.IsEnabled = Free(_publicModeShortcut);", StringComparison.Ordinal)
            && shellCs.Contains("TogglePublicMode(showToast: true);", StringComparison.Ordinal)
            && ratingCs.Contains("internal void TogglePublicMode(bool showToast = false)", StringComparison.Ordinal)
            && shortcutsCs.Contains("Ctrl + Shift + G", StringComparison.Ordinal)
            && en.TryGetProperty("一键开关公共场合模式（仅全年龄）", out _)
            && en.TryGetProperty("已切换为仅显示全年龄壁纸。", out _)
            && en.TryGetProperty("已恢复之前的年龄分级筛选。", out _)
            && en.TryGetProperty("当前已在全年龄风景模式。", out _),
            "B5: MainPage Ctrl+Shift+G Public Mode shortcut, help entry, and translations are wired");
    }
}
