using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Media.Imaging;
using WallArchivist.Services;
using Windows.System;

namespace WallArchivist.Views;

public sealed partial class MainPage
{
    private const string GitHubHomeUrl = "https://github.com/cloverprof/wallpaper-collection-manager";
    private const string GitHubIssuesUrl = "https://github.com/cloverprof/wallpaper-collection-manager/issues";

    private bool _showingAboutDialog;

    private void SettingsButton_Click(object sender, RoutedEventArgs e)
    {
        DismissRailHintImmediate();
        var menu = new MenuFlyout
        {
            Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.RightEdgeAlignedBottom
        };

        var appearance = new MenuFlyoutItem { Text = UiText.Get("外观与性能…"), Icon = new FontIcon { Glyph = "\uE790" } };
        appearance.Click += AppearanceButton_Click;
        menu.Items.Add(appearance);

        var colorModeSub = new MenuFlyoutSubItem { Text = UiText.Get("颜色模式"), Icon = new FontIcon { Glyph = "\uE793" } };
        var currentColorMode = ThemeService.Active.GetPreference();
        AddColorModeOption(colorModeSub, UiText.Get("深色（默认）"), ThemePreference.Dark, currentColorMode);
        AddColorModeOption(colorModeSub, UiText.Get("浅色"), ThemePreference.Light, currentColorMode);
        AddColorModeOption(colorModeSub, UiText.Get("跟随系统"), ThemePreference.FollowSystem, currentColorMode);
        menu.Items.Add(colorModeSub);

        var languages = new MenuFlyoutSubItem { Text = UiText.Get("语言"), Icon = new FontIcon { Glyph = "\uE774" } };
        ToolTipService.SetToolTip(languages, UiText.Get("切换语言时会重新打开 WallArchivist。"));
        AddLanguage(languages, "中文", english: false);
        AddLanguage(languages, "English", english: true);
        menu.Items.Add(languages);

        menu.Items.Add(new MenuFlyoutSeparator());

        var closeSub = new MenuFlyoutSubItem { Text = UiText.Get("关闭窗口时"), Icon = new FontIcon { Glyph = "\uE8BB" } };
        var currentCloseBehavior = App.Current.CurrentCloseBehavior;
        AddCloseBehaviorOption(closeSub, UiText.Get("最小化到系统托盘"), CloseBehavior.MinimizeToTray, currentCloseBehavior);
        AddCloseBehaviorOption(closeSub, UiText.Get("直接退出程序"), CloseBehavior.Exit, currentCloseBehavior);
        menu.Items.Add(closeSub);

        var autoStartItem = new ToggleMenuFlyoutItem
        {
            Text = UiText.Get("开机自动启动"),
            IsChecked = StartupRegistration.IsEnabled()
        };
        ToolTipService.SetToolTip(autoStartItem, UiText.Get("登录 Windows 时自动静默启动到系统托盘，无需管理员权限。"));
        autoStartItem.Click += (_, _) =>
        {
            bool target = autoStartItem.IsChecked;
            if (!StartupRegistration.TrySetEnabled(target, out string? error))
            {
                autoStartItem.IsChecked = StartupRegistration.IsEnabled();
                ShowToastNotification(UiText.Get("开机自启设置失败"), error ?? UiText.Get("无法更新开机自启设置。"));
                return;
            }
            ShowToastNotification(
                UiText.Get("开机自动启动"),
                target ? UiText.Get("已开启开机静默启动到系统托盘。") : UiText.Get("已关闭开机自动启动。"));
        };
        menu.Items.Add(autoStartItem);

        menu.Items.Add(new MenuFlyoutSeparator());

        var vaultItem = new MenuFlyoutItem { Text = UiText.Get("数据备份与迁移…"), Icon = new FontIcon { Glyph = "\uE72E" } };
        ToolTipService.SetToolTip(vaultItem, UiText.Get("管理自动备份、打包迁移全部个人数据或从备份恢复。"));
        vaultItem.Click += (_, _) => OpenUsageStatsWindow(UsageStatsTab.Vault);
        menu.Items.Add(vaultItem);

        menu.Items.Add(new MenuFlyoutSeparator());

        var helpSub = new MenuFlyoutSubItem { Text = UiText.Get("帮助与指南"), Icon = new FontIcon { Glyph = "\uE897" } };
        var guideItem = new MenuFlyoutItem { Text = UiText.Get("新手引导与功能指南…"), Icon = new FontIcon { Glyph = "\uE734" } };
        ToolTipService.SetToolTip(guideItem, UiText.Get("重新运行主界面 5 步交互式功能导览，可随时跳过。"));
        guideItem.Click += OnboardingGuide_Click;
        helpSub.Items.Add(guideItem);

        var manual = new MenuFlyoutItem { Text = UiText.Get("使用手册"), Icon = new FontIcon { Glyph = "\uE82D" } };
        manual.Click += async (_, _) =>
        {
            try { await OpenUserGuideAsync(); }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                ShowToastNotification(UiText.Get("错误"), ex.Message);
            }
        };
        helpSub.Items.Add(manual);

        var shortcuts = new MenuFlyoutItem
        {
            Text = UiText.Get("快捷键一览…"),
            Icon = new FontIcon { Glyph = "\uE765" },
            KeyboardAcceleratorTextOverride = "F1"
        };
        shortcuts.Click += async (_, _) =>
        {
            try { await ShowKeyboardShortcutsDialogAsync(); }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Debug.WriteLine($"ShowKeyboardShortcutsDialogAsync failed: {ex.Message}");
            }
        };
        helpSub.Items.Add(shortcuts);
        menu.Items.Add(helpSub);

        menu.Items.Add(new MenuFlyoutSeparator());

        var checkUpdates = new MenuFlyoutItem { Text = UiText.Get("检查更新…"), Icon = new FontIcon { Glyph = "\uE895" } };
        checkUpdates.Click += async (_, _) =>
        {
            try { await ShowUpdateAndAboutDialogAsync(autoCheckImmediately: true); }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                ShowToastNotification(UiText.Get("检查更新"), ex.Message);
            }
        };
        menu.Items.Add(checkUpdates);

        var about = new MenuFlyoutItem { Text = UiText.Format($"关于 {AppIdentity.Name}…"), Icon = new FontIcon { Glyph = "\uE946" } };
        about.Click += async (_, _) =>
        {
            try { await ShowAboutDialogAsync(); }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Debug.WriteLine($"ShowAboutDialogAsync failed: {ex.Message}");
            }
        };
        menu.Items.Add(about);

        menu.ShowAt(SettingsButton);
    }

    private void AddColorModeOption(MenuFlyoutSubItem parent, string label, ThemePreference value, ThemePreference current)
    {
        var option = new ToggleMenuFlyoutItem
        {
            Text = label,
            IsChecked = current == value
        };
        option.Click += (_, _) =>
        {
            try
            {
                var themes = ThemeService.Active;
                var persisted = AppearanceSettings.PersistThemeMode(LocalDataPaths.ProfileDirectory, value);
                themes.RecordPersisted(persisted);
                themes.SetPreference(value);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or COMException)
            {
                ShowToastNotification(UiText.Get("保存设置失败"), ex.Message);
            }
        };
        parent.Items.Add(option);
    }

    private void AddCloseBehaviorOption(MenuFlyoutSubItem parent, string label, CloseBehavior value, CloseBehavior current)
    {
        var option = new RadioMenuFlyoutItem
        {
            Text = label,
            GroupName = "CloseWindowBehavior",
            IsChecked = current == value
        };
        option.Click += (_, _) =>
        {
            try
            {
                App.Current.SaveCloseBehavior(value);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or COMException)
            {
                ShowToastNotification(UiText.Get("保存设置失败"), ex.Message);
            }
        };
        parent.Items.Add(option);
    }

    private async Task ShowAboutDialogAsync()
    {
        if (_showingAboutDialog || IsContentDialogOpen || XamlRoot is null) return;
        _showingAboutDialog = true;
        bool openUpdaterAfterClose = false;
        bool autoCheckUpdates = false;

        try
        {
            var themes = ThemeService.Active;
            var currentVer = AppUpdateService.GetCurrentVersion();
            var installMode = AppUpdateService.DetectInstallMode();
            string modeLabel = installMode == AppInstallMode.Installed
                ? UiText.Get("标准安装版")
                : UiText.Get("便携版");

            var body = new StackPanel { Spacing = 14, MinWidth = 360, MaxWidth = 420 };

            // Top identity row: App icon + Title/Version + 1-line description + MIT license
            var headerGrid = new Grid { ColumnSpacing = 14 };
            headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var iconImage = new Image
            {
                Width = 56,
                Height = 56,
                Stretch = Microsoft.UI.Xaml.Media.Stretch.Uniform
            };
            try
            {
                iconImage.Source = new BitmapImage
                {
                    DecodePixelWidth = 112,
                    DecodePixelType = DecodePixelType.Physical,
                    UriSource = new Uri(App.BrandImagePath)
                };
            }
            catch (Exception ex) when (ex is UriFormatException or IOException or COMException)
            {
                Debug.WriteLine($"About dialog icon load skipped: {ex.Message}");
            }

            var iconFrame = new Border
            {
                Width = 60,
                Height = 60,
                CornerRadius = new CornerRadius(12),
                Padding = new Thickness(2),
                Background = ThemeService.Brush("SurfaceBrush"),
                BorderBrush = ThemeService.Brush("BorderBrush"),
                BorderThickness = new Thickness(1),
                VerticalAlignment = VerticalAlignment.Top,
                Child = iconImage
            };
            headerGrid.Children.Add(iconFrame);

            var infoStack = new StackPanel { Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
            var titleRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            titleRow.Children.Add(new TextBlock
            {
                Text = $"{AppIdentity.Name} v{currentVer}",
                FontSize = 18,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center
            });
            titleRow.Children.Add(new Border
            {
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(7, 2, 7, 2),
                Background = ThemeService.Brush("SelectionBrush"),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = modeLabel,
                    FontSize = 11.5,
                    Foreground = ThemeService.Brush("PrimaryBrush")
                }
            });
            infoStack.Children.Add(titleRow);
            infoStack.Children.Add(new TextBlock
            {
                Text = UiText.Get("Wallpaper Engine 壁纸整理与桌面视觉工具。"),
                FontSize = 13,
                TextWrapping = TextWrapping.Wrap,
                Foreground = ThemeService.Brush("TextPrimaryBrush")
            });
            infoStack.Children.Add(new TextBlock
            {
                Text = UiText.Get("MIT 开源许可 · 基于 WallpaperDock"),
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                Foreground = ThemeService.Brush("TextSecondaryBrush")
            });
            Grid.SetColumn(infoStack, 1);
            headerGrid.Children.Add(infoStack);
            body.Children.Add(headerGrid);

            body.Children.Add(new Border { Height = 1, Background = ThemeService.Brush("BorderBrush") });

            // Action buttons (2x2 clean grid — single primary CTA stays on dialog's Close button)
            var checkUpdatesBtn = new Button
            {
                Content = UiText.Get("检查更新"),
                HorizontalAlignment = HorizontalAlignment.Stretch
            };

            var openDataDirBtn = new Button
            {
                Content = UiText.Get("打开本地数据目录"),
                HorizontalAlignment = HorizontalAlignment.Stretch
            };
            var githubHomeBtn = new Button
            {
                Content = UiText.Get("GitHub 主页"),
                HorizontalAlignment = HorizontalAlignment.Stretch
            };
            var githubIssuesBtn = new Button
            {
                Content = UiText.Get("反馈问题"),
                HorizontalAlignment = HorizontalAlignment.Stretch
            };

            var actionsGrid = new Grid { ColumnSpacing = 8, RowSpacing = 8 };
            actionsGrid.ColumnDefinitions.Add(new ColumnDefinition());
            actionsGrid.ColumnDefinitions.Add(new ColumnDefinition());
            actionsGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            actionsGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Grid.SetRow(checkUpdatesBtn, 0);
            Grid.SetColumn(checkUpdatesBtn, 0);
            Grid.SetRow(openDataDirBtn, 0);
            Grid.SetColumn(openDataDirBtn, 1);
            Grid.SetRow(githubHomeBtn, 1);
            Grid.SetColumn(githubHomeBtn, 0);
            Grid.SetRow(githubIssuesBtn, 1);
            Grid.SetColumn(githubIssuesBtn, 1);
            actionsGrid.Children.Add(checkUpdatesBtn);
            actionsGrid.Children.Add(openDataDirBtn);
            actionsGrid.Children.Add(githubHomeBtn);
            actionsGrid.Children.Add(githubIssuesBtn);
            body.Children.Add(actionsGrid);

            var primaryBrush = ThemeService.Brush("PrimaryBrush");
            var diagLink = new HyperlinkButton
            {
                Content = UiText.Get("问题诊断与日志…"),
                Foreground = primaryBrush,
                Padding = new Thickness(2, 4, 2, 4),
                HorizontalAlignment = HorizontalAlignment.Left
            };
            diagLink.Resources["HyperlinkButtonForeground"] = primaryBrush;
            diagLink.Resources["HyperlinkButtonForegroundPointerOver"] = primaryBrush;
            diagLink.Resources["HyperlinkButtonForegroundPressed"] = primaryBrush;
            body.Children.Add(diagLink);

            var dialog = new ContentDialog
            {
                Title = UiText.Format($"关于 {AppIdentity.Name}"),
                XamlRoot = XamlRoot,
                RequestedTheme = themes.Mode,
                Content = body,
                CloseButtonText = UiText.Get("关闭"),
                DefaultButton = ContentDialogButton.Close
            };
            FitBatchDialog(dialog);

            checkUpdatesBtn.Click += (_, _) =>
            {
                openUpdaterAfterClose = true;
                autoCheckUpdates = true;
                dialog.Hide();
            };
            diagLink.Click += (_, _) =>
            {
                openUpdaterAfterClose = true;
                autoCheckUpdates = false;
                dialog.Hide();
            };
            openDataDirBtn.Click += (_, _) =>
            {
                try
                {
                    string dir = LocalDataPaths.ProfileDirectory;
                    Directory.CreateDirectory(dir);
                    Process.Start(new ProcessStartInfo { FileName = dir, UseShellExecute = true });
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or InvalidOperationException)
                {
                    ShowToastNotification(UiText.Get("打开目录失败"), ex.Message);
                }
            };
            githubHomeBtn.Click += async (_, _) =>
            {
                try { await Launcher.LaunchUriAsync(new Uri(GitHubHomeUrl)); }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    Debug.WriteLine($"Launch GitHub home failed: {ex.Message}");
                }
            };
            githubIssuesBtn.Click += async (_, _) =>
            {
                try { await Launcher.LaunchUriAsync(new Uri(GitHubIssuesUrl)); }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    Debug.WriteLine($"Launch GitHub issues failed: {ex.Message}");
                }
            };

            await TryShowContentDialogAsync(dialog);
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException)
        {
            Debug.WriteLine($"ShowAboutDialogAsync skipped: {ex.Message}");
        }
        finally
        {
            _showingAboutDialog = false;
        }

        if (openUpdaterAfterClose)
            await ShowUpdateAndAboutDialogAsync(autoCheckImmediately: autoCheckUpdates);
    }

    private void AddLanguage(MenuFlyoutSubItem languages, string name, bool english)
    {
        var option = new RadioMenuFlyoutItem
        {
            Text = name, GroupName = "InterfaceLanguage",
            IsChecked = UiText.IsEnglish == english
        };
        option.Click += (_, _) =>
        {
            try { App.Current.ChangeLanguage(english); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException
                or COMException)
            {
                ShowToastNotification(UiText.Get("切换语言失败"), error.Message);
            }
        };
        languages.Items.Add(option);
    }
}
