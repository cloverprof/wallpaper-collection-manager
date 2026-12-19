using System;
using System.Linq;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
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
            try { win.Close(); }
            catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException) { }
        }
    }

    private void RandomDeckButton_Click(object sender, RoutedEventArgs e) => OpenRandomPickDeck(startInPkMode: false);

    private void OpenRandomPickDeck(bool startInPkMode = false)
    {
        if (ViewModel.IsLoading) return;
        var scope = CurrentFilteredPlaybackScope();
        bool isFiltered = scope.Length < ViewModel.LibraryCount
            || !string.IsNullOrWhiteSpace(SearchBox.Text)
            || ViewModel.GeneralSceneryOnly
            || _showingPendingReviews
            || _folderPath.Depth > 0;
        string scopeLabel = LibraryHeading.Text is { Length: > 0 } heading ? heading : UiText.Get("全部壁纸");

        if (_randomDeckWindow is { } existing)
        {
            existing.UpdatePool(scope, scopeLabel, isFiltered, switchToPk: startInPkMode ? true : null);
            existing.Activate();
            return;
        }

        var options = new RandomPickDeckOptions
        {
            Pool = scope,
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
                ShowToastNotification(UiText.Get("壁纸盲盒"), UiText.Format($"已加入「{groupName}」：{wp.DisplayName}"));
            },
            GetMonitors = () =>
            {
                ViewModel.LoadMonitors();
                return ViewModel.Monitors;
            },
            FormatSizeBadge = wp => ViewModel.FormatWallpaperSizeBadge(wp)
        };

        var win = new RandomPickDeckWindow(options);
        win.Closed += (_, _) =>
        {
            if (ReferenceEquals(_randomDeckWindow, win))
                _randomDeckWindow = null;
        };
        _randomDeckWindow = win;
        win.Activate();
    }

    private void LocateWallpaperInMainList(WallpaperInfo target)
    {
        if (target.ProjectJsonPath is not { Length: > 0 } targetPath) return;

        if (WallpaperSetsToggle.IsChecked == true)
            SetWallpaperSetsOpen(false);

        App.Current.MainWindow.Activate();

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

        // Fallback: if currently browsing folder cards, show flat wallpapers in this scope once.
        if (IsShowingClassificationFolders)
        {
            _showFolderWallpapers = true;
            UpdateUI(resetScroll: false);
            var revealed = WallpaperList.Items.OfType<WallpaperGalleryEntry>()
                .FirstOrDefault(item => item.Folder is null
                    && item.Wallpaper?.ProjectJsonPath is { Length: > 0 } path
                    && string.Equals(path, targetPath, StringComparison.OrdinalIgnoreCase));
            if (revealed is not null)
            {
                ViewModel.SelectedWallpaper = revealed.Wallpaper;
                WallpaperList.SelectedItem = revealed;
                WallpaperList.ScrollIntoView(revealed, ScrollIntoViewAlignment.Leading);
                ShowToastNotification(UiText.Get("已定位壁纸"), target.DisplayName);
                return;
            }
        }

        ShowToastNotification(UiText.Get("未在当前视图找到"), target.DisplayName);
    }
}
