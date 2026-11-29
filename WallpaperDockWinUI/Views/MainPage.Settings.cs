using System.IO;
using WallpaperDockWinUI.Services;

namespace WallpaperDockWinUI.Views;

public sealed partial class MainPage
{
    private void SettingsButton_Click(object sender, RoutedEventArgs e)
    {
        var menu = new MenuFlyout();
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
