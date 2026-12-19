using System.IO;
using WallArchivist.Services;

namespace WallArchivist.Views;

public sealed partial class MainPage
{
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

        var languages = new MenuFlyoutSubItem { Text = UiText.Get("语言"), Icon = new FontIcon { Glyph = "\uE774" } };
        ToolTipService.SetToolTip(languages, UiText.Get("切换语言时会重新打开 WallArchivist。"));
        AddLanguage(languages, "中文", english: false);
        AddLanguage(languages, "English", english: true);
        menu.Items.Add(languages);

        menu.Items.Add(new MenuFlyoutSeparator());

        var vaultItem = new MenuFlyoutItem { Text = UiText.Get("数据备份与迁移…"), Icon = new FontIcon { Glyph = "\uE72E" } };
        vaultItem.Click += (_, _) => OpenUsageStatsWindow(UsageStatsTab.Vault);
        menu.Items.Add(vaultItem);

        var backupSub = new MenuFlyoutSubItem { Text = UiText.Get("配置备份与还原") };
        var exportBackup = new MenuFlyoutItem { Text = UiText.Get("导出配置备份…") };
        exportBackup.Click += LibraryBackupExport_Click;
        var restoreBackup = new MenuFlyoutItem { Text = UiText.Get("从备份还原配置…") };
        restoreBackup.Click += LibraryBackupRestore_Click;
        var rollbackSnapshots = new MenuFlyoutItem { Text = UiText.Get("回滚历史快照…") };
        rollbackSnapshots.Click += RollbackSnapshots_Click;
        backupSub.Items.Add(exportBackup);
        backupSub.Items.Add(restoreBackup);
        backupSub.Items.Add(new MenuFlyoutSeparator());
        backupSub.Items.Add(rollbackSnapshots);
        menu.Items.Add(backupSub);

        menu.Items.Add(new MenuFlyoutSeparator());

        var guideItem = new MenuFlyoutItem { Text = UiText.Get("新手引导与功能指南…") };
        ToolTipService.SetToolTip(guideItem, UiText.Get("随时打开分模块功能指南，可自由选章节查看或跳过。"));
        guideItem.Click += OnboardingGuide_Click;
        menu.Items.Add(guideItem);

        var manual = new MenuFlyoutItem { Text = UiText.Get("使用手册"), Icon = new FontIcon { Glyph = "\uE82D" } };
        manual.Click += async (_, _) => await OpenUserGuideAsync();
        menu.Items.Add(manual);

        var shortcuts = new MenuFlyoutItem
        {
            Text = UiText.Get("快捷键一览…"),
            Icon = new FontIcon { Glyph = "\uE765" },
            KeyboardAcceleratorTextOverride = "F1"
        };
        shortcuts.Click += async (_, _) => await ShowKeyboardShortcutsDialogAsync();
        menu.Items.Add(shortcuts);

        menu.Items.Add(new MenuFlyoutSeparator());

        var checkUpdates = new MenuFlyoutItem { Text = UiText.Get("检查更新…"), Icon = new FontIcon { Glyph = "\uE895" } };
        checkUpdates.Click += async (_, _) => await ShowUpdateAndAboutDialogAsync(autoCheckImmediately: true);
        menu.Items.Add(checkUpdates);

        var aboutDiag = new MenuFlyoutItem { Text = UiText.Get("关于与诊断…"), Icon = new FontIcon { Glyph = "\uE946" } };
        aboutDiag.Click += async (_, _) => await ShowUpdateAndAboutDialogAsync(autoCheckImmediately: false);
        menu.Items.Add(aboutDiag);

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
