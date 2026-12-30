using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Input;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using WallArchivist.Classification;
using WallArchivist.Services;
using Windows.System;
using Windows.UI;
using Windows.UI.Core;

namespace WallArchivist.Views;

public sealed partial class MainPage
{
    private const ulong QuickLookMaxStreamBytes = 64UL * 1024 * 1024;
    private const ulong QuickLookMaxAnimatedGifBytes = 16UL * 1024 * 1024;

    private WeakReference<WallpaperGalleryEntry>? _hoveredGalleryEntry;
    private Grid? _quickLookOverlay;
    private Border? _quickLookCard;
    private Grid? _quickLookMediaStage;
    private Image? _quickLookImage;
    private ProgressRing? _quickLookSpinner;
    private TextBlock? _quickLookCounterText;
    private TextBlock? _quickLookTitleText;
    private TextBlock? _quickLookRatingText;
    private StackPanel? _quickLookMetaStack;
    private Button? _quickLookPrevBtn;
    private Button? _quickLookNextBtn;
    private Button? _quickLookFavBtn;
    private Button? _quickLookCopyShareBtn;
    private TextBlock? _quickLookCopyShareLabel;
    private FontIcon? _quickLookCopyShareIcon;
    private Button? _quickLookCopyTitleBtn;
    private Button? _quickLookCopyIdBtn;
    private Grid? _quickLookCopySubRow;
    private DispatcherTimer? _quickLookCopyFeedbackTimer;
    private Button[]? _quickLookMiniActionButtons;
    private FontIcon? _quickLookFavIcon;
    private Grid? _quickLookLayoutGrid;
    private Grid? _quickLookInfoInner;
    private Border? _quickLookInfoPane;
    private LinearGradientBrush? _quickLookRimBrush;
    private SolidColorBrush? _quickLookBackdropBrush;
    private SolidColorBrush? _quickLookCardBrush;
    private SolidColorBrush? _quickLookMediaBrush;
    private SolidColorBrush? _quickLookHairlineBrush;
    private TextShadowHelper? _quickLookTextShadow;
    private bool _quickLookThemeSubscribed;
    private bool _quickLookSizeSubscribed;
    private bool? _quickLookLayoutStacked;
    private CancellationTokenSource? _quickLookDecodeCts;
    private int _quickLookGeneration;
    private WallpaperInfo? _quickLookWallpaper;

    internal bool IsQuickLookOpen => _quickLookOverlay is not null;

    internal void TrackHoveredGalleryEntry(WallpaperGalleryEntry? entry, bool entered)
    {
        if (entered && entry is not null)
        {
            _hoveredGalleryEntry = new WeakReference<WallpaperGalleryEntry>(entry);
        }
        else if (!entered && entry is not null
            && _hoveredGalleryEntry is not null
            && _hoveredGalleryEntry.TryGetTarget(out var current)
            && ReferenceEquals(current, entry))
        {
            _hoveredGalleryEntry = null;
        }
    }

    private void InitializeQuickLookHooks()
    {
        MainGrid.PreviewKeyDown += MainGrid_QuickLookAndPastePreviewKeyDown;
    }

    private void ReleaseQuickLookHooks()
    {
        MainGrid.PreviewKeyDown -= MainGrid_QuickLookAndPastePreviewKeyDown;
        CloseQuickLookImmediate();
    }

    private void MainGrid_QuickLookAndPastePreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (!CanTouchUi) return;

        if (IsQuickLookOpen)
        {
            HandleQuickLookPreviewKeyDown(e);
            return;
        }

        bool ctrl = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(CoreVirtualKeyStates.Down);
        bool alt = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Menu).HasFlag(CoreVirtualKeyStates.Down);
        bool shift = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift).HasFlag(CoreVirtualKeyStates.Down);

        // F3: Global Ctrl+V image paste -> Screenshot Workshop Search
        if (ctrl && !alt && !shift && e.Key == VirtualKey.V)
        {
            TryHandleMainClipboardImagePaste(e);
            return;
        }

        // F1: Space -> Quick Look lightbox on hovered / focused / selected wallpaper
        if (e.Key != VirtualKey.Space || ctrl || alt || shift) return;
        if (!CanTriggerQuickLookFromSpace()) return;

        var target = ResolveQuickLookTargetWallpaper();
        if (target is null) return;

        e.Handled = true;
        OpenQuickLook(target);
    }

    private bool CanTriggerQuickLookFromSpace()
    {
        if (!NoModalPopup()
            || _mainTourController?.IsActive == true
            || WallpaperSetsToggle.IsChecked == true
            || ViewModel.IsLoading
            || _isBatchMode
            || _tagOrganizer.IsActive)
        {
            return false;
        }

        if (XamlRoot is { } root && FocusManager.GetFocusedElement(root) is DependencyObject focused)
        {
            if (IsInteractiveInputOrControl(focused))
                return false;
        }
        return true;
    }

    private bool IsInteractiveInputOrControl(DependencyObject element) =>
        element is TextBox or AutoSuggestBox or PasswordBox or RichEditBox or ButtonBase or ComboBox or ToggleSwitch or Slider
        || FindParentOfType<TextBox>(element) is not null
        || FindParentOfType<AutoSuggestBox>(element) is not null
        || FindParentOfType<ComboBox>(element) is not null
        || FindParentOfType<ButtonBase>(element) is not null;

    private bool IsTextInputControl(DependencyObject element) =>
        element is TextBox or AutoSuggestBox or PasswordBox or RichEditBox
        || FindParentOfType<TextBox>(element) is not null
        || FindParentOfType<AutoSuggestBox>(element) is not null;

    private WallpaperInfo? ResolveQuickLookTargetWallpaper()
    {
        // Priority 1: hovered gallery card
        if (_hoveredGalleryEntry is not null && _hoveredGalleryEntry.TryGetTarget(out var hovered))
        {
            if (hovered.Folder is not null) return null;
            if (hovered.Wallpaper is { } hoveredWp) return hoveredWp;
        }

        // Priority 2: keyboard-focused GridViewItem
        if (XamlRoot is { } root
            && FocusManager.GetFocusedElement(root) is DependencyObject focused
            && FindParentOfType<GridViewItem>(focused) is { Content: WallpaperGalleryEntry focusedEntry })
        {
            if (focusedEntry.Folder is not null) return null;
            if (focusedEntry.Wallpaper is { } focusedWp) return focusedWp;
        }

        // Priority 3: currently selected wallpaper if still visible in current WallpaperList
        if (ViewModel.SelectedWallpaper is { } selected
            && WallpaperList.Items.OfType<WallpaperGalleryEntry>().Any(e => e.Folder is null && ReferenceEquals(e.Wallpaper, selected)))
        {
            return selected;
        }

        return null;
    }

    private List<WallpaperGalleryEntry> CurrentQuickLookEntries()
    {
        var items = WallpaperList.Items;
        var list = new List<WallpaperGalleryEntry>(items.Count);
        for (int i = 0; i < items.Count; i++)
        {
            if (items[i] is WallpaperGalleryEntry entry && entry.Folder is null && entry.Wallpaper is not null)
                list.Add(entry);
        }
        return list;
    }

    internal void OpenQuickLook(WallpaperInfo wallpaper)
    {
        if (!CanTouchUi || wallpaper is null || !NoModalPopup()) return;
        DismissActiveTour();
        UiSoundService.Shared.Play(UiSoundCue.Tap);
        EnsureQuickLookOverlayCreated();
        BindQuickLookWallpaper(wallpaper);
        _quickLookOverlay!.Focus(FocusState.Programmatic);
    }

    internal bool CloseQuickLookIfOpen()
    {
        if (!IsQuickLookOpen) return false;
        CloseQuickLookImmediate();
        if (CanTouchUi) WallpaperList.Focus(FocusState.Programmatic);
        return true;
    }

    internal void CloseQuickLookIfDisallowedByPublicMode()
    {
        if (!IsQuickLookOpen || _quickLookWallpaper is not { } wp) return;
        if (wp.EffectiveArchiveRating != ArchiveRating.Safe)
            CloseQuickLookImmediate();
    }

    internal void CloseQuickLookImmediate()
    {
        CancelQuickLookDecode();
        StopQuickLookCopyFeedbackTimer();
        if (_quickLookThemeSubscribed)
        {
            _quickLookThemeSubscribed = false;
            ThemeService.Active.ThemeChanged -= OnQuickLookThemeChanged;
        }
        if (_quickLookSizeSubscribed)
        {
            _quickLookSizeSubscribed = false;
            MainGrid.SizeChanged -= OnQuickLookHostSizeChanged;
        }
        _quickLookLayoutStacked = null;
        _quickLookWallpaper = null;
        _quickLookTextShadow?.Dispose();
        _quickLookTextShadow = null;
        _quickLookRimBrush = null;
        if (_quickLookImage is not null)
            _quickLookImage.Source = null;
        if (_quickLookOverlay is not null)
        {
            MainGrid.Children.Remove(_quickLookOverlay);
            _quickLookOverlay = null;
        }
        _quickLookCard = null;
        _quickLookMediaStage = null;
        _quickLookImage = null;
        _quickLookSpinner = null;
        _quickLookCounterText = null;
        _quickLookTitleText = null;
        _quickLookRatingText = null;
        _quickLookMetaStack = null;
        _quickLookPrevBtn = null;
        _quickLookNextBtn = null;
        _quickLookFavBtn = null;
        _quickLookCopyShareBtn = null;
        _quickLookCopyShareLabel = null;
        _quickLookCopyShareIcon = null;
        _quickLookCopyTitleBtn = null;
        _quickLookCopyIdBtn = null;
        _quickLookCopySubRow = null;
        _quickLookMiniActionButtons = null;
        _quickLookFavIcon = null;
        _quickLookLayoutGrid = null;
        _quickLookInfoInner = null;
        _quickLookInfoPane = null;
    }

    private void OnQuickLookThemeChanged(object? sender, EventArgs e)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (CanTouchUi && IsQuickLookOpen)
                ApplyQuickLookThemeBrushes();
        });
    }

    private void ApplyQuickLookThemeBrushes()
    {
        if (_quickLookOverlay is null) return;
        var theme = ThemeService.Active;
        bool light = theme.Mode == ElementTheme.Light;
        bool hc = theme.IsHighContrast;
        var signature = WindowMaterialHelper.CaptureSecondaryThemeSignature(theme, App.Current.MainWindow);
        var palette = WindowMaterialHelper.ComputeSurfacePalette(signature);
        bool darkLiveGlass = !palette.IsLight && palette.IsTranslucent && !hc && signature.Material.LiveGlassAttached;

        Brush backdropBg;
        Brush cardBg;
        Brush borderBrush;
        Brush mediaBg;
        if (hc)
        {
            backdropBg = ThemeService.Brush("BackgroundBrush");
            cardBg = ThemeService.Brush("BackgroundBrush");
            borderBrush = ThemeService.Brush("TextPrimaryBrush");
            mediaBg = ThemeService.Brush("SurfaceBrush");
        }
        else if (darkLiveGlass)
        {
            byte scrimAlpha = (byte)Math.Round(palette.Panel.A * 0.65);
            _quickLookBackdropBrush ??= new SolidColorBrush();
            _quickLookCardBrush ??= new SolidColorBrush();
            _quickLookMediaBrush ??= new SolidColorBrush();
            _quickLookHairlineBrush ??= new SolidColorBrush();
            _quickLookBackdropBrush.Color = Color.FromArgb(scrimAlpha, palette.Panel.R, palette.Panel.G, palette.Panel.B);
            _quickLookCardBrush.Color = WindowMaterialHelper.ToWinUiColor(palette.Card);
            _quickLookMediaBrush.Color = WindowMaterialHelper.ToWinUiColor(palette.PanelSubtle);
            _quickLookHairlineBrush.Color = WindowMaterialHelper.ToWinUiColor(palette.BorderHairline);
            backdropBg = _quickLookBackdropBrush;
            cardBg = _quickLookCardBrush;
            mediaBg = _quickLookMediaBrush;
            borderBrush = WindowMaterialHelper.UpdateGlassRimBrush(ref _quickLookRimBrush, translucent: true, light: false, _quickLookHairlineBrush);
        }
        else
        {
            byte scrimAlpha = light ? (byte)0x96 : (byte)Math.Max((int)palette.Panel.A, 0xB4);
            _quickLookBackdropBrush ??= new SolidColorBrush();
            _quickLookCardBrush ??= new SolidColorBrush();
            _quickLookMediaBrush ??= new SolidColorBrush();
            _quickLookHairlineBrush ??= new SolidColorBrush();
            _quickLookBackdropBrush.Color = light
                ? Color.FromArgb(scrimAlpha, 0xEE, 0xF2, 0xF8)
                : Color.FromArgb(scrimAlpha, palette.Panel.R, palette.Panel.G, palette.Panel.B);
            _quickLookCardBrush.Color = WindowMaterialHelper.ToWinUiColor(palette.Card);
            _quickLookMediaBrush.Color = light
                ? Color.FromArgb(0x16, 0x0F, 0x17, 0x2A)
                : WindowMaterialHelper.ToWinUiColor(palette.PanelSubtle);
            _quickLookHairlineBrush.Color = light
                ? Color.FromArgb(0x28, 0x0F, 0x17, 0x2A)
                : WindowMaterialHelper.ToWinUiColor(palette.BorderHairline);
            backdropBg = _quickLookBackdropBrush;
            cardBg = _quickLookCardBrush;
            mediaBg = _quickLookMediaBrush;
            borderBrush = WindowMaterialHelper.UpdateGlassRimBrush(ref _quickLookRimBrush, palette.IsTranslucent, light, _quickLookHairlineBrush);
        }

        var primaryText = ThemeService.Brush("TextPrimaryBrush");
        var secondaryText = ThemeService.Brush("TextSecondaryBrush");
        var accentText = ThemeService.Brush("PrimaryBrush");

        _quickLookOverlay.Background = backdropBg;
        if (_quickLookCard is not null)
        {
            _quickLookCard.Background = cardBg;
            _quickLookCard.BorderBrush = borderBrush;
        }
        if (_quickLookMediaStage is not null)
            _quickLookMediaStage.Background = mediaBg;
        if (_quickLookCounterText is not null)
            _quickLookCounterText.Foreground = secondaryText;
        if (_quickLookTitleText is not null)
            _quickLookTitleText.Foreground = primaryText;
        if (_quickLookRatingText is not null)
            _quickLookRatingText.Foreground = accentText;
        if (_quickLookMiniActionButtons is not null)
        {
            foreach (var btn in _quickLookMiniActionButtons)
                btn.BorderBrush = borderBrush;
        }
        if (_quickLookMetaStack is not null)
        {
            foreach (var child in _quickLookMetaStack.Children)
            {
                if (child is Grid row && row.Children.Count >= 2)
                {
                    if (row.Children[0] is TextBlock lbl) lbl.Foreground = secondaryText;
                    if (row.Children[1] is TextBlock val) val.Foreground = primaryText;
                }
            }
        }
        if (_quickLookInfoInner is not null
            && _quickLookTitleText is not null
            && _quickLookCounterText is not null
            && _quickLookRatingText is not null)
        {
            var readability = WindowMaterialHelper.ComputeSecondaryReadability(theme, palette);
            WindowMaterialHelper.ApplyReadabilityTextShadows(
                ref _quickLookTextShadow, _quickLookInfoInner, "QuickLookTextShadowHost", readability,
                [_quickLookTitleText, _quickLookCounterText, _quickLookRatingText]);
        }
        if (_quickLookWallpaper is { } wp)
            UpdateQuickLookFavoriteIcon(wp);
    }

    private void CancelQuickLookDecode()
    {
        _quickLookGeneration++;
        if (_quickLookDecodeCts is { } cts)
        {
            _quickLookDecodeCts = null;
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
            try { cts.Dispose(); } catch (ObjectDisposedException) { }
        }
    }

    private void EnsureQuickLookOverlayCreated()
    {
        if (_quickLookOverlay is not null) return;

        var ghostStyle = Application.Current.Resources.TryGetValue("GlassGhostButtonStyle", out object? gObj) ? gObj as Style : null;
        var accentStyle = Application.Current.Resources.TryGetValue("GlassPrimaryButtonStyle", out object? aObj) ? aObj as Style : null;

        _quickLookImage = new Image
        {
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        _quickLookSpinner = new ProgressRing
        {
            Width = 30,
            Height = 30,
            IsActive = false,
            Visibility = Visibility.Collapsed,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };

        _quickLookPrevBtn = new Button
        {
            Width = 36,
            Height = 48,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(8),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(10, 0, 0, 0),
            Content = new FontIcon { Glyph = "\uE76B", FontSize = 15 }
        };
        if (ghostStyle is not null) _quickLookPrevBtn.Style = ghostStyle;
        _quickLookPrevBtn.Click += (_, _) => StepQuickLook(-1);
        AutomationProperties.SetName(_quickLookPrevBtn, UiText.Get("上一张"));

        _quickLookNextBtn = new Button
        {
            Width = 36,
            Height = 48,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(8),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 10, 0),
            Content = new FontIcon { Glyph = "\uE76C", FontSize = 15 }
        };
        if (ghostStyle is not null) _quickLookNextBtn.Style = ghostStyle;
        _quickLookNextBtn.Click += (_, _) => StepQuickLook(1);
        AutomationProperties.SetName(_quickLookNextBtn, UiText.Get("下一张"));

        var mediaStage = new Grid
        {
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(8),
            Children = { _quickLookImage, _quickLookSpinner, _quickLookPrevBtn, _quickLookNextBtn }
        };
        _quickLookMediaStage = mediaStage;
        mediaStage.PointerWheelChanged += (_, args) =>
        {
            int delta = args.GetCurrentPoint(mediaStage).Properties.MouseWheelDelta;
            if (delta != 0)
            {
                args.Handled = true;
                StepQuickLook(delta > 0 ? -1 : 1);
            }
        };

        // Right / bottom info pane
        _quickLookCounterText = new TextBlock
        {
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center
        };
        Typography.SetNumeralAlignment(_quickLookCounterText, FontNumeralAlignment.Tabular);

        var closeBtn = new Button
        {
            Width = 30,
            Height = 30,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(6),
            Content = new FontIcon { Glyph = "\uE711", FontSize = 12 }
        };
        if (ghostStyle is not null) closeBtn.Style = ghostStyle;
        closeBtn.Click += (_, _) => CloseQuickLookIfOpen();
        ToolTipService.SetToolTip(closeBtn, UiText.Get("关闭") + " (Esc / Space)");
        AutomationProperties.SetName(closeBtn, UiText.Get("关闭"));

        var topRow = new Grid();
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        topRow.Children.Add(_quickLookCounterText);
        Grid.SetColumn(closeBtn, 1);
        topRow.Children.Add(closeBtn);

        _quickLookTitleText = new TextBlock
        {
            FontSize = 15,
            LineHeight = 22,
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true,
            MaxLines = 3,
            TextTrimming = TextTrimming.CharacterEllipsis
        };

        _quickLookRatingText = new TextBlock
        {
            FontSize = 12,
            FontWeight = FontWeights.Medium,
            IsTextSelectionEnabled = true
        };

        _quickLookMetaStack = new StackPanel { Spacing = 6 };

        var applyBtn = new Button
        {
            Height = 36,
            CornerRadius = new CornerRadius(6),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6,
                HorizontalAlignment = HorizontalAlignment.Center,
                Children =
                {
                    new FontIcon { Glyph = "\uE73E", FontSize = 13 },
                    new TextBlock { Text = UiText.Get("设为壁纸") + " (Enter)", VerticalAlignment = VerticalAlignment.Center }
                }
            }
        };
        if (accentStyle is not null) applyBtn.Style = accentStyle;
        applyBtn.Click += (_, _) => ApplyQuickLookWallpaper();

        Button MakeMiniAction(string glyph, string tip, RoutedEventHandler onClick, out FontIcon iconOut)
        {
            iconOut = new FontIcon { Glyph = glyph, FontSize = 14 };
            var btn = new Button
            {
                Height = 32,
                Padding = new Thickness(8, 0, 8, 0),
                CornerRadius = new CornerRadius(6),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Content = iconOut
            };
            if (ghostStyle is not null) btn.Style = ghostStyle;
            ToolTipService.SetToolTip(btn, tip);
            AutomationProperties.SetName(btn, tip);
            btn.Click += onClick;
            return btn;
        }

        var configBtn = MakeMiniAction("\uE790", UiText.Get("壁纸配置") + " (C)", (_, _) => TriggerQuickLookConfig(), out _);
        var exportBtn = MakeMiniAction("\uE896", UiText.Get("导出图像 / 解包素材…") + " (E)", (_, _) => TriggerQuickLookExport(), out _);
        var tagBtn = MakeMiniAction("\uE8EC", UiText.Get("编辑标签") + " (T)", (_, _) => _ = TriggerQuickLookTagEditorAsync(), out _);
        _quickLookFavBtn = MakeMiniAction("\uE734", UiText.Get("收藏") + " (F)", (_, _) => ToggleQuickLookFavorite(), out _quickLookFavIcon);

        _quickLookCopyShareIcon = new FontIcon { Glyph = "\uE8C8", FontSize = 13 };
        _quickLookCopyShareLabel = new TextBlock
        {
            Text = UiText.Get("复制壁纸名 + 工坊号"),
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        _quickLookCopyShareBtn = new Button
        {
            Height = 32,
            Padding = new Thickness(10, 0, 10, 0),
            CornerRadius = new CornerRadius(6),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6,
                HorizontalAlignment = HorizontalAlignment.Center,
                Children = { _quickLookCopyShareIcon, _quickLookCopyShareLabel }
            }
        };
        if (ghostStyle is not null) _quickLookCopyShareBtn.Style = ghostStyle;
        _quickLookCopyShareBtn.Click += (_, _) => CopyFromQuickLook(WallpaperCopyKind.TitleAndWorkshopId);

        _quickLookCopyTitleBtn = new Button
        {
            Height = 28,
            Padding = new Thickness(8, 0, 8, 0),
            CornerRadius = new CornerRadius(6),
            FontSize = 12,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Content = UiText.Get("仅复制壁纸名")
        };
        if (ghostStyle is not null) _quickLookCopyTitleBtn.Style = ghostStyle;
        _quickLookCopyTitleBtn.Click += (_, _) => CopyFromQuickLook(WallpaperCopyKind.TitleOnly);

        _quickLookCopyIdBtn = new Button
        {
            Height = 28,
            Padding = new Thickness(8, 0, 8, 0),
            CornerRadius = new CornerRadius(6),
            FontSize = 12,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Content = UiText.Get("仅复制工坊号")
        };
        if (ghostStyle is not null) _quickLookCopyIdBtn.Style = ghostStyle;
        _quickLookCopyIdBtn.Click += (_, _) => CopyFromQuickLook(WallpaperCopyKind.WorkshopIdOnly);

        _quickLookCopySubRow = new Grid { ColumnSpacing = 6 };
        _quickLookCopySubRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _quickLookCopySubRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(_quickLookCopyTitleBtn, 0);
        Grid.SetColumn(_quickLookCopyIdBtn, 1);
        _quickLookCopySubRow.Children.Add(_quickLookCopyTitleBtn);
        _quickLookCopySubRow.Children.Add(_quickLookCopyIdBtn);

        _quickLookMiniActionButtons = [configBtn, exportBtn, tagBtn, _quickLookFavBtn, _quickLookCopyShareBtn, _quickLookCopyTitleBtn, _quickLookCopyIdBtn];

        var miniGrid = new Grid { ColumnSpacing = 6 };
        for (int i = 0; i < 4; i++)
            miniGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(configBtn, 0);
        Grid.SetColumn(exportBtn, 1);
        Grid.SetColumn(tagBtn, 2);
        Grid.SetColumn(_quickLookFavBtn, 3);
        miniGrid.Children.Add(configBtn);
        miniGrid.Children.Add(exportBtn);
        miniGrid.Children.Add(tagBtn);
        miniGrid.Children.Add(_quickLookFavBtn);

        var actionStack = new StackPanel { Spacing = 6, Children = { _quickLookCopyShareBtn, _quickLookCopySubRow, applyBtn, miniGrid } };

        var infoInner = new Grid { RowSpacing = 10 };
        _quickLookInfoInner = infoInner;
        infoInner.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        infoInner.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        infoInner.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        infoInner.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        infoInner.Children.Add(topRow);
        var titleBlock = new StackPanel { Spacing = 4, Children = { _quickLookTitleText, _quickLookRatingText } };
        Grid.SetRow(titleBlock, 1);
        infoInner.Children.Add(titleBlock);

        var metaScroll = new ScrollViewer
        {
            Content = _quickLookMetaStack,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        };
        Grid.SetRow(metaScroll, 2);
        infoInner.Children.Add(metaScroll);

        Grid.SetRow(actionStack, 3);
        infoInner.Children.Add(actionStack);

        _quickLookInfoPane = new Border
        {
            Padding = new Thickness(14, 12, 14, 12),
            Child = infoInner
        };

        _quickLookLayoutGrid = new Grid { ColumnSpacing = 10, RowSpacing = 10 };
        _quickLookLayoutGrid.Children.Add(mediaStage);
        _quickLookLayoutGrid.Children.Add(_quickLookInfoPane);

        _quickLookCard = new Border
        {
            CornerRadius = new CornerRadius(12),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(10),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Child = _quickLookLayoutGrid
        };
        _quickLookCard.Tapped += (_, args) => args.Handled = true;
        UpdateQuickLookLayoutForSize(MainGrid.ActualWidth > 0 ? MainGrid.ActualWidth : ActualWidth,
            MainGrid.ActualHeight > 0 ? MainGrid.ActualHeight : ActualHeight);

        _quickLookOverlay = new Grid
        {
            IsTabStop = true,
            Children = { _quickLookCard }
        };
        _quickLookOverlay.Tapped += (_, _) => CloseQuickLookIfOpen();
        Canvas.SetZIndex(_quickLookOverlay, 950);
        MainGrid.Children.Add(_quickLookOverlay);
        ApplyQuickLookThemeBrushes();
        if (!_quickLookThemeSubscribed)
        {
            _quickLookThemeSubscribed = true;
            ThemeService.Active.ThemeChanged += OnQuickLookThemeChanged;
        }
        if (!_quickLookSizeSubscribed)
        {
            _quickLookSizeSubscribed = true;
            MainGrid.SizeChanged += OnQuickLookHostSizeChanged;
        }
    }

    private void OnQuickLookHostSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (CanTouchUi && IsQuickLookOpen)
            UpdateQuickLookLayoutForSize(e.NewSize.Width, e.NewSize.Height);
    }

    private void UpdateQuickLookLayoutForSize(double width, double height)
    {
        if (_quickLookCard is null || _quickLookLayoutGrid is null || _quickLookMediaStage is null || _quickLookInfoPane is null)
            return;

        double effectiveW = width > 0 ? width : (ActualWidth > 0 ? ActualWidth : 1200);
        double effectiveH = height > 0 ? height : (ActualHeight > 0 ? ActualHeight : 760);
        double padX = effectiveW < 640 ? 24 : 72;
        double padY = effectiveH < 560 ? 24 : 64;
        double minW = Math.Min(320, Math.Max(240, effectiveW - 16));
        double minH = Math.Min(300, Math.Max(240, effectiveH - 16));
        double maxW = Math.Clamp(effectiveW - padX, minW, 1180);
        double maxH = Math.Clamp(effectiveH - padY, minH, 820);

        _quickLookCard.MaxWidth = maxW;
        _quickLookCard.Width = maxW;
        _quickLookCard.MaxHeight = maxH;
        _quickLookCard.Height = maxH;

        bool stacked = effectiveW < 760;
        if (_quickLookLayoutStacked == stacked) return;
        _quickLookLayoutStacked = stacked;

        _quickLookLayoutGrid.RowDefinitions.Clear();
        _quickLookLayoutGrid.ColumnDefinitions.Clear();
        Grid.SetRow(_quickLookMediaStage, 0);
        Grid.SetColumn(_quickLookMediaStage, 0);
        Grid.SetRow(_quickLookInfoPane, 0);
        Grid.SetColumn(_quickLookInfoPane, 0);

        if (stacked)
        {
            double infoH = Math.Clamp(maxH * 0.38, 180, 240);
            _quickLookLayoutGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            _quickLookLayoutGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(infoH) });
            Grid.SetRow(_quickLookMediaStage, 0);
            Grid.SetRow(_quickLookInfoPane, 1);
        }
        else
        {
            double infoW = effectiveW < 920 ? 248 : 280;
            _quickLookLayoutGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            _quickLookLayoutGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(infoW) });
            Grid.SetColumn(_quickLookMediaStage, 0);
            Grid.SetColumn(_quickLookInfoPane, 1);
        }
    }

    private void BindQuickLookWallpaper(
        WallpaperInfo wallpaper,
        IReadOnlyList<WallpaperGalleryEntry>? entries = null,
        int knownIndex = -1)
    {
        _quickLookWallpaper = wallpaper;
        entries ??= CurrentQuickLookEntries();
        int idx = knownIndex >= 0 && knownIndex < entries.Count
            ? knownIndex
            : FindQuickLookEntryIndex(entries, wallpaper);

        if (_quickLookCounterText is not null)
            _quickLookCounterText.Text = idx >= 0 && entries.Count > 0 ? $"{idx + 1} / {entries.Count}" : "";
        if (_quickLookPrevBtn is not null)
            _quickLookPrevBtn.IsEnabled = entries.Count > 1;
        if (_quickLookNextBtn is not null)
            _quickLookNextBtn.IsEnabled = entries.Count > 1;

        if (_quickLookTitleText is not null)
            _quickLookTitleText.Text = wallpaper.DisplayName;
        RefreshQuickLookRatingLabel();
        UpdateQuickLookFavoriteIcon(wallpaper);
        ResetQuickLookCopyButtons(wallpaper);

        if (_quickLookMetaStack is not null)
        {
            _quickLookMetaStack.Children.Clear();
            var secondary = ThemeService.Brush("TextSecondaryBrush");
            var primary = ThemeService.Brush("TextPrimaryBrush");
            void AddMeta(string label, string? value, bool tabular = false)
            {
                if (string.IsNullOrWhiteSpace(value)) return;
                var row = new Grid { ColumnSpacing = 8 };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(68) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.Children.Add(new TextBlock { Text = UiText.Get(label), FontSize = 12, Foreground = secondary });
                var valText = new TextBlock
                {
                    Text = value,
                    FontSize = 12,
                    LineHeight = 18,
                    Foreground = primary,
                    TextWrapping = TextWrapping.Wrap,
                    IsTextSelectionEnabled = true
                };
                if (tabular) Typography.SetNumeralAlignment(valText, FontNumeralAlignment.Tabular);
                Grid.SetColumn(valText, 1);
                row.Children.Add(valText);
                _quickLookMetaStack.Children.Add(row);
            }

            if (WallpaperCopyFormatter.ExtractNumericWorkshopId(wallpaper) is { } workshopId)
                AddMeta("工坊号", workshopId, tabular: true);
            AddMeta("类型", string.IsNullOrWhiteSpace(wallpaper.WallpaperType) ? null : HealthTypeLabel(wallpaper.WallpaperType));
            if (!string.IsNullOrWhiteSpace(wallpaper.ProjectJsonPath))
            {
                var aspect = WallpaperAspectClassifier.Shared.Classify(wallpaper);
                if (aspect.Width > 0 && aspect.Height > 0)
                    AddMeta("分辨率", $"{aspect.Width} × {aspect.Height}", tabular: true);
            }
            AddMeta("体积", ViewModel.FormatWallpaperDiskSizeLabel(wallpaper), tabular: true);
            AddMeta("作者", wallpaper.ProjectAuthor);

            if (ViewModel.CurrentClassificationIndex is { } idxRules && !string.IsNullOrWhiteSpace(wallpaper.ProjectJsonPath))
            {
                List<string>? works = null, chars = null, sceneries = null, objects = null;
                foreach (var tag in idxRules.GetTags(wallpaper.ProjectJsonPath))
                {
                    if (string.IsNullOrWhiteSpace(tag.Name)) continue;
                    switch (tag.Key.Kind)
                    {
                        case FacetKind.Work:
                            works ??= new List<string>(2);
                            if (!works.Contains(tag.Name, StringComparer.Ordinal)) works.Add(tag.Name);
                            break;
                        case FacetKind.Character:
                            chars ??= new List<string>(2);
                            if (!chars.Contains(tag.Name, StringComparer.Ordinal)) chars.Add(tag.Name);
                            break;
                        case FacetKind.Scenery:
                            sceneries ??= new List<string>(2);
                            if (!sceneries.Contains(tag.Name, StringComparer.Ordinal)) sceneries.Add(tag.Name);
                            break;
                        case FacetKind.ObjectElement:
                            objects ??= new List<string>(4);
                            if (!objects.Contains(tag.Name, StringComparer.Ordinal)) objects.Add(tag.Name);
                            break;
                    }
                }
                if (works is { Count: > 0 }) AddMeta("作品", string.Join(" · ", works));
                if (chars is { Count: > 0 }) AddMeta("角色", string.Join(" · ", chars));
                if (sceneries is { Count: > 0 }) AddMeta("景色", string.Join(" · ", sceneries));
                if (objects is { Count: > 0 }) AddMeta("物体/元素", string.Join(" · ", objects));
            }
        }

        _ = LoadQuickLookImageAsync(wallpaper);
    }

    private static int FindQuickLookEntryIndex(IReadOnlyList<WallpaperGalleryEntry> entries, WallpaperInfo wallpaper)
    {
        for (int i = 0; i < entries.Count; i++)
        {
            var candidate = entries[i].Wallpaper;
            if (ReferenceEquals(candidate, wallpaper) || Equals(candidate, wallpaper))
                return i;
        }
        return -1;
    }

    private void UpdateQuickLookFavoriteIcon(WallpaperInfo wallpaper)
    {
        if (_quickLookFavIcon is null) return;
        _quickLookFavIcon.Glyph = wallpaper.IsFavorite ? "\uE735" : "\uE734";
        _quickLookFavIcon.Foreground = wallpaper.IsFavorite
            ? ThemeService.Brush("PrimaryBrush")
            : ThemeService.Brush("TextPrimaryBrush");
    }

    private async Task LoadQuickLookImageAsync(WallpaperInfo wallpaper)
    {
        CancelQuickLookDecode();
        if (_quickLookImage is null) return;
        _quickLookImage.Source = null;

        string? path = wallpaper.PreviewPath;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return;

        int gen = _quickLookGeneration;
        var cts = new CancellationTokenSource();
        _quickLookDecodeCts = cts;
        var token = cts.Token;

        if (_quickLookSpinner is not null)
        {
            _quickLookSpinner.IsActive = true;
            _quickLookSpinner.Visibility = Visibility.Visible;
        }

        try
        {
            bool isGif = path.EndsWith(".gif", StringComparison.OrdinalIgnoreCase);
            bool lowMemory = ThemeService.Active.Current.LowMemory;
            using var stream = await ThemeArtwork.OpenNativeReadStreamAsync(path, token);
            if (token.IsCancellationRequested || gen != _quickLookGeneration || _quickLookImage is null || !CanTouchUi)
                return;
            if (stream.Size == 0 || stream.Size > QuickLookMaxStreamBytes)
                return;

            bool allowAnimatedGif = isGif && !lowMemory && stream.Size <= QuickLookMaxAnimatedGifBytes;
            var bmp = new BitmapImage
            {
                DecodePixelType = DecodePixelType.Physical,
                AutoPlay = allowAnimatedGif,
                DecodePixelWidth = isGif
                    ? (allowAnimatedGif ? 1080 : (lowMemory ? 960 : 1280))
                    : (lowMemory ? 960 : 1440)
            };

            // Do not forward CancellationToken to WinRT SetSourceAsync: cancelling IAsyncAction exits the
            // `using var stream` scope while XAML's native decoder may still be unwinding the stream.
            await bmp.SetSourceAsync(stream);
            if (token.IsCancellationRequested || gen != _quickLookGeneration || _quickLookImage is null || !CanTouchUi)
                return;
            _quickLookImage.Source = bmp;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or COMException or InvalidOperationException)
        {
            System.Diagnostics.Debug.WriteLine($"QuickLook image decode failed: {ex.Message}");
        }
        finally
        {
            if (ReferenceEquals(_quickLookDecodeCts, cts))
            {
                _quickLookDecodeCts = null;
                try { cts.Dispose(); } catch (ObjectDisposedException) { }
            }
            if (gen == _quickLookGeneration && _quickLookSpinner is not null)
            {
                _quickLookSpinner.IsActive = false;
                _quickLookSpinner.Visibility = Visibility.Collapsed;
            }
        }
    }

    private void StepQuickLook(int delta)
    {
        if (_quickLookWallpaper is not { } current) return;
        var entries = CurrentQuickLookEntries();
        if (entries.Count <= 1) return;

        int idx = FindQuickLookEntryIndex(entries, current);
        int nextIdx = idx < 0 ? 0 : (idx + delta + entries.Count) % entries.Count;
        var nextEntry = entries[nextIdx];
        if (nextEntry.Wallpaper is not { } nextWp) return;

        UiSoundService.Shared.Play(UiSoundCue.Tap);
        ViewModel.SelectedWallpaper = nextWp;
        try { WallpaperList.ScrollIntoView(nextEntry); }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or COMException)
        {
            System.Diagnostics.Debug.WriteLine($"QuickLook ScrollIntoView skipped: {ex.Message}");
        }
        BindQuickLookWallpaper(nextWp, entries, nextIdx);
    }

    private void HandleQuickLookPreviewKeyDown(KeyRoutedEventArgs e)
    {
        bool ctrl = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(CoreVirtualKeyStates.Down);
        bool shift = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift).HasFlag(CoreVirtualKeyStates.Down);
        // Always let Boss Key (Ctrl+Shift+G) pass through!
        if (ctrl && shift && e.Key == VirtualKey.G) return;

        switch (e.Key)
        {
            case VirtualKey.Escape:
            case VirtualKey.Space:
                e.Handled = true;
                CloseQuickLookIfOpen();
                break;
            case VirtualKey.Left:
                e.Handled = true;
                StepQuickLook(-1);
                break;
            case VirtualKey.Right:
                e.Handled = true;
                StepQuickLook(1);
                break;
            case VirtualKey.Enter:
                e.Handled = true;
                ApplyQuickLookWallpaper();
                break;
            case VirtualKey.C when !ctrl:
                e.Handled = true;
                TriggerQuickLookConfig();
                break;
            case VirtualKey.E when !ctrl:
                e.Handled = true;
                TriggerQuickLookExport();
                break;
            case VirtualKey.T when !ctrl:
                e.Handled = true;
                _ = TriggerQuickLookTagEditorAsync();
                break;
            case VirtualKey.F when !ctrl:
                e.Handled = true;
                ToggleQuickLookFavorite();
                break;
        }
    }

    private void ApplyQuickLookWallpaper()
    {
        if (_quickLookWallpaper is not { } wp) return;
        UiSoundService.Shared.Play(UiSoundCue.Confirm);
        if (TryApplyGalleryWallpaperImmediately(wp, _quickLookCard ?? (FrameworkElement)WallpaperList))
            ShowToastNotification(UiText.Get("已应用壁纸"), wp.DisplayName);
    }

    private void TriggerQuickLookConfig()
    {
        if (_quickLookWallpaper is not { } wp) return;
        CloseQuickLookImmediate();
        _ = OpenWallpaperConfigAsync(wp);
    }

    private void TriggerQuickLookExport()
    {
        if (_quickLookWallpaper is not { } wp) return;
        CloseQuickLookImmediate();
        OpenHdExportWindow(wp);
    }

    private async Task TriggerQuickLookTagEditorAsync()
    {
        if (_quickLookWallpaper is not { } wp || XamlRoot is not { } root) return;
        CloseQuickLookImmediate();
        try
        {
            await TryRunContentDialogScopeAsync(() => new ClassificationTagEditor(ViewModel, wp, root).ShowAsync());
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine($"QuickLook tag editor failed: {ex.Message}");
        }
    }

    private void ToggleQuickLookFavorite()
    {
        if (_quickLookWallpaper is not { } wp) return;
        UiSoundService.Shared.Play(UiSoundCue.Tap);
        ViewModel.ToggleFavorite(wp);
        UpdateQuickLookFavoriteIcon(wp);
        UpdateUI();
    }

    private void ResetQuickLookCopyButtons(WallpaperInfo? wallpaper)
    {
        StopQuickLookCopyFeedbackTimer();
        bool hasId = WallpaperCopyFormatter.ExtractNumericWorkshopId(wallpaper) is not null;
        if (_quickLookCopyShareIcon is not null) _quickLookCopyShareIcon.Glyph = "\uE8C8";
        if (_quickLookCopyShareLabel is not null)
            _quickLookCopyShareLabel.Text = hasId ? UiText.Get("复制壁纸名 + 工坊号") : UiText.Get("复制壁纸名");
        if (_quickLookCopySubRow is not null)
            _quickLookCopySubRow.Visibility = hasId ? Visibility.Visible : Visibility.Collapsed;
    }

    private void StopQuickLookCopyFeedbackTimer()
    {
        if (_quickLookCopyFeedbackTimer is { } timer)
        {
            timer.Stop();
            timer.Tick -= OnQuickLookCopyFeedbackTimerTick;
            _quickLookCopyFeedbackTimer = null;
        }
    }

    private void OnQuickLookCopyFeedbackTimerTick(object? sender, object e)
    {
        StopQuickLookCopyFeedbackTimer();
        if (CanTouchUi && IsQuickLookOpen)
            ResetQuickLookCopyButtons(_quickLookWallpaper);
    }

    private void CopyFromQuickLook(WallpaperCopyKind kind)
    {
        if (_quickLookWallpaper is not { } wp) return;
        if (!WallpaperClipboardHelper.TryCopyWallpaper(wp, kind, out string? copied) || copied is null)
            return;

        UiSoundService.Shared.Play(UiSoundCue.Tap);
        if (_quickLookCopyShareIcon is not null) _quickLookCopyShareIcon.Glyph = "\uE73E";
        if (_quickLookCopyShareLabel is not null)
        {
            _quickLookCopyShareLabel.Text = kind switch
            {
                WallpaperCopyKind.TitleOnly => UiText.Get("已复制壁纸名"),
                WallpaperCopyKind.WorkshopIdOnly => UiText.Get("已复制工坊号"),
                _ => UiText.Get("已复制")
            };
        }
        StopQuickLookCopyFeedbackTimer();
        _quickLookCopyFeedbackTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1600) };
        _quickLookCopyFeedbackTimer.Tick += OnQuickLookCopyFeedbackTimerTick;
        _quickLookCopyFeedbackTimer.Start();
    }

    private void RefreshQuickLookRatingLabel()
    {
        if (_quickLookRatingText is not null && _quickLookWallpaper is { } wp)
            _quickLookRatingText.Text = RatingLabels.Name(wp.EffectiveArchiveRating);
    }
}
