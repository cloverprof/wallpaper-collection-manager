using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WallArchivist.Services;

namespace WallArchivist.Views;

public sealed partial class MainPage
{
    private bool _vaultRecoveryBannerChecked;
    private UsageStatsWindow? _usageStatsWindow;
    private InfoBar? _vaultRecoveryBanner;

    private void UsageStatsMenu_Click(object sender, RoutedEventArgs e) =>
        OpenUsageStatsWindow(UsageStatsTab.Overview);

    internal void OpenUsageStatsWindow(UsageStatsTab initialTab = UsageStatsTab.Overview)
    {
        if (_usageStatsWindow is not null)
        {
            _usageStatsWindow.SelectTab(initialTab);
            return;
        }

        var usageTracker = App.Current.Services.GetService(typeof(WallpaperUsageTracker)) as WallpaperUsageTracker;
        var dataVault = App.Current.Services.GetService(typeof(PersonalDataVaultService)) as PersonalDataVaultService;
        var wallpaperService = App.Current.Services.GetService(typeof(IWallpaperService)) as IWallpaperService;

        var monitorService = App.Current.Services.GetService(typeof(IMonitorService)) as IMonitorService;

        var options = new UsageStatsWindowOptions(
            BuildInsights: rankBy => ViewModel.BuildUsageInsights(rankBy),
            GetMonitors: () => (IReadOnlyList<MonitorInfo>?)monitorService?.GetAllMonitors() ?? ViewModel.Monitors ?? [],
            ApplyWallpaper: (wallpaper, monitorIndex) =>
            {
                if (wallpaper.ProjectJsonPath is { Length: > 0 } path)
                    wallpaperService?.SwitchWallpaper(path, monitorIndex);
            },
            LocateWallpaper: LocateWallpaperInGallery,
            ReloadAfterVaultImportAsync: ApplyReloadAfterVaultImportAsync,
            UsageTracker: usageTracker,
            DataVault: dataVault,
            OwnerWindow: App.Current.MainWindow,
            NotifyToast: (title, message) => ShowToastNotification(title, message),
            ScanLibraryHealthAsync: ScanLibraryHealthReportAsync,
            ReloadAfterHealthCleanupAsync: async () =>
            {
                await ViewModel.ReloadProfileAfterCleanupAsync();
                UpdateUI();
            });

        var window = new UsageStatsWindow(options, initialTab);
        MemoryTrimHelper.RegisterWindowOpened();
        window.Closed += (_, _) =>
        {
            if (ReferenceEquals(_usageStatsWindow, window))
                _usageStatsWindow = null;
            if (!window.IsHidden)
                MemoryTrimHelper.RegisterWindowClosed(compactLoh: true);
        };
        _usageStatsWindow = window;
        window.Activate();
    }

    internal void ShutdownStatsAndVaultWindow()
    {
        var window = _usageStatsWindow;
        _usageStatsWindow = null;
        if (window is not null)
        {
            try { window.ForceClose(); } catch { }
        }
    }

    private async Task ApplyReloadAfterVaultImportAsync()
    {
        await ViewModel.ReloadAfterVaultImportAsync();
        _wallpaperSetsView?.ReloadFromDisk();
        var restoredSession = _sessionStateStore?.Load();
        if (restoredSession is not null)
        {
            if (WallpaperSetsToggle.IsChecked == true && restoredSession.ActiveSection != SessionWorkspaceSection.WallpaperSets)
                SetWallpaperSetsOpen(false);
            RestoreSessionAfterLibraryLoad();
        }
        else
        {
            _folderPath.RestoreGroupings(ViewModel.ClassificationFolderGroupings);
            GoToClassificationFolder(0);
            UpdateUI();
        }
        RefreshPinnedSavedViews(force: true);
        ApplyThemeResources();
        _bilibiliHarvestWindow?.ReloadPresetsFromDisk();
        if (_wallpaperConfigOpen && _wallpaperConfigPanel is { CurrentWallpaper: { } activeWp })
            _ = _wallpaperConfigPanel.LoadWallpaperAsync(activeWp);
    }

    private void LocateWallpaperInGallery(WallpaperInfo wallpaper)
    {
        if (wallpaper is null) return;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!CanTouchUi || !IsLoaded) return;
            try
            {
                WindowMaterialHelper.BringToFront(App.Current.MainWindow);
                if (WallpaperSetsToggle.IsChecked == true)
                    SetWallpaperSetsOpen(false);

                if (ViewModel.GeneralSceneryOnly)
                    SetGeneralSceneryOnly(false);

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

                // Open flat view so the located wallpaper is immediately visible regardless of folder depth
                SetClassificationPanelOpen(false);

                string searchTerm = !string.IsNullOrWhiteSpace(wallpaper.WorkshopId)
                    ? wallpaper.WorkshopId
                    : wallpaper.DisplayName;
                SetSingleCommittedSearch(searchTerm, updateUi: true);

                DispatcherQueue.TryEnqueue(() =>
                {
                    if (!CanTouchUi || !IsLoaded) return;
                    try
                    {
                        var match = WallpaperList.Items.OfType<WallpaperGalleryEntry>()
                            .FirstOrDefault(e => e.Wallpaper is not null && e.Wallpaper.Equals(wallpaper));
                        if (match is not null)
                        {
                            WallpaperList.SelectedItem = match;
                            WallpaperList.ScrollIntoView(match, ScrollIntoViewAlignment.Leading);
                        }
                    }
                    catch (Exception ex) when (ex is not OutOfMemoryException)
                    {
                        System.Diagnostics.Debug.WriteLine($"LocateWallpaperInGallery scroll warning: {ex.Message}");
                    }
                });
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                System.Diagnostics.Debug.WriteLine($"LocateWallpaperInGallery warning: {ex.Message}");
            }
        });
    }

    private async Task CheckRecoverableVaultBackupOnStartupAsync()
    {
        if (_vaultRecoveryBannerChecked || XamlRoot is null) return;
        _vaultRecoveryBannerChecked = true;

        if (App.Current.Services.GetService(typeof(PersonalDataVaultService)) is not PersonalDataVaultService vault)
            return;

        RecoverableBackupInfo? recoverable;
        try
        {
            recoverable = await Task.Run(() => vault.DetectRecoverableBackup());
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine($"Vault recovery check skipped: {ex.Message}");
            return;
        }

        if (!CanTouchUi || !IsLoaded || recoverable is null || FollowNotice.Parent is not StackPanel bannerHost)
            return;

        if (_vaultRecoveryBanner is not null)
            return;

        var restoreBtn = new Button
        {
            Content = UiText.Get("恢复数据")
        };
        restoreBtn.Click += async (_, _) =>
        {
            try { await ConfirmAndRestoreRecoverableBackupAsync(vault, recoverable); }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                System.Diagnostics.Debug.WriteLine($"Vault recovery click failed: {ex.Message}");
            }
        };

        var infoBar = new InfoBar
        {
            IsOpen = true,
            IsClosable = true,
            Severity = InfoBarSeverity.Informational,
            Margin = new Thickness(16, 4, 16, 4),
            Title = UiText.Get("检测到本地自动备份，可恢复个人数据"),
            Message = UsageStatsFormatters.FormatManifestHeadline(recoverable.Manifest)
                + " · " + UsageStatsFormatters.FormatManifestCompactSummary(recoverable.Manifest),
            ActionButton = restoreBtn
        };
        infoBar.Closed += (_, _) =>
        {
            bannerHost.Children.Remove(infoBar);
            if (ReferenceEquals(_vaultRecoveryBanner, infoBar))
                _vaultRecoveryBanner = null;
        };

        _vaultRecoveryBanner = infoBar;
        bannerHost.Children.Insert(0, infoBar);
    }

    private async Task ConfirmAndRestoreRecoverableBackupAsync(PersonalDataVaultService vault, RecoverableBackupInfo recoverable)
    {
        if (XamlRoot is null || _editingClassification || _batchOperationRunning || IsContentDialogOpen) return;
        _editingClassification = true;
        try
        {
            string details = UsageStatsFormatters.FormatManifestHeadline(recoverable.Manifest)
                + "\n\n" + UsageStatsFormatters.FormatManifestCompactSummary(recoverable.Manifest)
                + "\n\n" + UiText.Get("恢复前会自动保存当前空白配置快照，可随时回滚。");

            var dialog = new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = UiText.Get("恢复个人数据备份"),
                Content = BatchDialogText(details),
                PrimaryButtonText = UiText.Get("立即恢复"),
                CloseButtonText = UiText.Get("暂不恢复"),
                DefaultButton = ContentDialogButton.Primary
            };
            FitBatchDialog(dialog);
            var choice = await TryShowContentDialogAsync(dialog);
            if (choice != ContentDialogResult.Primary)
                return;

            var usageTracker = App.Current.Services.GetService(typeof(WallpaperUsageTracker)) as WallpaperUsageTracker;
            usageTracker?.Flush();
            _sessionStateStore?.Flush();
            await Task.Run(() => vault.ImportBackupPackage(
                recoverable.BackupPath, LocalDataPaths.ProfileDirectory, VaultImportMode.Replace));

            await ApplyReloadAfterVaultImportAsync();

            if (_vaultRecoveryBanner is { } bar)
            {
                bar.IsOpen = false;
                _vaultRecoveryBanner = null;
            }
            UiSoundService.Shared.Play(UiSoundCue.Confirm);
            ShowToastNotification(UiText.Get("个人数据已恢复"), Path.GetFileName(recoverable.BackupPath));
        }
        catch (Exception ex) when (IsBatchError(ex))
        {
            ShowToastNotification(UiText.Get("恢复备份失败"), ex.Message);
        }
        finally
        {
            _editingClassification = false;
        }
    }
}
