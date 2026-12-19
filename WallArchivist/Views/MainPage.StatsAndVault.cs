using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WallArchivist.Services;

namespace WallArchivist.Views;

public sealed partial class MainPage
{
    private bool _statsAndVaultMenuAdded;
    private bool _vaultRecoveryBannerChecked;
    private UsageStatsWindow? _usageStatsWindow;
    private InfoBar? _vaultRecoveryBanner;

    private void InitializeStatsAndVaultMenu()
    {
        if (_statsAndVaultMenuAdded || ClassificationDataButton.Flyout is not MenuFlyout flyout)
            return;
        _statsAndVaultMenuAdded = true;

        var statsItem = new MenuFlyoutItem
        {
            Text = UiText.Get("使用统计与最爱看板…"),
            Icon = new FontIcon { Glyph = "\uE9D9" }
        };
        ToolTipService.SetToolTip(statsItem, UiText.Get("查看亮屏陪伴时长、严格挂图跨度、最爱排行、作品/角色偏好与冷门宝藏。"));
        statsItem.Click += (_, _) => OpenUsageStatsWindow(UsageStatsTab.Overview);

        flyout.Items.Insert(0, statsItem);
        flyout.Items.Insert(1, new MenuFlyoutSeparator());

        var vaultItem = new MenuFlyoutItem
        {
            Text = UiText.Get("个人数据保险箱与跨机迁移…"),
            Icon = new FontIcon { Glyph = "\uE72E" }
        };
        ToolTipService.SetToolTip(vaultItem, UiText.Get("管理三层防丢备份：本地自动守护、一键导出/智能合并迁移包与云盘同步目录。"));
        vaultItem.Click += (_, _) => OpenUsageStatsWindow(UsageStatsTab.Vault);

        MenuFlyoutSubItem? backupSubmenu = flyout.Items
            .OfType<MenuFlyoutSubItem>()
            .FirstOrDefault(s => string.Equals(s.Text, UiText.Get("备份与还原"), StringComparison.Ordinal));
        if (backupSubmenu is not null)
        {
            backupSubmenu.Items.Insert(0, vaultItem);
            backupSubmenu.Items.Insert(1, new MenuFlyoutSeparator());
        }
        else
        {
            flyout.Items.Insert(2, vaultItem);
        }
    }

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
            ReloadAfterVaultImportAsync: async () =>
            {
                await ViewModel.ReloadAfterVaultImportAsync();
                _folderPath.RestoreGroupings(ViewModel.ClassificationFolderGroupings);
                GoToClassificationFolder(0);
                RefreshPinnedSavedViews(force: true);
                ApplyThemeResources();
                UpdateUI();
            },
            UsageTracker: usageTracker,
            DataVault: dataVault,
            OwnerWindow: App.Current.MainWindow,
            NotifyToast: (title, message) => ShowToastNotification(title, message));

        var window = new UsageStatsWindow(options, initialTab);
        window.Closed += (_, _) =>
        {
            if (ReferenceEquals(_usageStatsWindow, window))
                _usageStatsWindow = null;
        };
        _usageStatsWindow = window;
        window.Activate();
    }

    private void ShutdownStatsAndVaultWindow()
    {
        var window = _usageStatsWindow;
        _usageStatsWindow = null;
        if (window is not null)
        {
            try { window.Close(); } catch { }
        }
    }

    private void LocateWallpaperInGallery(WallpaperInfo wallpaper)
    {
        if (wallpaper is null) return;
        DispatcherQueue.TryEnqueue(() =>
        {
            try
            {
                App.Current.MainWindow.Activate();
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
                SearchBox.Text = searchTerm;
                ViewModel.SearchText = searchTerm;
                UpdateUI(resetScroll: true);

                DispatcherQueue.TryEnqueue(() =>
                {
                    var match = WallpaperList.Items.OfType<WallpaperGalleryEntry>()
                        .FirstOrDefault(e => e.Wallpaper is not null && e.Wallpaper.Equals(wallpaper));
                    if (match is not null)
                    {
                        WallpaperList.SelectedItem = match;
                        WallpaperList.ScrollIntoView(match, ScrollIntoViewAlignment.Leading);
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

        if (recoverable is null || FollowNotice.Parent is not StackPanel bannerHost)
            return;

        if (_vaultRecoveryBanner is not null)
            return;

        var restoreBtn = new Button
        {
            Content = UiText.Get("一键恢复数据")
        };
        restoreBtn.Click += async (_, _) => await ConfirmAndRestoreRecoverableBackupAsync(vault, recoverable);

        var infoBar = new InfoBar
        {
            IsOpen = true,
            IsClosable = true,
            Severity = InfoBarSeverity.Informational,
            Margin = new Thickness(16, 4, 16, 4),
            Title = UiText.Get("检测到本地自动备份，可一键恢复个人数据"),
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
        if (XamlRoot is null || _editingClassification || _batchOperationRunning) return;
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
            if (await dialog.ShowAsync() != ContentDialogResult.Primary)
                return;

            var usageTracker = App.Current.Services.GetService(typeof(WallpaperUsageTracker)) as WallpaperUsageTracker;
            usageTracker?.Flush();
            await Task.Run(() => vault.ImportBackupPackage(
                recoverable.BackupPath, LocalDataPaths.ProfileDirectory, VaultImportMode.Replace));

            await ViewModel.ReloadAfterVaultImportAsync();
            _folderPath.RestoreGroupings(ViewModel.ClassificationFolderGroupings);
            GoToClassificationFolder(0);
            RefreshPinnedSavedViews(force: true);
            ApplyThemeResources();
            UpdateUI();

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
