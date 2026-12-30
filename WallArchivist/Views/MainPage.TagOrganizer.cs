using Microsoft.UI.Input;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using WallArchivist.Classification;
using WallArchivist.Controls;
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
    private Grid? _organizerCardHost;
    private SegmentedIconStrip? _organizerModeStrip;
    private StackPanel? _organizerDimensionStrip;
    private Button? _organizerDimensionDropdown;
    private TextBlock? _organizerDimensionDropdownLabel;
    private readonly Dictionary<TagOrganizerDimension, (Button Button, TextBlock Label, Border Underline)> _organizerDimButtons = new();
    private readonly List<TextBlock> _organizerShadowTargets = [];
    private TextBlock? _organizerStatusText;
    private Button? _organizerUndoButton;
    private HyperlinkButton? _organizerRefreshLink;
    private Button? _organizerDoneButton;
    private Grid? _organizerValueRow;
    private StackPanel? _organizerLeadingInputHost;
    private StackPanel? _organizerChipsHost;
    private Button? _organizerMoreButton;
    private TextBox? _organizerEnumSearchBox;
    private Button? _organizerObjectScanButton;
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

    // Unified Studio V2 glass brush set + live-glass panel/rim/shadow (zero forced dark alpha floor).
    private readonly GlassControlBrushes _organizerBrushes = new();
    private readonly SolidColorBrush _organizerCardBgBrush = new();
    private LinearGradientBrush? _organizerCardRimBrush;
    private SecondaryGlassSurfacePalette _organizerPalette;
    private TextShadowHelper? _organizerTextShadow;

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
        _organizerTextShadow?.Dispose();
        _organizerTextShadow = null;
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
        bool highContrast = theme.IsHighContrast;
        var sig = WindowMaterialHelper.CaptureSecondaryThemeSignature(theme);
        var organizerSig = sig with
        {
            Material = sig.Material with
            {
                Translucent = !highContrast && theme.Translucent,
                LiveGlassAttached = theme.Glass.Attached
            }
        };
        var palette = SecondaryGlassSurfacePalette.Compute(organizerSig);
        _organizerPalette = palette;

        var hcBg = ThemeService.Brush("BackgroundBrush").Color;
        var hcFg = ThemeService.Brush("TextPrimaryBrush").Color;
        var hcAccent = ThemeService.Brush("PrimaryBrush").Color;

        _organizerBrushes.Update(
            palette,
            ResolveControlAccentColor(theme),
            highContrast,
            hcBg,
            hcFg,
            hcAccent);

        WindowMaterialHelper.SetBrushColor(_organizerCardBgBrush, highContrast ? hcBg : WindowMaterialHelper.ToWinUiColor(palette.Panel));
        if (_tagOrganizerCard is not null)
        {
            _tagOrganizerCard.BorderBrush = WindowMaterialHelper.UpdateGlassRimBrush(
                ref _organizerCardRimBrush,
                palette.IsTranslucent && !highContrast,
                palette.IsLight,
                _organizerBrushes.Border);
        }

        SyncOrganizerDimensionVisuals();
        RefreshTagOrganizerTextShadows(theme);
    }

    private void RefreshTagOrganizerTextShadows(ThemeService? theme = null)
    {
        if (!_tagOrganizer.IsActive || _organizerCardHost is null || XamlRoot is null || _organizerShadowTargets.Count == 0)
        {
            _organizerTextShadow?.Clear();
            return;
        }
        theme ??= ThemeService.Active;
        var decision = WindowMaterialHelper.ComputeSecondaryReadability(theme, _organizerPalette);
        WindowMaterialHelper.ApplyReadabilityTextShadows(
            ref _organizerTextShadow,
            _organizerCardHost,
            "TagOrganizerTextShadowHost",
            decision,
            _organizerShadowTargets,
            insertIndex: 0);
    }

    private void SyncOrganizerDimensionVisuals()
    {
        foreach (var (dim, (btn, label, underline)) in _organizerDimButtons)
        {
            bool active = dim == _tagOrganizer.Dimension;
            label.FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
            label.Foreground = active ? _organizerBrushes.TextPrimary : _organizerBrushes.TextSecondary;
            btn.Background = active ? _organizerBrushes.CardOn : _organizerBrushes.Transparent;
            btn.BorderBrush = active ? _organizerBrushes.BorderOn : _organizerBrushes.Transparent;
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
        _organizerObjectScanButton = null;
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
        _organizerTextShadow?.Clear();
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
            _organizerTextShadow?.Clear();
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

        _organizerShadowTargets.Clear();

        // Row 1 (36 DIP): 7 text dimensions (or dropdown below breakpoint) + mode strip + status + undo + refresh + Done.
        var row1 = new Grid { MinHeight = 36, ColumnSpacing = 8 };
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
                LineHeight = 18,
                VerticalAlignment = VerticalAlignment.Center
            };
            _organizerShadowTargets.Add(label);
            var underline = new Border
            {
                Height = 2,
                CornerRadius = new CornerRadius(1),
                Margin = new Thickness(0, 2, 0, 0),
                Background = _organizerBrushes.Accent,
                Visibility = Visibility.Collapsed
            };
            var stack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            stack.Children.Add(label);
            stack.Children.Add(underline);
            var btn = new Button
            {
                Content = stack,
                Background = _organizerBrushes.Transparent,
                BorderBrush = _organizerBrushes.Transparent,
                BorderThickness = new Thickness(1),
                Padding = new Thickness(8, 3, 8, 2),
                CornerRadius = new CornerRadius(6),
                MinHeight = 32
            };
            btn.Resources["ButtonBackgroundPointerOver"] = _organizerBrushes.CardHover;
            btn.Resources["ButtonBorderBrushPointerOver"] = _organizerBrushes.BorderHover;
            btn.Resources["ButtonBackgroundPressed"] = _organizerBrushes.CardPressed;
            btn.Resources["ButtonBorderBrushPressed"] = _organizerBrushes.BorderHover;
            btn.Click += (_, _) => SetTagOrganizerDimension(captured);
            _organizerDimButtons[dim] = (btn, label, underline);
            _organizerDimensionStrip.Children.Add(btn);
        }

        _organizerDimensionDropdownLabel = new TextBlock
        {
            FontSize = 13,
            LineHeight = 18,
            Foreground = _organizerBrushes.TextPrimary,
            VerticalAlignment = VerticalAlignment.Center
        };
        _organizerShadowTargets.Add(_organizerDimensionDropdownLabel);
        var dropdownContent = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 };
        dropdownContent.Children.Add(_organizerDimensionDropdownLabel);
        dropdownContent.Children.Add(new FontIcon { Glyph = "\uE70D", FontSize = 11, Foreground = _organizerBrushes.TextPrimary, VerticalAlignment = VerticalAlignment.Center });
        _organizerDimensionDropdown = new Button
        {
            Content = dropdownContent,
            Height = 32,
            MinHeight = 32,
            Padding = new Thickness(10, 0, 8, 0),
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            BorderBrush = _organizerBrushes.Border,
            Background = _organizerBrushes.Card,
            Foreground = _organizerBrushes.TextPrimary,
            Visibility = Visibility.Collapsed
        };
        ApplyOrganizerGlassButtonResources(_organizerDimensionDropdown);
        _organizerDimensionDropdown.Click += OrganizerDimensionDropdown_Click;

        leftHost.Children.Add(_organizerDimensionStrip);
        leftHost.Children.Add(_organizerDimensionDropdown);
        row1.Children.Add(leftHost);

        var rightHost = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        _organizerModeStrip = new SegmentedIconStrip(
            [
                new(UiText.Get("多选赋标")),
                new(UiText.Get("画笔"))
            ],
            _tagOrganizer.Mode == TagOrganizerMode.Brush ? 1 : 0,
            _organizerBrushes,
            UiText.Get("标签整理"));
        _organizerModeStrip.MinWidth = 148;
        _organizerModeStrip.VerticalAlignment = VerticalAlignment.Center;
        _organizerModeStrip.SelectionChanged += index =>
            SwitchOrganizerMode(index == 1 ? TagOrganizerMode.Brush : TagOrganizerMode.MultiSelect);

        _organizerStatusText = new TextBlock
        {
            FontSize = 12,
            LineHeight = 17,
            Foreground = _organizerBrushes.TextSecondary,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(2, 0, 2, 0),
            MaxWidth = 160,
            TextTrimming = TextTrimming.CharacterEllipsis,
            IsTextSelectionEnabled = true
        };
        Typography.SetNumeralAlignment(_organizerStatusText, FontNumeralAlignment.Tabular);
        _organizerShadowTargets.Add(_organizerStatusText);

        _organizerUndoButton = new Button
        {
            Content = new FontIcon { Glyph = "\uE7A7", FontSize = 14 },
            Width = 32,
            Height = 32,
            MinHeight = 32,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(6),
            Background = _organizerBrushes.Card,
            BorderBrush = _organizerBrushes.Border,
            BorderThickness = new Thickness(1),
            Foreground = _organizerBrushes.TextPrimary,
            VerticalAlignment = VerticalAlignment.Center
        };
        ApplyOrganizerGlassButtonResources(_organizerUndoButton);
        ToolTipService.SetToolTip(_organizerUndoButton, UiText.Get("撤销（Ctrl+Z）"));
        AutomationProperties.SetName(_organizerUndoButton, UiText.Get("撤销（Ctrl+Z）"));
        _organizerUndoButton.Click += (_, _) => PerformUndo();

        _organizerRefreshLink = new HyperlinkButton
        {
            Padding = new Thickness(6, 0, 6, 0),
            MinHeight = 32,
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
            Height = 32,
            MinHeight = 32,
            Padding = new Thickness(12, 0, 12, 0),
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            Background = _organizerBrushes.Card,
            BorderBrush = _organizerBrushes.Border,
            Foreground = _organizerBrushes.TextPrimary,
            VerticalAlignment = VerticalAlignment.Center
        };
        ApplyOrganizerGlassButtonResources(_organizerDoneButton);
        ToolTipService.SetToolTip(_organizerDoneButton, UiText.Get("完成并退出标签整理（Esc）"));
        _organizerDoneButton.Click += (_, _) => ExitTagOrganizer(refreshIfPending: true);

        rightHost.Children.Add(_organizerModeStrip);
        rightHost.Children.Add(_organizerStatusText);
        rightHost.Children.Add(_organizerUndoButton);
        rightHost.Children.Add(_organizerRefreshLink);
        rightHost.Children.Add(_organizerDoneButton);
        Grid.SetColumn(rightHost, 1);
        row1.Children.Add(rightHost);

        // Row 2 (36 DIP): Target quick values (1-9 shortcuts mapped left to right across full uncollapsed order).
        _organizerValueRow = new Grid { MinHeight = 36, ColumnSpacing = 6 };
        _organizerValueRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _organizerValueRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _organizerValueRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        _organizerLeadingInputHost = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        _organizerChipsHost = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        _organizerMoreButton = new Button
        {
            Height = 32,
            MinHeight = 32,
            Padding = new Thickness(10, 0, 8, 0),
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            Background = _organizerBrushes.Card,
            BorderBrush = _organizerBrushes.Border,
            Foreground = _organizerBrushes.TextPrimary,
            VerticalAlignment = VerticalAlignment.Center,
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 4,
                Children =
                {
                    new TextBlock { Text = UiText.Get("更多"), FontSize = 12, VerticalAlignment = VerticalAlignment.Center },
                    new FontIcon { Glyph = "\uE70D", FontSize = 11, VerticalAlignment = VerticalAlignment.Center }
                }
            }
        };
        ApplyOrganizerGlassButtonResources(_organizerMoreButton);
        _organizerMoreButton.Click += OrganizerMoreButton_Click;

        Grid.SetColumn(_organizerChipsHost, 1);
        Grid.SetColumn(_organizerMoreButton, 2);
        _organizerValueRow.Children.Add(_organizerLeadingInputHost);
        _organizerValueRow.Children.Add(_organizerChipsHost);
        _organizerValueRow.Children.Add(_organizerMoreButton);

        var content = new StackPanel { Spacing = 6 };
        content.Children.Add(row1);
        content.Children.Add(_organizerValueRow);

        _organizerCardHost = new Grid();
        _organizerCardHost.Loaded += (_, _) =>
        {
            if (_tagOrganizer.IsActive)
                RefreshTagOrganizerTextShadows();
        };
        _organizerCardHost.Children.Add(content);

        _tagOrganizerCard = new Border
        {
            Margin = new Thickness(16, 0, 16, 8),
            Padding = new Thickness(12, 8, 12, 8),
            CornerRadius = new CornerRadius(10),
            BorderThickness = new Thickness(1),
            Background = _organizerCardBgBrush,
            BorderBrush = _organizerBrushes.Border,
            Child = _organizerCardHost
        };

        TagOrganizerContainer.Children.Clear();
        TagOrganizerContainer.Children.Add(_tagOrganizerCard);
        ApplyTagOrganizerTheme();
    }

    private void ApplyOrganizerGlassButtonResources(Button btn)
    {
        btn.Resources["ButtonBackgroundPointerOver"] = _organizerBrushes.CardHover;
        btn.Resources["ButtonBorderBrushPointerOver"] = _organizerBrushes.BorderHover;
        btn.Resources["ButtonForegroundPointerOver"] = _organizerBrushes.TextPrimary;
        btn.Resources["ButtonBackgroundPressed"] = _organizerBrushes.CardPressed;
        btn.Resources["ButtonBorderBrushPressed"] = _organizerBrushes.BorderHover;
        btn.Resources["ButtonForegroundPressed"] = _organizerBrushes.TextPrimary;
        btn.Resources["ButtonBackgroundDisabled"] = _organizerBrushes.Card;
        btn.Resources["ButtonBorderBrushDisabled"] = _organizerBrushes.Border;
        btn.Resources["ButtonForegroundDisabled"] = _organizerBrushes.TextSecondary;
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
        if (_organizerModeStrip is not null)
            _organizerModeStrip.SelectedIndex = _tagOrganizer.Mode == TagOrganizerMode.Brush ? 1 : 0;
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
