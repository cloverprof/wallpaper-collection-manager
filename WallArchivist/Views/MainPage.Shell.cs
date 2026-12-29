using System.Globalization;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Input;
using Windows.System;
using WallArchivist.Services;
using Windows.UI;

namespace WallArchivist.Views;

public sealed partial class MainPage
{
    private readonly SceneBackdrop _scene = new();
    private RailBackdrop? _railArt;
    private readonly DispatcherTimer _coverTimer = new();
    private string _folderSummary = "", _compactSummary = "", _collapsedSummary = "";
    private bool _previewsPaused;
    private bool _visualCachesEvicted;
    private bool _backdropArtEvicted;
    private (bool Active, bool Mature, bool Unknown) _rotationPolicy;
    private int _coverIndex;
    private string? _lastScene;
    private ElementTheme? _lastThemeMode;
    private bool? _lastAdaptiveLightSurface;
    private WindowFinish? _lastWindowFinish;
    private Color _lastAccentColor;
    private CardStyleSignature? _lastCardStyle;
    private bool _readabilityHooked;
    private bool _railLoadedHooked;
    private bool _artworkWasSuppressed;
    private TextShadowHelper? _bannerShadow;
    private TextShadowHelper? _railShadow;
    private TextShadowHelper? _folderChromeShadow;
    private TextShadowHelper? _folderNoticeShadow;
    private SolidColorBrush? _folderTotalBrush, _folderJumpBrush, _folderJumpHoverBrush, _folderJumpPressedBrush;
    private bool _folderJumpResourcesInstalled;
    private SolidColorBrush? _heroAdaptiveHeadingBrush, _heroAdaptiveCaptionBrush;
    private enum RailInkKind { Primary, Caption, Icon }

    internal static readonly Color GlassCaptionInkDark = Color.FromArgb(0xC7, 0xEE, 0xF2, 0xFA);
    internal static readonly Color GlassCaptionInkLight = Color.FromArgb(0xB3, 0x14, 0x18, 0x1F);
    internal static readonly Color GlassIconInkDark = Color.FromArgb(0xD9, 0xEE, 0xF2, 0xFA);
    internal static readonly Color GlassIconInkLight = Color.FromArgb(0xBF, 0x14, 0x18, 0x1F);
    internal static readonly Color GlassIconActiveInkDark = Color.FromArgb(0xFF, 0xEE, 0xF2, 0xFA);
    internal static readonly Color GlassIconActiveInkLight = Color.FromArgb(0xFF, 0x14, 0x18, 0x1F);
    internal const float GlassSecondaryShadowScale = 0.8f;

    private SolidColorBrush? _railAdaptivePrimaryBrush;
    private SolidColorBrush? _railGlassCaptionBrush, _railGlassIconBrush, _railGlassIconActiveBrush;
    private List<TextBlock>? _railFixedLabels;
    private List<TextBlock>? _railScrolledLabels;
    private HashSet<TextBlock>? _railSecondaryShadowTargets;
    private List<(TextBlock Element, RailInkKind Kind)>? _railInkTargets;
    private List<FontIcon>? _railIconTargets;
    private bool _railInkOverridden;
    private bool _compactFilterButton, _overflowSearchHelpers, _overflowSecondaryActions;
    private LinearGradientBrush? _railBottomFadeBrush;
    private LinearGradientBrush? _horizonFadeBrush;
    private static readonly SolidColorBrush s_transparentShellBrush = new(Microsoft.UI.Colors.Transparent);
    private static readonly FontFamily s_heroGiltHeadingFont = new("Georgia, SimSun");
    private static readonly FontFamily s_heroDefaultHeadingFont = new("Segoe UI Variable Display, Microsoft YaHei UI");
    private static readonly FontFamily s_heroCityCaptionFont = new("Cascadia Mono, Microsoft YaHei UI");

    private void Shell_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (Shell is null || ViewModel is null) return;
        UpdateRail(e.NewSize.Width);
    }

    private void UpdateRail(double width)
    {
        bool inline = width >= (UiText.IsEnglish ? 948 : 855) && !App.Current.IsDockMode;
        var next = inline ? SplitViewDisplayMode.Inline : SplitViewDisplayMode.Overlay;
        if (Shell.DisplayMode != next)
        {
            // Close the pane before switching Inline -> Overlay so WinUI SplitView never leaves
            // the overlay drawer stuck open across initial layout or Windowed -> Dock transitions.
            if (!inline && Shell.IsPaneOpen)
                Shell.IsPaneOpen = false;
            Shell.DisplayMode = next;
            Shell.IsPaneOpen = inline;
            if (IsLoaded) PaintWindow(ThemeService.Active);
        }
        else if (!inline && App.Current.IsDockMode && !IsLoaded && Shell.IsPaneOpen)
        {
            Shell.IsPaneOpen = false;
        }
        Shell.OpenPaneLength = UiText.IsEnglish ? (width >= 1200 ? 232 : 221) : 187;
        MenuButton.Visibility = inline ? Visibility.Collapsed : Visibility.Visible;
        UpdateToolbarLayout();
        UpdateRailScrollFade();
        HandleWallpaperConfigAfterWindowModeChange();
    }

    private void RailScrollViewer_OverflowChanged(object? sender, object e) => UpdateRailScrollFade();

    private void UpdateRailScrollFade()
    {
        if (RailScrollViewer is null || RailBottomFade is null) return;
        bool hasMoreBelow = RailScrollViewer.ScrollableHeight > 2
            && RailScrollViewer.VerticalOffset < RailScrollViewer.ScrollableHeight - 2;
        if (hasMoreBelow && RailBottomFade.Background is null)
            RefreshRailScrollFadeBrush();
        RailBottomFade.Visibility = hasMoreBelow ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RefreshRailScrollFadeBrush()
    {
        if (RailBottomFade is null) return;
        var side = ThemeService.Brush("SideBrush").Color;
        byte bottomAlpha = ThemeService.Active.RailTranslucent ? (byte)205 : (byte)242;
        if (_railBottomFadeBrush is null || _railBottomFadeBrush.GradientStops.Count != 3)
        {
            _railBottomFadeBrush = new LinearGradientBrush
            {
                StartPoint = new Windows.Foundation.Point(0, 0),
                EndPoint = new Windows.Foundation.Point(0, 1)
            };
            _railBottomFadeBrush.GradientStops.Add(new GradientStop { Offset = 0.0, Color = Color.FromArgb(0, side.R, side.G, side.B) });
            _railBottomFadeBrush.GradientStops.Add(new GradientStop { Offset = 0.55, Color = Color.FromArgb((byte)(bottomAlpha / 2), side.R, side.G, side.B) });
            _railBottomFadeBrush.GradientStops.Add(new GradientStop { Offset = 1.0, Color = Color.FromArgb(bottomAlpha, side.R, side.G, side.B) });
        }
        else
        {
            _railBottomFadeBrush.GradientStops[0].Color = Color.FromArgb(0, side.R, side.G, side.B);
            _railBottomFadeBrush.GradientStops[1].Color = Color.FromArgb((byte)(bottomAlpha / 2), side.R, side.G, side.B);
            _railBottomFadeBrush.GradientStops[2].Color = Color.FromArgb(bottomAlpha, side.R, side.G, side.B);
        }
        RailBottomFade.Background = _railBottomFadeBrush;
    }

    private readonly KeyboardAccelerator _searchShortcut = new() { Key = VirtualKey.F, Modifiers = VirtualKeyModifiers.Control };
    private readonly KeyboardAccelerator _searchAltShortcut = new() { Key = VirtualKey.K, Modifiers = VirtualKeyModifiers.Control };
    private readonly KeyboardAccelerator _upShortcut = new() { Key = VirtualKey.Up, Modifiers = VirtualKeyModifiers.Menu };
    private readonly KeyboardAccelerator _backShortcut = new() { Key = VirtualKey.Left, Modifiers = VirtualKeyModifiers.Menu };
    private readonly KeyboardAccelerator _forwardShortcut = new() { Key = VirtualKey.Right, Modifiers = VirtualKeyModifiers.Menu };
    private readonly KeyboardAccelerator _randomShortcut = new() { Key = VirtualKey.R, Modifiers = VirtualKeyModifiers.Control | VirtualKeyModifiers.Shift };
    private readonly KeyboardAccelerator _prevWallpaperShortcut = new() { Key = VirtualKey.B, Modifiers = VirtualKeyModifiers.Control | VirtualKeyModifiers.Shift };
    private readonly KeyboardAccelerator _publicModeShortcut = new() { Key = VirtualKey.G, Modifiers = VirtualKeyModifiers.Control | VirtualKeyModifiers.Shift };
    private readonly WallpaperSwitchHistory _switchHistory = new();
    private IWallpaperService? _switchHistoryService;
    private readonly KeyboardAccelerator _escapeShortcut = new() { Key = VirtualKey.Escape };
    private readonly KeyboardAccelerator _undoShortcut = new() { Key = VirtualKey.Z, Modifiers = VirtualKeyModifiers.Control };
    private readonly KeyboardAccelerator _helpShortcut = new() { Key = VirtualKey.F1 };
    private readonly KeyboardAccelerator _shortcutsSlashShortcut = new() { Key = (VirtualKey)191, Modifiers = VirtualKeyModifiers.Control };
    private readonly KeyboardAccelerator[] _savedViewShortcuts =
    [
        new() { Key = VirtualKey.Number1, Modifiers = VirtualKeyModifiers.Control },
        new() { Key = VirtualKey.Number2, Modifiers = VirtualKeyModifiers.Control },
        new() { Key = VirtualKey.Number3, Modifiers = VirtualKeyModifiers.Control },
        new() { Key = VirtualKey.Number4, Modifiers = VirtualKeyModifiers.Control },
        new() { Key = VirtualKey.Number5, Modifiers = VirtualKeyModifiers.Control },
        new() { Key = VirtualKey.Number6, Modifiers = VirtualKeyModifiers.Control },
        new() { Key = VirtualKey.Number7, Modifiers = VirtualKeyModifiers.Control },
        new() { Key = VirtualKey.Number8, Modifiers = VirtualKeyModifiers.Control },
        new() { Key = VirtualKey.Number9, Modifiers = VirtualKeyModifiers.Control }
    ];

    private bool _contentDialogOpen;

    internal bool IsContentDialogOpen =>
        _contentDialogOpen || (XamlRoot is { } root && HasOpenContentDialogPopup(root));

    private static bool HasOpenContentDialogPopup(XamlRoot root) =>
        VisualTreeHelper.GetOpenPopupsForXamlRoot(root).Any(p => p.IsOpen && p.Child is ContentDialog);

    private bool NoModalPopup() =>
        !_contentDialogOpen && !_editingAppearance && !_editingSceneryShortcut && !_batchOperationRunning
        && XamlRoot is { } root && !VisualTreeHelper.GetOpenPopupsForXamlRoot(root).Any(p => p.Child is not ToolTip);

    internal async Task<ContentDialogResult?> TryShowContentDialogAsync(ContentDialog dialog)
    {
        if (!CanTouchUi || !IsLoaded || XamlRoot is not { } root || _contentDialogOpen || HasOpenContentDialogPopup(root))
            return null;

        DismissActiveTour();
        dialog.XamlRoot ??= root;
        _contentDialogOpen = true;
        try
        {
            return await dialog.ShowAsync();
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException)
        {
            System.Diagnostics.Debug.WriteLine($"ContentDialog skipped: {ex.Message}");
            return null;
        }
        finally
        {
            _contentDialogOpen = false;
        }
    }

    private async Task<bool> TryRunContentDialogScopeAsync(Func<Task> showAsync)
    {
        if (XamlRoot is not { } root || _contentDialogOpen || HasOpenContentDialogPopup(root))
            return false;

        DismissActiveTour();
        _contentDialogOpen = true;
        try
        {
            await showAsync();
            return true;
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException)
        {
            System.Diagnostics.Debug.WriteLine($"ContentDialog scope skipped: {ex.Message}");
            return false;
        }
        finally
        {
            _contentDialogOpen = false;
        }
    }

    private void InitializeBrowsingKeys()
    {
        bool Available() => NoModalPopup() && WallpaperSetsToggle.IsChecked != true;

        void FocusSearch(KeyboardAcceleratorInvokedEventArgs args)
        {
            if (!NoModalPopup()) return;
            CloseNavigation();
            if (WallpaperSetsToggle.IsChecked == true)
            {
                if (_wallpaperSetsView?.FocusSearchBox() == true) args.Handled = true;
                return;
            }
            if (_headerCollapse.IsCollapsed) ExpandHeaderManually();
            if (SearchBox.Focus(FocusState.Keyboard)) { SearchBox.SelectAll(); args.Handled = true; }
            else
            {
                args.Handled = true;
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (SearchBox.Focus(FocusState.Keyboard)) SearchBox.SelectAll();
                });
            }
        }
        _searchShortcut.Invoked += (_, args) => FocusSearch(args);
        _searchAltShortcut.Invoked += (_, args) => FocusSearch(args);
        _upShortcut.Invoked += (_, args) =>
        {
            if (!Available() || !ClassificationUp.IsEnabled || _folderPath.Depth == 0 ||
                ClassificationPanel.Visibility != Visibility.Visible) return;
            CloseNavigation();
            GoToClassificationFolder(_folderPath.Depth - 1);
            args.Handled = true;
        };
        _backShortcut.Invoked += (_, args) =>
        {
            if (!Available() || _isBatchMode || ClassificationPanel.Visibility != Visibility.Visible || !_canNavigateFolderBack) return;
            if (_tagOrganizer.IsActive) return;
            CloseNavigation();
            NavigateFolderHistory(-1);
            args.Handled = true;
        };
        _forwardShortcut.Invoked += (_, args) =>
        {
            if (!Available() || _isBatchMode || ClassificationPanel.Visibility != Visibility.Visible || !_canNavigateFolderForward) return;
            if (_tagOrganizer.IsActive) return;
            CloseNavigation();
            NavigateFolderHistory(1);
            args.Handled = true;
        };
        _randomShortcut.Invoked += (_, args) =>
        {
            if (!Available()) return;
            OpenRandomPickDeck();
            args.Handled = true;
        };
        _prevWallpaperShortcut.Invoked += (_, args) =>
        {
            if (!NoModalPopup() || ViewModel.IsLoading) return;
            args.Handled = true;
            StepBackPreviousWallpaper();
        };
        _publicModeShortcut.Invoked += (_, args) =>
        {
            // Boss key (Ctrl+Shift+G) MUST work unconditionally in search box, WallpaperSets, and open flyouts/dialogs;
            // only skip while recording a custom scenery shortcut key.
            if (_editingSceneryShortcut) return;
            args.Handled = true;
            TogglePublicMode(showToast: true);
        };
        _escapeShortcut.Invoked += (_, args) =>
        {
            if (CloseQuickLookIfOpen())
            {
                args.Handled = true;
                return;
            }
            if (!NoModalPopup()) return;
            if (_mainTourController?.IsActive == true)
            {
                _mainTourController.Skip();
                args.Handled = true;
                return;
            }
            if (Shell.DisplayMode == SplitViewDisplayMode.Overlay && Shell.IsPaneOpen)
            {
                Shell.IsPaneOpen = false;
                WallpaperList.Focus(FocusState.Programmatic);
                args.Handled = true;
                return;
            }
            if (WallpaperSetsToggle.IsChecked == true)
            {
                SetWallpaperSetsOpen(false);
                WallpaperList.Focus(FocusState.Programmatic);
                args.Handled = true;
                return;
            }
            if (_tagOrganizer.IsActive)
            {
                HandleTagOrganizerEscape();
                args.Handled = true;
                return;
            }
            if (_isBatchMode)
            {
                SetBatchMode(false);
                WallpaperList.Focus(FocusState.Programmatic);
                args.Handled = true;
                return;
            }
            if (ClassificationPanel.Visibility == Visibility.Visible
                && ClassificationFolderSearch.Visibility == Visibility.Visible
                && !string.IsNullOrEmpty(ClassificationFolderSearch.Text))
            {
                ClassificationFolderSearch.Text = "";
                WallpaperList.Focus(FocusState.Programmatic);
                args.Handled = true;
                return;
            }
            if (!string.IsNullOrEmpty(SearchBox.Text))
            {
                SearchBox.Text = "";
                WallpaperList.Focus(FocusState.Programmatic);
                args.Handled = true;
                return;
            }
            if (ViewModel.GeneralSceneryOnly)
            {
                SetGeneralSceneryOnly(false);
                WallpaperList.Focus(FocusState.Programmatic);
                args.Handled = true;
                return;
            }
            if (_showingPendingReviews)
            {
                SetPendingReviewsVisible(false);
                UpdateUI(resetScroll: true);
                WallpaperList.Focus(FocusState.Programmatic);
                args.Handled = true;
            }
        };
        _undoShortcut.Invoked += (_, args) =>
        {
            if (!Available() || !ViewModel.UndoManager.CanUndo) return;
            if (XamlRoot is { } root && FocusManager.GetFocusedElement(root) is DependencyObject focused
                && FindParentOfType<TextBox>(focused) is not null)
                return;
            PerformUndo();
            args.Handled = true;
        };
        async void OpenShortcutsFromAccelerator(KeyboardAcceleratorInvokedEventArgs args, bool allowInTextBox)
        {
            if (!NoModalPopup()) return;
            if (!allowInTextBox && XamlRoot is { } r && FocusManager.GetFocusedElement(r) is DependencyObject focused
                && FindParentOfType<TextBox>(focused) is not null)
                return;
            args.Handled = true;
            try
            {
                await ShowKeyboardShortcutsDialogAsync();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                System.Diagnostics.Debug.WriteLine($"Shortcuts dialog failed: {ex}");
            }
        }
        _helpShortcut.Invoked += (_, args) => OpenShortcutsFromAccelerator(args, allowInTextBox: true);
        _shortcutsSlashShortcut.Invoked += (_, args) => OpenShortcutsFromAccelerator(args, allowInTextBox: false);
        MainGrid.KeyboardAccelerators.Add(_searchShortcut);
        MainGrid.KeyboardAccelerators.Add(_searchAltShortcut);
        MainGrid.KeyboardAccelerators.Add(_upShortcut);
        MainGrid.KeyboardAccelerators.Add(_backShortcut);
        MainGrid.KeyboardAccelerators.Add(_forwardShortcut);
        MainGrid.KeyboardAccelerators.Add(_randomShortcut);
        MainGrid.KeyboardAccelerators.Add(_prevWallpaperShortcut);
        MainGrid.KeyboardAccelerators.Add(_publicModeShortcut);
        MainGrid.KeyboardAccelerators.Add(_escapeShortcut);
        MainGrid.KeyboardAccelerators.Add(_undoShortcut);
        MainGrid.KeyboardAccelerators.Add(_helpShortcut);
        MainGrid.KeyboardAccelerators.Add(_shortcutsSlashShortcut);
        for (int i = 0; i < _savedViewShortcuts.Length; i++)
        {
            int slotIndex = i;
            var acc = _savedViewShortcuts[i];
            acc.Invoked += async (_, args) =>
            {
                if (!Available()) return;
                if (XamlRoot is { } r && FocusManager.GetFocusedElement(r) is DependencyObject focused
                    && FindParentOfType<TextBox>(focused) is not null)
                    return;
                args.Handled = true;
                try
                {
                    await ApplySavedViewByShortcutIndexAsync(slotIndex);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    System.Diagnostics.Debug.WriteLine($"Saved view shortcut failed: {ex.Message}");
                }
            };
            MainGrid.KeyboardAccelerators.Add(acc);
        }
        UpdateBrowsingKeys();
    }

    internal void InvokeUndoFromToast() => PerformUndo();

    private void UndoLastEdit_Click(object sender, RoutedEventArgs e) => PerformUndo();

    private void PerformUndo()
    {
        if (ViewModel.IsLoading || _batchOperationRunning || _editingClassification) return;
        try
        {
            if (!ViewModel.UndoManager.TryUndo(out string description, out var effects))
            {
                SyncClassificationNoticeUndoButton();
                return;
            }
            UiSoundService.Shared.Play(UiSoundCue.SoftBack);
            if ((effects & WallArchivist.Classification.UndoEffects.WallpaperSets) != 0)
            {
                _wallpaperSetsView?.ReloadFromDisk();
                RefreshPinnedSavedViews(force: true);
            }
            if (_tagOrganizer.IsActive)
            {
                if ((effects & WallArchivist.Classification.UndoEffects.GridStructure) != 0)
                    UpdateUI(resetScroll: false);
                SyncOrganizerPendingAfterUndo();
                RefreshRealizedOrganizerCards();
                RefreshTagOrganizerBar();
            }
            else
            {
                UpdateUI();
                if (WallpaperSetsHost.Visibility == Visibility.Visible && (effects & WallArchivist.Classification.UndoEffects.GridStructure) != 0)
                    _wallpaperSetsView?.RefreshDirectoryIfOpen();
            }
            if (ClassificationPanel.Visibility == Visibility.Visible && WallpaperSetsHost.Visibility != Visibility.Visible)
                ShowClassificationNotice(UiText.Format($"已撤销：{description}"), undoToken: null, showToast: false);
            ShowToastNotification(UiText.Get("已撤销"), description);
        }
        catch (Exception error) when (IsBatchError(error))
        {
            SyncClassificationNoticeUndoButton();
            UiSoundService.Shared.Play(UiSoundCue.SoftBack);
            ShowToastNotification(UiText.Get("撤销失败"), error.Message);
        }
    }

    private void UpdateBrowsingKeys()
    {
        // A key assigned explicitly to scenery mode takes precedence over navigation.
        bool Free(KeyboardAccelerator key) => _sceneryAccelerator is null ||
            key.Key != _sceneryAccelerator.Key || key.Modifiers != _sceneryAccelerator.Modifiers;
        _searchShortcut.IsEnabled = Free(_searchShortcut);
        _searchAltShortcut.IsEnabled = Free(_searchAltShortcut);
        _upShortcut.IsEnabled = Free(_upShortcut);
        _backShortcut.IsEnabled = Free(_backShortcut);
        _forwardShortcut.IsEnabled = Free(_forwardShortcut);
        _randomShortcut.IsEnabled = Free(_randomShortcut);
        _prevWallpaperShortcut.IsEnabled = Free(_prevWallpaperShortcut);
        _publicModeShortcut.IsEnabled = Free(_publicModeShortcut);
        _undoShortcut.IsEnabled = Free(_undoShortcut);
        _helpShortcut.IsEnabled = Free(_helpShortcut);
        _shortcutsSlashShortcut.IsEnabled = Free(_shortcutsSlashShortcut);
        foreach (var acc in _savedViewShortcuts) acc.IsEnabled = Free(acc);
        ToolTipService.SetToolTip(SearchBox, _searchShortcut.IsEnabled
            ? UiText.Get("输入关键词按回车添加筛选，可连续叠加多个；词前加 -（如 -横屏）可排除。高级语法点右侧“?”（Ctrl+F）")
            : UiText.Get("输入关键词按回车添加筛选，可连续叠加多个；词前加 -（如 -横屏）可排除。高级语法点右侧“?”"));
        ToolTipService.SetToolTip(ClassificationUp, UiText.Get("返回上一级") + (_upShortcut.IsEnabled ? "  Alt+↑" : ""));
    }

    private void SearchBox_GotFocus(object sender, RoutedEventArgs e)
    {
        _searchBoxFocused = true;
        SearchBar.BorderBrush = ThemeService.Brush("PrimaryBrush");
    }

    private void SearchBox_LostFocus(object sender, RoutedEventArgs e)
    {
        _searchBoxFocused = false;
        var theme = ThemeService.Active;
        SearchBar.BorderBrush = theme.Finish == WindowFinish.Glass && _searchGlassBorderBrush is not null
            ? _searchGlassBorderBrush
            : LookupGlassBrush("GlassInputBorderBrush") ?? ThemeService.Brush("BorderBrush");
    }

    private void ClassificationFolderSearch_GotFocus(object sender, RoutedEventArgs e)
    {
        ClassificationAttachedFrame.BorderBrush = ThemeService.Brush("PrimaryBrush");
    }

    private void ClassificationFolderSearch_LostFocus(object sender, RoutedEventArgs e)
    {
        ClassificationAttachedFrame.BorderBrush = LookupGlassBrush("GlassInputBorderBrush") ?? ThemeService.Brush("BorderBrush");
    }

    private void PublicModeIndicatorButton_Click(object sender, RoutedEventArgs e)
    {
        UiSoundService.Shared.Play(UiSoundCue.Tap);
        TogglePublicMode(showToast: true);
    }

    private void RandomSplitButton_Click(SplitButton sender, SplitButtonClickEventArgs args)
    {
        UiSoundService.Shared.Play(UiSoundCue.Tap);
        PickRandomFromCurrentScope();
    }

    private void RandomSplitFlyout_Opening(object sender, object e)
    {
        if (ViewModel.IsLoading) return;
        PopulateRandomMenu(RandomSplitFlyout);
    }

    private void PopulateRandomMenu(MenuFlyout menu)
    {
        menu.Items.Clear();
        var scope = CurrentFilteredPlaybackScope();

        var randomOne = new MenuFlyoutItem
        {
            Text = UiText.Get("随机换一张壁纸"),
            Icon = new FontIcon { Glyph = "\uE8B1" },
            IsEnabled = scope.Length > 0
        };
        randomOne.Click += (_, _) => PickRandomFromCurrentScope();
        menu.Items.Add(randomOne);

        var prevEntry = _switchHistory.PeekPrevious(IsSwitchHistoryPathAllowed);
        var prevItem = new MenuFlyoutItem
        {
            Text = prevEntry is { } pe
                ? $"{UiText.Format($"回到上一张：{pe.DisplayName}")} (Ctrl+Shift+B)"
                : $"{UiText.Get("回到上一张壁纸")} (Ctrl+Shift+B)",
            Icon = new FontIcon { Glyph = "\uE72B" },
            IsEnabled = prevEntry is not null
        };
        prevItem.Click += (_, _) => StepBackPreviousWallpaper();
        menu.Items.Add(prevItem);

        var openDeck = new MenuFlyoutItem
        {
            Text = UiText.Get("随机抽选：抽一批挑选… (Ctrl+Shift+R)"),
            Icon = new FontIcon { Glyph = "\uE8A9" },
            IsEnabled = scope.Length > 0
        };
        openDeck.Click += (_, _) => OpenRandomPickDeck(startInPkMode: false);
        menu.Items.Add(openDeck);

        var openPk = new MenuFlyoutItem
        {
            Text = UiText.Get("随机抽选：二选一对比…"),
            Icon = new FontIcon { Glyph = "\uE7EE" },
            IsEnabled = scope.Length > 0
        };
        openPk.Click += (_, _) => OpenRandomPickDeck(startInPkMode: true);
        menu.Items.Add(openPk);

        ViewModel.LoadMonitors();
        if (ViewModel.Monitors.Count > 1 && scope.Length > 0)
        {
            var randomOnScreen = new MenuFlyoutSubItem { Text = UiText.Get("随机应用到指定屏幕") };
            foreach (var monitor in ViewModel.Monitors)
            {
                string label = string.IsNullOrWhiteSpace(monitor.Name)
                    ? UiText.Format($"应用到显示器 {monitor.Index + 1}")
                    : UiText.Format($"屏幕 {monitor.Index + 1} · {monitor.Name}");
                var item = new MenuFlyoutItem { Text = label };
                int idx = monitor.Index;
                item.Click += (_, _) => PickRandomFromCurrentScope(idx);
                randomOnScreen.Items.Add(item);
            }
            menu.Items.Add(randomOnScreen);
        }

        menu.Items.Add(new MenuFlyoutSeparator());

        var tempSlideshow = new MenuFlyoutSubItem
        {
            Text = UiText.Format($"将当前筛选播成临时轮播（{scope.Length:N0} 张）"),
            Icon = new SymbolIcon(Symbol.Play),
            IsEnabled = scope.Length > 0
        };
        foreach (var (seconds, label) in new[]
        {
            (300, UiText.Get("每 5 分钟 · 随机")),
            (600, UiText.Get("每 10 分钟 · 随机")),
            (900, UiText.Get("每 15 分钟 · 随机")),
            (1800, UiText.Get("每 30 分钟 · 随机")),
            (3600, UiText.Get("每 1 小时 · 随机")),
            (300, UiText.Get("每 5 分钟 · 顺序"))
        })
        {
            bool isSeq = label == UiText.Get("每 5 分钟 · 顺序");
            var option = new MenuFlyoutItem { Text = label };
            int intervalSec = seconds;
            string order = isSeq ? "Sequential" : "Random";
            option.Click += (_, _) => StartTemporarySlideshowFromCurrentScope(intervalSec, order);
            tempSlideshow.Items.Add(option);
        }
        menu.Items.Add(tempSlideshow);

        if (ViewModel.IsPlaying)
        {
            menu.Items.Add(new MenuFlyoutSeparator());
            var next = new MenuFlyoutItem { Text = UiText.Get("切到下一张"), Icon = new SymbolIcon(Symbol.Next) };
            next.Click += (_, _) => ViewModel.PlayNextWallpaper();
            menu.Items.Add(next);
            var stop = new MenuFlyoutItem { Text = UiText.Get("停止轮播"), Icon = new SymbolIcon(Symbol.Stop) };
            stop.Click += (_, _) =>
            {
                ViewModel.StopPlaylistPlayback();
                ShowToastNotification(UiText.Get("播放列表"), UiText.Get("已停止轮播。"));
            };
            menu.Items.Add(stop);
        }
    }

    private void PlaybackStatusText_Tapped(object sender, TappedRoutedEventArgs e)
    {
        if (sender is FrameworkElement anchor) ShowPlaybackQuickMenu(anchor);
    }

    private void PlaybackStatusText_ContextRequested(UIElement sender, ContextRequestedEventArgs e)
    {
        if (sender is FrameworkElement anchor)
        {
            ShowPlaybackQuickMenu(anchor);
            e.Handled = true;
        }
    }

    private void ShowPlaybackQuickMenu(FrameworkElement anchor)
    {
        if (!ViewModel.IsPlaying) return;
        DismissRailHintImmediate();
        var menu = UiFlyouts.CreateMenu();
        var next = new MenuFlyoutItem { Text = UiText.Get("切到下一张"), Icon = new SymbolIcon(Symbol.Next) };
        next.Click += (_, _) => ViewModel.PlayNextWallpaper();
        menu.Items.Add(next);
        var stop = new MenuFlyoutItem { Text = UiText.Get("停止轮播"), Icon = new SymbolIcon(Symbol.Stop) };
        stop.Click += (_, _) =>
        {
            ViewModel.StopPlaylistPlayback();
            ShowToastNotification(UiText.Get("播放列表"), UiText.Get("已停止轮播。"));
        };
        menu.Items.Add(stop);
        menu.ShowAt(anchor);
    }

    private WallpaperInfo[] CurrentFilteredPlaybackScope() =>
        (_showingPendingReviews ? ViewModel.VisiblePendingReviews() : ViewModel.Wallpapers).ToArray();

    private void InitializeSwitchHistoryHooks()
    {
        _switchHistoryService = App.Current.Services.GetService(typeof(IWallpaperService)) as IWallpaperService;
        if (_switchHistoryService is not null)
        {
            _switchHistoryService.WallpaperSwitchedOnMonitor += OnWallpaperSwitchedForHistory;
            SeedInitialWallpaperForSwitchHistory();
        }
    }

    private void ReleaseSwitchHistoryHooks()
    {
        if (_switchHistoryService is not null)
        {
            _switchHistoryService.WallpaperSwitchedOnMonitor -= OnWallpaperSwitchedForHistory;
            _switchHistoryService = null;
        }
    }

    private void SeedInitialWallpaperForSwitchHistory()
    {
        try
        {
            string? configPath = _switchHistoryService?.GetWallpaperEngineConfigPath();
            string? activeFile = WallpaperConfigStore.ReadActiveWallpaperFile(configPath, 0);
            if (string.IsNullOrWhiteSpace(activeFile)) return;
            var matched = FindWallpaperByEngineFile(activeFile);
            if (matched?.ProjectJsonPath is { Length: > 0 } projPath && System.IO.File.Exists(projPath))
                _switchHistory.SeedCurrentIfEmpty(projPath, -1, matched.DisplayName);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine($"SeedInitialWallpaperForSwitchHistory skipped: {ex.Message}");
        }
    }

    private void OnWallpaperSwitchedForHistory(string projectJsonPath, int monitorIndex)
    {
        if (string.IsNullOrWhiteSpace(projectJsonPath)) return;
        string displayName = ViewModel.AllWallpapersSnapshot
            .FirstOrDefault(w => string.Equals(w.ProjectJsonPath, projectJsonPath, StringComparison.OrdinalIgnoreCase))
            ?.DisplayName ?? "";
        _switchHistory.RecordSwitch(projectJsonPath, monitorIndex, displayName);
    }

    private bool IsSwitchHistoryPathAllowed(string projectJsonPath)
    {
        if (string.IsNullOrWhiteSpace(projectJsonPath) || !System.IO.File.Exists(projectJsonPath))
            return false;
        bool publicSafeOnly = ViewModel.GeneralSceneryOnly || ViewModel.AgeRatings == WallpaperRatingFilter.Everyone;
        if (!publicSafeOnly) return true;
        var matched = ViewModel.AllWallpapersSnapshot
            .FirstOrDefault(w => string.Equals(w.ProjectJsonPath, projectJsonPath, StringComparison.OrdinalIgnoreCase));
        return matched is not null && matched.EffectiveArchiveRating == ArchiveRating.Safe;
    }

    private bool _isSteppingBackWallpaper;

    internal bool CanStepBackWallpaper =>
        _switchHistory.PeekPrevious(IsSwitchHistoryPathAllowed) is not null;

    internal void StepBackPreviousWallpaper() => _ = StepBackPreviousWallpaperAsync();

    private async Task StepBackPreviousWallpaperAsync()
    {
        if (ViewModel.IsLoading || _isSteppingBackWallpaper) return;
        if (!_switchHistory.TryPopPrevious(IsSwitchHistoryPathAllowed, out var target, out bool skippedDisallowed))
        {
            ShowToastNotification(
                UiText.Get("回到上一张壁纸"),
                skippedDisallowed
                    ? UiText.Get("公共场合模式下已跳过非全年龄历史记录")
                    : UiText.Get("没有可回退的上一张壁纸"));
            return;
        }

        if (_switchHistoryService is null)
        {
            _switchHistory.CancelPendingReplay(target.ProjectJsonPath, restoreEntry: true);
            ShowToastNotification(UiText.Get("回到上一张壁纸"), UiText.Get("切换上一张壁纸失败，请确认 Wallpaper Engine 可用。"));
            return;
        }

        _isSteppingBackWallpaper = true;
        try
        {
            UiSoundService.Shared.Play(UiSoundCue.SoftBack);
            bool switched = await _switchHistoryService.SwitchWallpaperAsync(target.ProjectJsonPath, target.MonitorIndex);
            if (!switched)
            {
                _switchHistory.CancelPendingReplay(target.ProjectJsonPath, restoreEntry: true);
                if (CanTouchUi)
                    ShowToastNotification(UiText.Get("回到上一张壁纸"), UiText.Get("切换上一张壁纸失败，请确认 Wallpaper Engine 可用。"));
                return;
            }

            if (CanTouchUi)
                ShowToastNotification(UiText.Get("已切回上一张壁纸"), target.DisplayName);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _switchHistory.CancelPendingReplay(target.ProjectJsonPath, restoreEntry: true);
            System.Diagnostics.Debug.WriteLine($"StepBackPreviousWallpaper failed: {ex.Message}");
            if (CanTouchUi)
                ShowToastNotification(UiText.Get("回到上一张壁纸"), UiText.Get("切换上一张壁纸失败，请确认 Wallpaper Engine 可用。"));
        }
        finally
        {
            _isSteppingBackWallpaper = false;
        }
    }

    private void ShowRandomSwitchedToast(string pickedName)
    {
        if (CanStepBackWallpaper)
            ShowToastNotification(UiText.Get("已随机切换壁纸"), pickedName, UiText.Get("回到上一张"), StepBackPreviousWallpaper);
        else
            ShowToastNotification(UiText.Get("已随机切换壁纸"), pickedName);
    }

    private void PickRandomFromWallpaperSet(WallpaperInfo[] scope, string setName)
    {
        if (ViewModel.IsLoading) return;
        var picked = ViewModel.PickRandomWallpaper(scope);
        if (picked is null)
        {
            ShowToastNotification(setName, UiText.Get("当前壁纸集没有可切换的壁纸。"));
            return;
        }
        ShowRandomSwitchedToast(picked.DisplayName);
    }

    private void StartTemporarySlideshowFromWallpaperSet(string setName, WallpaperInfo[] scope, int intervalSeconds, string playOrder)
    {
        string label = UiText.Format($"临时轮播 · {setName}");
        if (ViewModel.StartTemporarySlideshow(label, scope, intervalSeconds, playOrder))
        {
            ShowToastNotification(UiText.Get("临时轮播"),
                UiText.Format($"已按壁纸集「{setName}」开始临时轮播（{scope.Length:N0} 张）。"));
        }
        else
        {
            ShowToastNotification(UiText.Get("临时轮播"), UiText.Get("当前壁纸集没有可切换的壁纸。"));
        }
    }

    internal void PickRandomWallpaperFromTray()
    {
        if (ViewModel.IsLoading) return;
        var scope = CurrentFilteredPlaybackScope();
        if (scope.Length == 0)
            scope = ViewModel.GetWallpapersSnapshot();
        var picked = ViewModel.PickRandomWallpaper(scope);
        if (picked is null)
        {
            ShowToastNotification(UiText.Get("随机换壁纸"), UiText.Get("当前筛选范围内没有可切换的壁纸。"));
            return;
        }
        ShowRandomSwitchedToast(picked.DisplayName);
    }

    private void PickRandomFromCurrentScope(int monitorIndex = -1)
    {
        if (ViewModel.IsLoading) return;
        var scope = CurrentFilteredPlaybackScope();
        var picked = ViewModel.PickRandomWallpaper(scope, monitorIndex);
        if (picked is null)
        {
            ShowToastNotification(UiText.Get("随机换壁纸"), UiText.Get("当前筛选范围内没有可切换的壁纸。"));
            return;
        }
        ShowRandomSwitchedToast(picked.DisplayName);
    }

    private void StartTemporarySlideshowFromCurrentScope(int intervalSeconds, string playOrder)
    {
        var scope = CurrentFilteredPlaybackScope();
        string scopeName = LibraryHeading.Text is { Length: > 0 } heading
            ? UiText.Format($"临时轮播 · {heading}")
            : UiText.Get("临时轮播");
        if (ViewModel.StartTemporarySlideshow(scopeName, scope, intervalSeconds, playOrder))
        {
            ShowToastNotification(UiText.Get("临时轮播"),
                UiText.Format($"已按当前筛选开始临时轮播（{scope.Length:N0} 张，不改写本地播放列表）。"));
        }
        else
        {
            ShowToastNotification(UiText.Get("临时轮播"), UiText.Get("当前筛选范围内没有可播放的壁纸。"));
        }
    }

    private void MenuButton_Click(object sender, RoutedEventArgs e) => Shell.IsPaneOpen = !Shell.IsPaneOpen;
    private void CloseNavigation()
    {
        if (Shell.DisplayMode == SplitViewDisplayMode.Overlay) Shell.IsPaneOpen = false;
    }

    private void AllWallpapersTab_Click(object sender, RoutedEventArgs e)
    {
        _activeSmartSetId = null;
        OpenLibrary(false);
    }

    private void OpenLibrary(bool folders)
    {
        CloseNavigation();
        if (WallpaperSetsToggle.IsChecked == true) SetWallpaperSetsOpen(false);
        if (_isBatchMode) SetBatchMode(false);
        if (_tagOrganizer.IsActive) ExitTagOrganizer(refreshIfPending: true);
        SetPendingReviewsVisible(false);
        if (ViewModel.GeneralSceneryOnly) SetGeneralSceneryOnly(false);
        SetClassificationPanelOpen(folders);
    }

    private void UpdateHeading()
    {
        bool narrow = Workspace.ActualWidth is > 0 and < 580;
        bool sets = WallpaperSetsToggle.IsChecked == true;
        bool folders = ClassificationPanel.Visibility == Visibility.Visible;
        bool scenery = ViewModel.GeneralSceneryOnly;
        int activeFilterCount = scenery ? 0
            : (ViewModel.AgeRatings != WallpaperRatingFilter.All ? 1 : 0)
            + (ViewModel.MissingCharacterOnly ? 1 : 0)
            + (ViewModel.UnclassifiedOnly ? 1 : 0)
            + (ViewModel.WorkshopFavoriteFilter is not null ? 1 : 0)
            + (ViewModel.ThemeCachedOnly ? 1 : 0);
        bool filtered = activeFilterCount > 0;
        if (WorkshopFavoritesToggle is not null)
            WorkshopFavoritesToggle.IsChecked = ViewModel.WorkshopFavoriteFilter is not null;
        if (UnclassifiedOnlyToggle is not null)
            UnclassifiedOnlyToggle.IsChecked = ViewModel.UnclassifiedOnly;
        if (ThemeCachedOnlyToggle is not null)
            ThemeCachedOnlyToggle.IsChecked = ViewModel.ThemeCachedOnly;
        string filter = scenery ? UiText.Get("风景") : UiText.Get("筛选");
        AgeRatingIcon.Visibility = Visibility.Visible;
        if (_compactFilterButton)
        {
            AgeRatingLabel.Visibility = Visibility.Collapsed;
            AgeRatingCount.Text = scenery ? UiText.Get("风景")
                : activeFilterCount > 0 ? activeFilterCount.ToString(CultureInfo.CurrentCulture) : "";
            AgeRatingCount.Visibility = AgeRatingCount.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        else
        {
            AgeRatingLabel.Visibility = Visibility.Visible;
            AgeRatingLabel.Text = !scenery && filtered ? filter + " •" : filter;
            AgeRatingCount.Visibility = Visibility.Collapsed;
        }
        bool isPublicMode = !scenery && ViewModel.AgeRatings == WallpaperRatingFilter.Everyone;
        PublicModeIndicatorButton.Visibility = isPublicMode && !_compactFilterButton ? Visibility.Visible : Visibility.Collapsed;
        if (isPublicMode)
            ToolTipService.SetToolTip(PublicModeIndicatorButton, UiText.Get("已开启公共场合模式（仅全年龄），点击退出（Ctrl+Shift+G）"));
        AgeRatingButton.Foreground = ThemeService.Brush(scenery || filtered ? "PrimaryBrush" : "TextPrimaryBrush");
        AgeRatingButton.Background = scenery || filtered
            ? (LookupGlassBrush("GlassToolbarActiveBgBrush") ?? ThemeService.Brush("SelectionBrush"))
            : (LookupGlassBrush("GlassToolbarBgBrush") ?? s_transparentShellBrush);
        AgeRatingButton.BorderBrush = scenery || filtered
            ? (LookupGlassBrush("GlassToolbarActiveBorderBrush") ?? ThemeService.Brush("PrimaryBrush"))
            : s_transparentShellBrush;
        bool browsing = !sets && !_showingPendingReviews && !scenery;
        ClassificationToggle.IsChecked = browsing && folders;
        AllWallpapersTab.IsChecked = browsing && !folders;
        LibraryHeading.Text = sets ? UiText.Get("壁纸集")
            : _showingPendingReviews ? UiText.Get("待确认标签")
            : scenery ? UiText.Get("全年龄风景")
            : folders ? _folderPath.Folders.LastOrDefault()?.Name ?? UiText.Get("壁纸库")
            : UiText.Get("全部壁纸");
        LibraryCaption.Text = sets ? UiText.Get("手动整理的收藏")
            : _showingPendingReviews ? UiText.Format($"{ViewModel.PendingReviewCount:N0} 张待确认")
            : scenery || !folders ? UiText.Format($"{ViewModel.Wallpapers.Count:N0} 张壁纸")
            : _headerCollapse.IsCollapsed ? _collapsedSummary
            : narrow ? _compactSummary : _folderSummary;
        if (TagOrganizerToggle is not null)
            TagOrganizerToggle.IsChecked = _tagOrganizer.IsActive;
        if (UndoLastEditAction is not null)
        {
            bool canUndo = !ViewModel.IsLoading && ViewModel.UndoManager.CanUndo;
            UndoLastEditAction.IsEnabled = canUndo;
            UndoLastEditAction.Text = canUndo && ViewModel.UndoManager.PeekDescription is { Length: > 0 } desc
                ? UiText.Format($"撤销：{desc}")
                : UiText.Get("撤销上次修改");
        }
        SyncClassificationNoticeUndoButton();
        ToolTipService.SetToolTip(LibraryHeading, LibraryHeading.Text);
        ToolTipService.SetToolTip(LibraryCaption, browsing && folders ? _folderSummary : LibraryCaption.Text);
        UpdateCompactHeaderContext();
    }

    private void ConfigureCaption()
    {
        var window = App.Current.MainWindow;
        bool extended = window.ExtendsContentIntoTitleBar;
        CaptionDrag.Visibility = extended ? Visibility.Visible : Visibility.Collapsed;
        if (extended) window.SetTitleBar(CaptionDrag);
    }

    /// <summary>
    /// Width (DIP) reserved for the native caption buttons. The inset is reported in physical pixels;
    /// 138 DIP is only a fallback until the system has measured it.
    /// </summary>
    private double CaptionRightReserve()
    {
        var title = App.Current.MainWindow.AppWindow.TitleBar;
        double scale = XamlRoot?.RasterizationScale ?? 1;
        double inset = scale > 0 ? title.RightInset / scale : 0;
        return inset > 0 ? inset : 138;
    }

    /// <summary>
    /// Only owns the drag region. Masthead padding/geometry is decided once in UpdateToolbarLayout.
    /// </summary>
    private void UpdateCaptionLayout()
    {
        if (CaptionDrag.Visibility != Visibility.Visible) return;
        bool narrow = Workspace.ActualWidth is > 0 and < 530;
        if (narrow)
        {
            CaptionDrag.Margin = new Thickness(0);
            return;
        }
        // Exclude the interactive groups using the real padding and measured group widths.
        var pad = Masthead.Padding;
        bool hasLeading = MenuButton.Visibility == Visibility.Visible || CompactBackButton.Visibility == Visibility.Visible;
        double left = !hasLeading ? 0
            : MastheadLeadingActions.ActualWidth > 0 ? pad.Left + MastheadLeadingActions.ActualWidth + 6 : 65;
        CaptionDrag.Margin = new Thickness(left, 0, pad.Right + WindowActions.ActualWidth + 5, 0);
    }

    private void UpdateToolbarLayout() => UpdateToolbarLayout(headerTransitionOnly: false);

    /// <param name="headerTransitionOnly">
    /// True for scroll-driven collapse/expand swaps: skips work that does not depend on header state
    /// (pinned saved views, batch toolbar width, cover rotation timer).
    /// </param>
    private void UpdateToolbarLayout(bool headerTransitionOnly)
    {
        if (ViewModel is null || CategoryBar is null) return;
        CacheExpandedHeaderHeights();
        double width = Workspace.ActualWidth;
        bool dock = App.Current.IsDockMode;
        bool small = dock || width is > 0 and < 520;
        double barWidth = CategoryBar.ActualWidth > 0 ? CategoryBar.ActualWidth : width;
        bool sets = WallpaperSetsToggle.IsChecked == true;
        bool scenery = ViewModel.GeneralSceneryOnly;
        var themes = ThemeService.Active;
        var prefs = themes.Current;
        bool scene = themes.ShowScene;
        bool headerCollapsed = _headerCollapse.IsCollapsed;
        int inset = small ? 12 : 20;
        double innerToolbarWidth = Math.Max(0, barWidth - inset * 2);
        bool stackedToolbar = dock || width is > 0 and < 520;
        bool compact = stackedToolbar || (innerToolbarWidth > 0 && innerToolbarWidth < (UiText.IsEnglish ? 680 : 620));
        _compactFilterButton = stackedToolbar ? innerToolbarWidth is > 0 and < 390 : innerToolbarWidth is > 0 and < 560;
        _overflowSearchHelpers = stackedToolbar ? innerToolbarWidth is > 0 and < 300 : innerToolbarWidth is > 0 and < 560;
        _overflowSecondaryActions = stackedToolbar ? innerToolbarWidth is > 0 and < 340 : innerToolbarWidth is > 0 and < 515;
        double expandedMasthead = ComputeExpandedMastheadHeight(width, small, scene, prefs);
        double collapsedMasthead = ComputeCollapsedMastheadHeight(small);
        Masthead.Height = headerCollapsed ? collapsedMasthead : expandedMasthead;
        bool integrated = CaptionDrag.Visibility == Visibility.Visible;
        bool sidebarDocked = WallpaperConfigSidebarHost?.Visibility == Visibility.Visible;
        // Wide integrated windows share the masthead row with the native caption buttons unless the right
        // Studio sidebar occupies the top-right corner beneath those caption buttons.
        bool captionBeside = integrated && !small && !sidebarDocked;
        double top = integrated && small ? 48 : 0;
        Masthead.Margin = new Thickness(0, top, 0, 0);
        // Collapsed: no artwork bleed below the bar; the gallery starts right under the hairline.
        Sky.Height = headerCollapsed ? top + collapsedMasthead : top + expandedMasthead + 58;
        Sky.Visibility = scene ? Visibility.Visible : Visibility.Collapsed;
        Horizon.Visibility = headerCollapsed ? Visibility.Collapsed : Visibility.Visible;
        CaptionShade.Height = headerCollapsed ? Math.Max(48, top + collapsedMasthead) : 100;
        CaptionShade.Visibility = !headerCollapsed && integrated && scene && !sidebarDocked ? Visibility.Visible : Visibility.Collapsed;
        WashTail.Margin = new Thickness(0, Sky.Height, 0, 0);
        WashTail.Visibility = scene && themes.Translucent && !headerCollapsed ? Visibility.Visible : Visibility.Collapsed;
        ApplyCollapsedSurface(headerCollapsed, top + collapsedMasthead);
        double captionReserve = captionBeside ? CaptionRightReserve() : 0;
        // Collapsed bars centre their content with zero vertical padding so 34/32 DIP targets never clip.
        Masthead.Padding = headerCollapsed
            ? new Thickness(inset, 0, captionBeside ? captionReserve + 12 : inset, 0)
            : captionBeside ? new Thickness(20, 7, captionReserve + 8, 7)
            : new Thickness(inset, small ? 10 : 14, inset, 10);
        bool canShowCompactBack = headerCollapsed && !sets && !_showingPendingReviews && !scenery && !_isBatchMode && !_tagOrganizer.IsActive
            && ClassificationPanel.Visibility == Visibility.Visible && _folderPath.Depth > 0;
        bool hasLeading = MenuButton.Visibility == Visibility.Visible || canShowCompactBack;
        // Explicit gaps instead of Grid.ColumnSpacing so an empty leading column adds no offset and the
        // title shares one left edge with the search box and the first gallery column.
        double leadingGap = headerCollapsed ? (small ? 6 : 8) : (small ? 7 : 10);
        double actionsGap = headerCollapsed ? (small ? 8 : 12) : (small ? 7 : 10);
        MastheadTitleGrid.Margin = new Thickness(hasLeading ? leadingGap : 0, 0, actionsGap, 0);
        MastheadLeadingActions.Spacing = headerCollapsed ? (small ? 6 : 8) : 6;
        WindowActions.Spacing = headerCollapsed ? (small ? 6 : 8) : small ? 4 : 6;
        WindowActions.VerticalAlignment = headerCollapsed || small || (!integrated && (!scene || prefs.CompactHeader))
            ? VerticalAlignment.Center : VerticalAlignment.Top;
        bool showInlineCaption = !headerCollapsed || (!small && width >= 640);
        if (headerCollapsed)
        {
            Grid.SetRow(LibraryHeading, 0);
            Grid.SetColumn(LibraryHeading, 0);
            Grid.SetColumnSpan(LibraryHeading, showInlineCaption ? 1 : 2);
            LibraryHeading.MaxWidth = showInlineCaption ? Math.Clamp(width * 0.28, 130, 300) : double.PositiveInfinity;
            LibraryHeading.VerticalAlignment = VerticalAlignment.Center;

            Grid.SetRow(LibraryCaption, 0);
            Grid.SetColumn(LibraryCaption, 1);
            Grid.SetColumnSpan(LibraryCaption, 1);
            LibraryCaption.Margin = new Thickness(10, 0, 0, 0);
            LibraryCaption.VerticalAlignment = VerticalAlignment.Center;
            LibraryCaption.Visibility = showInlineCaption ? Visibility.Visible : Visibility.Collapsed;
        }
        else
        {
            Grid.SetRow(LibraryHeading, 0);
            Grid.SetColumn(LibraryHeading, 0);
            Grid.SetColumnSpan(LibraryHeading, 2);
            LibraryHeading.MaxWidth = double.PositiveInfinity;
            LibraryHeading.VerticalAlignment = VerticalAlignment.Top;

            Grid.SetRow(LibraryCaption, 1);
            Grid.SetColumn(LibraryCaption, 0);
            Grid.SetColumnSpan(LibraryCaption, 2);
            LibraryCaption.Margin = new Thickness(0, 5, 0, 0);
            LibraryCaption.VerticalAlignment = VerticalAlignment.Top;
            LibraryCaption.Visibility = Visibility.Visible;
        }
        LibraryHeading.FontSize = headerCollapsed ? (small ? 15 : 16)
            : small ? 19 : scene && !prefs.CompactHeader ? 30 : 23;
        LibraryCaption.FontSize = headerCollapsed ? 12 : (small ? 12 : 13);
        ApplyHeaderTypography(headerCollapsed);
        // Show the action label "主题外观" when expanded; collapsed bars keep the palette icon and put both action + active theme in tooltip.
        bool hideThemeName = headerCollapsed || small || (integrated && width < 650);
        ThemeName.Visibility = hideThemeName ? Visibility.Collapsed : Visibility.Visible;
        AppearanceButton.Padding = hideThemeName ? new Thickness(0) : new Thickness(11, 0, 11, 0);
        string currentThemeSummary = CurrentThemeSummary(ThemeService.Active);
        ToolTipService.SetToolTip(AppearanceButton, UiText.Format($"外观与主题（当前：{currentThemeSummary}）"));
        // Narrow/Dock collapsed bars shed the appearance entry first; it stays reachable once expanded.
        bool showAppearance = !(headerCollapsed && small);
        AppearanceButton.Visibility = showAppearance ? Visibility.Visible : Visibility.Collapsed;
        CloseSidebarButton.Visibility = dock ? Visibility.Visible : Visibility.Collapsed;
        CategoryBar.Padding = new Thickness(inset, 4, inset, 8);
        CategoryBar.ColumnSpacing = stackedToolbar ? 0 : (small ? 4 : 8);
        CategoryBar.RowSpacing = stackedToolbar ? 6 : 0;
        Grid.SetRow(SearchBar, 0);
        Grid.SetColumn(SearchBar, 0);
        Grid.SetColumnSpan(SearchBar, stackedToolbar ? 2 : 1);
        Grid.SetRow(BrowseOptions, stackedToolbar ? 1 : 0);
        Grid.SetColumn(BrowseOptions, stackedToolbar ? 0 : 1);
        Grid.SetColumnSpan(BrowseOptions, stackedToolbar ? 2 : 1);
        BrowseOptions.HorizontalAlignment = stackedToolbar ? HorizontalAlignment.Left : HorizontalAlignment.Right;
        SearchBox.MinWidth = stackedToolbar ? 120 : 140;
        SearchSyntaxButton.Visibility = _overflowSearchHelpers ? Visibility.Collapsed : Visibility.Visible;
        MicrophoneButton.Visibility = _overflowSearchHelpers && !_isListening ? Visibility.Collapsed : Visibility.Visible;
        SearchInlineActions.Visibility = SearchSyntaxButton.Visibility == Visibility.Visible || MicrophoneButton.Visibility == Visibility.Visible
            ? Visibility.Visible : Visibility.Collapsed;
        RandomSplitButton.Visibility = _overflowSecondaryActions ? Visibility.Collapsed : Visibility.Visible;
        RandomSplitLabel.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        ToolbarSep1.Visibility = _overflowSecondaryActions ? Visibility.Collapsed : Visibility.Visible;
        ToolbarSep2.Visibility = _overflowSecondaryActions ? Visibility.Collapsed : Visibility.Visible;
        ToolbarSep3.Visibility = scenery ? Visibility.Collapsed : Visibility.Visible;
        ToolbarOverflowButton.Visibility = _overflowSearchHelpers || _overflowSecondaryActions
            ? Visibility.Visible : Visibility.Collapsed;
        var focusRegion = headerCollapsed ? GetHeaderFocusRegion() : HeaderFocusRegion.None;
        bool hideCategoryBar = sets || (headerCollapsed && !KeepCategoryBarVisibleWhileCollapsed(focusRegion));
        CategoryBar.Visibility = hideCategoryBar ? Visibility.Collapsed : Visibility.Visible;
        LibraryContextChrome.Visibility = headerCollapsed && !KeepContextChromeVisibleWhileCollapsed(focusRegion)
            ? Visibility.Collapsed : Visibility.Visible;
        LibraryFilterChrome.Visibility = headerCollapsed && !KeepFilterChromeVisibleWhileCollapsed(focusRegion)
            ? Visibility.Collapsed : Visibility.Visible;
        if (_firstRunBannerActive && FirstRunWelcomeBanner is not null)
        {
            bool showFirstRun = !headerCollapsed && !sets;
            FirstRunWelcomeBanner.Visibility = showFirstRun ? Visibility.Visible : Visibility.Collapsed;
            if (showFirstRun)
                UpdateFirstRunWelcomeLayout(width);
        }
        CompactBackButton.Visibility = canShowCompactBack ? Visibility.Visible : Visibility.Collapsed;
        CompactSearchButton.Visibility = headerCollapsed && !sets && hideCategoryBar
            ? Visibility.Visible : Visibility.Collapsed;
        CompactExpandButton.Visibility = headerCollapsed ? Visibility.Visible : Visibility.Collapsed;
        CompactActionsDivider.Visibility = headerCollapsed && !small && showAppearance
            ? Visibility.Visible : Visibility.Collapsed;
        ApplyHeaderButtonChrome(headerCollapsed, small);
        UpdateCaptionLayout();
        BrowseOptions.Spacing = small || _compactFilterButton ? 4 : 6;
        AgeRatingButton.Padding = _compactFilterButton ? new Thickness(7, 0, 7, 0) : new Thickness(8, 0, 8, 0);
        MissingCharacterToggle.Visibility = scenery || _showingPendingReviews ? Visibility.Collapsed : Visibility.Visible;
        UnclassifiedOnlyToggle.Visibility = scenery || _showingPendingReviews ? Visibility.Collapsed : Visibility.Visible;
        WorkshopFavoritesToggle.Visibility = scenery || _showingPendingReviews ? Visibility.Collapsed : Visibility.Visible;
        ThemeCachedOnlyToggle.Visibility = scenery || _showingPendingReviews ? Visibility.Collapsed : Visibility.Visible;
        PendingReviewButton.Visibility = WallpaperSetsToggle.Visibility = scenery ? Visibility.Collapsed : Visibility.Visible;
        TagOrganizerToggle.Visibility = scenery ? Visibility.Collapsed : Visibility.Visible;
        BatchOperationsButton.Visibility = scenery ? Visibility.Collapsed : Visibility.Visible;
        GalleryNamingButton.Visibility = scenery ? Visibility.Collapsed : Visibility.Visible;
        if (!_isListening) SearchBox.PlaceholderText = SearchPlaceholder();
        SetCompactCommand(CardViewButton, CardViewLabel, compact);
        SetCompactCommand(GallerySortButton, GallerySortLabel, compact);
        SetCompactCommand(BatchOperationsButton, BatchOperationsLabel, compact);
        ClassificationPanel.Margin = new Thickness(inset, 0, inset, 5);
        PendingReviewPanel.Margin = SceneryModePanel.Margin = ClassificationPanel.Margin;
        WallpaperList.Padding = new Thickness(inset - 6, 1, inset - 12, 14);
        UpdateHeading();
        if (headerTransitionOnly) return;
        RefreshPinnedSavedViews();
        UpdateBatchToolbarLayout(width);
        UpdateTagOrganizerLayout(width);
        UpdateCoverTimer();
    }

    private void ToolbarOverflowFlyout_Opening(object sender, object e)
    {
        ToolbarOverflowFlyout.Items.Clear();
        if (_overflowSearchHelpers)
        {
            var syntaxItem = new MenuFlyoutItem
            {
                Text = UiText.Get("搜索语法说明"),
                Icon = new FontIcon { Glyph = "\uE897" }
            };
            syntaxItem.Click += (_, _) => SearchSyntaxButton_Click(ToolbarOverflowButton, new RoutedEventArgs());
            ToolbarOverflowFlyout.Items.Add(syntaxItem);

            var voiceItem = new MenuFlyoutItem
            {
                Text = _isListening ? UiText.Get("停止语音搜索") : UiText.Get("语音搜索"),
                Icon = new SymbolIcon(Symbol.Microphone)
            };
            voiceItem.Click += (_, _) => MicrophoneButton_Click(MicrophoneButton, new RoutedEventArgs());
            ToolbarOverflowFlyout.Items.Add(voiceItem);
        }
        if (_overflowSecondaryActions)
        {
            if (ToolbarOverflowFlyout.Items.Count > 0)
                ToolbarOverflowFlyout.Items.Add(new MenuFlyoutSeparator());

            var randomItem = new MenuFlyoutItem
            {
                Text = UiText.Get("随机换一张壁纸"),
                Icon = new FontIcon { Glyph = "\uE8B1" },
                IsEnabled = RandomSplitButton.IsEnabled
            };
            randomItem.Click += (_, _) => PickRandomFromCurrentScope();
            ToolbarOverflowFlyout.Items.Add(randomItem);

            var deckItem = new MenuFlyoutItem
            {
                Text = UiText.Get("随机抽选"),
                Icon = new FontIcon { Glyph = "\uE8A9" },
                IsEnabled = RandomSplitButton.IsEnabled
            };
            deckItem.Click += (_, _) => OpenRandomPickDeck(startInPkMode: false);
            ToolbarOverflowFlyout.Items.Add(deckItem);
        }
    }

    private int _directCount;
    private void UpdateJumpLabel(double width)
    {
        if (_directCount > 0)
        {
            string label = width < 610
                ? UiText.Format($"单张 {_directCount:N0}")
                : UiText.Format($"跳到单张壁纸 · {_directCount:N0}");
            ClassificationJumpLabel.Text = label;
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(ClassificationJumpToWallpapers, label);
        }
    }

    private void UpdateFolderLayout(double width)
    {
        UpdateJumpLabel(width);
        bool inside = _folderPath.Depth > 0;
        bool limited = width < (UiText.IsEnglish ? 740 : 610);
        RootLocation.Visibility = !inside && !limited ? Visibility.Visible : Visibility.Collapsed;
        bool stacked = inside && width < (UiText.IsEnglish ? 850 : 740);
        FolderLocation.Visibility = inside ? Visibility.Visible : Visibility.Collapsed;
        Grid.SetRow(ClassificationControls, stacked ? 1 : 0);
        Grid.SetColumn(ClassificationControls, !stacked && (inside || !limited) ? 2 : 0);
        Grid.SetColumnSpan(ClassificationControls, stacked ? 3 : 1);
        ClassificationControls.Margin = stacked ? new Thickness(0, 5, 0, 0) : new Thickness(0);
        ClassificationFolderSearch.Width = limited || stacked ? double.NaN : Math.Clamp(width * .21, 150, 245);
        ClassificationFolderSearch.PlaceholderText = width < 470 ? UiText.Get("搜文件夹") : UiText.Get("搜索本层分类");
        ClassificationKind.MaxWidth = width < 470 ? 114 : 185;
        UpdateClassificationViewCaption();
        if (!inside) ClassificationShowWallpapers.Visibility = Visibility.Collapsed;
    }

    private static string CurrentThemeSummary(ThemeService themes)
    {
        var prefs = themes.Current;
        if (prefs.LowMemory) return UiText.Get("低占用模式");
        if (themes.ActivePreset is { } preset) return preset.Name;
        if (themes.SuppressFollowArtwork) return UiText.Get("跟随桌面壁纸");
        if (prefs.Personal)
            return prefs.FollowWallpaper && themes.Followed is not null
                ? UiText.Get("跟随桌面壁纸")
                : UiText.Get("自定义壁纸主题");
        return prefs.Theme.Name;
    }

    private void AppearanceChanged(object? sender, EventArgs e)
    {
        if (!CanTouchUi) return;
        ApplyThemeResources();
    }

    private static void StartArtworkFadeIn(UIElement element)
    {
        var visual = Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(element);
        var compositor = visual.Compositor;
        using var easing = compositor.CreateCubicBezierEasingFunction(new(0.2f, 0f), new(0.2f, 1f));
        using var animation = compositor.CreateScalarKeyFrameAnimation();
        animation.InsertKeyFrame(0f, 0f);
        animation.InsertKeyFrame(1f, 1f, easing);
        animation.Duration = TimeSpan.FromMilliseconds(240);
        visual.StartAnimation(nameof(visual.Opacity), animation);
    }

    private void ReadabilityChanged(object? sender, EventArgs e)
    {
        if (!CanTouchUi) return;
        var themes = ThemeService.Active;
        var prefs = themes.Current;
        bool scene = themes.ShowScene;
        bool showArt = scene && !themes.SuppressFollowArtwork;
        var art = showArt ? prefs.Scene switch
        {
            "city" => "Grate", "camp" => "Fabric", "prism" => "Flare", "gilt" => "Gold", _ => null
        } : null;
        (_railArt ??= new RailBackdrop(RailArt)).Show(prefs, art, themes.Draft ?? themes.Followed, showArt, themes.Translucent);
        ApplyTextReadability();
        RefreshRealizedCards();
    }

    private void EnsureReadabilityHooked()
    {
        if (_readabilityHooked) return;
        _readabilityHooked = true;
        ThemeService.Active.ReadabilityChanged += ReadabilityChanged;
    }

    private void ReleaseTextReadability()
    {
        if (_readabilityHooked)
        {
            _readabilityHooked = false;
            ThemeService.Active.ReadabilityChanged -= ReadabilityChanged;
        }
        if (_railLoadedHooked)
        {
            _railLoadedHooked = false;
            RailRoot.Loaded -= OnRailRootLoadedForReadability;
        }
        _bannerShadow?.Dispose();
        _bannerShadow = null;
        _railShadow?.Dispose();
        _railShadow = null;
        _folderChromeShadow?.Dispose();
        _folderChromeShadow = null;
        _folderNoticeShadow?.Dispose();
        _folderNoticeShadow = null;
    }

    private void OnRailRootLoadedForReadability(object sender, RoutedEventArgs e)
    {
        if (_railLoadedHooked)
        {
            _railLoadedHooked = false;
            RailRoot.Loaded -= OnRailRootLoadedForReadability;
        }
        ApplyTextReadability();
    }

    private static Color ToWinColor(ArgbColor c) => Color.FromArgb(c.A, c.R, c.G, c.B);

    private void ApplyTextReadability()
    {
        var themes = ThemeService.Active;
        bool scene = themes.ShowScene;
        bool showArt = scene && !themes.SuppressFollowArtwork;
        var titleDecision = themes.BannerTitleReadability;
        var captionDecision = themes.BannerCaptionReadability;

        if (showArt)
        {
            _heroAdaptiveHeadingBrush ??= new SolidColorBrush();
            _heroAdaptiveCaptionBrush ??= new SolidColorBrush();
            _heroAdaptiveHeadingBrush.Color = ToWinColor(titleDecision.UseDarkInk
                ? TextReadabilityMath.DarkInkHeading
                : TextReadabilityMath.LightInkHeading);
            _heroAdaptiveCaptionBrush.Color = ToWinColor(titleDecision.UseDarkInk
                ? TextReadabilityMath.DarkInkCaption
                : TextReadabilityMath.LightInkCaption);
            _heroHeadingBrush = _heroAdaptiveHeadingBrush;
            _heroCaptionBrush = _heroAdaptiveCaptionBrush;

            // Suppress dark wash overlays whenever dark charcoal ink is active (or collapsed Light Mode)
            // so bright white wallpapers and light compact bars never render muddy gray shading.
            SyncCollapsedSkyShade(_headerCollapse.IsCollapsed);
            CaptionShade.Opacity = captionDecision.UseDarkInk ? 0d : 1d;
        }
        else
        {
            _heroHeadingBrush = ThemeService.Brush("TextPrimaryBrush");
            _heroCaptionBrush = ThemeService.Brush("TextSecondaryBrush");
            SyncCollapsedSkyShade(_headerCollapse.IsCollapsed);
            CaptionShade.Opacity = 0d;
        }

        RefreshCollapsedChromeBrushes();
        bool collapsed = _headerCollapse.IsCollapsed;
        ApplyHeaderTypography(collapsed);
        if (collapsed)
        {
            CollapsedSurface.Background = _collapsedSurfaceBrush;
            CollapsedSurface.BorderBrush = _collapsedHairlineBrush;
        }
        ApplyHeaderButtonChrome(collapsed, App.Current.IsDockMode || Workspace.ActualWidth is > 0 and < 530);
        SyncTitleBarCaptionForActiveSurface();
        ApplyRailReadability(themes);
        ApplyGlassCaptionTargets(themes);
        RefreshFolderChromeWash(themes);
        ApplyFolderChromeReadability(themes);
    }

    private void ApplyFolderChromeReadability(ThemeService themes)
    {
        if (FolderTotal is null || ClassificationJumpToWallpapers is null || ClassificationJumpLabel is null || ClassificationToolbar is null)
            return;

        var decision = themes.FolderChromeReadability;
        if (!decision.OverrideColors)
        {
            if (_folderJumpResourcesInstalled)
            {
                ClassificationJumpToWallpapers.Resources.Remove("HyperlinkButtonForeground");
                ClassificationJumpToWallpapers.Resources.Remove("HyperlinkButtonForegroundPointerOver");
                ClassificationJumpToWallpapers.Resources.Remove("HyperlinkButtonForegroundPressed");
                if (ClassificationNoticeUndoButton is not null)
                {
                    ClassificationNoticeUndoButton.Resources.Remove("HyperlinkButtonForeground");
                    ClassificationNoticeUndoButton.Resources.Remove("HyperlinkButtonForegroundPointerOver");
                    ClassificationNoticeUndoButton.Resources.Remove("HyperlinkButtonForegroundPressed");
                }
                _folderJumpResourcesInstalled = false;
            }
            FolderTotal.Foreground = ThemeService.Brush("TextSecondaryBrush");
            ClassificationJumpToWallpapers.Foreground = ThemeService.Brush("PrimaryBrush");
            if (ClassificationNoticeText is not null)
                ClassificationNoticeText.Foreground = ThemeService.Brush("TextSecondaryBrush");
            if (ClassificationNoticeUndoButton is not null)
                ClassificationNoticeUndoButton.Foreground = ThemeService.Brush("PrimaryBrush");
            _folderChromeShadow?.Clear();
            _folderNoticeShadow?.Clear();
            return;
        }

        _folderTotalBrush ??= new SolidColorBrush();
        _folderJumpBrush ??= new SolidColorBrush();
        _folderJumpHoverBrush ??= new SolidColorBrush();
        _folderJumpPressedBrush ??= new SolidColorBrush();

        _folderTotalBrush.Color = Color.FromArgb(255, decision.SecondaryCountColor.R, decision.SecondaryCountColor.G, decision.SecondaryCountColor.B);
        _folderJumpBrush.Color = Color.FromArgb(255, decision.AccentColor.R, decision.AccentColor.G, decision.AccentColor.B);
        _folderJumpHoverBrush.Color = Color.FromArgb(255, decision.AccentHoverColor.R, decision.AccentHoverColor.G, decision.AccentHoverColor.B);
        _folderJumpPressedBrush.Color = Color.FromArgb(255, decision.AccentPressedColor.R, decision.AccentPressedColor.G, decision.AccentPressedColor.B);

        if (!_folderJumpResourcesInstalled)
        {
            ClassificationJumpToWallpapers.Resources["HyperlinkButtonForeground"] = _folderJumpBrush;
            ClassificationJumpToWallpapers.Resources["HyperlinkButtonForegroundPointerOver"] = _folderJumpHoverBrush;
            ClassificationJumpToWallpapers.Resources["HyperlinkButtonForegroundPressed"] = _folderJumpPressedBrush;
            if (ClassificationNoticeUndoButton is not null)
            {
                ClassificationNoticeUndoButton.Resources["HyperlinkButtonForeground"] = _folderJumpBrush;
                ClassificationNoticeUndoButton.Resources["HyperlinkButtonForegroundPointerOver"] = _folderJumpHoverBrush;
                ClassificationNoticeUndoButton.Resources["HyperlinkButtonForegroundPressed"] = _folderJumpPressedBrush;
            }
            _folderJumpResourcesInstalled = true;
        }

        FolderTotal.Foreground = _folderTotalBrush;
        ClassificationJumpToWallpapers.Foreground = _folderJumpBrush;
        if (ClassificationNoticeText is not null)
            ClassificationNoticeText.Foreground = _folderTotalBrush;
        if (ClassificationNoticeUndoButton is not null)
            ClassificationNoticeUndoButton.Foreground = _folderJumpBrush;

        if (!decision.ShadowDecision.UseShadow || ClassificationToolbar.XamlRoot is null)
        {
            _folderChromeShadow?.Clear();
            _folderNoticeShadow?.Clear();
            return;
        }

        bool singleLayer = themes.Current.LowMemory;
        if (_folderChromeShadow is null)
        {
            var host = TextShadowHelper.EnsureBehindHost(ClassificationToolbar, "FolderChromeTextShadowHost", insertIndex: 0);
            _folderChromeShadow = new TextShadowHelper(host);
        }
        _folderChromeShadow.Apply(decision.ShadowDecision, [FolderTotal, ClassificationJumpLabel], singleLayerFallback: singleLayer);

        if (ClassificationNoticeRow is not null && ClassificationNoticeUndoLabel is not null && ClassificationNoticeRow.XamlRoot is not null)
        {
            if (_folderNoticeShadow is null)
            {
                var noticeHost = TextShadowHelper.EnsureBehindHost(ClassificationNoticeRow, "FolderNoticeTextShadowHost", insertIndex: 0);
                _folderNoticeShadow = new TextShadowHelper(noticeHost);
            }
            _folderNoticeShadow.Apply(decision.ShadowDecision, [ClassificationNoticeUndoLabel], singleLayerFallback: singleLayer);
        }
        else
        {
            _folderNoticeShadow?.Clear();
        }
    }

    private TextBlock[]? _bannerShadowTargets;
    private HashSet<TextBlock>? _bannerCaptionShadowTargets;

    private void ApplyBannerTextShadow(bool collapsed)
    {
        var themes = ThemeService.Active;
        var decision = collapsed ? ResolveCollapsedHeaderShadowDecision(themes) : themes.BannerTitleReadability;
        if (!decision.UseShadow)
        {
            _bannerShadow?.Clear();
            return;
        }

        if (_bannerShadow is null)
        {
            var host = TextShadowHelper.EnsureBehindHost(MastheadTitleGrid, "MastheadTextShadowHost", insertIndex: 0);
            _bannerShadow = new TextShadowHelper(host);
        }
        _bannerShadowTargets ??= [LibraryHeading, LibraryCaption];
        _bannerCaptionShadowTargets ??= [LibraryCaption];
        _bannerShadow.Apply(
            decision,
            _bannerShadowTargets,
            singleLayerFallback: themes.Current.LowMemory,
            secondaryTargets: collapsed && decision.TightGlyphShadow ? _bannerCaptionShadowTargets : null,
            secondaryOpacityScale: GlassSecondaryShadowScale);
    }

    private void UpdateGlassInkBrushes(ThemeService themes)
    {
        bool useDarkInk = themes.RailReadability.UseDarkInk;
        _railGlassCaptionBrush ??= new SolidColorBrush();
        _railGlassIconBrush ??= new SolidColorBrush();
        _railGlassIconActiveBrush ??= new SolidColorBrush();
        _railGlassCaptionBrush.Color = useDarkInk ? GlassCaptionInkLight : GlassCaptionInkDark;
        _railGlassIconBrush.Color = useDarkInk ? GlassIconInkLight : GlassIconInkDark;
        _railGlassIconActiveBrush.Color = useDarkInk ? GlassIconActiveInkLight : GlassIconActiveInkDark;
    }

    private SolidColorBrush ResolveRailCaptionBrush(ThemeService themes)
    {
        if (themes.IsHighContrast) return ThemeService.Brush("TextSecondaryBrush");
        UpdateGlassInkBrushes(themes);
        return _railGlassCaptionBrush!;
    }

    private void ApplyGlassCaptionTargets(ThemeService themes)
    {
        if (PendingReviewInstructions is null && PendingReviewFeedback is null) return;
        bool onGlass = !themes.IsHighContrast && (themes.ShowScene || themes.Translucent);
        var brush = onGlass ? ResolveRailCaptionBrush(themes) : ThemeService.Brush("TextSecondaryBrush");
        if (PendingReviewInstructions is not null) PendingReviewInstructions.Foreground = brush;
        if (PendingReviewFeedback is not null) PendingReviewFeedback.Foreground = brush;
    }

    private void UpdateTrailingIconForeground(TextBlock icon, ThemeService themes)
    {
        icon.Opacity = 1.0;
        if (_wallpaperConfigOpen && ReferenceEquals(icon, WallpaperConfigTrailingIcon))
        {
            icon.Foreground = ThemeService.Brush("PrimaryBrush");
            return;
        }
        bool active = _activeTrailingIcons.Contains(icon);
        if (themes.IsHighContrast)
        {
            icon.Foreground = ThemeService.Brush(active ? "TextPrimaryBrush" : "TextSecondaryBrush");
            return;
        }
        UpdateGlassInkBrushes(themes);
        icon.Foreground = active ? _railGlassIconActiveBrush! : _railGlassIconBrush!;
    }

    private void UpdateWallpaperConfigLeftIconForeground(ThemeService themes, bool floating)
    {
        if (WallpaperConfigLeftIcon is null) return;
        if (_wallpaperConfigOpen && !floating)
            WallpaperConfigLeftIcon.Foreground = ThemeService.Brush("PrimaryBrush");
        else if (_railInkOverridden && _railAdaptivePrimaryBrush is not null)
            WallpaperConfigLeftIcon.Foreground = _railAdaptivePrimaryBrush;
        else
            WallpaperConfigLeftIcon.Foreground = ThemeService.Brush("TextPrimaryBrush");
    }

    private void CollectRailTargets()
    {
        if (_railFixedLabels is not null && _railScrolledLabels is not null
            && _railSecondaryShadowTargets is not null && _railInkTargets is not null && _railIconTargets is not null)
            return;

        _railFixedLabels = [];
        _railScrolledLabels = [];
        _railSecondaryShadowTargets = [];
        _railInkTargets = [];
        _railIconTargets = [];
        var sectionStyle = Resources["RailSection"] as Style;
        var trailingIconStyle = Resources["RailTrailingIcon"] as Style;

        void Walk(DependencyObject node, bool inScrollViewer)
        {
            if (ReferenceEquals(node, RailArt)
                || ReferenceEquals(node, PinnedSavedViewsPanel)
                || ReferenceEquals(node, NowPlayingBar)) return;
            if (node is Canvas { Name: "RailTextShadowHost" }) return;

            bool childInScroll = inScrollViewer || ReferenceEquals(node, RailScrollViewer);
            if (node is TextBlock tb)
            {
                if (childInScroll) _railScrolledLabels.Add(tb);
                else _railFixedLabels.Add(tb);

                RailInkKind kind = tb.Style is Style s && ReferenceEquals(s, trailingIconStyle)
                    ? RailInkKind.Icon
                    : ReferenceEquals(tb, PlaybackStatusText)
                        || ReferenceEquals(tb, RailBottomFadeChevron)
                        || (tb.Style is Style rs && ReferenceEquals(rs, sectionStyle))
                        ? RailInkKind.Caption
                        : RailInkKind.Primary;
                _railInkTargets.Add((tb, kind));
                if (kind != RailInkKind.Primary)
                    _railSecondaryShadowTargets.Add(tb);
                return;
            }
            if (node is FontIcon icon)
            {
                _railIconTargets.Add(icon);
                return;
            }

            int count = VisualTreeHelper.GetChildrenCount(node);
            for (int i = 0; i < count; i++)
                Walk(VisualTreeHelper.GetChild(node, i), childInScroll);
        }

        Walk(RailRoot, inScrollViewer: false);
    }

    private void ApplyRailReadability(ThemeService themes)
    {
        var decision = themes.RailReadability;
        bool themeLight = themes.Mode == ElementTheme.Light;
        bool highContrast = themes.IsHighContrast;
        bool shouldOverridePrimaryInk = !highContrast && themes.ShowScene && !themes.SuppressFollowArtwork
            && themes.Current.Personal && decision.UseDarkInk != themeLight;
        bool allowRailShadow = !highContrast && !themes.Current.LowMemory
            && (themes.ShowScene || themes.Translucent || themes.RailTranslucent) && decision.UseShadow;

        if (!RailRoot.IsLoaded)
        {
            if (!_railLoadedHooked)
            {
                _railLoadedHooked = true;
                RailRoot.Loaded += OnRailRootLoadedForReadability;
            }
            return;
        }
        CollectRailTargets();

        if (!highContrast)
            UpdateGlassInkBrushes(themes);

        if (shouldOverridePrimaryInk)
        {
            _railAdaptivePrimaryBrush ??= new SolidColorBrush();
            _railAdaptivePrimaryBrush.Color = ToWinColor(decision.UseDarkInk
                ? TextReadabilityMath.DarkInkHeading
                : TextReadabilityMath.LightInkHeading);
            _railInkOverridden = true;
        }
        else
        {
            _railInkOverridden = false;
        }

        var primaryBrush = shouldOverridePrimaryInk ? _railAdaptivePrimaryBrush! : ThemeService.Brush("TextPrimaryBrush");
        var captionBrush = highContrast ? ThemeService.Brush("TextSecondaryBrush") : _railGlassCaptionBrush!;
        bool floatingConfig = IsWallpaperConfigFloating();

        foreach (var (tb, kind) in _railInkTargets!)
        {
            switch (kind)
            {
                case RailInkKind.Caption:
                    tb.Foreground = captionBrush;
                    break;
                case RailInkKind.Icon:
                    UpdateTrailingIconForeground(tb, themes);
                    break;
                default:
                    tb.Foreground = primaryBrush;
                    break;
            }
        }
        foreach (var icon in _railIconTargets!)
        {
            if (ReferenceEquals(icon, WallpaperConfigLeftIcon))
                UpdateWallpaperConfigLeftIconForeground(themes, floatingConfig);
            else
                icon.Foreground = primaryBrush;
        }

        if (!allowRailShadow)
        {
            _railShadow?.Clear();
            ApplyNowPlayingTheme(themes);
            return;
        }

        if (_railShadow is null)
        {
            // Insert immediately after RailArt (index 0) and before Brand / RailScrollViewer / Bottom bar.
            var host = TextShadowHelper.EnsureBehindHost(RailRoot, "RailTextShadowHost", insertIndex: 1, margin: new Thickness(-12, 0, -12, 0));
            _railShadow = new TextShadowHelper(host, RailScrollViewer);
        }
        _railShadow.Apply(
            decision,
            _railFixedLabels!,
            _railScrolledLabels,
            secondaryTargets: _railSecondaryShadowTargets,
            secondaryOpacityScale: GlassSecondaryShadowScale);
        ApplyNowPlayingTheme(themes);
    }

    private void ApplyThemeResources()
    {
        if (!CanTouchUi) return;
        EnsureReadabilityHooked();
        var themes = ThemeService.Active;
        var prefs = themes.Current;
        bool scene = themes.ShowScene;
        bool showArt = scene && !themes.SuppressFollowArtwork;
        var personal = showArt && prefs.Personal && prefs.ArtworkId is { } id ? themes.Artwork(id) : null;
        _scene.Show(showArt ? prefs.Theme : null, prefs.Texture, personal, personal is null ? null : prefs);
        if (!themes.Translucent)
        {
            var bg = themes.CanvasColor;
            if (_horizonFadeBrush is null)
            {
                _horizonFadeBrush = new LinearGradientBrush { StartPoint = new(0, 0), EndPoint = new(0, 1) };
                _horizonFadeBrush.GradientStops.Add(new GradientStop { Offset = 0d });
                _horizonFadeBrush.GradientStops.Add(new GradientStop { Offset = .42 });
                _horizonFadeBrush.GradientStops.Add(new GradientStop { Offset = .64 });
                _horizonFadeBrush.GradientStops.Add(new GradientStop { Offset = 1d });
            }
            _horizonFadeBrush.GradientStops[0].Color = Color.FromArgb(0, bg.R, bg.G, bg.B);
            _horizonFadeBrush.GradientStops[1].Color = Color.FromArgb(126, bg.R, bg.G, bg.B);
            _horizonFadeBrush.GradientStops[2].Color = Color.FromArgb(222, bg.R, bg.G, bg.B);
            _horizonFadeBrush.GradientStops[3].Color = Color.FromArgb(255, bg.R, bg.G, bg.B);
            Horizon.Background = _horizonFadeBrush;
        }
        Horizon.Opacity = showArt ? 1d : 0d;
        WashTail.Opacity = showArt ? 1d : 0d;
        PaintWindow(themes);
        ApplyImageDropTheme(themes);
        var art = showArt ? prefs.Scene switch
        {
            "city" => "Grate", "camp" => "Fabric", "prism" => "Flare", "gilt" => "Gold", _ => null
        } : null;
        (_railArt ??= new RailBackdrop(RailArt)).Show(prefs, art, themes.Draft ?? themes.Followed, showArt, themes.Translucent);
        if (themes.SuppressFollowArtwork)
        {
            _artworkWasSuppressed = true;
        }
        else if (_artworkWasSuppressed)
        {
            _artworkWasSuppressed = false;
            if (showArt && themes.Animations)
            {
                StartArtworkFadeIn(Sky);
                StartArtworkFadeIn(RailArt);
                if (CaptionShade.Visibility == Visibility.Visible)
                    StartArtworkFadeIn(CaptionShade);
            }
        }
        ThemeName.Text = UiText.Get("主题外观");
        // Expanded hero keeps the theme's character fonts; ApplyHeaderTypography swaps in the
        // functional UI font and resolved brushes while the sticky header is collapsed.
        _heroHeadingFont = prefs.Scene == "gilt" ? s_heroGiltHeadingFont : s_heroDefaultHeadingFont;
        _heroCaptionFont = prefs.Scene == "city" ? s_heroCityCaptionFont : FunctionalHeaderFont;
        ApplyTextReadability();
        if (!themes.Animations) StopHeaderMotion();
        var cache = (IImageCacheService)App.Current.Services.GetService(typeof(IImageCacheService))!;
        bool resized = cache.SetLowMemory(prefs.LowMemory);
        if (WallpaperList.ItemsPanelRoot is ItemsWrapGrid items) items.CacheLength = prefs.LowMemory ? .25 : .75;
        if (!themes.Animations) StopInertia();
        var policy = (prefs.CanRotate && themes.Animations, prefs.RotateMature, prefs.RotateUnknown);
        if (_rotationPolicy != policy && IsLoaded && WallpaperList.Items.Count > 0) UpdateUI();
        _rotationPolicy = policy;
        var nextCardStyle = CardStyleSignature.From(prefs);
        bool cardGeometryChanged = _lastCardStyle is not { } prevStyle
            || prevStyle.AspectRatio != nextCardStyle.AspectRatio
            || prevStyle.InfoLayout != nextCardStyle.InfoLayout
            || prevStyle.Density != nextCardStyle.Density
            || prevStyle.TitleLines != nextCardStyle.TitleLines;
        bool cardStyleChanged = _lastCardStyle != nextCardStyle;
        bool restoreGalleryAnchor = false;
        if (resized || cardGeometryChanged)
        {
            var gridPanel = WallpaperList.ItemsPanelRoot as ItemsWrapGrid;
            double prevW = gridPanel?.ItemWidth ?? double.NaN;
            double prevH = gridPanel?.ItemHeight ?? double.NaN;
            bool canAnchor = cardGeometryChanged && _lastCardStyle is not null && gridPanel is not null && WallpaperList.Items.Count > 0;
            if (canAnchor) RememberGalleryPosition(null, EventArgs.Empty);
            RecalculateGalleryColumns(WallpaperList.ActualWidth, refreshOnDecodeChange: false);
            bool itemSizeChanged = gridPanel is not null && (gridPanel.ItemWidth != prevW || gridPanel.ItemHeight != prevH);
            if (canAnchor && itemSizeChanged && _modeChangeAnchor is not null)
                restoreGalleryAnchor = true;
            else if (canAnchor && !itemSizeChanged)
                _modeChangeAnchor = null;
        }
        if (resized || _lastScene != prefs.Scene || _lastThemeMode != themes.Mode || cardStyleChanged
            || _lastAdaptiveLightSurface != themes.IsLightAdaptiveSurface() || _lastWindowFinish != themes.Finish
            || _lastAccentColor != themes.AccentColor)
            RefreshRealizedCards();
        if (restoreGalleryAnchor) WallpaperList.LayoutUpdated += RestoreGalleryPosition;
        InvalidateFilterStrip();
        RefreshPinnedSavedViews(force: true);
        if (resized && prefs.LowMemory)
        {
            themes.ReleaseArtworkCache();
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                if (!CanTouchUi || App.Current.IsExiting) return;
                _ = Task.Run(() =>
                {
                    if (!App.Current.IsExiting)
                        App.ReclaimMemory(compactLoh: true, trimWorkingSet: false);
                });
            });
        }
        _lastScene = prefs.Scene;
        _lastThemeMode = themes.Mode;
        _lastAdaptiveLightSurface = themes.IsLightAdaptiveSurface();
        _lastWindowFinish = themes.Finish;
        _lastAccentColor = themes.AccentColor;
        _lastCardStyle = nextCardStyle;
        UpdateToolbarLayout();
        RefreshRailScrollFadeBrush();
        UpdateRailScrollFade();
        UpdateWallpaperConfigRailState();
        UpdateSidebarGlassBrush();
        UpdateSidebarCaptionPadding();
        SyncTitleBarCaptionForActiveSurface();
    }
}
