using Microsoft.UI.Input;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using WallArchivist.Classification;
using WallArchivist.Services;
using Windows.System;
using Windows.UI.Core;

namespace WallArchivist.Views;

public sealed partial class MainPage
{
    private (CheckBox Box, WallpaperRatingFilter Flags)[] _ageRatingOptions = [];
    private bool _refreshingRatingFilters;
    private WallpaperRatingFilter _ratingsBeforePublicMode = WallpaperRatingFilter.All;
    private string _searchBeforeSceneryMode = "";
    private bool _foldersBeforeScenery;
    private bool _editingSceneryShortcut;
    private SceneryShortcut? _installedSceneryShortcut;
    private KeyboardAccelerator? _sceneryAccelerator;

    private void InitializeAgeRatingFilters()
    {
        foreach (var box in new[] { EveryoneRating, GuidanceRating, NsfwRating, MatureRating, UnknownRating })
        {
            box.Checked += AgeRating_Changed;
            box.Unchecked += AgeRating_Changed;
        }
        AgeRatingFlyout.Opening += (_, _) => RefreshAgeRatingFilters();
        RefreshAgeRatingFilters();
        UpdateSceneryShortcutBinding();
    }

    private void RefreshAgeRatingFilters()
    {
        _refreshingRatingFilters = true;
        try
        {
            bool sceneryOnly = ViewModel.GeneralSceneryOnly;
            var displayedRatings = sceneryOnly ? WallpaperRatingFilter.Everyone : ViewModel.AgeRatings;
            var (safeCount, mildCount, nsfwCount, adultCount, unknownCount, refinedCount) = ViewModel.GetArchiveRatingCounts();
            var tiers = RatingLabels.Tiers;
            NsfwRating.Visibility = RatingLabels.IsWeNative ? Visibility.Collapsed : Visibility.Visible;

            var activeOptions = new (CheckBox Box, WallpaperRatingFilter Flags)[tiers.Count];
            for (int i = 0; i < tiers.Count; i++)
            {
                var tier = tiers[i];
                var box = ResolveAgeRatingCheckBox(tier.Flags);
                int count = 0;
                if ((tier.Flags & WallpaperRatingFilter.Everyone) != 0) count += safeCount;
                if ((tier.Flags & WallpaperRatingFilter.Questionable) != 0) count += mildCount;
                if ((tier.Flags & WallpaperRatingFilter.Nsfw) != 0) count += nsfwCount;
                if ((tier.Flags & WallpaperRatingFilter.Mature) != 0) count += adultCount;
                if ((tier.Flags & WallpaperRatingFilter.Unknown) != 0) count += unknownCount;

                box.Visibility = Visibility.Visible;
                box.Content = $"{tier.Label} {count:N0}";
                box.IsChecked = RatingLabels.IsTierChecked(displayedRatings, tier);
                box.IsEnabled = !sceneryOnly;
                activeOptions[i] = (box, tier.Flags);
            }
            _ageRatingOptions = activeOptions;
            PublicModeToggle.IsChecked = !sceneryOnly && ViewModel.AgeRatings == WallpaperRatingFilter.Everyone;
            PublicModeToggle.IsEnabled = !sceneryOnly;
            SceneryModeToggle.IsChecked = sceneryOnly;

            RefinedRatingsLink.Visibility = refinedCount > 0 ? Visibility.Visible : Visibility.Collapsed;
            if (refinedCount > 0)
                RefinedRatingsLink.Content = UiText.Format($"其中 {refinedCount:N0} 张已修正");

            string description = sceneryOnly ? UiText.Get("正在显示全年龄风景。退出此模式可恢复年龄分级勾选。")
                : UiText.Get("可同时勾选多个年龄分级。在菜单下方可直接打开全年龄风景模式。");
            AutomationProperties.SetHelpText(AgeRatingButton, description);
            ToolTipService.SetToolTip(AgeRatingButton, description);
        }
        finally { _refreshingRatingFilters = false; }
    }

    private CheckBox ResolveAgeRatingCheckBox(WallpaperRatingFilter flags)
    {
        if (flags == WallpaperRatingFilter.Everyone) return EveryoneRating;
        if (flags == WallpaperRatingFilter.Questionable) return GuidanceRating;
        if (flags == WallpaperRatingFilter.Nsfw) return NsfwRating;
        if ((flags & WallpaperRatingFilter.Mature) != 0) return MatureRating;
        return UnknownRating;
    }

    private void AgeRating_Changed(object sender, RoutedEventArgs e)
    {
        if (_refreshingRatingFilters || ViewModel.GeneralSceneryOnly) return;
        var ratings = WallpaperRatingFilter.None;
        foreach (var (box, flags) in _ageRatingOptions)
            if (box.IsChecked == true) ratings |= flags;
        ViewModel.AgeRatings = ratings;
        _refreshingRatingFilters = true;
        try { PublicModeToggle.IsChecked = ratings == WallpaperRatingFilter.Everyone; }
        finally { _refreshingRatingFilters = false; }
        UpdateUI(resetScroll: true);
        RefreshNowPlayingUi();
    }

    private void PublicModeToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_refreshingRatingFilters || ViewModel.GeneralSceneryOnly) return;
        ApplyPublicMode(PublicModeToggle.IsChecked == true);
    }

    internal bool IsPublicModeActive =>
        ViewModel.GeneralSceneryOnly || ViewModel.AgeRatings == WallpaperRatingFilter.Everyone;

    internal void TogglePublicMode(bool showToast = false)
    {
        if (ViewModel.IsLoading) return;
        if (ViewModel.GeneralSceneryOnly)
        {
            if (showToast)
                ShowToastNotification(UiText.Get("公共场合模式"), UiText.Get("当前已在全年龄风景模式。"));
            return;
        }
        bool enable = ViewModel.AgeRatings != WallpaperRatingFilter.Everyone;
        ApplyPublicMode(enable);
        if (showToast)
        {
            UiSoundService.Shared.Play(enable ? UiSoundCue.Confirm : UiSoundCue.SoftBack);
            ShowToastNotification(
                UiText.Get("公共场合模式"),
                enable ? UiText.Get("已切换为仅显示全年龄壁纸。") : UiText.Get("已恢复之前的年龄分级筛选。"));
        }
    }

    private void ApplyPublicMode(bool enable)
    {
        if (enable)
        {
            if (ViewModel.AgeRatings != WallpaperRatingFilter.Everyone)
                _ratingsBeforePublicMode = ViewModel.AgeRatings;
            ViewModel.AgeRatings = WallpaperRatingFilter.Everyone;
            CloseQuickLookIfDisallowedByPublicMode();
            _workshopBrowserWindow?.ResetToSafeEveryoneOnly();
        }
        else
        {
            ViewModel.AgeRatings = _ratingsBeforePublicMode == WallpaperRatingFilter.Everyone
                || _ratingsBeforePublicMode == WallpaperRatingFilter.None
                ? WallpaperRatingFilter.All
                : _ratingsBeforePublicMode;
        }
        RefreshAgeRatingFilters();
        UpdateUI(resetScroll: true);
        RefreshNowPlayingUi();
        SyncOpenRandomDeckPool();
    }

    private void RefinedRatingsLink_Click(object sender, RoutedEventArgs e)
    {
        AgeRatingFlyout.Hide();
        if (ViewModel.GeneralSceneryOnly)
            SetGeneralSceneryOnly(false);
        string current = _searchChips.EffectiveQuery;
        string next = WallpaperSearchQuery.ToggleSyntaxToken(current, "is:rating-edited");
        RestoreSearchStateFromCombined(next, updateUi: true);
    }

    private void SceneryModeToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (!_refreshingRatingFilters && ViewModel is not null)
            SetGeneralSceneryOnly(SceneryModeToggle.IsChecked == true);
    }

    private void ExitSceneryMode_Click(object sender, RoutedEventArgs e) => SetGeneralSceneryOnly(false);

    private void SetGeneralSceneryOnly(bool enabled)
    {
        if (enabled == ViewModel.GeneralSceneryOnly) return;
        AgeRatingFlyout.Hide();
        if (enabled)
        {
            _searchBeforeSceneryMode = _searchChips.EffectiveQuery;
            CloseQuickLookIfDisallowedByPublicMode();
            _workshopBrowserWindow?.ResetToSafeEveryoneOnly();
            SetBatchMode(false);
            if (_tagOrganizer.IsActive) ExitTagOrganizer(refreshIfPending: true);
            if (WallpaperSetsToggle.IsChecked == true) SetWallpaperSetsOpen(false);
            SetPendingReviewsVisible(false);
            _foldersBeforeScenery = ClassificationPanel.Visibility == Visibility.Visible;
        }

        ViewModel.GeneralSceneryOnly = enabled;
        ClassificationPanel.Visibility = !enabled && _foldersBeforeScenery
            ? Visibility.Visible : Visibility.Collapsed;
        SceneryModePanel.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
        string search = enabled ? "" : _searchBeforeSceneryMode;
        RestoreSearchStateFromCombined(search, updateUi: false);
        RefreshAgeRatingFilters();
        UpdateToolbarLayout();
        UpdateUI(resetScroll: true);
        RefreshNowPlayingUi();
        SyncOpenRandomDeckPool();
    }

    private async void SceneryShortcutButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await EditSceneryShortcutAsync();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine($"SceneryShortcutButton_Click failed: {ex.Message}");
        }
    }

    private void ClearSceneryShortcutButton_Click(object sender, RoutedEventArgs e)
    {
        if (!TrySaveSceneryShortcut(null, out string? error)) ShowToastNotification(UiText.Get("快捷键保存失败"), error!);
    }

    private async Task EditSceneryShortcutAsync()
    {
        if (_editingSceneryShortcut || XamlRoot is not { } root) return;
        _editingSceneryShortcut = true;
        AgeRatingFlyout.Hide();
        try
        {
            var original = ViewModel.GeneralSceneryShortcut;
            var candidate = original;
            var capture = new Button
            {
                Content = original is null ? UiText.Get("点击此处录入快捷键") : DescribeShortcut(original),
                HorizontalAlignment = HorizontalAlignment.Stretch
            };
            ToolTipService.SetToolTip(capture, UiText.Get("在此处按键，录入窗口内快捷键。"));
            var error = new TextBlock { TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
            AutomationProperties.SetLiveSetting(error, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
            var dialog = new ContentDialog
            {
                XamlRoot = root, Title = UiText.Get("全年龄风景快捷键"), PrimaryButtonText = UiText.Get("保存"), CloseButtonText = UiText.Get("取消"),
                IsPrimaryButtonEnabled = false, DefaultButton = ContentDialogButton.Primary,
                Content = new StackPanel
                {
                    Spacing = 8,
                    Children =
                    {
                        new TextBlock { Text = UiText.Get("按单键，或搭配 Ctrl、Alt、Shift。WallArchivist 在前台时可使用。"), TextWrapping = TextWrapping.Wrap },
                        capture, error
                    }
                }
            };
            FitBatchDialog(dialog);
            dialog.Opened += (_, _) => DispatcherQueue.TryEnqueue(() => capture.Focus(FocusState.Programmatic));
            dialog.PreviewKeyDown += (_, args) =>
            {
                if (args.Key is VirtualKey.Tab or VirtualKey.Escape) return;
                if (args.Key is VirtualKey.Control or VirtualKey.LeftControl or VirtualKey.RightControl
                    or VirtualKey.Menu or VirtualKey.LeftMenu or VirtualKey.RightMenu
                    or VirtualKey.Shift or VirtualKey.LeftShift or VirtualKey.RightShift)
                {
                    args.Handled = true;
                    return;
                }

                var pressed = new SceneryShortcut((int)args.Key, IsKeyDown(VirtualKey.Control), IsKeyDown(VirtualKey.Menu),
                    IsKeyDown(VirtualKey.Shift));
                if (args.Key == VirtualKey.Enter && !(pressed.Control || pressed.Alt || pressed.Shift)) return;
                args.Handled = true;
                if (SceneryShortcut.Normalize(pressed) is null || IsKeyDown(VirtualKey.LeftWindows) || IsKeyDown(VirtualKey.RightWindows))
                {
                    error.Text = UiText.Get("这个按键用于系统或对话框操作。请换一个快捷键。");
                    error.Visibility = Visibility.Visible;
                    return;
                }
                candidate = pressed;
                capture.Content = DescribeShortcut(candidate);
                dialog.IsPrimaryButtonEnabled = candidate != original;
                error.Visibility = Visibility.Collapsed;
            };
            dialog.PrimaryButtonClick += (_, args) =>
            {
                if (TrySaveSceneryShortcut(candidate, out string? message)) return;
                args.Cancel = true;
                error.Text = message;
                error.Visibility = Visibility.Visible;
            };
            await TryShowContentDialogAsync(dialog);
        }
        finally { _editingSceneryShortcut = false; }
    }

    private bool TrySaveSceneryShortcut(SceneryShortcut? shortcut, out string? error)
    {
        try
        {
            if (ViewModel.IsLoading) throw new InvalidOperationException(UiText.Get("壁纸库正在加载，请稍后再保存。"));
            ViewModel.SaveGeneralSceneryShortcut(shortcut);
            UpdateSceneryShortcutBinding();
            error = null;
            return true;
        }
        catch (Exception exception) when (IsBatchError(exception))
        {
            error = exception.Message;
            return false;
        }
    }

    private void UpdateSceneryShortcutBinding()
    {
        var shortcut = ViewModel.GeneralSceneryShortcut;
        if (shortcut == _installedSceneryShortcut) return;
        if (_sceneryAccelerator is not null) MainGrid.KeyboardAccelerators.Remove(_sceneryAccelerator);

        _installedSceneryShortcut = shortcut;
        _sceneryAccelerator = null;
        SceneryShortcutButton.Content = shortcut is null ? UiText.Get("设置快捷键…") : UiText.Format($"快捷键 {DescribeShortcut(shortcut)}");
        ClearSceneryShortcutButton.IsEnabled = shortcut is not null;
        ToolTipService.SetToolTip(SceneryShortcutButton, UiText.Format($"设置全年龄风景快捷键。当前键位为{DescribeShortcut(shortcut)}。"));
        if (shortcut is null) { UpdateBrowsingKeys(); return; }
        var modifiers = VirtualKeyModifiers.None;
        if (shortcut.Control) modifiers |= VirtualKeyModifiers.Control;
        if (shortcut.Alt) modifiers |= VirtualKeyModifiers.Menu;
        if (shortcut.Shift) modifiers |= VirtualKeyModifiers.Shift;
        _sceneryAccelerator = new KeyboardAccelerator { Key = (VirtualKey)shortcut.Key, Modifiers = modifiers };
        _sceneryAccelerator.Invoked += SceneryShortcut_Invoked;
        MainGrid.KeyboardAccelerators.Add(_sceneryAccelerator);
        UpdateBrowsingKeys();
    }

    private void SceneryShortcut_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs e)
    {
        if (_editingSceneryShortcut || _editingClassification || _batchOperationRunning) return;
        if (XamlRoot is { } root)
        {
            if (VisualTreeHelper.GetOpenPopupsForXamlRoot(root).Any(p => p.Child is not ToolTip)) return;
            if ((int)sender.Key is < 112 or > 135
                && FocusManager.GetFocusedElement(root) is DependencyObject focused
                && FindParentOfType<TextBox>(focused) is not null) return;
        }
        e.Handled = true;
        SetGeneralSceneryOnly(!ViewModel.GeneralSceneryOnly);
    }

    private static bool IsKeyDown(VirtualKey key) =>
        (InputKeyboardSource.GetKeyStateForCurrentThread(key) & CoreVirtualKeyStates.Down) != 0;

    private static string DescribeShortcut(SceneryShortcut? shortcut)
    {
        if (shortcut is null) return UiText.Get("未设置");
        var keys = new List<string>(4);
        if (shortcut.Control) keys.Add("Ctrl");
        if (shortcut.Alt) keys.Add("Alt");
        if (shortcut.Shift) keys.Add("Shift");
        keys.Add(shortcut.Key is >= 48 and <= 57 ? ((char)shortcut.Key).ToString() : ((VirtualKey)shortcut.Key).ToString());
        return string.Join(" + ", keys);
    }
}
