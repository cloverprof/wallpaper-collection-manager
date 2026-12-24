using System.Text;
using System.Text.Json;
using WallArchivist.Classification;
using WallArchivist.Services;

namespace WallArchivist.ClassificationChecks;

internal static class StatusBarUndoChecks
{
    public static void Run(Action<bool, string> check)
    {
        RunSingleFolderCoverUndoChecks(check);
        RunBatchFolderCoverResetUndoChecks(check);
        RunUndoTokenGuardChecks(check);
        RunSourceAndUiTextGuards(check);
    }

    private static void RunSingleFolderCoverUndoChecks(Action<bool, string> check)
    {
        var temp = Directory.CreateTempSubdirectory("wallarchivist-cover-undo-single-");
        try
        {
            var store = new ClassificationStore(temp.FullName, "unused.json");
            var azurLane = new FacetKey(FacetKind.Work, "azur-lane");
            var other = new FacetKey(FacetKind.Work, "genshin");
            var settings = new ClassificationDirectorySettings([], [], [new([other], "workshop:99")]);
            int writes = 0;
            void Save(ClassificationDirectorySettings next)
            {
                store.SaveDirectorySettings(next);
                settings = next;
                writes++;
            }

            var undo = new LibraryUndoManager();

            // 1. Set cover on folder that previously used automatic cover (null -> workshop:10) -> undo restores null.
            var path = new[] { azurLane };
            string? prevAuto = settings.CoverFor(path);
            Save(settings.WithCover(path.ToArray(), "workshop:10"));
            var pathSnap1 = path.ToArray();
            undo.Push("设为「碧蓝航线」的封面", () => Save(settings.WithCover(pathSnap1, prevAuto)));
            path[0] = other; // Mutating caller array must not affect captured undo snapshot.

            check(store.ReadDirectorySettings().CoverFor([azurLane]) == "workshop:10" && writes == 1,
                "Setting a single folder cover persists to disk");
            check(undo.TryUndo(out string desc1) && desc1 == "设为「碧蓝航线」的封面"
                && store.ReadDirectorySettings().CoverFor([azurLane]) is null
                && store.ReadDirectorySettings().CoverFor([other]) == "workshop:99"
                && writes == 2,
                "Undoing single folder cover set from auto restores automatic cover while keeping other folders intact");

            // 2. Replace custom cover (workshop:10 -> workshop:20) -> undo restores workshop:10.
            var path2 = new[] { azurLane };
            Save(settings.WithCover(path2, "workshop:10"));
            writes = 0;
            string? prevCustom = settings.CoverFor(path2);
            Save(settings.WithCover(path2, "workshop:20"));
            undo.Push("设为「碧蓝航线」的封面", () => Save(settings.WithCover(path2, prevCustom)));
            check(undo.TryUndo(out _) && store.ReadDirectorySettings().CoverFor([azurLane]) == "workshop:10" && writes == 2,
                "Undoing single folder cover replacement restores the previous custom cover");

            // 3. Reset custom cover (workshop:10 -> null) -> undo restores workshop:10.
            writes = 0;
            string? prevBeforeReset = settings.CoverFor(path2);
            Save(settings.WithCover(path2, null));
            undo.Push("恢复「碧蓝航线」的自动封面", () => Save(settings.WithCover(path2, prevBeforeReset)));
            check(store.ReadDirectorySettings().CoverFor([azurLane]) is null
                && undo.TryUndo(out string desc3) && desc3 == "恢复「碧蓝航线」的自动封面"
                && store.ReadDirectorySettings().CoverFor([azurLane]) == "workshop:10"
                && writes == 2,
                "Undoing single folder reset-to-auto restores the cleared custom cover in a single write");
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    private static void RunBatchFolderCoverResetUndoChecks(Action<bool, string> check)
    {
        var temp = Directory.CreateTempSubdirectory("wallarchivist-cover-undo-batch-");
        try
        {
            var store = new ClassificationStore(temp.FullName, "unused.json");
            var f1 = new FacetKey(FacetKind.Work, "azur-lane");
            var f2 = new FacetKey(FacetKind.Work, "genshin");
            var f3 = new FacetKey(FacetKind.Work, "hsr");
            var keep = new FacetKey(FacetKind.Work, "arknights");
            var author = new FacetKey(FacetKind.Author, "creator-1");

            var settings = new ClassificationDirectorySettings(
                new() { [0] = FacetKind.Work },
                [],
                [
                    new([f1], "workshop:1"),
                    new([f2], "workshop:2"),
                    new([author, f3], "workshop:3"),
                    new([keep], "workshop:99")
                ]);
            store.SaveDirectorySettings(settings);

            int writes = 0;
            void Save(ClassificationDirectorySettings next)
            {
                store.SaveDirectorySettings(next);
                settings = next;
                writes++;
            }

            var undo = new LibraryUndoManager();
            FacetKey[][] targets = [[f1], [f2], [author, f3], [new FacetKey(FacetKind.Work, "no-cover")]];

            var (afterClear, removed) = settings.ClearCoversWithSnapshot(targets);
            check(removed.Length == 3, "ClearCoversWithSnapshot captures all 3 affected custom covers and skips missing ones");

            // Mutate caller path arrays after snapshotting to prove snapshot isolation.
            targets[0][0] = keep;
            Save(afterClear);
            undo.Push($"恢复 {removed.Length:N0} 个文件夹的自动封面", () => Save(settings.WithCoversRestored(removed)));

            check(writes == 1
                && store.ReadDirectorySettings().CoverFor([f1]) is null
                && store.ReadDirectorySettings().CoverFor([f2]) is null
                && store.ReadDirectorySettings().CoverFor([author, f3]) is null
                && store.ReadDirectorySettings().CoverFor([keep]) == "workshop:99",
                "Batch reset clears all 3 folder covers in a single disk write while keeping unrelated covers");

            // Verify undo restores all 3 folders in ONE atomic write.
            int writesBeforeUndo = writes;
            check(undo.TryUndo(out string desc) && desc == "恢复 3 个文件夹的自动封面"
                && writes - writesBeforeUndo == 1,
                "Batch reset undo executes exactly one atomic disk write");

            var reloaded = store.ReadDirectorySettings();
            check(reloaded.Covers.Length == 4
                && reloaded.CoverFor([f1]) == "workshop:1"
                && reloaded.CoverFor([f2]) == "workshop:2"
                && reloaded.CoverFor([author, f3]) == "workshop:3"
                && reloaded.CoverFor([keep]) == "workshop:99",
                "Batch reset undo restores all N cleared folder covers (root and nested) and preserves unrelated scopes");

            // WithCoversRestored with empty input returns original instance without rewriting.
            var unchanged = settings.WithCoversRestored([]);
            check(ReferenceEquals(unchanged, settings),
                "WithCoversRestored returns original settings instance for empty input");

            // WithCoversRestored overrides a conflicting later cover for the same path cleanly.
            var overwritten = settings.WithCover([f1], "workshop:777");
            var restoredAgain = overwritten.WithCoversRestored([new([f1], "workshop:1")]);
            check(restoredAgain.CoverFor([f1]) == "workshop:1" && restoredAgain.Covers.Length == 4,
                "WithCoversRestored replaces conflicting path entry without duplicates");
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    private static void RunUndoTokenGuardChecks(Action<bool, string> check)
    {
        var undo = new LibraryUndoManager();
        int executions = 0;

        check(undo.PeekToken is null && !undo.MatchesTop(null) && !undo.MatchesTop(1),
            "Empty undo stack has null PeekToken and never matches");

        // Identical descriptions produce distinct monotonic tokens so stale notice buttons never undo newer edits.
        undo.Push("设为「碧蓝航线」的封面", () => executions += 1);
        long? token1 = undo.PeekToken;
        undo.Push("设为「碧蓝航线」的封面", () => executions += 10);
        long? token2 = undo.PeekToken;

        check(token1 is not null && token2 is not null && token1 != token2,
            "Duplicate undo descriptions receive distinct stack tokens");
        check(!undo.MatchesTop(token1) && undo.MatchesTop(token2),
            "MatchesTop rejects stale token even when description text matches");
        check(!undo.TryUndoIfMatches(token1, out _) && executions == 0 && undo.Count == 2,
            "TryUndoIfMatches refuses to pop when token does not match stack top");

        // Matching undo executes once and immediately invalidates the token (prevents double-click mis-undo).
        check(undo.TryUndoIfMatches(token2, out _) && executions == 10 && !undo.MatchesTop(token2),
            "TryUndoIfMatches pops matching top entry and immediately invalidates its token");
        check(!undo.TryUndoIfMatches(token2, out _) && executions == 10 && undo.Count == 1,
            "Repeating inline undo click with invalidated token cannot undo the previous entry");

        // Overflow past MaxEntries invalidates evicted tokens.
        for (int i = 0; i < LibraryUndoManager.MaxEntries + 2; i++)
            undo.Push($"op-{i}", () => executions += 100);
        check(!undo.MatchesTop(token1) && undo.Count == LibraryUndoManager.MaxEntries,
            "Overflowing undo stack beyond MaxEntries invalidates evicted tokens");

        long? newest = undo.PeekToken;
        undo.Clear();
        check(undo.PeekToken is null && !undo.MatchesTop(newest),
            "Clearing undo stack immediately invalidates the previously top token");
    }

    private static void RunSourceAndUiTextGuards(Action<bool, string> check)
    {
        string appDir = NativeImageStreamGuardChecks.FindProductionSourceRoot();
        string xaml = File.ReadAllText(Path.Combine(appDir, "Views", "MainPage.xaml"));
        string classCs = File.ReadAllText(Path.Combine(appDir, "Views", "MainPage.Classification.cs"));
        string batchToolbarCs = File.ReadAllText(Path.Combine(appDir, "Views", "MainPage.BatchToolbar.cs"));
        string shellCs = File.ReadAllText(Path.Combine(appDir, "Views", "MainPage.Shell.cs"));
        string vmClassCs = File.ReadAllText(Path.Combine(appDir, "ViewModels", "MainViewModel.Classification.cs"));

        check(xaml.Contains("x:Name=\"ClassificationNoticeRow\"", StringComparison.Ordinal)
            && xaml.Contains("x:Name=\"ClassificationNoticeText\"", StringComparison.Ordinal)
            && xaml.Contains("x:Name=\"ClassificationNoticeUndoButton\"", StringComparison.Ordinal)
            && xaml.Contains("Click=\"ClassificationNoticeUndo_Click\"", StringComparison.Ordinal)
            && xaml.Contains("<HyperlinkButton x:Name=\"ClassificationNoticeUndoButton\"", StringComparison.Ordinal),
            "MainPage.xaml defines lightweight inline HyperlinkButton undo control beside ClassificationNoticeText");

        check(classCs.Contains("private void ShowClassificationNotice(string message, long? undoToken = null, bool showToast = true)", StringComparison.Ordinal)
            && classCs.Contains("ViewModel.UndoManager.MatchesTop(token)", StringComparison.Ordinal)
            && classCs.Contains("undoToken: ViewModel.UndoManager.PeekToken", StringComparison.Ordinal)
            && classCs.Contains("PerformUndo();", StringComparison.Ordinal),
            "MainPage.Classification.cs gates inline undo visibility and clicks strictly on UndoManager.MatchesTop");

        check(batchToolbarCs.Contains("ShowClassificationNotice(message, undoToken: undoToken, showToast: false);", StringComparison.Ordinal)
            && batchToolbarCs.Contains("ViewModel.UndoManager.MatchesTop(token)", StringComparison.Ordinal)
            && !batchToolbarCs.Contains("PeekDescription", StringComparison.Ordinal),
            "BatchToolbar guards all toast undo callbacks (reset cover, group add, batch hide) strictly with PeekToken/MatchesTop");

        check(shellCs.Contains("SyncClassificationNoticeUndoButton();", StringComparison.Ordinal)
            && shellCs.Contains("UiText.Format($\"已撤销：{description}\"), undoToken: null, showToast: false", StringComparison.Ordinal)
            && shellCs.Contains("FindParentOfType<TextBox>(focused) is not null", StringComparison.Ordinal)
            && shellCs.Contains("!Available() || _isBatchMode || ClassificationPanel.Visibility != Visibility.Visible || !_canNavigateFolderBack", StringComparison.Ordinal)
            && shellCs.Contains("!Available() || _isBatchMode || ClassificationPanel.Visibility != Visibility.Visible || !_canNavigateFolderForward", StringComparison.Ordinal),
            "MainPage.Shell.cs refreshes inline undo status, preserves Ctrl+Z outside TextBox, and blocks Alt+Left/Right during batch mode");

        check(vmClassCs.Contains("internal bool SetClassificationFolderCover(", StringComparison.Ordinal)
            && vmClassCs.Contains("internal bool HideClassificationFolder(", StringComparison.Ordinal)
            && classCs.Contains("if (!ViewModel.HideClassificationFolder(option)) return;", StringComparison.Ordinal)
            && vmClassCs.Contains("ClearCoversWithSnapshot(paths)", StringComparison.Ordinal)
            && vmClassCs.Contains("RestoreClassificationFolderCovers(snapshot)", StringComparison.Ordinal)
            && vmClassCs.Contains("RestoreSingleFolderCover(pathSnapshot, previous)", StringComparison.Ordinal)
            && vmClassCs.Contains("UnhideClassificationFolder(key)", StringComparison.Ordinal)
            && vmClassCs.Contains("RestoreHiddenEntries(removed)", StringComparison.Ordinal),
            "MainViewModel.Classification.cs returns bool from HideClassificationFolder (skipping duplicate write/notice) and hooks cover/hide/restore into UndoManager");

        string coversCs = File.ReadAllText(Path.Combine(appDir, "Views", "MainPage.Covers.cs"));
        string mainPageCs = File.ReadAllText(Path.Combine(appDir, "Views", "MainPage.xaml.cs"));
        check(coversCs.Contains("_lastScheduledCoverColumns", StringComparison.Ordinal)
            && coversCs.Contains("NotifyCoverEntriesChanged(", StringComparison.Ordinal)
            && mainPageCs.Contains("NotifyCoverEntriesChanged(entries);", StringComparison.Ordinal)
            && (mainPageCs.Contains("if (itemWidthChanged)\r\n                UpdateCoverTimer();", StringComparison.Ordinal)
                || mainPageCs.Contains("if (itemWidthChanged)\n                UpdateCoverTimer();", StringComparison.Ordinal)),
            "MainPage.Covers.cs invalidates stale wave timers and full-wait flag on column or folder-entry changes");

        int clearCalls = coversCs.Split("ClearCoverStaggerTimers();", StringSplitOptions.None).Length - 1;
        check(clearCalls >= 7,
            $"MainPage.Covers.cs clears stagger timers on stop, entry change, column change, drag/popup pause, and empty rotating counts (calls={clearCalls})");

        // Verify UiText.json remains UTF-8 without BOM, pure CRLF, and valid JSON.
        byte[] uiBytes = File.ReadAllBytes(Path.Combine(appDir, "Assets", "UiText.json"));
        bool hasBom = uiBytes.Length >= 3 && uiBytes[0] == 0xEF && uiBytes[1] == 0xBB && uiBytes[2] == 0xBF;
        string uiText = Encoding.UTF8.GetString(uiBytes);
        int bareLf = 0;
        for (int i = 0; i < uiText.Length; i++)
        {
            if (uiText[i] == '\n' && (i == 0 || uiText[i - 1] != '\r'))
                bareLf++;
        }
        using var _ = JsonDocument.Parse(uiText);
        check(!hasBom && bareLf == 0,
            $"UiText.json stays UTF-8 without BOM and pure CRLF (hasBom={hasBom}, bareLf={bareLf})");
    }
}
