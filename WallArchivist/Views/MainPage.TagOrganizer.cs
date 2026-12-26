using Microsoft.UI.Input;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using WallArchivist.Classification;
using WallArchivist.Services;
using WallArchivist.ViewModels;
using Windows.System;
using Windows.UI;
using Windows.UI.Core;

namespace WallArchivist.Views;

public sealed partial class MainPage
{
    private readonly TagOrganizerState _tagOrganizer = new();
    private Border? _tagOrganizerCard;
    private Border? _organizerSegmentHost;
    private StackPanel? _organizerDimensionStrip;
    private Button? _organizerDimensionDropdown;
    private TextBlock? _organizerDimensionDropdownLabel;
    private readonly Dictionary<TagOrganizerDimension, (Button Button, TextBlock Label, Border Underline)> _organizerDimButtons = new();
    private ToggleButton? _organizerMultiToggle;
    private ToggleButton? _organizerBrushToggle;
    private TextBlock? _organizerStatusText;
    private Button? _organizerUndoButton;
    private HyperlinkButton? _organizerRefreshLink;
    private Button? _organizerDoneButton;
    private Grid? _organizerValueRow;
    private StackPanel? _organizerLeadingInputHost;
    private StackPanel? _organizerChipsHost;
    private Button? _organizerMoreButton;
    private TextBox? _organizerEnumSearchBox;
    private AutoSuggestBox? _organizerSuggestBox;
    private readonly List<(Button Button, TagOrganizerValue Value)> _organizerChipSlots = [];
    private double[] _organizerChipWidths = [];
    private List<TagOrganizerValue> _organizerQuickValues = [];
    private List<TagOrganizerValue> _organizerAllCandidates = [];
    private string _organizerEnumQuery = "";
    private string? _organizerPendingCreateLabel;
    private string? _organizerPendingCreateRawName;
    private double _lastTagOrganizerWidth;
    private bool _organizerInitialized;
    private bool _organizerSelectionHooked;
    private bool _restoringOrganizerSelection;
    private bool _organizerKeyHooked;
    private bool _organizerThemeHooked;
    private bool _organizerOperationRunning;

    // Theme-reactive glass backing brushes for TagOrganizer so bright wallpapers never wash out text/chips.
    private readonly SolidColorBrush _organizerCardBgBrush = new();
    private readonly SolidColorBrush _organizerCardBorderBrush = new();
    private readonly SolidColorBrush _organizerSegmentTrackBgBrush = new();
    private readonly SolidColorBrush _organizerDimIdleBgBrush = new();
    private readonly SolidColorBrush _organizerDimIdleBorderBrush = new();
    private readonly SolidColorBrush _organizerDimActiveBgBrush = new();
    private readonly SolidColorBrush _organizerDimActiveBorderBrush = new();
    private readonly SolidColorBrush _organizerDimIdleFgBrush = new();
    private readonly SolidColorBrush _organizerPrimaryFgBrush = new();
    private readonly SolidColorBrush _organizerStatusFgBrush = new();
    private readonly SolidColorBrush _organizerActionBgBrush = new();
    private readonly SolidColorBrush _organizerActionBorderBrush = new();
    private readonly SolidColorBrush _organizerChipBgBrush = new();
    private readonly SolidColorBrush _organizerChipBorderBrush = new();
    private readonly SolidColorBrush _organizerChipHoverBgBrush = new();
    private readonly SolidColorBrush _organizerChipHoverBorderBrush = new();
    private readonly SolidColorBrush _organizerChipPressedBgBrush = new();
    private readonly SolidColorBrush _organizerChipDisabledBgBrush = new();
    private readonly SolidColorBrush _organizerChipDisabledBorderBrush = new();
    private readonly SolidColorBrush _organizerChipDisabledFgBrush = new();
    private readonly SolidColorBrush _organizerRestoreBgBrush = new();
    private readonly SolidColorBrush _organizerRestoreBorderBrush = new();
    private readonly SolidColorBrush _organizerInputBgBrush = new();
    private readonly SolidColorBrush _organizerPlaceholderFgBrush = new();

    private void InitializeTagOrganizer()
    {
        if (_organizerInitialized) return;
        _organizerInitialized = true;
        if (!_organizerKeyHooked)
        {
            _organizerKeyHooked = true;
            MainGrid.PreviewKeyDown += TagOrganizer_PreviewKeyDown;
        }
        if (!_organizerSelectionHooked)
        {
            _organizerSelectionHooked = true;
            WallpaperList.SelectionChanged += TagOrganizer_SelectionChanged;
        }
        if (!_organizerThemeHooked)
        {
            _organizerThemeHooked = true;
            ThemeService.Active.ThemeChanged += TagOrganizer_ThemeChanged;
        }
    }

    private void ReleaseTagOrganizer()
    {
        if (_organizerThemeHooked)
        {
            _organizerThemeHooked = false;
            ThemeService.Active.ThemeChanged -= TagOrganizer_ThemeChanged;
        }
        if (_organizerKeyHooked)
        {
            _organizerKeyHooked = false;
            MainGrid.PreviewKeyDown -= TagOrganizer_PreviewKeyDown;
        }
        if (_organizerSelectionHooked)
        {
            _organizerSelectionHooked = false;
            WallpaperList.SelectionChanged -= TagOrganizer_SelectionChanged;
        }
    }

    private void TagOrganizer_ThemeChanged(object? sender, EventArgs e)
    {
        if (_tagOrganizerCard is null || App.Current.IsExiting) return;
        if (DispatcherQueue is { HasThreadAccess: false } queue)
        {
            queue.TryEnqueue(() => TagOrganizer_ThemeChanged(sender, e));
            return;
        }
        ApplyTagOrganizerTheme();
        if (_tagOrganizer.IsActive)
            RefreshTagOrganizerStatusAndTriStates();
    }

    private void ApplyTagOrganizerTheme()
    {
        var theme = ThemeService.Active;
        bool light = theme.Mode == ElementTheme.Light;
        bool highContrast = theme.IsHighContrast;
        bool darkTranslucent = !light && !highContrast && theme.Translucent;

        var transparent = Color.FromArgb(0, 0, 0, 0);
        var textPrimary = ThemeService.Brush("TextPrimaryBrush").Color;
        var textSecondary = ThemeService.Brush("TextSecondaryBrush").Color;
        var surfaceColor = ThemeService.Brush("SurfaceBrush").Color;
        var borderColor = ThemeService.Brush("BorderBrush").Color;
        var glassInputBg = LookupGlassBrush("GlassInputBgBrush")?.Color ?? surfaceColor;
        var glassInputBorder = LookupGlassBrush("GlassInputBorderBrush")?.Color ?? borderColor;
        var glassTrackBg = LookupGlassBrush("GlassSegmentTrackBgBrush")?.Color ?? transparent;

        if (darkTranslucent)
        {
            int surface = Math.Clamp(theme.Current.Surface, 0, 100);
            byte cardAlpha = (byte)Math.Clamp((int)Math.Round(70 + surface * 1.46), 70, 216);
            byte chipAlpha = (byte)Math.Clamp((int)Math.Round(68 + surface * 1.44), 68, 212);
            byte chipDisabledAlpha = (byte)Math.Clamp((int)Math.Round(62 + surface * 1.38), 62, 200);
            byte actionAlpha = (byte)Math.Clamp((int)Math.Round(64 + surface * 1.40), 64, 206);
            byte restoreAlpha = (byte)Math.Clamp((int)Math.Round(58 + surface * 1.32), 58, 194);
            byte inputAlpha = (byte)Math.Clamp((int)Math.Round(72 + surface * 1.44), 72, 216);
            byte trackAlpha = (byte)Math.Clamp((int)Math.Round(66 + surface * 1.36), 66, 204);

            _organizerCardBgBrush.Color = Color.FromArgb(cardAlpha, 0x08, 0x0D, 0x16);
            _organizerCardBorderBrush.Color = Color.FromArgb(0x54, 0xFF, 0xFF, 0xFF);
            _organizerSegmentTrackBgBrush.Color = Color.FromArgb(trackAlpha, 0x08, 0x0D, 0x16);

            _organizerDimIdleBgBrush.Color = Color.FromArgb(0x28, 0x08, 0x0D, 0x16);
            _organizerDimIdleBorderBrush.Color = Color.FromArgb(0x30, 0xFF, 0xFF, 0xFF);
            _organizerDimActiveBgBrush.Color = Color.FromArgb(0x3E, 0x08, 0x0D, 0x16);
            _organizerDimActiveBorderBrush.Color = Color.FromArgb(0x52, 0xFF, 0xFF, 0xFF);
            _organizerDimIdleFgBrush.Color = Color.FromArgb(0xF2, 0xEA, 0xF2, 0xFE);

            _organizerPrimaryFgBrush.Color = Color.FromArgb(0xFF, 0xF8, 0xFB, 0xFF);
            _organizerStatusFgBrush.Color = Color.FromArgb(0xF2, 0xEA, 0xF2, 0xFE);
            _organizerActionBgBrush.Color = Color.FromArgb(actionAlpha, 0x08, 0x0D, 0x16);
            _organizerActionBorderBrush.Color = Color.FromArgb(0x52, 0xFF, 0xFF, 0xFF);

            _organizerChipBgBrush.Color = Color.FromArgb(chipAlpha, 0x08, 0x0D, 0x16);
            _organizerChipBorderBrush.Color = Color.FromArgb(0x56, 0xFF, 0xFF, 0xFF);
            _organizerChipHoverBgBrush.Color = Color.FromArgb((byte)Math.Min(232, chipAlpha + 26), 0x0E, 0x17, 0x26);
            _organizerChipHoverBorderBrush.Color = Color.FromArgb(0x78, 0xFF, 0xFF, 0xFF);
            _organizerChipPressedBgBrush.Color = Color.FromArgb((byte)Math.Min(240, chipAlpha + 42), 0x06, 0x0B, 0x14);
            _organizerChipDisabledBgBrush.Color = Color.FromArgb(chipDisabledAlpha, 0x08, 0x0D, 0x16);
            _organizerChipDisabledBorderBrush.Color = Color.FromArgb(0x4E, 0xFF, 0xFF, 0xFF);
            _organizerChipDisabledFgBrush.Color = Color.FromArgb(0xE6, 0xF0, 0xF6, 0xFF);

            _organizerRestoreBgBrush.Color = Color.FromArgb(restoreAlpha, 0x08, 0x0D, 0x16);
            _organizerRestoreBorderBrush.Color = Color.FromArgb(0x4E, 0xFF, 0xFF, 0xFF);
            _organizerInputBgBrush.Color = Color.FromArgb(inputAlpha, 0x08, 0x0D, 0x16);
            _organizerPlaceholderFgBrush.Color = Color.FromArgb(0xD8, 0xDC, 0xE7, 0xF6);
        }
        else if (highContrast)
        {
            var winBg = ThemeService.Brush("BackgroundBrush").Color;
            _organizerCardBgBrush.Color = winBg;
            _organizerCardBorderBrush.Color = textPrimary;
            _organizerSegmentTrackBgBrush.Color = winBg;

            _organizerDimIdleBgBrush.Color = transparent;
            _organizerDimIdleBorderBrush.Color = transparent;
            _organizerDimActiveBgBrush.Color = transparent;
            _organizerDimActiveBorderBrush.Color = textPrimary;
            _organizerDimIdleFgBrush.Color = textPrimary;

            _organizerPrimaryFgBrush.Color = textPrimary;
            _organizerStatusFgBrush.Color = textPrimary;
            _organizerActionBgBrush.Color = winBg;
            _organizerActionBorderBrush.Color = textPrimary;

            _organizerChipBgBrush.Color = winBg;
            _organizerChipBorderBrush.Color = textPrimary;
            _organizerChipHoverBgBrush.Color = surfaceColor;
            _organizerChipHoverBorderBrush.Color = textPrimary;
            _organizerChipPressedBgBrush.Color = surfaceColor;
            _organizerChipDisabledBgBrush.Color = winBg;
            _organizerChipDisabledBorderBrush.Color = textSecondary;
            _organizerChipDisabledFgBrush.Color = textSecondary;

            _organizerRestoreBgBrush.Color = winBg;
            _organizerRestoreBorderBrush.Color = textPrimary;
            _organizerInputBgBrush.Color = winBg;
            _organizerPlaceholderFgBrush.Color = textSecondary;
        }
        else
        {
            // Light mode and Dark Solid mode: preserve native calm chrome.
            _organizerCardBgBrush.Color = glassInputBg;
            _organizerCardBorderBrush.Color = glassInputBorder;
            _organizerSegmentTrackBgBrush.Color = glassTrackBg;

            _organizerDimIdleBgBrush.Color = transparent;
            _organizerDimIdleBorderBrush.Color = transparent;
            _organizerDimActiveBgBrush.Color = transparent;
            _organizerDimActiveBorderBrush.Color = transparent;
            _organizerDimIdleFgBrush.Color = textSecondary;

            _organizerPrimaryFgBrush.Color = textPrimary;
            _organizerStatusFgBrush.Color = textSecondary;
            _organizerActionBgBrush.Color = transparent;
            _organizerActionBorderBrush.Color = transparent;

            _organizerChipBgBrush.Color = surfaceColor;
            _organizerChipBorderBrush.Color = borderColor;
            _organizerChipHoverBgBrush.Color = LookupGlassBrush("GlassToolbarHoverBgBrush")?.Color ?? surfaceColor;
            _organizerChipHoverBorderBrush.Color = glassInputBorder;
            _organizerChipPressedBgBrush.Color = LookupGlassBrush("GlassToolbarPressedBgBrush")?.Color ?? surfaceColor;
            _organizerChipDisabledBgBrush.Color = surfaceColor;
            _organizerChipDisabledBorderBrush.Color = borderColor;
            _organizerChipDisabledFgBrush.Color = textSecondary;

            _organizerRestoreBgBrush.Color = surfaceColor;
            _organizerRestoreBorderBrush.Color = borderColor;
            _organizerInputBgBrush.Color = glassInputBg;
            _organizerPlaceholderFgBrush.Color = textSecondary;
        }

        SyncOrganizerDimensionVisuals();
    }

    private void SyncOrganizerDimensionVisuals()
    {
        foreach (var (dim, (btn, label, underline)) in _organizerDimButtons)
        {
            bool active = dim == _tagOrganizer.Dimension;
            label.FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
            label.Foreground = active ? _organizerPrimaryFgBrush : _organizerDimIdleFgBrush;
            btn.Background = active ? _organizerDimActiveBgBrush : _organizerDimIdleBgBrush;
            btn.BorderBrush = active ? _organizerDimActiveBorderBrush : _organizerDimIdleBorderBrush;
            underline.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
            AutomationProperties.SetName(btn, TagOrganizerTaxonomy.DimensionLabel(dim));
        }
    }

    private void TagOrganizerToggle_Click(object sender, RoutedEventArgs e)
    {
        CloseNavigation();
        if (_tagOrganizer.IsActive)
            ExitTagOrganizer(refreshIfPending: true);
        else
            EnterTagOrganizer(carriedEntries: null);
    }

    private void EnterTagOrganizerWithCurrentSelection()
    {
        var carried = SelectedGalleryEntries();
        EnterTagOrganizer(carried);
    }

    private void EnterTagOrganizer(WallpaperGalleryEntry[]? carriedEntries)
    {
        if (ViewModel.IsLoading)
        {
            TagOrganizerToggle.IsChecked = false;
            return;
        }
        if (WallpaperSetsToggle.IsChecked == true) SetWallpaperSetsOpen(false);
        if (ViewModel.GeneralSceneryOnly) SetGeneralSceneryOnly(false);
        if (_showingPendingReviews) SetPendingReviewsVisible(false);

        if (_isBatchMode)
            SetBatchMode(false);

        _tagOrganizer.Enter(initialMode: TagOrganizerMode.MultiSelect);
        TagOrganizerToggle.IsChecked = true;
        BatchOperationsButton.IsChecked = false;
        HideBatchToolbar();
        EnsureTagOrganizerBar();
        TagOrganizerContainer.Visibility = Visibility.Visible;
        UpdateCoverTimer();
        ApplyOrganizerListInteractionMode();

        if (carriedEntries is { Length: > 0 })
        {
            _restoringOrganizerSelection = true;
            try
            {
                var folders = carriedEntries.Select(e => e.Folder?.Key).OfType<FacetKey>().ToHashSet();
                var walls = carriedEntries.Where(e => e.Folder is null).Select(e => e.Wallpaper).ToHashSet();
                foreach (var item in WallpaperList.Items.OfType<WallpaperGalleryEntry>())
                {
                    if (item.Folder is { } f ? folders.Contains(f.Key) : walls.Contains(item.Wallpaper))
                        WallpaperList.SelectedItems.Add(item);
                }
            }
            finally { _restoringOrganizerSelection = false; }
        }

        _organizerEnumQuery = "";
        UpdateTagOrganizerLayout(Workspace.ActualWidth > 0 ? Workspace.ActualWidth : CategoryBar.ActualWidth);
        RefreshTagOrganizerBar();
        RefreshRealizedOrganizerCards();
        UpdateHeading();
    }

    private void ClearOrganizerTransientRefs()
    {
        _organizerEnumQuery = "";
        _organizerPendingCreateLabel = null;
        _organizerPendingCreateRawName = null;
        _organizerEnumSearchBox = null;
        _organizerSuggestBox = null;
        _organizerLeadingInputHost?.Children.Clear();
        _organizerChipsHost?.Children.Clear();
        _organizerChipSlots.Clear();
        _organizerChipWidths = [];
        _organizerQuickValues.Clear();
        _organizerAllCandidates.Clear();
    }

    private void ClearWallpaperListSelectionSafely()
    {
        if (WallpaperList is not { IsLoaded: true } list) return;
        try
        {
            if (list.SelectedItems is { Count: > 0 } selected)
                selected.Clear();
        }
        catch (System.Runtime.InteropServices.COMException ex)
        {
            System.Diagnostics.Debug.WriteLine($"WallpaperList selection clear skipped: 0x{ex.HResult:X8} {ex.Message}");
        }
    }

    private void ExitTagOrganizer(bool refreshIfPending = true)
    {
        if (!_tagOrganizer.IsActive) return;
        bool hadPending = _tagOrganizer.PendingRemovalCount > 0;
        _tagOrganizer.Exit();
        TagOrganizerToggle.IsChecked = false;
        TagOrganizerContainer.Visibility = Visibility.Collapsed;
        ClearOrganizerTransientRefs();

        _restoringOrganizerSelection = true;
        try
        {
            ClearWallpaperListSelectionSafely();
            WallpaperList.SelectionMode = ListViewSelectionMode.None;
            WallpaperList.IsItemClickEnabled = true;
            WallpaperList.CanDragItems = true;
        }
        finally { _restoringOrganizerSelection = false; }

        SyncRealizedSelectionState();
        RefreshRealizedOrganizerCards();
        UpdateCoverTimer();
        UpdateHeading();
        if (refreshIfPending && hadPending)
        {
            ViewModel.FilterWallpapers(forceNotify: true);
            UpdateUI(resetScroll: false);
        }
        if (MemoryTrimHelper.ActiveHeavyWindowCount == 0)
            MemoryTrimHelper.ScheduleTrim(compactLoh: false, debounceMs: 2500, gentle: true);
    }

    private void HandleTagOrganizerEscape()
    {
        bool hadPending = _tagOrganizer.PendingRemovalCount > 0;
        var action = _tagOrganizer.HandleEscape();
        if (action == TagOrganizerEscapeAction.ExitBrushToMultiSelect)
        {
            ApplyOrganizerListInteractionMode();
            RefreshTagOrganizerBar();
            RefreshRealizedOrganizerCards();
            UiSoundService.Shared.Play(UiSoundCue.SoftBack);
        }
        else if (action == TagOrganizerEscapeAction.ExitOrganizer)
        {
            // Exit() was already called inside HandleEscape(); finish teardown cleanly.
            TagOrganizerToggle.IsChecked = false;
            TagOrganizerContainer.Visibility = Visibility.Collapsed;
            ClearOrganizerTransientRefs();
            ClearWallpaperListSelectionSafely();
            WallpaperList.SelectionMode = ListViewSelectionMode.None;
            WallpaperList.IsItemClickEnabled = true;
            WallpaperList.CanDragItems = true;
            SyncRealizedSelectionState();
            RefreshRealizedOrganizerCards();
            UpdateCoverTimer();
            UpdateHeading();
            if (hadPending)
            {
                ViewModel.FilterWallpapers(forceNotify: true);
                UpdateUI(resetScroll: false);
            }
            WallpaperList.Focus(FocusState.Programmatic);
            if (MemoryTrimHelper.ActiveHeavyWindowCount == 0)
                MemoryTrimHelper.ScheduleTrim(compactLoh: false, debounceMs: 2500, gentle: true);
        }
    }

    private void ApplyOrganizerListInteractionMode()
    {
        if (_tagOrganizer.Mode == TagOrganizerMode.MultiSelect)
        {
            WallpaperList.SelectionMode = ListViewSelectionMode.Multiple;
            WallpaperList.IsItemClickEnabled = false;
            WallpaperList.CanDragItems = false;
        }
        else
        {
            _restoringOrganizerSelection = true;
            try
            {
                ClearWallpaperListSelectionSafely();
                WallpaperList.SelectionMode = ListViewSelectionMode.None;
                WallpaperList.IsItemClickEnabled = true;
                WallpaperList.CanDragItems = false;
            }
            finally { _restoringOrganizerSelection = false; }
            SyncRealizedSelectionState();
        }
    }

    private void TagOrganizer_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_tagOrganizer.IsActive || _restoringOrganizerSelection) return;
        SyncRealizedSelectionState();
        RefreshTagOrganizerStatusAndTriStates();
    }

    private void TagOrganizer_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (!_tagOrganizer.IsActive || !NoModalPopup() || _organizerOperationRunning) return;
        if (IsTypingInOrganizerTextInput()) return;

        bool ctrl = (InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control) & CoreVirtualKeyStates.Down) != 0;
        bool alt = (InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Menu) & CoreVirtualKeyStates.Down) != 0;
        bool shift = (InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift) & CoreVirtualKeyStates.Down) != 0;
        if (ctrl || alt || shift) return;

        int rawKey = (int)e.Key;
        if (rawKey == 219) // '['
        {
            SetTagOrganizerDimension(_tagOrganizer.CycleDimension(-1));
            e.Handled = true;
            return;
        }
        if (rawKey == 221) // ']'
        {
            SetTagOrganizerDimension(_tagOrganizer.CycleDimension(1));
            e.Handled = true;
            return;
        }

        int digit = rawKey switch
        {
            >= (int)VirtualKey.Number1 and <= (int)VirtualKey.Number9 => rawKey - (int)VirtualKey.Number1 + 1,
            >= (int)VirtualKey.NumberPad1 and <= (int)VirtualKey.NumberPad9 => rawKey - (int)VirtualKey.NumberPad1 + 1,
            _ => 0
        };
        if (digit == 0) return;

        var targetValue = TagOrganizerState.ResolveShortcutValue(digit, _organizerQuickValues);
        if (targetValue is null) return;
        e.Handled = true;
        if (_tagOrganizer.Mode == TagOrganizerMode.Brush)
        {
            _tagOrganizer.ActiveBrushTarget = targetValue;
            RefreshTagOrganizerBar();
            RefreshRealizedOrganizerCards();
        }
        else
        {
            _ = ApplyOrganizerValueToSelectionAsync(targetValue);
        }
    }

    private bool IsTypingInOrganizerTextInput()
    {
        if (XamlRoot is not { } root) return false;
        if (FocusManager.GetFocusedElement(root) is not DependencyObject focused) return false;
        return FindParentOfType<TextBox>(focused) is not null
            || FindParentOfType<AutoSuggestBox>(focused) is not null
            || FindParentOfType<PasswordBox>(focused) is not null
            || FindParentOfType<RichEditBox>(focused) is not null;
    }

    private void SetTagOrganizerDimension(TagOrganizerDimension dimension)
    {
        if (_tagOrganizer.Dimension == dimension) return;
        // Switching dimension deliberately preserves pending-removal placeholders (no grid jump).
        _tagOrganizer.SetDimension(dimension);
        _organizerEnumQuery = "";
        RefreshTagOrganizerBar();
        RefreshRealizedOrganizerCards();
    }

    private void EnsureTagOrganizerBar()
    {
        if (_tagOrganizerCard is not null)
        {
            ApplyTagOrganizerTheme();
            return;
        }

        ApplyTagOrganizerTheme();

        // Row 1 (36 DIP): 6 text dimensions (or dropdown <720) + mode toggle + status + undo + refresh + Done.
        var row1 = new Grid { Height = 36, ColumnSpacing = 8 };
        row1.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row1.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var leftHost = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        _organizerDimensionStrip = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        foreach (var dim in TagOrganizerTaxonomy.AllDimensions)
        {
            var captured = dim;
            var label = new TextBlock
            {
                Text = TagOrganizerTaxonomy.DimensionLabel(dim),
                FontSize = 13,
                VerticalAlignment = VerticalAlignment.Center
            };
            var underline = new Border
            {
                Height = 2,
                CornerRadius = new CornerRadius(1),
                Margin = new Thickness(0, 2, 0, 0),
                Background = ThemeService.Brush("PrimaryBrush"),
                Visibility = Visibility.Collapsed
            };
            var stack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            stack.Children.Add(label);
            stack.Children.Add(underline);
            var btn = new Button
            {
                Content = stack,
                Background = _organizerDimIdleBgBrush,
                BorderBrush = _organizerDimIdleBorderBrush,
                BorderThickness = new Thickness(1),
                Padding = new Thickness(8, 3, 8, 2),
                CornerRadius = new CornerRadius(6),
                MinHeight = 30
            };
            btn.Resources["ButtonBackgroundPointerOver"] = _organizerChipHoverBgBrush;
            btn.Resources["ButtonBorderBrushPointerOver"] = _organizerChipHoverBorderBrush;
            btn.Resources["ButtonBackgroundPressed"] = _organizerChipPressedBgBrush;
            btn.Resources["ButtonBorderBrushPressed"] = _organizerChipHoverBorderBrush;
            btn.Click += (_, _) => SetTagOrganizerDimension(captured);
            _organizerDimButtons[dim] = (btn, label, underline);
            _organizerDimensionStrip.Children.Add(btn);
        }

        _organizerDimensionDropdownLabel = new TextBlock { FontSize = 13, Foreground = _organizerPrimaryFgBrush, VerticalAlignment = VerticalAlignment.Center };
        var dropdownContent = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        dropdownContent.Children.Add(_organizerDimensionDropdownLabel);
        dropdownContent.Children.Add(new FontIcon { Glyph = "\uE70D", FontSize = 10, Foreground = _organizerPrimaryFgBrush, VerticalAlignment = VerticalAlignment.Center });
        _organizerDimensionDropdown = new Button
        {
            Content = dropdownContent,
            Height = 28,
            Padding = new Thickness(10, 0, 8, 0),
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            BorderBrush = _organizerChipBorderBrush,
            Background = _organizerChipBgBrush,
            Foreground = _organizerPrimaryFgBrush,
            Visibility = Visibility.Collapsed
        };
        ApplyOrganizerGlassButtonResources(_organizerDimensionDropdown);
        _organizerDimensionDropdown.Click += OrganizerDimensionDropdown_Click;

        leftHost.Children.Add(_organizerDimensionStrip);
        leftHost.Children.Add(_organizerDimensionDropdown);
        row1.Children.Add(leftHost);

        var rightHost = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        _organizerSegmentHost = new Border
        {
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            BorderBrush = _organizerChipBorderBrush,
            Background = _organizerSegmentTrackBgBrush,
            Padding = new Thickness(2),
            Height = 30,
            VerticalAlignment = VerticalAlignment.Center
        };
        var segmentStack = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 1 };
        _organizerMultiToggle = CreateSegmentToggle(UiText.Get("多选赋标"), () => SwitchOrganizerMode(TagOrganizerMode.MultiSelect));
        _organizerBrushToggle = CreateSegmentToggle(UiText.Get("画笔"), () => SwitchOrganizerMode(TagOrganizerMode.Brush));
        segmentStack.Children.Add(_organizerMultiToggle);
        segmentStack.Children.Add(_organizerBrushToggle);
        _organizerSegmentHost.Child = segmentStack;

        _organizerStatusText = new TextBlock
        {
            FontSize = 12,
            Foreground = _organizerStatusFgBrush,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(2, 0, 2, 0),
            MaxWidth = 160,
            TextTrimming = TextTrimming.CharacterEllipsis
        };

        _organizerUndoButton = new Button
        {
            Content = new FontIcon { Glyph = "\uE7A7", FontSize = 14 },
            Width = 28,
            Height = 28,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(6),
            Background = _organizerActionBgBrush,
            BorderBrush = _organizerActionBorderBrush,
            BorderThickness = new Thickness(1),
            Foreground = _organizerPrimaryFgBrush,
            VerticalAlignment = VerticalAlignment.Center
        };
        ApplyOrganizerGlassButtonResources(_organizerUndoButton);
        ToolTipService.SetToolTip(_organizerUndoButton, UiText.Get("撤销（Ctrl+Z）"));
        AutomationProperties.SetName(_organizerUndoButton, UiText.Get("撤销（Ctrl+Z）"));
        _organizerUndoButton.Click += (_, _) => PerformUndo();

        _organizerRefreshLink = new HyperlinkButton
        {
            Padding = new Thickness(4, 0, 4, 0),
            MinHeight = 26,
            MinWidth = 0,
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed
        };
        _organizerRefreshLink.Click += (_, _) =>
        {
            _tagOrganizer.ClearPendingRemovals();
            ViewModel.FilterWallpapers(forceNotify: true);
            UpdateUI(resetScroll: false);
            RefreshTagOrganizerBar();
        };

        _organizerDoneButton = new Button
        {
            Content = UiText.Get("完成"),
            Height = 28,
            Padding = new Thickness(10, 0, 10, 0),
            CornerRadius = new CornerRadius(6),
            VerticalAlignment = VerticalAlignment.Center
        };
        if (Application.Current.Resources.TryGetValue("GlassGhostButtonStyle", out object? doneGhost) && doneGhost is Style doneStyle)
            _organizerDoneButton.Style = doneStyle;
        _organizerDoneButton.Background = _organizerActionBgBrush;
        _organizerDoneButton.BorderBrush = _organizerActionBorderBrush;
        _organizerDoneButton.Foreground = _organizerPrimaryFgBrush;
        ToolTipService.SetToolTip(_organizerDoneButton, UiText.Get("完成并退出标签整理（Esc）"));
        _organizerDoneButton.Click += (_, _) => ExitTagOrganizer(refreshIfPending: true);

        rightHost.Children.Add(_organizerSegmentHost);
        rightHost.Children.Add(_organizerStatusText);
        rightHost.Children.Add(_organizerUndoButton);
        rightHost.Children.Add(_organizerRefreshLink);
        rightHost.Children.Add(_organizerDoneButton);
        Grid.SetColumn(rightHost, 1);
        row1.Children.Add(rightHost);

        // Row 2 (36 DIP): Target quick values (1-9 shortcuts mapped left to right across full uncollapsed order).
        _organizerValueRow = new Grid { Height = 36, ColumnSpacing = 6 };
        _organizerValueRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _organizerValueRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _organizerValueRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        _organizerLeadingInputHost = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        _organizerChipsHost = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        _organizerMoreButton = new Button
        {
            Height = 28,
            Padding = new Thickness(8, 0, 6, 0),
            CornerRadius = new CornerRadius(6),
            VerticalAlignment = VerticalAlignment.Center,
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 4,
                Children =
                {
                    new TextBlock { Text = UiText.Get("更多"), FontSize = 12, VerticalAlignment = VerticalAlignment.Center },
                    new FontIcon { Glyph = "\uE70D", FontSize = 10, VerticalAlignment = VerticalAlignment.Center }
                }
            }
        };
        if (Application.Current.Resources.TryGetValue("GlassGhostButtonStyle", out object? moreGhost) && moreGhost is Style moreStyle)
            _organizerMoreButton.Style = moreStyle;
        _organizerMoreButton.Background = _organizerActionBgBrush;
        _organizerMoreButton.BorderBrush = _organizerActionBorderBrush;
        _organizerMoreButton.Foreground = _organizerPrimaryFgBrush;
        _organizerMoreButton.Click += OrganizerMoreButton_Click;

        Grid.SetColumn(_organizerChipsHost, 1);
        Grid.SetColumn(_organizerMoreButton, 2);
        _organizerValueRow.Children.Add(_organizerLeadingInputHost);
        _organizerValueRow.Children.Add(_organizerChipsHost);
        _organizerValueRow.Children.Add(_organizerMoreButton);

        var content = new StackPanel { Spacing = 6 };
        content.Children.Add(row1);
        content.Children.Add(_organizerValueRow);

        _tagOrganizerCard = new Border
        {
            Margin = new Thickness(16, 0, 16, 8),
            Padding = new Thickness(12, 8, 12, 8),
            CornerRadius = new CornerRadius(10),
            BorderThickness = new Thickness(1),
            Background = _organizerCardBgBrush,
            BorderBrush = _organizerCardBorderBrush,
            Child = content
        };

        TagOrganizerContainer.Children.Clear();
        TagOrganizerContainer.Children.Add(_tagOrganizerCard);
    }

    private void ApplyOrganizerGlassButtonResources(Button btn)
    {
        btn.Resources["ButtonBackgroundPointerOver"] = _organizerChipHoverBgBrush;
        btn.Resources["ButtonBorderBrushPointerOver"] = _organizerChipHoverBorderBrush;
        btn.Resources["ButtonForegroundPointerOver"] = _organizerPrimaryFgBrush;
        btn.Resources["ButtonBackgroundPressed"] = _organizerChipPressedBgBrush;
        btn.Resources["ButtonBorderBrushPressed"] = _organizerChipHoverBorderBrush;
        btn.Resources["ButtonForegroundPressed"] = _organizerPrimaryFgBrush;
        btn.Resources["ButtonBackgroundDisabled"] = _organizerChipDisabledBgBrush;
        btn.Resources["ButtonBorderBrushDisabled"] = _organizerChipDisabledBorderBrush;
        btn.Resources["ButtonForegroundDisabled"] = _organizerChipDisabledFgBrush;
    }

    private static ToggleButton CreateSegmentToggle(string text, Action onClick)
    {
        var btn = new ToggleButton
        {
            Content = text,
            FontSize = 12,
            Height = 24,
            MinWidth = 0,
            Padding = new Thickness(8, 0, 8, 0),
            CornerRadius = new CornerRadius(6),
            VerticalAlignment = VerticalAlignment.Center
        };
        if (Application.Current.Resources.TryGetValue("GlassSegmentItemStyle", out object? segObj) && segObj is Style segStyle)
            btn.Style = segStyle;
        btn.Click += (_, _) => onClick();
        return btn;
    }

    private void SwitchOrganizerMode(TagOrganizerMode mode)
    {
        if (_tagOrganizer.Mode == mode)
        {
            SyncOrganizerModeToggles();
            return;
        }
        _tagOrganizer.SetMode(mode);
        ApplyOrganizerListInteractionMode();
        RefreshTagOrganizerBar();
        RefreshRealizedOrganizerCards();
    }

    private void SyncOrganizerModeToggles()
    {
        if (_organizerMultiToggle is not null) _organizerMultiToggle.IsChecked = _tagOrganizer.Mode == TagOrganizerMode.MultiSelect;
        if (_organizerBrushToggle is not null) _organizerBrushToggle.IsChecked = _tagOrganizer.Mode == TagOrganizerMode.Brush;
    }

    private void OrganizerDimensionDropdown_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement anchor) return;
        var menu = UiFlyouts.CreateMenu(FlyoutPlacementMode.BottomEdgeAlignedLeft);
        foreach (var dim in TagOrganizerTaxonomy.AllDimensions)
        {
            var captured = dim;
            var item = new RadioMenuFlyoutItem
            {
                Text = TagOrganizerTaxonomy.DimensionLabel(dim),
                GroupName = "OrganizerDimension",
                IsChecked = _tagOrganizer.Dimension == dim
            };
            item.Click += (_, _) => SetTagOrganizerDimension(captured);
            menu.Items.Add(item);
        }
        menu.ShowAt(anchor);
    }

    private void RefreshTagOrganizerBar()
    {
        if (!_tagOrganizer.IsActive || _tagOrganizerCard is null) return;
        ApplyTagOrganizerTheme();
        SyncOrganizerModeToggles();

        if (_organizerDimensionDropdownLabel is not null)
            _organizerDimensionDropdownLabel.Text = UiText.Format($"维度：{TagOrganizerTaxonomy.DimensionLabel(_tagOrganizer.Dimension)}");

        if (_organizerUndoButton is not null)
        {
            bool canUndo = !ViewModel.IsLoading && ViewModel.UndoManager.CanUndo;
            _organizerUndoButton.IsEnabled = canUndo;
            string tip = canUndo && ViewModel.UndoManager.PeekDescription is { Length: > 0 } desc
                ? UiText.Format($"撤销：{desc}（Ctrl+Z）")
                : UiText.Get("撤销（Ctrl+Z）");
            ToolTipService.SetToolTip(_organizerUndoButton, tip);
        }

        if (_organizerRefreshLink is not null)
        {
            int pending = _tagOrganizer.PendingRemovalCount;
            _organizerRefreshLink.Visibility = pending > 0 ? Visibility.Visible : Visibility.Collapsed;
            if (pending > 0)
                _organizerRefreshLink.Content = TagOrganizerState.FormatRefreshLinkText(pending);
        }

        RebuildOrganizerValueRow();
        RefreshTagOrganizerStatusAndTriStates();
        UpdateTagOrganizerLayout(_lastTagOrganizerWidth > 0 ? _lastTagOrganizerWidth : Workspace.ActualWidth);
    }

    private WallpaperInfo[] CurrentOrganizerViewScope() =>
        WallpaperList.Items.OfType<WallpaperGalleryEntry>()
            .Select(e => e.Wallpaper)
            .OfType<WallpaperInfo>()
            .DistinctBy(w => w.ProjectJsonPath ?? w.WorkshopId ?? w.Title, StringComparer.OrdinalIgnoreCase)
            .ToArray();
}
