using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using WallArchivist.Services;
using Windows.System;
using Windows.UI;

namespace WallArchivist.Views;

public sealed partial class MainPage
{
    private const string GitHubHomeUrl = "https://github.com/cloverprof/wallpaper-collection-manager";
    private const string GitHubIssuesUrl = "https://github.com/cloverprof/wallpaper-collection-manager/issues";

    private bool _showingAboutDialog;
    private bool _showingHelpDialog;

    private void SettingsButton_Click(object sender, RoutedEventArgs e)
    {
        DismissRailHintImmediate();

        var themes = ThemeService.Active;
        bool light = themes.Mode == ElementTheme.Light;
        var secondaryBrush = BuildSettingsSecondaryBrush(themes, light);
        var separatorBrush = BuildSettingsSeparatorBrush(themes, light);
        var segmentTrackBrush = BuildSettingsSegmentTrackBrush(themes, light);
        var segmentBorderBrush = BuildSettingsSegmentBorderBrush(themes, light);
        var transparentBrush = new SolidColorBrush(Microsoft.UI.Colors.Transparent);

        var flyout = UiFlyouts.Decorate(new Flyout
        {
            Placement = FlyoutPlacementMode.RightEdgeAlignedBottom
        });

        // FlyoutContentThemePadding is 12px horizontally each side, so 296 + 24 = 320px total width.
        var root = new StackPanel
        {
            Width = 296,
            Spacing = 10,
            RequestedTheme = themes.Mode
        };

        // 1. Color mode (3-segment ToggleButton: Dark / Light / Follow system)
        var colorButtons = new ToggleButton[3];
        var colorValues = new[] { ThemePreference.Dark, ThemePreference.Light, ThemePreference.FollowSystem };
        int colorIndex = Array.IndexOf(colorValues, themes.GetPreference());
        if (colorIndex < 0) colorIndex = 0;
        root.Children.Add(BuildQuickSettingsSegmented(
            UiText.Get("颜色模式"),
            colorButtons,
            [UiText.Get("深色"), UiText.Get("浅色"), UiText.Get("跟随系统")],
            colorIndex,
            secondaryBrush,
            segmentTrackBrush,
            segmentBorderBrush,
            transparentBrush,
            index =>
            {
                SetQuickSegmentActive(colorButtons, index, transparentBrush);
                try
                {
                    var active = ThemeService.Active;
                    var persisted = AppearanceSettings.PersistThemeMode(LocalDataPaths.ProfileDirectory, colorValues[index]);
                    active.RecordPersisted(persisted);
                    active.SetPreference(colorValues[index]);
                    bool isLightNow = active.Mode == ElementTheme.Light;
                    root.RequestedTheme = active.Mode;
                    secondaryBrush.Color = ComputeSettingsSecondaryColor(active, isLightNow);
                    separatorBrush.Color = ComputeSettingsSeparatorColor(active, isLightNow);
                    segmentTrackBrush.Color = ComputeSettingsSegmentTrackColor(active, isLightNow);
                    segmentBorderBrush.Color = ComputeSettingsSegmentBorderColor(active, isLightNow);
                    UiFlyouts.RefreshTheme(flyout);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or COMException)
                {
                    ShowToastNotification(UiText.Get("保存设置失败"), ex.Message);
                }
            }));

        // 2. Language (2-segment ToggleButton: 中文 / English + inline hint)
        var langButtons = new ToggleButton[2];
        int langIndex = UiText.IsEnglish ? 1 : 0;
        var langSection = BuildQuickSettingsSegmented(
            UiText.Get("语言"),
            langButtons,
            ["中文", "English"],
            langIndex,
            secondaryBrush,
            segmentTrackBrush,
            segmentBorderBrush,
            transparentBrush,
            index =>
            {
                bool targetEnglish = index == 1;
                SetQuickSegmentActive(langButtons, targetEnglish ? 1 : 0, transparentBrush);
                if (targetEnglish == UiText.IsEnglish) return;
                flyout.Hide();
                try
                {
                    App.Current.ChangeLanguage(targetEnglish);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or COMException)
                {
                    SetQuickSegmentActive(langButtons, UiText.IsEnglish ? 1 : 0, transparentBrush);
                    ShowToastNotification(UiText.Get("切换语言失败"), error.Message);
                }
            });
        langSection.Children.Add(new TextBlock
        {
            Text = UiText.Get("切换后会重新打开"),
            FontSize = 11.5,
            Foreground = secondaryBrush,
            TextWrapping = TextWrapping.Wrap
        });
        root.Children.Add(langSection);

        // 3. Close behavior (2-segment ToggleButton: Tray / Exit)
        var closeButtons = new ToggleButton[2];
        var closeValues = new[] { CloseBehavior.MinimizeToTray, CloseBehavior.Exit };
        int closeIndex = App.Current.CurrentCloseBehavior == CloseBehavior.Exit ? 1 : 0;
        root.Children.Add(BuildQuickSettingsSegmented(
            UiText.Get("关闭窗口时"),
            closeButtons,
            [UiText.Get("托盘"), UiText.Get("退出")],
            closeIndex,
            secondaryBrush,
            segmentTrackBrush,
            segmentBorderBrush,
            transparentBrush,
            index =>
            {
                SetQuickSegmentActive(closeButtons, index, transparentBrush);
                try
                {
                    App.Current.SaveCloseBehavior(closeValues[index]);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or COMException)
                {
                    ShowToastNotification(UiText.Get("保存设置失败"), ex.Message);
                }
            }));

        // 4. Launch at Windows startup (ToggleSwitch)
        bool syncingStartup = true;
        var startupSwitch = new ToggleSwitch
        {
            OffContent = "",
            OnContent = "",
            MinWidth = 0,
            Width = 46,
            IsOn = StartupRegistration.IsEnabled(),
            VerticalAlignment = VerticalAlignment.Center
        };
        AutomationProperties.SetName(startupSwitch, UiText.Get("开机自动启动"));
        startupSwitch.Toggled += (_, _) =>
        {
            if (syncingStartup) return;
            bool target = startupSwitch.IsOn;
            UiSoundService.Shared.Play(UiSoundCue.Tap);
            if (!StartupRegistration.TrySetEnabled(target, out string? error))
            {
                syncingStartup = true;
                startupSwitch.IsOn = StartupRegistration.IsEnabled();
                syncingStartup = false;
                ShowToastNotification(UiText.Get("开机自启设置失败"), error ?? UiText.Get("无法更新开机自启设置。"));
                return;
            }
            ShowToastNotification(
                UiText.Get("开机自动启动"),
                target ? UiText.Get("已开启开机静默启动到系统托盘。") : UiText.Get("已关闭开机自动启动。"));
        };
        syncingStartup = false;

        var startupRow = new Grid { ColumnSpacing = 8, Margin = new Thickness(0, 1, 0, 1) };
        startupRow.ColumnDefinitions.Add(new ColumnDefinition());
        startupRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var startupText = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
        startupText.Children.Add(new TextBlock
        {
            Text = UiText.Get("开机自动启动"),
            FontSize = 13,
            TextWrapping = TextWrapping.NoWrap,
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        startupText.Children.Add(new TextBlock
        {
            Text = UiText.Get("静默启动到系统托盘"),
            FontSize = 11.5,
            Foreground = secondaryBrush,
            TextWrapping = TextWrapping.Wrap
        });
        Grid.SetColumn(startupSwitch, 1);
        startupRow.Children.Add(startupText);
        startupRow.Children.Add(startupSwitch);
        root.Children.Add(startupRow);

        // Divider between inline toggles and entry rows
        root.Children.Add(new Border
        {
            Height = 1,
            Margin = new Thickness(0, 2, 0, 2),
            Background = separatorBrush
        });

        // Lower section: 5 entry rows (MinHeight=40, 16px icon, 13px title, 11.5px inline subtitle, zero ToolTips)
        var entriesPanel = new StackPanel { Spacing = 2 };
        entriesPanel.Children.Add(BuildQuickSettingsEntryRow(
            "\uE790",
            UiText.Get("外观与性能…"),
            UiText.Get("外观、材质与卡片布局"),
            secondaryBrush,
            () =>
            {
                flyout.Hide();
                AppearanceButton_Click(SettingsButton, new RoutedEventArgs());
            }));
        entriesPanel.Children.Add(BuildQuickSettingsEntryRow(
            "\uE72E",
            UiText.Get("数据备份与迁移…"),
            UiText.Get("自动备份、迁移与恢复"),
            secondaryBrush,
            () =>
            {
                flyout.Hide();
                OpenUsageStatsWindow(UsageStatsTab.Vault);
            }));
        entriesPanel.Children.Add(BuildQuickSettingsEntryRow(
            "\uE897",
            UiText.Get("帮助与指南"),
            UiText.Get("新手引导、手册与快捷键"),
            secondaryBrush,
            async () =>
            {
                flyout.Hide();
                try { await ShowHelpHubDialogAsync(); }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    Debug.WriteLine($"ShowHelpHubDialogAsync failed: {ex.Message}");
                }
            }));
        entriesPanel.Children.Add(BuildQuickSettingsEntryRow(
            "\uE895",
            UiText.Get("检查更新…"),
            UiText.Get("检查新版本与更新日志"),
            secondaryBrush,
            async () =>
            {
                flyout.Hide();
                try { await ShowUpdateAndAboutDialogAsync(autoCheckImmediately: true); }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    ShowToastNotification(UiText.Get("检查更新"), ex.Message);
                }
            }));
        var currentVer = AppUpdateService.GetCurrentVersion();
        entriesPanel.Children.Add(BuildQuickSettingsEntryRow(
            "\uE946",
            UiText.Format($"关于 {AppIdentity.Name}…"),
            UiText.Format($"v{currentVer} · 开源许可与问题诊断"),
            secondaryBrush,
            async () =>
            {
                flyout.Hide();
                try { await ShowAboutDialogAsync(); }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    Debug.WriteLine($"ShowAboutDialogAsync failed: {ex.Message}");
                }
            }));
        root.Children.Add(entriesPanel);

        flyout.Content = root;
        flyout.ShowAt(SettingsButton);
    }

    private static SolidColorBrush BuildSettingsSecondaryBrush(ThemeService themes, bool light) =>
        new(ComputeSettingsSecondaryColor(themes, light));

    private static SolidColorBrush BuildSettingsSeparatorBrush(ThemeService themes, bool light) =>
        new(ComputeSettingsSeparatorColor(themes, light));

    private static SolidColorBrush BuildSettingsSegmentTrackBrush(ThemeService themes, bool light) =>
        new(ComputeSettingsSegmentTrackColor(themes, light));

    private static SolidColorBrush BuildSettingsSegmentBorderBrush(ThemeService themes, bool light) =>
        new(ComputeSettingsSegmentBorderColor(themes, light));

    private static Color ComputeSettingsSecondaryColor(ThemeService themes, bool light)
    {
        if (themes.IsHighContrast)
            return ThemeService.Brush("TextPrimaryBrush").Color;
        return ThemeService.Brush("TextSecondaryBrush").Color;
    }

    private static Color ComputeSettingsSeparatorColor(ThemeService themes, bool light)
    {
        if (themes.IsHighContrast)
            return ThemeService.Brush("TextPrimaryBrush").Color;
        return light
            ? Color.FromArgb(0x18, 0x00, 0x00, 0x00)
            : Color.FromArgb(0x1E, 0xFF, 0xFF, 0xFF);
    }

    private static Color ComputeSettingsSegmentTrackColor(ThemeService themes, bool light)
    {
        if (themes.IsHighContrast)
            return ThemeService.Brush("SurfaceBrush").Color;
        return light
            ? Color.FromArgb(0x14, 0x0F, 0x17, 0x2A)
            : Color.FromArgb(0x36, 0x08, 0x0D, 0x16);
    }

    private static Color ComputeSettingsSegmentBorderColor(ThemeService themes, bool light)
    {
        if (themes.IsHighContrast)
            return ThemeService.Brush("TextPrimaryBrush").Color;
        return light
            ? Color.FromArgb(0x20, 0x0F, 0x17, 0x2A)
            : Color.FromArgb(0x24, 0xFF, 0xFF, 0xFF);
    }

    private static StackPanel BuildQuickSettingsSegmented(
        string title,
        ToggleButton[] buttons,
        string[] labels,
        int activeIndex,
        Brush secondaryBrush,
        Brush segmentTrackBrush,
        Brush segmentBorderBrush,
        Brush transparentBrush,
        Action<int> onSelected)
    {
        var section = new StackPanel { Spacing = 4 };
        section.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 12,
            Foreground = secondaryBrush
        });

        var row = new Grid { ColumnSpacing = 2 };
        for (int i = 0; i < buttons.Length; i++)
        {
            row.ColumnDefinitions.Add(new ColumnDefinition());
            int index = i;
            bool active = i == activeIndex;
            var btn = new ToggleButton
            {
                Content = labels[i],
                FontSize = 12,
                MinWidth = 0,
                MinHeight = 28,
                Height = 28,
                Padding = new Thickness(6, 0, 6, 0),
                CornerRadius = new CornerRadius(6),
                BorderThickness = new Thickness(1),
                Background = active ? ThemeService.Brush("SelectionBrush") : transparentBrush,
                BorderBrush = active ? ThemeService.Brush("PrimaryBrush") : transparentBrush,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Center,
                IsChecked = active
            };
            AutomationProperties.SetName(btn, $"{title} · {labels[i]}");
            btn.Click += (_, _) =>
            {
                UiSoundService.Shared.Play(UiSoundCue.Tap);
                onSelected(index);
            };
            Grid.SetColumn(btn, i);
            row.Children.Add(btn);
            buttons[i] = btn;
        }

        section.Children.Add(new Border
        {
            Background = segmentTrackBrush,
            BorderBrush = segmentBorderBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(2),
            Child = row
        });
        return section;
    }

    private static void SetQuickSegmentActive(ToggleButton[] buttons, int activeIndex, Brush transparentBrush)
    {
        var selection = ThemeService.Brush("SelectionBrush");
        var primary = ThemeService.Brush("PrimaryBrush");
        for (int i = 0; i < buttons.Length; i++)
        {
            if (buttons[i] is not { } btn) continue;
            bool active = i == activeIndex;
            btn.IsChecked = active;
            btn.Background = active ? selection : transparentBrush;
            btn.BorderBrush = active ? primary : transparentBrush;
        }
    }

    private static Button BuildQuickSettingsEntryRow(
        string glyph,
        string title,
        string subtitle,
        Brush secondaryBrush,
        Action onClick)
    {
        var grid = new Grid { ColumnSpacing = 12 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(16) });
        grid.ColumnDefinitions.Add(new ColumnDefinition());

        var icon = new FontIcon
        {
            Glyph = glyph,
            FontSize = 16,
            VerticalAlignment = VerticalAlignment.Center
        };
        grid.Children.Add(icon);

        var text = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 13,
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        text.Children.Add(new TextBlock
        {
            Text = subtitle,
            FontSize = 11.5,
            Foreground = secondaryBrush,
            TextWrapping = TextWrapping.Wrap
        });
        Grid.SetColumn(text, 1);
        grid.Children.Add(text);

        var button = new Button
        {
            Content = grid,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            BorderThickness = new Thickness(0),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(8, 6, 8, 6),
            MinHeight = 40
        };
        AutomationProperties.SetName(button, title);
        button.Click += (_, _) =>
        {
            UiSoundService.Shared.Play(UiSoundCue.Tap);
            onClick();
        };
        return button;
    }

    private async Task ShowHelpHubDialogAsync()
    {
        if (_showingHelpDialog || IsContentDialogOpen || XamlRoot is null) return;
        _showingHelpDialog = true;
        int chosen = 0;

        try
        {
            var themes = ThemeService.Active;
            var secondaryBrush = BuildSettingsSecondaryBrush(themes, themes.Mode == ElementTheme.Light);
            var body = new StackPanel { Spacing = 4, MinWidth = 340, MaxWidth = 400 };
            var dialog = new ContentDialog
            {
                Title = UiText.Get("帮助与指南"),
                XamlRoot = XamlRoot,
                RequestedTheme = themes.Mode,
                CloseButtonText = UiText.Get("关闭"),
                DefaultButton = ContentDialogButton.Close
            };

            body.Children.Add(BuildQuickSettingsEntryRow(
                "\uE734",
                UiText.Get("新手引导与功能指南…"),
                UiText.Get("重新运行主界面交互式导览，可随时跳过。"),
                secondaryBrush,
                () => { chosen = 1; dialog.Hide(); }));
            body.Children.Add(BuildQuickSettingsEntryRow(
                "\uE82D",
                UiText.Get("使用手册"),
                UiText.Get("在默认阅读器中打开使用手册。"),
                secondaryBrush,
                () => { chosen = 2; dialog.Hide(); }));
            body.Children.Add(BuildQuickSettingsEntryRow(
                "\uE765",
                UiText.Get("快捷键一览…"),
                UiText.Get("查看常用键盘快捷键（F1）。"),
                secondaryBrush,
                () => { chosen = 3; dialog.Hide(); }));

            dialog.Content = body;
            FitBatchDialog(dialog);
            await TryShowContentDialogAsync(dialog);
        }
        finally
        {
            _showingHelpDialog = false;
        }

        if (chosen == 1)
        {
            OnboardingGuide_Click(SettingsButton, new RoutedEventArgs());
        }
        else if (chosen == 2)
        {
            try { await OpenUserGuideAsync(); }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                ShowToastNotification(UiText.Get("错误"), ex.Message);
            }
        }
        else if (chosen == 3)
        {
            try { await ShowKeyboardShortcutsDialogAsync(); }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Debug.WriteLine($"ShowKeyboardShortcutsDialogAsync failed: {ex.Message}");
            }
        }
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
                Stretch = Stretch.Uniform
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
}
