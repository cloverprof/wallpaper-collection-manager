using System.IO;
using WallArchivist.Services;

namespace WallArchivist.Views;

public sealed partial class MainPage
{
    private void SettingsButton_Click(object sender, RoutedEventArgs e)
    {
        var menu = new MenuFlyout();
        var appearance = new MenuFlyoutItem { Text = UiText.Get("外观与性能"), Icon = new FontIcon { Glyph = "\uE790" } };
        appearance.Click += AppearanceButton_Click;
        menu.Items.Add(appearance);
        var statsItem = new MenuFlyoutItem { Text = UiText.Get("使用统计与最爱看板…"), Icon = new FontIcon { Glyph = "\uE9D9" } };
        statsItem.Click += (_, _) => OpenUsageStatsWindow(UsageStatsTab.Overview);
        menu.Items.Add(statsItem);
        var vaultItem = new MenuFlyoutItem { Text = UiText.Get("数据保险箱与迁移…"), Icon = new FontIcon { Glyph = "\uE72E" } };
        vaultItem.Click += (_, _) => OpenUsageStatsWindow(UsageStatsTab.Vault);
        menu.Items.Add(vaultItem);
        var guideItem = new MenuFlyoutItem { Text = UiText.Get("新手引导与功能指南…") };
        ToolTipService.SetToolTip(guideItem, UiText.Get("随时打开分模块新手引导，可自由选模块查看或跳过。"));
        guideItem.Click += OnboardingGuide_Click;
        menu.Items.Add(guideItem);
        var manual = new MenuFlyoutItem { Text = UiText.Get("使用指南…"), Icon = new FontIcon { Glyph = "\uE82D" } };
        manual.Click += async (_, _) => await OpenUserGuideAsync();
        menu.Items.Add(manual);
        var shortcuts = new MenuFlyoutItem { Text = UiText.Get("快捷键一览… (F1)"), Icon = new FontIcon { Glyph = "\uE765" } };
        shortcuts.Click += async (_, _) => await ShowKeyboardShortcutsDialogAsync();
        menu.Items.Add(shortcuts);
        menu.Items.Add(new MenuFlyoutSeparator());
        var checkUpdates = new MenuFlyoutItem { Text = UiText.Get("检查更新…"), Icon = new FontIcon { Glyph = "\uE895" } };
        checkUpdates.Click += async (_, _) => await ShowUpdateAndAboutDialogAsync(autoCheckImmediately: true);
        menu.Items.Add(checkUpdates);
        var aboutDiag = new MenuFlyoutItem { Text = UiText.Get("关于与诊断信息…"), Icon = new FontIcon { Glyph = "\uE946" } };
        aboutDiag.Click += async (_, _) => await ShowUpdateAndAboutDialogAsync(autoCheckImmediately: false);
        menu.Items.Add(aboutDiag);
        menu.Items.Add(new MenuFlyoutSeparator());
        var languages = new MenuFlyoutSubItem { Text = UiText.Get("语言") };
        ToolTipService.SetToolTip(languages, UiText.Get("切换语言时会重新打开 WallArchivist。"));
        AddLanguage(languages, "中文", english: false);
        AddLanguage(languages, "English", english: true);
        menu.Items.Add(languages);
        menu.ShowAt(SettingsButton);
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
                or System.Runtime.InteropServices.COMException)
            {
                ShowToastNotification(UiText.Get("切换语言失败"), error.Message);
            }
        };
        languages.Items.Add(option);
    }
}
