using System.Globalization;
using Microsoft.UI.Xaml.Controls.Primitives;
using WallArchivist.Classification;
using WallArchivist.Services;

namespace WallArchivist.Views;

public sealed partial class MainPage
{
    private static readonly StringComparer GalleryNameComparer =
        StringComparer.Create(CultureInfo.GetCultureInfo("zh-CN"), ignoreCase: true);
    private bool _readingSortSubscriptionTimes;
    private bool _readingSortDiskSizes;
    private DateTimeOffset _subscriptionTimesReadAt;
    private DateTimeOffset _subscriptionTimesFailedAt;
    private bool _shownWorkshopStatsUnavailableToast;

    private void GallerySortButton_Click(object sender, RoutedEventArgs e)
    {
        if (XamlRoot is null || ViewModel.IsLoading) return;

        var editor = new GallerySortEditor(ViewModel.GallerySortRules)
        {
            Width = Math.Clamp(XamlRoot.Size.Width - 36, 180, 360)
        };
        var presenter = new Style(typeof(FlyoutPresenter));
        presenter.Setters.Add(new Setter(FlyoutPresenter.PaddingProperty, new Thickness(12)));
        var flyout = new Flyout
        {
            Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft,
            Content = editor,
            FlyoutPresenterStyle = presenter
        };
        editor.ApplyButton.Click += async (_, _) =>
        {
            try
            {
                var rules = editor.Rules;
                if (rules.Any(r => r.Field == GallerySortField.Random))
                    ViewModel.RerollRandomSortSeed();
                ViewModel.SaveGallerySortRules(rules);
                flyout.Hide();
                UpdateUI(resetScroll: true);
                await RefreshSortSubscriptionTimesAsync(forceRetry: true, showFailureToast: true);
            }
            catch (Exception error) when (IsBatchError(error))
            {
                ShowToastNotification(UiText.Get("排序保存失败"), error.Message);
            }
        };
        TrackHeaderAnchoredFlyout(flyout);
        flyout.ShowAt(GallerySortButton);
    }

    private string? CurrentGalleryPinScope()
    {
        if (_showingPendingReviews) return null;
        if (ActiveSmartSetScopeOrNull() is { } smartScope)
            return smartScope;
        if (ClassificationPanel.Visibility == Visibility.Visible)
        {
            if (_folderPath.Depth > 0)
                return PinnedItemsStore.PathScope(_folderPath.Filters);
            if (IsShowingClassificationFolders && _folderPath.Grouping is { } rootKind)
                return PinnedItemsStore.FacetScope(rootKind);
        }
        return PinnedItemsStore.AllScopeKey;
    }

    private static string? EntryPinItemKey(WallpaperGalleryEntry entry) =>
        entry.Folder is { } folder
            ? PinnedItemsStore.FolderItemKey(folder.Key)
            : entry.Wallpaper is { } wallpaper ? PinnedItemsStore.WallpaperItemKey(wallpaper) : null;

    private WallpaperGalleryEntry[] SortGalleryEntries(WallpaperGalleryEntry[] entries)
    {
        if (entries.Length == 0) return entries;
        entries = SortGalleryEntriesCore(entries);
        if (CurrentGalleryPinScope() is { } pinScope)
        {
            var pinnedKeys = ViewModel.GetPinnedKeys(pinScope);
            if (pinnedKeys.Count > 0)
            {
                entries = ViewModel.OrderWithScopedPins(pinScope, entries, EntryPinItemKey, static e => e.Folder is not null);
                var pinnedSet = new HashSet<string>(pinnedKeys, StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < entries.Length; i++)
                {
                    string? key = EntryPinItemKey(entries[i]);
                    bool isPinned = !string.IsNullOrEmpty(key) && pinnedSet.Contains(key);
                    if (entries[i].IsPinned != isPinned)
                        entries[i] = entries[i] with { IsPinned = isPinned };
                }
            }
        }
        return entries;
    }

    private WallpaperGalleryEntry[] SortGalleryEntriesCore(WallpaperGalleryEntry[] entries)
    {
        var rules = ViewModel.GallerySortRules;
        if (entries.Length < 2) return entries;
        bool hasTopicWorkFolders = entries.Any(entry =>
            entry.Folder is { Key: var key } && ClassificationDirectorySettings.IsGenericTopicWork(key));
        if (rules.Count == 0 && !hasTopicWorkFolders) return entries;

        // Keep specific IP work folders before generic topic-* folders, and all folders before direct wallpapers.
        var sorted = entries.OrderBy(entry => ClassificationDirectorySettings.WorkFolderSortBucket(entry.Folder?.Key));
        foreach (var rule in rules)
        {
            sorted = rule.Field switch
            {
                GallerySortField.WallpaperCount => rule.Descending
                    ? sorted.ThenByDescending(entry => entry.Folder?.Count ?? 1)
                    : sorted.ThenBy(entry => entry.Folder?.Count ?? 1),
                GallerySortField.Name => rule.Descending
                    ? sorted.ThenByDescending(entry => entry.Name, GalleryNameComparer)
                    : sorted.ThenBy(entry => entry.Name, GalleryNameComparer),
                GallerySortField.SubscriptionTime =>
                    sorted.ThenBy(EntrySubscriptionTime, UintMetricComparer(rule.Descending)),
                GallerySortField.CreationTime =>
                    sorted.ThenBy(EntryCreationTime, UintMetricComparer(rule.Descending)),
                GallerySortField.UpdateTime =>
                    sorted.ThenBy(EntryUpdateTime, UintMetricComparer(rule.Descending)),
                GallerySortField.DiskSize =>
                    sorted.ThenBy(EntryDiskSize, DiskSizeComparer(rule.Descending)),
                GallerySortField.WorkshopSubscribers =>
                    sorted.ThenBy(EntrySubscribers, UlongPairComparer(rule.Descending)),
                GallerySortField.WorkshopFavorites =>
                    sorted.ThenBy(EntryFavorites, UlongMetricComparer(rule.Descending)),
                GallerySortField.WorkshopScore =>
                    sorted.ThenBy(EntryScore, ScorePairComparer(rule.Descending)),
                GallerySortField.ApprovedTrophy => rule.Descending
                    ? sorted.ThenByDescending(EntryApprovedRank)
                    : sorted.ThenBy(EntryApprovedRank),
                GallerySortField.Random => rule.Descending
                    ? sorted.ThenByDescending(EntryRandomRank)
                    : sorted.ThenBy(EntryRandomRank),
                _ => sorted
            };
        }
        return sorted.ToArray();
    }

    private uint EntrySubscriptionTime(WallpaperGalleryEntry entry)
    {
        if (entry.Folder is { } folder) return folder.LatestSubscriptionTime;
        return entry.Wallpaper is { } wallpaper ? ViewModel.SubscriptionTimeOf(wallpaper) : 0;
    }

    private uint EntryCreationTime(WallpaperGalleryEntry entry)
    {
        if (entry.Folder is { } folder) return folder.LatestCreationTime;
        return entry.Wallpaper is { } wallpaper ? ViewModel.CreationTimeOf(wallpaper) : 0;
    }

    private uint EntryUpdateTime(WallpaperGalleryEntry entry)
    {
        if (entry.Folder is { } folder) return folder.LatestUpdateTime;
        return entry.Wallpaper is { } wallpaper ? ViewModel.UpdateTimeOf(wallpaper) : 0;
    }

    private long EntryDiskSize(WallpaperGalleryEntry entry)
    {
        if (entry.Folder is { } folder) return folder.TotalBytes;
        return entry.Wallpaper is { } wallpaper ? ViewModel.DiskSizeOf(wallpaper) : 0;
    }

    private (ulong Primary, ulong Secondary) EntrySubscribers(WallpaperGalleryEntry entry)
    {
        if (entry.Folder is { } folder) return (folder.MaxSubscribers, 0);
        if (entry.Wallpaper is { } wallpaper)
            return (ViewModel.WorkshopSubscribersOf(wallpaper), ViewModel.WorkshopLifetimeSubscribersOf(wallpaper));
        return (0, 0);
    }

    private ulong EntryFavorites(WallpaperGalleryEntry entry)
    {
        if (entry.Folder is { } folder) return folder.MaxFavorites;
        return entry.Wallpaper is { } wallpaper ? ViewModel.WorkshopFavoritesOf(wallpaper) : 0;
    }

    private (double Score, uint Votes) EntryScore(WallpaperGalleryEntry entry)
    {
        if (entry.Folder is { } folder) return (folder.BestScore, 0);
        if (entry.Wallpaper is { } wallpaper)
            return (ViewModel.WorkshopScoreOf(wallpaper), ViewModel.WorkshopVotesUpOf(wallpaper));
        return (0.0, 0);
    }

    private int EntryApprovedRank(WallpaperGalleryEntry entry)
    {
        if (entry.Folder is { } folder) return folder.ApprovedCount;
        return entry.Wallpaper is { } wallpaper && ViewModel.IsApprovedOf(wallpaper) ? 1 : 0;
    }

    private int EntryRandomRank(WallpaperGalleryEntry entry)
    {
        string key = entry.Folder is { } folder
            ? $"{folder.Key.Kind}:{folder.Key.Id}"
            : entry.Wallpaper?.ProjectJsonPath ?? entry.Name;
        return ViewModel.RandomRankOf(key);
    }

    private static IComparer<uint> UintMetricComparer(bool descending) =>
        Comparer<uint>.Create((left, right) => WorkshopSubscriptions.CompareUintMetric(left, right, descending));

    private static IComparer<ulong> UlongMetricComparer(bool descending) =>
        Comparer<ulong>.Create((left, right) =>
        {
            if (left == right) return 0;
            if (left == 0) return 1;
            if (right == 0) return -1;
            return descending ? right.CompareTo(left) : left.CompareTo(right);
        });

    private static IComparer<(ulong Primary, ulong Secondary)> UlongPairComparer(bool descending) =>
        Comparer<(ulong Primary, ulong Secondary)>.Create((left, right) =>
        {
            bool lZero = left.Primary == 0 && left.Secondary == 0;
            bool rZero = right.Primary == 0 && right.Secondary == 0;
            if (lZero && rZero) return 0;
            if (lZero) return 1;
            if (rZero) return -1;
            int cmp = descending ? right.Primary.CompareTo(left.Primary) : left.Primary.CompareTo(right.Primary);
            if (cmp != 0) return cmp;
            return descending ? right.Secondary.CompareTo(left.Secondary) : left.Secondary.CompareTo(right.Secondary);
        });

    private static IComparer<(double Score, uint Votes)> ScorePairComparer(bool descending) =>
        Comparer<(double Score, uint Votes)>.Create((left, right) =>
        {
            bool lZero = left.Score <= 0 && left.Votes == 0;
            bool rZero = right.Score <= 0 && right.Votes == 0;
            if (lZero && rZero) return 0;
            if (lZero) return 1;
            if (rZero) return -1;
            int cmp = descending ? right.Score.CompareTo(left.Score) : left.Score.CompareTo(right.Score);
            if (cmp != 0) return cmp;
            return descending ? right.Votes.CompareTo(left.Votes) : left.Votes.CompareTo(right.Votes);
        });

    private static IComparer<long> DiskSizeComparer(bool descending) =>
        Comparer<long>.Create((left, right) =>
        {
            if (left == right) return 0;
            if (left <= 0) return 1;
            if (right <= 0) return -1;
            return descending ? right.CompareTo(left) : left.CompareTo(right);
        });

    private void UpdateSortProgressIndicator()
    {
        bool busy = _readingSortDiskSizes || _readingSortSubscriptionTimes;
        GallerySortProgress.IsActive = busy;
        GallerySortProgress.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        GallerySortIcon.Visibility = busy ? Visibility.Collapsed : Visibility.Visible;
        string tip = _readingSortSubscriptionTimes ? UiText.Get("正在从 Steam 读取工坊统计与时间…")
            : _readingSortDiskSizes ? UiText.Get("正在统计壁纸占用大小")
            : UiText.Get("按壁纸数、占用大小、名称、时间、工坊订阅/收藏/评分、绿色奖杯或随机排序，支持多级决胜。");
        ToolTipService.SetToolTip(GallerySortButton, tip);
    }

    private async Task RefreshSortDiskSizesAsync()
    {
        if (_readingSortDiskSizes || !ViewModel.HasUnmeasuredDiskSizes) return;

        _readingSortDiskSizes = true;
        UpdateSortProgressIndicator();
        try
        {
            bool updated = await ViewModel.RefreshDiskSizesAsync();
            if (!CanTouchUi || !IsLoaded) return;
            if (updated && (ViewModel.SortsByDiskSize || ThemeService.Active.Current.CardShowSizeBadge)) UpdateUI();
        }
        finally
        {
            _readingSortDiskSizes = false;
            if (CanTouchUi) UpdateSortProgressIndicator();
        }
    }

    private async Task RefreshSortSubscriptionTimesAsync(bool forceRetry = false, bool showFailureToast = true)
    {
        await RefreshSortDiskSizesAsync();
        if (_readingSortSubscriptionTimes || !ViewModel.NeedsWorkshopSortStats) return;
        var now = DateTimeOffset.UtcNow;
        if (now - _subscriptionTimesReadAt < TimeSpan.FromMinutes(2)) return;
        if (!forceRetry && now - _subscriptionTimesFailedAt < TimeSpan.FromSeconds(15)) return;

        _readingSortSubscriptionTimes = true;
        UpdateSortProgressIndicator();
        try
        {
            var stats = await WorkshopSubscriptions.ReadSubscribedStatsAsync(WallpaperEngineExecutable());
            if (!CanTouchUi || !IsLoaded) return;
            if (stats.Count > 0)
            {
                ViewModel.SetWorkshopStats(stats);
                _subscriptionTimesReadAt = DateTimeOffset.UtcNow;
                _subscriptionTimesFailedAt = default;
                if (ViewModel.NeedsWorkshopSortStats) UpdateUI();
            }
            else
            {
                // Never lock out retries for 2 minutes or overwrite valid cache when Steam returns empty.
                _subscriptionTimesFailedAt = DateTimeOffset.UtcNow;
            }
        }
        catch (Exception error) when (IsBatchError(error) || error is TimeoutException
            or System.Runtime.InteropServices.ExternalException or ArgumentException or NotSupportedException)
        {
            _subscriptionTimesFailedAt = DateTimeOffset.UtcNow;
            if (CanTouchUi && ViewModel.NeedsWorkshopSortStats && (showFailureToast || !_shownWorkshopStatsUnavailableToast))
            {
                _shownWorkshopStatsUnavailableToast = true;
                ShowToastNotification(UiText.Get("Steam 工坊数据暂不可用"), UiText.Get("当前将使用本地缓存或文件时间排序；确认 Steam 已登录后可重新应用排序。"));
            }
        }
        finally
        {
            _readingSortSubscriptionTimes = false;
            if (CanTouchUi) UpdateSortProgressIndicator();
        }
    }
}
