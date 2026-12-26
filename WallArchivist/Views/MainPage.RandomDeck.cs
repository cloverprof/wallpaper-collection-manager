using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WallArchivist.Classification;
using WallArchivist.Services;

namespace WallArchivist.Views;

public sealed partial class MainPage
{
    private WallpaperUsageHistoryStore? _usageHistoryStore;
    private RandomPickDeckService? _randomDeckService;
    private QuickPkSession? _quickPkSession;
    private RandomPickDeckWindow? _randomDeckWindow;
    private IWallpaperService? _randomDeckWallpaperService;

    private WallpaperUsageHistoryStore UsageHistoryStore =>
        _usageHistoryStore ??= new WallpaperUsageHistoryStore(LocalDataPaths.ProfileDirectory);

    private RandomPickDeckService RandomDeckService =>
        _randomDeckService ??= new RandomPickDeckService(UsageHistoryStore);

    private QuickPkSession QuickPkSession =>
        _quickPkSession ??= new QuickPkSession(RandomDeckService);

    private void InitializeRandomDeckHooks()
    {
        _randomDeckWallpaperService = App.Current.Services.GetService(typeof(IWallpaperService)) as IWallpaperService;
        if (_randomDeckWallpaperService is not null)
            _randomDeckWallpaperService.WallpaperSwitched += OnWallpaperSwitchedForDeckHistory;
    }

    private void ReleaseRandomDeckHooks()
    {
        if (_randomDeckWallpaperService is not null)
        {
            _randomDeckWallpaperService.WallpaperSwitched -= OnWallpaperSwitchedForDeckHistory;
            _randomDeckWallpaperService = null;
        }
    }

    private void OnWallpaperSwitchedForDeckHistory(string projectJsonPath)
    {
        if (string.IsNullOrWhiteSpace(projectJsonPath)) return;
        UsageHistoryStore.RecordApplied(projectJsonPath);
    }

    internal void ShutdownRandomDeckWindow()
    {
        if (_randomDeckWindow is { } win)
        {
            _randomDeckWindow = null;
            try { win.ForceClose(); }
            catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException) { }
        }
    }

    private void OpenRandomPickDeck(bool startInPkMode = false)
    {
        if (ViewModel.IsLoading) return;
        var scope = CurrentFilteredPlaybackScope();
        bool isFiltered = scope.Length < ViewModel.LibraryCount
            || HasActiveSearchQuery
            || ViewModel.GeneralSceneryOnly
            || _showingPendingReviews
            || _folderPath.Depth > 0;
        string scopeLabel = LibraryHeading.Text is { Length: > 0 } heading ? heading : UiText.Get("全部壁纸");

        if (_randomDeckWindow is { } existing)
        {
            existing.ShowAndRefresh(scope, scopeLabel, isFiltered, switchToPk: startInPkMode ? true : null);
            return;
        }

        var options = new RandomPickDeckOptions
        {
            MainFilterPool = scope,
            GetEntireLibrary = GetSafeAwareEntireLibraryForDeck,
            GetClassificationIndex = () => ViewModel.CurrentClassificationIndex,
            GetVisualStyles = () => ViewModel.HasVisualStyleIndex ? ViewModel.VisualStyleSnapshot() : null,
            GetWallpaperSets = LoadWallpaperSetMembersForDeck,
            ScopeLabel = scopeLabel,
            IsFiltered = isFiltered,
            DeckService = RandomDeckService,
            PkSession = QuickPkSession,
            StartInPkMode = startInPkMode,
            ApplyWallpaper = (wp, monitorIndex) =>
            {
                if (wp.ProjectJsonPath is not { Length: > 0 } path) return;
                ViewModel.SelectedWallpaper = wp;
                var service = App.Current.Services.GetService(typeof(IWallpaperService)) as IWallpaperService;
                service?.SwitchWallpaper(path, monitorIndex);
            },
            ToggleFavorite = wp =>
            {
                ViewModel.ToggleFavorite(wp);
                return wp.IsFavorite;
            },
            LocateInMainList = LocateWallpaperInMainList,
            GetGroups = () => ViewModel.Groups,
            AddToGroup = (wp, groupName) =>
            {
                ViewModel.AddWallpaperToGroup(wp, groupName);
                ShowToastNotification(UiText.Get("随机抽选"), UiText.Format($"已加入「{groupName}」：{wp.DisplayName}"));
            },
            GetMonitors = () =>
            {
                ViewModel.LoadMonitors();
                return ViewModel.Monitors;
            },
            FormatSizeBadge = wp => ViewModel.FormatWallpaperDiskSizeLabel(wp)
        };

        var win = new RandomPickDeckWindow(options);
        MemoryTrimHelper.RegisterWindowOpened();
        win.Closed += (_, _) =>
        {
            if (ReferenceEquals(_randomDeckWindow, win))
                _randomDeckWindow = null;
            if (!win.IsHidden)
                MemoryTrimHelper.RegisterWindowClosed(compactLoh: true);
        };
        _randomDeckWindow = win;
        win.Activate();
    }

    private IReadOnlyList<WallpaperInfo> GetSafeAwareEntireLibraryForDeck()
    {
        bool publicSafeOnly = ViewModel.GeneralSceneryOnly || ViewModel.AgeRatings == WallpaperRatingFilter.Everyone;
        return WallpaperSwitchHistory.FilterAllowedWallpapers(
            ViewModel.AllWallpapersSnapshot,
            publicSafeOnly: publicSafeOnly,
            sceneryPredicate: ViewModel.GeneralSceneryOnly ? ViewModel.MatchesGeneralScenery : null);
    }

    private void SyncOpenRandomDeckPool()
    {
        if (_randomDeckWindow is not { } existing || existing.IsHidden || ViewModel.IsLoading) return;
        var scope = CurrentFilteredPlaybackScope();
        bool isFiltered = scope.Length < ViewModel.LibraryCount
            || HasActiveSearchQuery
            || ViewModel.GeneralSceneryOnly
            || _showingPendingReviews
            || _folderPath.Depth > 0;
        string scopeLabel = LibraryHeading.Text is { Length: > 0 } heading ? heading : UiText.Get("全部壁纸");
        existing.UpdatePool(scope, scopeLabel, isFiltered);
    }

    private void LocateWallpaperInMainList(WallpaperInfo target)
    {
        if (target.ProjectJsonPath is not { Length: > 0 } targetPath) return;

        if (WallpaperSetsToggle.IsChecked == true)
            SetWallpaperSetsOpen(false);

        WindowMaterialHelper.BringToFront(App.Current.MainWindow);

        var entry = WallpaperList.Items.OfType<WallpaperGalleryEntry>()
            .FirstOrDefault(item => item.Folder is null
                && item.Wallpaper?.ProjectJsonPath is { Length: > 0 } path
                && string.Equals(path, targetPath, StringComparison.OrdinalIgnoreCase));

        if (entry is not null)
        {
            ViewModel.SelectedWallpaper = entry.Wallpaper;
            WallpaperList.SelectedItem = entry;
            WallpaperList.ScrollIntoView(entry, ScrollIntoViewAlignment.Leading);
            ShowToastNotification(UiText.Get("已定位壁纸"), target.DisplayName);
            return;
        }

        // Fallback aligned with LocateWallpaperInGallery: clear blocking filters and switch to flat view
        // so locating works cleanly from subfolders or filtered views without leaving _showFolderWallpapers dirty.
        if (ViewModel.GeneralSceneryOnly)
            SetGeneralSceneryOnly(false);
        if (_showingPendingReviews)
            SetPendingReviewsVisible(false);

        ViewModel.AgeRatings = WallpaperRatingFilter.All;
        ViewModel.MissingCharacterOnly = false;
        ViewModel.UnclassifiedOnly = false;
        ViewModel.SetWorkshopFavoriteFilter(null);
        ViewModel.ThemeCachedOnly = false;
        WorkshopFavoritesToggle.IsChecked = false;
        ThemeCachedOnlyToggle.IsChecked = false;
        MissingCharacterToggle.IsChecked = false;
        UnclassifiedOnlyToggle.IsChecked = false;
        RefreshAgeRatingFilters();

        SetClassificationPanelOpen(false);

        string searchTerm = !string.IsNullOrWhiteSpace(target.WorkshopId)
            ? target.WorkshopId
            : target.DisplayName;
        SetSingleCommittedSearch(searchTerm, updateUi: true);

        var revealed = WallpaperList.Items.OfType<WallpaperGalleryEntry>()
            .FirstOrDefault(item => item.Folder is null
                && item.Wallpaper?.ProjectJsonPath is { Length: > 0 } path
                && string.Equals(path, targetPath, StringComparison.OrdinalIgnoreCase));
        if (revealed is not null)
        {
            ViewModel.SelectedWallpaper = revealed.Wallpaper;
            WallpaperList.SelectedItem = revealed;
            WallpaperList.ScrollIntoView(revealed, ScrollIntoViewAlignment.Leading);
            DispatcherQueue.TryEnqueue(() =>
            {
                if (!CanTouchUi || !IsLoaded) return;
                try
                {
                    if (WallpaperList.Items.Contains(revealed))
                    {
                        WallpaperList.SelectedItem = revealed;
                        WallpaperList.ScrollIntoView(revealed, ScrollIntoViewAlignment.Leading);
                    }
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    System.Diagnostics.Debug.WriteLine($"LocateWallpaperInMainList scroll warning: {ex.Message}");
                }
            });
            ShowToastNotification(UiText.Get("已定位壁纸"), target.DisplayName);
            return;
        }

        ShowToastNotification(UiText.Get("未在当前视图找到"), target.DisplayName);
    }

    private IReadOnlyList<(string Id, string Name, HashSet<string> MemberKeys)> LoadWallpaperSetMembersForDeck()
    {
        try
        {
            var store = ViewModel.GetWallpaperSetsStore();
            var manualFolders = store.ManualFolders.ToArray();
            if (manualFolders.Length == 0) return [];

            var result = new List<(string Id, string Name, HashSet<string> MemberKeys)>(manualFolders.Length);
            foreach (var folder in manualFolders.OrderBy(f => f.Name, StringComparer.CurrentCultureIgnoreCase))
            {
                var members = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var item in store.WallpapersIn([folder.Id]))
                {
                    if (!string.IsNullOrWhiteSpace(item.Key))
                        members.Add(item.Key);
                }
                if (members.Count > 0)
                    result.Add((folder.Id.ToString("D"), folder.Name, members));
            }
            return result;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException
            or InvalidOperationException or System.Text.Json.JsonException)
        {
            System.Diagnostics.Debug.WriteLine($"Could not load wallpaper sets for deck pool: {ex.Message}");
            return [];
        }
    }
}
