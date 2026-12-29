using System.IO;
using System.Runtime.InteropServices;
using Microsoft.UI;
using Microsoft.UI.Input;
using Microsoft.UI.Text;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using WallArchivist.Classification;
using WallArchivist.Services;
using Windows.System;
using Windows.UI;
using WinRT.Interop;

namespace WallArchivist.Views;

internal sealed class SimilarWallpapersWindowOptions
{
    public required IReadOnlyList<SimilarGroupState<WallpaperInfo>> InitialGroups { get; init; }
    public required int ComparedCount { get; init; }
    public required int TotalCount { get; init; }
    public required int InitialIgnoredPairCount { get; init; }
    public required string ProfileDirectory { get; init; }
    public required IReadOnlyList<MonitorInfo> Monitors { get; init; }
    public required Func<WallpaperInfo, long> ResolveDiskBytes { get; init; }
    public required Func<WallpaperInfo, string> ResolveCategorySummary { get; init; }
    public required Func<WallpaperInfo, string[]> ResolveReferences { get; init; }
    public required Func<IReadOnlyList<WallpaperInfo>, IProgress<string>?, CancellationToken, Task<WorkshopUnsubscribeResult>> UnsubscribeAsync { get; init; }
    public Func<string, int, bool>? SwitchWallpaper { get; init; }
    public Action<string>? OpenWallpaperLocation { get; init; }
    public Action<string, string>? ShowToast { get; init; }
    public Action<IReadOnlyList<WallpaperInfo>>? OnWallpapersRemoved { get; init; }
    public IReadOnlyDictionary<string, (int Width, int Height)>? PreviewDimensionsByKey { get; init; }
}

/// <summary>
/// Standalone true liquid-glass window for side-by-side comparison and zero-flicker deduplication
/// of visually similar wallpapers.
/// </summary>
public sealed partial class SimilarWallpapersWindow : Window
{
    private const int CoverDecodeWidthPx = 640;

    private sealed class GroupComboEntry(int index, string label)
    {
        public int Index { get; } = index;
        public override string ToString() => label;
    }

    private sealed class CardVisualRefs
    {
        public required Border Card { get; init; }
        public required Border CoverWell { get; init; }
        public required Image CoverImage { get; init; }
        public required List<Control> ActionControls { get; init; }
        public bool Hovered { get; set; }
    }

    private readonly SimilarWallpapersWindowOptions _options;
    private readonly List<SimilarGroupState<WallpaperInfo>> _groups;
    private readonly Dictionary<string, (int Width, int Height)> _previewDimensions;
    private readonly List<CardVisualRefs> _activeCards = [];
    private readonly CancellationTokenSource _windowCts = new();

    private int _currentIndex;
    private int _ignoredPairCount;
    private int _renderGeneration;
    private bool _suppressSelectionChanged;
    private bool _isBusy;
    private bool _isDialogOpen;
    private bool _isClosed;
    private int _lastColumnCount;

    // True liquid glass & readability resources
    private SystemBackdrop? _backdrop;
    private SecondaryThemeSignature? _lastThemeSignature;
    private bool _themeBindingsInitialized;
    private LinearGradientBrush? _glassRimBrush;
    private LinearGradientBrush? _topScrimBrush;
    private TextShadowHelper? _textShadowHelper;

    // Window-owned brushes updated in-place (zero allocation churn on theme/live-glass updates)
    private readonly SolidColorBrush _panelBrush = new();
    private readonly SolidColorBrush _panelSubtleBrush = new();
    private readonly SolidColorBrush _cardBrush = new();
    private readonly SolidColorBrush _cardHoverBrush = new();
    private readonly SolidColorBrush _cardHoverBorderBrush = new();
    private readonly SolidColorBrush _coverWellBrush = new();
    private readonly SolidColorBrush _specDiffBrush = new();
    private readonly SolidColorBrush _textPrimaryBrush = new();
    private readonly SolidColorBrush _textSecondaryBrush = new();
    private readonly SolidColorBrush _borderHairlineBrush = new();
    private readonly SolidColorBrush _pillBgBrush = new();
    private readonly SolidColorBrush _pillBorderBrush = new();
    private readonly SolidColorBrush _accentBrush = new();
    private readonly SolidColorBrush _accentInkBrush = new();
    private readonly SolidColorBrush _goodBrush = new();
    private readonly SolidColorBrush _goodBgBrush = new();
    private readonly SolidColorBrush _warnBrush = new();
    private readonly SolidColorBrush _warnBgBrush = new();
    private readonly SolidColorBrush _dangerBrush = new();
    private readonly SolidColorBrush _footerGlazeBrush = new(Colors.Transparent);
    private readonly SolidColorBrush _transparentBrush = new(Colors.Transparent);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern nint SetWindowLongPtr(nint hwnd, int index, nint value);

    internal SimilarWallpapersWindow(SimilarWallpapersWindowOptions options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _groups = options.InitialGroups
            .Where(g => g.Members.Count >= 2)
            .Select(g => new SimilarGroupState<WallpaperInfo>(new List<WallpaperInfo>(g.Members), g.MatchSummary))
            .ToList();
        _ignoredPairCount = Math.Max(0, options.InitialIgnoredPairCount);
        _previewDimensions = options.PreviewDimensionsByKey is not null
            ? new Dictionary<string, (int Width, int Height)>(options.PreviewDimensionsByKey, StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, (int Width, int Height)>(StringComparer.OrdinalIgnoreCase);

        InitializeComponent();
        ConfigureWindowChrome();
        ApplyLocalizedText();
        ApplyThemeResources();

        Root.Loaded += Root_Loaded;
        Root.SizeChanged += Root_SizeChanged;
        Root.PreviewKeyDown += Root_PreviewKeyDown;
        CardsScrollViewer.SizeChanged += CardsScrollViewer_SizeChanged;
        ThemeService.Active.ThemeChanged += OnThemeChanged;
        RatingLabels.ModeChanged -= OnRatingModeChanged;
        RatingLabels.ModeChanged += OnRatingModeChanged;
        AppWindow.Closing += OnAppWindowClosing;
        Closed += Window_Closed;

        RebuildGroupPicker();
        RenderCurrentGroup();
        SetStatus(UiText.Get("使用 ← / → 快速切换相似组，Esc 关闭窗口。"));
    }

    private void ConfigureWindowChrome()
    {
        Title = UiText.Get("相似壁纸对比");

        var owner = App.Current.MainWindow;
        var ownerHwnd = WindowNative.GetWindowHandle(owner);
        var hwnd = WindowNative.GetWindowHandle(this);

        // Mandatory AGENTS.md liquid-glass ordering:
        // presenter -> icon -> ExtendsContentIntoTitleBar/SetTitleBar -> owner HWND -> position
        // BEFORE ApplyThemeResources() mounts backdrop and wall_glass.dll.
        var presenter = OverlappedPresenter.Create();
        presenter.IsMinimizable = true;
        presenter.IsMaximizable = true;
        presenter.IsResizable = true;
        AppWindow.SetPresenter(presenter);
        AppWindow.IsShownInSwitchers = true;

        WindowMaterialHelper.ApplySharedIcon(this, App.AppIconPath);

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(TitleBarDragArea);

        if (ownerHwnd != 0 && hwnd != 0 && ownerHwnd != hwnd)
            _ = SetWindowLongPtr(hwnd, -8, ownerHwnd);

        WindowMaterialHelper.PositionSecondaryWindow(
            this, owner,
            preferredWidthDip: 1220, preferredHeightDip: 840,
            minWidthDip: 820, minHeightDip: 600);
    }

    private void ApplyLocalizedText()
    {
        WindowTitleText.Text = UiText.Get("相似壁纸对比");
        SkipIgnoreLabel.Text = UiText.Get("并非相似");
        ResetIgnoredLabel.Text = UiText.Get("重置忽略");
        EmptyResetIgnoredButton.Content = UiText.Get("重置忽略");
        EmptyCloseButton.Content = UiText.Get("关闭");
        ShortcutsHeading.Text = UiText.Get("键盘快捷键");
        ShortcutsBody.Text = UiText.Get("← / →：上一组 / 下一组\nEsc：关闭当前窗口");
        FooterHintText.Text = UiText.Get("F1 快捷键");

        ToolTipService.SetToolTip(PrevGroupButton, UiText.Get("切换到上一组（←）"));
        ToolTipService.SetToolTip(NextGroupButton, UiText.Get("切换到下一组（→）"));
        ToolTipService.SetToolTip(SkipIgnoreButton, UiText.Get("将当前分组标记为“并非相似”，之后扫描将不再归为一组。"));
        ToolTipService.SetToolTip(ResetIgnoredButton, UiText.Get("清空所有已忽略的“并非相似”配对记录"));
        ToolTipService.SetToolTip(ShortcutsHelpButton, UiText.Get("查看键盘快捷键"));

        AutomationProperties.SetName(PrevGroupButton, UiText.Get("上一组"));
        AutomationProperties.SetName(NextGroupButton, UiText.Get("下一组"));
        AutomationProperties.SetName(SkipIgnoreButton, SkipIgnoreLabel.Text);
        AutomationProperties.SetName(GroupPickerCombo, UiText.Get("选择相似壁纸分组"));
    }

    private static ArgbColor ClampAlpha(ArgbColor color, byte floor, byte ceiling) =>
        color with { A = Math.Clamp(color.A, floor, ceiling) };

    private void OnLiveGlassChanged()
    {
        if (_isClosed) return;
        ApplyThemeResources();
    }

    private void ApplyThemeResources()
    {
        var theme = ThemeService.Active;
        var signature = WindowMaterialHelper.CaptureSecondaryThemeSignature(theme, this);
        if (_lastThemeSignature == signature) return;

        WindowMaterialHelper.Sync(this, Root, ref _backdrop, OnLiveGlassChanged);
        signature = WindowMaterialHelper.CaptureSecondaryThemeSignature(theme, this);
        _lastThemeSignature = signature;
        var palette = WindowMaterialHelper.ComputeSurfacePalette(signature);
        bool light = palette.IsLight;

        bool darkLiveGlass = palette.IsTranslucent && !light && (signature.Material.LiveGlassAttached || palette.Panel.A == 0);
        bool darkLiveGlassGlaze = darkLiveGlass && !theme.IsHighContrast;
        WindowMaterialHelper.SetBrushColor(_panelBrush, darkLiveGlassGlaze
            ? new ArgbColor(Math.Max(palette.Panel.A, (byte)0x48), 0x08, 0x0D, 0x16)
            : (darkLiveGlass ? palette.Panel : ClampAlpha(palette.Panel, 134, 218)));
        WindowMaterialHelper.SetBrushColor(_panelSubtleBrush, darkLiveGlassGlaze
            ? new ArgbColor(Math.Max(palette.PanelSubtle.A, (byte)0x46), 0x08, 0x0D, 0x16)
            : (darkLiveGlass ? palette.PanelSubtle : ClampAlpha(palette.PanelSubtle, 24, 96)));
        WindowMaterialHelper.SetBrushColor(_footerGlazeBrush, darkLiveGlassGlaze
            ? Color.FromArgb(0x32, 0x08, 0x0D, 0x16)
            : Colors.Transparent);
        WindowMaterialHelper.SetBrushColor(_cardBrush, darkLiveGlassGlaze
            ? new ArgbColor(Math.Max(palette.Card.A, (byte)0x48), 0x08, 0x0D, 0x16)
            : (darkLiveGlass ? palette.Card : ClampAlpha(palette.Card, 150, 214)));
        WindowMaterialHelper.SetBrushColor(_cardHoverBrush, darkLiveGlassGlaze
            ? new ArgbColor(Math.Max(palette.CardHover.A, (byte)0x62), 0x0E, 0x16, 0x24)
            : (darkLiveGlass ? palette.CardHover : ClampAlpha(palette.CardHover, 166, 228)));
        WindowMaterialHelper.SetBrushColor(_cardHoverBorderBrush, light ? CardLayoutSpec.HoverBorderLight : CardLayoutSpec.HoverBorderDark);
        WindowMaterialHelper.SetBrushColor(_coverWellBrush, palette.IsTranslucent
            ? (light ? Color.FromArgb(72, 226, 232, 240) : Color.FromArgb(52, 255, 255, 255))
            : WindowMaterialHelper.ToWinUiColor(palette.CoverFallback));
        WindowMaterialHelper.SetBrushColor(_specDiffBrush, light
            ? Color.FromArgb(26, 15, 23, 42)
            : Color.FromArgb(30, 255, 255, 255));
        WindowMaterialHelper.SetBrushColor(_textPrimaryBrush, palette.TextPrimary);
        WindowMaterialHelper.SetBrushColor(_textSecondaryBrush, palette.TextSecondary);
        WindowMaterialHelper.SetBrushColor(_borderHairlineBrush, palette.BorderHairline);
        WindowMaterialHelper.SetBrushColor(_pillBgBrush, darkLiveGlassGlaze
            ? new ArgbColor(Math.Max(palette.PillBackground.A, (byte)0x4E), 0x08, 0x0D, 0x16)
            : (darkLiveGlass ? palette.PillBackground : ClampAlpha(palette.PillBackground, 120, 214)));
        WindowMaterialHelper.SetBrushColor(_pillBorderBrush, palette.PillBorder);
        WindowMaterialHelper.SetBrushColor(_accentBrush, signature.PrimaryColor);
        double accentLuma = (0.2126 * signature.PrimaryColor.R + 0.7152 * signature.PrimaryColor.G + 0.0722 * signature.PrimaryColor.B) / 255.0;
        WindowMaterialHelper.SetBrushColor(_accentInkBrush, accentLuma > 0.62 ? Color.FromArgb(255, 17, 24, 39) : Colors.White);
        if (theme.IsHighContrast)
        {
            WindowMaterialHelper.SetBrushColor(_goodBrush, palette.TextPrimary);
            WindowMaterialHelper.SetBrushColor(_goodBgBrush, palette.PanelSubtle);
            WindowMaterialHelper.SetBrushColor(_warnBrush, palette.TextPrimary);
            WindowMaterialHelper.SetBrushColor(_warnBgBrush, palette.PanelSubtle);
            WindowMaterialHelper.SetBrushColor(_dangerBrush, palette.TextPrimary);
            WindowMaterialHelper.SetBrushColor(_specDiffBrush, palette.PanelSubtle);
        }
        else
        {
            WindowMaterialHelper.SetBrushColor(_goodBrush, light ? Color.FromArgb(255, 5, 122, 85) : Color.FromArgb(255, 52, 211, 153));
            WindowMaterialHelper.SetBrushColor(_goodBgBrush, light ? Color.FromArgb(32, 16, 185, 129) : Color.FromArgb(42, 16, 185, 129));
            WindowMaterialHelper.SetBrushColor(_warnBrush, light ? Color.FromArgb(255, 146, 64, 14) : Color.FromArgb(255, 251, 191, 36));
            WindowMaterialHelper.SetBrushColor(_warnBgBrush, light ? Color.FromArgb(34, 245, 158, 11) : Color.FromArgb(42, 245, 158, 11));
            WindowMaterialHelper.SetBrushColor(_dangerBrush, light ? Color.FromArgb(255, 185, 28, 28) : Color.FromArgb(255, 255, 134, 140));
        }

        var chromeRim = WindowMaterialHelper.UpdateGlassRimBrush(
            ref _glassRimBrush, palette.IsTranslucent, light, _borderHairlineBrush);
        NavGroupStrip.BorderBrush = _borderHairlineBrush;
        EmptyStateCard.BorderBrush = chromeRim;
        StatusFooterBorder.BorderBrush = _borderHairlineBrush;
        TitleBarScrim.Background = WindowMaterialHelper.UpdateAdaptiveTextScrimBrush(ref _topScrimBrush, palette);

        if (!_themeBindingsInitialized)
        {
            _themeBindingsInitialized = true;
            Typography.SetNumeralAlignment(Root, FontNumeralAlignment.Tabular);
            TitleIcon.Foreground = _accentBrush;
            WindowTitleText.Foreground = _textPrimaryBrush;
            ProgressPill.Background = _pillBgBrush;
            ProgressPill.BorderBrush = _borderHairlineBrush;
            ProgressPillText.Foreground = _textPrimaryBrush;
            ShortcutsHelpButton.Background = _transparentBrush;
            ShortcutsHelpButton.BorderBrush = _transparentBrush;
            ShortcutsIcon.Foreground = _textPrimaryBrush;

            NavGroupStrip.Background = _panelSubtleBrush;
            PrevGroupButton.Foreground = _textPrimaryBrush;
            NextGroupButton.Foreground = _textPrimaryBrush;
            SkipIgnoreButton.Foreground = _textPrimaryBrush;
            ResetIgnoredButton.Foreground = _textPrimaryBrush;
            ScanSummaryText.Foreground = _textSecondaryBrush;
            GroupDiffSummaryText.Foreground = _accentBrush;

            EmptyStateCard.Background = _panelBrush;
            EmptyStateIcon.Foreground = _goodBrush;
            EmptyStateTitle.Foreground = _textPrimaryBrush;
            EmptyStateSubtitle.Foreground = _textSecondaryBrush;
            EmptyResetIgnoredButton.Background = _panelSubtleBrush;
            EmptyResetIgnoredButton.BorderBrush = _borderHairlineBrush;

            StatusFooterBorder.Background = _footerGlazeBrush;
            BusyRing.Foreground = _accentBrush;
            StatusTextBlock.Foreground = _textSecondaryBrush;
            FooterHintText.Foreground = _textSecondaryBrush;
        }

        foreach (var card in _activeCards)
            card.Card.BorderBrush = card.Hovered ? _cardHoverBorderBrush : chromeRim;

        var readability = WindowMaterialHelper.ComputeSecondaryReadability(theme, palette);
        WindowMaterialHelper.ApplyReadabilityTextShadows(
            ref _textShadowHelper, Root, "SimilarWallpapersTextShadowHost", readability,
            [WindowTitleText, ProgressPillText, ScanSummaryText, StatusTextBlock, FooterHintText]);
        if (Root.Children.OfType<Canvas>().FirstOrDefault(c => c.Name == "SimilarWallpapersTextShadowHost") is { } host)
            Grid.SetRowSpan(host, 4);

        WindowMaterialHelper.ApplyTitleBarColors(this, WindowMaterialHelper.ToWinUiColor(palette.TextPrimary));
    }

    private void OnThemeChanged(object? sender, EventArgs e)
    {
        if (_isClosed) return;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_isClosed) return;
            ApplyThemeResources();
        });
    }

    private void Root_Loaded(object sender, RoutedEventArgs e)
    {
        if (_isClosed) return;
        UpdateTitleBarPassthroughRects();
        UpdateCardCoverDimensions();
        // Avoid landing initial keyboard focus rectangle on the secondary titlebar shortcut icon button.
        if (GroupPickerCombo.IsEnabled)
            GroupPickerCombo.Focus(FocusState.Programmatic);
        else if (EmptyCloseButton.Visibility == Visibility.Visible)
            EmptyCloseButton.Focus(FocusState.Programmatic);
    }

    private void Root_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_isClosed) return;
        UpdateTitleBarPassthroughRects();
        UpdateCardLayoutForWidth(e.NewSize.Width);
    }

    private void CardsScrollViewer_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_isClosed) return;
        UpdateCardLayoutForWidth(e.NewSize.Width);
    }

    private void UpdateTitleBarPassthroughRects()
    {
        if (_isClosed || !Root.IsLoaded || Root.XamlRoot is null) return;
        try
        {
            var nonClient = InputNonClientPointerSource.GetForWindowId(AppWindow.Id);
            var rects = TourChromeHelper.ComputePassthroughRects(
                Root,
                Root.XamlRoot.RasterizationScale,
                [ShortcutsHelpButton]);
            nonClient.SetRegionRects(NonClientRegionKind.Passthrough, rects);
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or ArgumentException) { }
    }

    private void RebuildGroupPicker()
    {
        _suppressSelectionChanged = true;
        try
        {
            if (_groups.Count == 0)
            {
                GroupPickerCombo.ItemsSource = Array.Empty<GroupComboEntry>();
                GroupPickerCombo.SelectedIndex = -1;
                GroupDiffSummaryText.Text = "";
                UpdateHeaderCounters();
                return;
            }

            _currentIndex = Math.Clamp(_currentIndex, 0, _groups.Count - 1);
            var entries = new GroupComboEntry[_groups.Count];
            for (int i = 0; i < _groups.Count; i++)
            {
                var g = _groups[i];
                string summary = FormatMatchSummary(g.MatchSummary);
                string label = $"{UiText.Format($"第 {i + 1:N0} 组 · {g.Members.Count:N0} 张")} · {summary}";
                entries[i] = new GroupComboEntry(i, label);
            }
            GroupPickerCombo.ItemsSource = entries;
            GroupPickerCombo.SelectedIndex = _currentIndex;
            UpdateHeaderCounters();
        }
        finally
        {
            _suppressSelectionChanged = false;
        }
    }

    private void UpdateHeaderCounters()
    {
        bool hasGroups = _groups.Count > 0;
        ProgressPillText.Text = hasGroups
            ? UiText.Format($"第 {_currentIndex + 1:N0} / {_groups.Count:N0} 组")
            : UiText.Get("已全部处理");
        ScanSummaryText.Text = UiText.Format($"已比较 {_options.ComparedCount:N0} / {_options.TotalCount:N0} 张预览 · 剩余 {_groups.Count:N0} 组");
        var resetVis = _ignoredPairCount > 0 ? Visibility.Visible : Visibility.Collapsed;
        ResetIgnoredButton.Visibility = resetVis;
        EmptyResetIgnoredButton.Visibility = resetVis;
        UpdateNavButtons();
    }

    private void UpdateNavButtons()
    {
        bool hasGroups = _groups.Count > 0;
        bool interactive = !_isBusy;
        GroupPickerCombo.IsEnabled = interactive && hasGroups;
        PrevGroupButton.IsEnabled = interactive && hasGroups && _currentIndex > 0;
        NextGroupButton.IsEnabled = interactive && hasGroups && _currentIndex + 1 < _groups.Count;
        SkipIgnoreButton.IsEnabled = interactive && hasGroups;
        ResetIgnoredButton.IsEnabled = interactive && _ignoredPairCount > 0;
        EmptyResetIgnoredButton.IsEnabled = interactive && _ignoredPairCount > 0;

        foreach (var card in _activeCards)
        {
            foreach (var ctrl in card.ActionControls)
                ctrl.IsEnabled = interactive;
        }
    }

    private SimilarMemberSnapshot BuildSnapshot(WallpaperInfo wallpaper)
    {
        string key = WorkshopWallpaperReference.ForWallpaper(wallpaper);
        _previewDimensions.TryGetValue(key, out var dims);
        long bytes = _options.ResolveDiskBytes(wallpaper);
        uint modified = SimilarWallpaperCompareModel.ResolveFileModifiedUnixFallback(
            wallpaper.ProjectJsonPath, wallpaper.LocalModifiedUnix);
        return new SimilarMemberSnapshot(
            Key: key,
            WorkshopId: WorkshopSubscriptions.IdOf(wallpaper),
            DisplayName: wallpaper.DisplayName,
            WallpaperType: wallpaper.WallpaperType,
            Rating: wallpaper.EffectiveArchiveRating,
            PreviewWidth: dims.Width,
            PreviewHeight: dims.Height,
            DiskBytes: bytes,
            LocalModifiedUnix: modified,
            CategorySummary: _options.ResolveCategorySummary(wallpaper),
            References: _options.ResolveReferences(wallpaper),
            IsFavorite: wallpaper.IsFavorite,
            IsApproved: wallpaper.IsApproved,
            ProjectJsonPath: wallpaper.ProjectJsonPath,
            PreviewPath: wallpaper.PreviewPath);
    }

    private void ReleaseActiveCards()
    {
        foreach (var card in _activeCards)
        {
            card.CoverImage.Source = null;
            card.Card.PointerEntered -= Card_PointerEntered;
            card.Card.PointerExited -= Card_PointerExited;
        }
        _activeCards.Clear();
        ComparisonsGrid.Children.Clear();
        ComparisonsGrid.RowDefinitions.Clear();
        ComparisonsGrid.ColumnDefinitions.Clear();
    }

    private void RenderCurrentGroup()
    {
        if (_isClosed) return;
        int myGeneration = ++_renderGeneration;
        ReleaseActiveCards();

        if (_groups.Count == 0)
        {
            CardsScrollViewer.Visibility = Visibility.Collapsed;
            EmptyStateCard.Visibility = Visibility.Visible;
            EmptyStateTitle.Text = UiText.Get("所有相似壁纸组已处理完毕");
            EmptyStateSubtitle.Text = _ignoredPairCount > 0
                ? UiText.Format($"当前仍有 {_ignoredPairCount:N0} 对已忽略的配对，可随时重置。")
                : UiText.Get("可以关闭窗口继续浏览壁纸库。");
            GroupDiffSummaryText.Text = "";
            UpdateHeaderCounters();
            return;
        }

        CardsScrollViewer.Visibility = Visibility.Visible;
        EmptyStateCard.Visibility = Visibility.Collapsed;
        _currentIndex = Math.Clamp(_currentIndex, 0, _groups.Count - 1);
        UpdateHeaderCounters();

        var group = _groups[_currentIndex];
        var snapshots = group.Members.Select(BuildSnapshot).ToArray();
        var comparison = SimilarWallpaperCompareModel.Analyze(snapshots);
        GroupDiffSummaryText.Text = BuildDiffHeadline(comparison.Diffs);

        double viewportWidth = GetCardViewportWidth();
        int columns = SimilarWallpaperCompareModel.ComputeColumnCount(snapshots.Length, viewportWidth);
        _lastColumnCount = columns;
        ComparisonsGrid.MaxWidth = columns >= 3 ? 1480 : 1040;

        for (int c = 0; c < columns; c++)
            ComparisonsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        int rows = (snapshots.Length + columns - 1) / columns;
        for (int r = 0; r < rows; r++)
            ComparisonsGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var chromeRim = _glassRimBrush is not null && _lastThemeSignature?.Material.Translucent == true
            && _lastThemeSignature.Value.Material.Finish != WindowFinish.Solid
            ? (Brush)_glassRimBrush
            : _borderHairlineBrush;

        for (int i = 0; i < snapshots.Length; i++)
        {
            var cardRefs = BuildComparisonCard(
                group.Members[i],
                snapshots[i],
                comparison.Members[i],
                comparison.Diffs,
                memberIndex: i,
                chromeRim,
                myGeneration);
            Grid.SetColumn(cardRefs.Card, i % columns);
            Grid.SetRow(cardRefs.Card, i / columns);
            ComparisonsGrid.Children.Add(cardRefs.Card);
            _activeCards.Add(cardRefs);
        }

        UpdateCardCoverDimensions();
        UpdateNavButtons();
    }

    private void PrevGroupButton_Click(object sender, RoutedEventArgs e) => StepGroup(-1);
    private void NextGroupButton_Click(object sender, RoutedEventArgs e) => StepGroup(1);

    private void StepGroup(int delta)
    {
        if (_isClosed || _isBusy || _groups.Count == 0) return;
        int next = Math.Clamp(_currentIndex + delta, 0, _groups.Count - 1);
        if (next == _currentIndex) return;
        _currentIndex = next;
        _suppressSelectionChanged = true;
        try { GroupPickerCombo.SelectedIndex = _currentIndex; }
        finally { _suppressSelectionChanged = false; }
        RenderCurrentGroup();
    }

    private void GroupPickerCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressSelectionChanged || _isClosed || _isBusy || GroupPickerCombo.SelectedIndex < 0) return;
        _currentIndex = Math.Clamp(GroupPickerCombo.SelectedIndex, 0, Math.Max(0, _groups.Count - 1));
        RenderCurrentGroup();
    }

    private void SkipIgnoreButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isClosed || _isBusy || _currentIndex < 0 || _currentIndex >= _groups.Count) return;
        var refs = _groups[_currentIndex].Members
            .Select(WorkshopWallpaperReference.ForWallpaper)
            .ToArray();
        _ignoredPairCount = SimilarIgnoreStore.AddGroupPairs(_options.ProfileDirectory, refs);
        _groups.RemoveAt(_currentIndex);
        if (_groups.Count > 0)
            _currentIndex = Math.Clamp(_currentIndex, 0, _groups.Count - 1);
        RebuildGroupPicker();
        RenderCurrentGroup();
        SetStatus(UiText.Get("已将本组标记为“并非相似”并切换至下一组。"));
    }

    private void ResetIgnoredButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isClosed || _isBusy) return;
        SimilarIgnoreStore.Clear(_options.ProfileDirectory);
        _ignoredPairCount = 0;
        UpdateHeaderCounters();
        if (_groups.Count == 0) RenderCurrentGroup();
        SetStatus(UiText.Get("已清空忽略记录"));
        _options.ShowToast?.Invoke(UiText.Get("相似壁纸对比"), UiText.Get("已清空忽略记录"));
    }

    private void EmptyCloseButton_Click(object sender, RoutedEventArgs e) => Close();

    private void Root_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (_isClosed || _isDialogOpen || GroupPickerCombo.IsDropDownOpen || ShortcutHelpDialog.IsOpenFor(Root.XamlRoot)) return;
        if (e.Key == VirtualKey.F1)
        {
            e.Handled = true;
            _ = ShortcutHelpDialog.ShowAsync(Root.XamlRoot, "相似壁纸对比",
            [
                ("← / →", "切换上一组或下一组相似壁纸"),
                ("Esc", "关闭相似壁纸对比窗口"),
                ("F1", "打开本快捷键一览")
            ]);
            return;
        }
        var focused = Root.XamlRoot is not null ? FocusManager.GetFocusedElement(Root.XamlRoot) : null;
        if (focused is TextBox or PasswordBox or RichEditBox) return;

        if (e.Key == VirtualKey.Left)
        {
            e.Handled = true;
            StepGroup(-1);
        }
        else if (e.Key == VirtualKey.Right)
        {
            e.Handled = true;
            StepGroup(1);
        }
        else if (e.Key == VirtualKey.Escape)
        {
            e.Handled = true;
            Close();
        }
    }

    private async Task KeepOnlyMemberAsync(int keepIndex)
    {
        if (_isClosed || _isBusy || _currentIndex < 0 || _currentIndex >= _groups.Count) return;
        var members = _groups[_currentIndex].Members;
        if (keepIndex < 0 || keepIndex >= members.Count) return;

        var snapshots = members.Select(BuildSnapshot).ToArray();
        var plan = SimilarWallpaperCompareModel.BuildKeepOnlyPlan(snapshots, keepIndex);
        if (!plan.CanExecute)
        {
            SetStatus(UiText.Get("其余项没有可退订的 Steam 工坊订阅。"));
            return;
        }

        var targetsByKey = new Dictionary<string, WallpaperInfo>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < members.Count; i++)
            targetsByKey[snapshots[i].Key] = members[i];

        var targetWallpapers = plan.ToUnsubscribe
            .Select(s => targetsByKey.TryGetValue(s.Key, out var wp) ? wp : null)
            .OfType<WallpaperInfo>()
            .ToArray();

        if (!await ConfirmKeepOnlyAsync(plan)) return;
        await ExecuteUnsubscribeAsync(targetWallpapers, plan.EstimatedBytesFreed);
    }

    private async Task UnsubscribeSingleMemberAsync(WallpaperInfo wallpaper)
    {
        if (_isClosed || _isBusy) return;
        var snapshot = BuildSnapshot(wallpaper);
        if (snapshot.WorkshopId == 0) return;
        if (!await ConfirmSingleUnsubscribeAsync(snapshot)) return;
        await ExecuteUnsubscribeAsync([wallpaper], snapshot.DiskBytes);
    }

    private async Task<bool> ConfirmKeepOnlyAsync(SimilarKeepOnlyPlan plan)
    {
        if (_isClosed || Root.XamlRoot is not { } root) return false;
        var body = new StackPanel { Spacing = 8, MaxWidth = 480 };
        body.Children.Add(new TextBlock
        {
            Text = UiText.Format($"将保留：{plan.KeepMember.DisplayName}"),
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap
        });

        string previewList = string.Join("\n", plan.ToUnsubscribe.Take(6).Select(m =>
        {
            string size = m.DiskBytes > 0 ? $" · {WallpaperDiskSize.FormatCompact(m.DiskBytes)}" : "";
            return $"• {m.DisplayName}{size}";
        }));
        if (plan.ToUnsubscribe.Length > 6)
            previewList += "\n" + UiText.Format($"另有 {plan.ToUnsubscribe.Length - 6:N0} 张");

        string freedText = plan.EstimatedBytesFreed > 0
            ? " " + UiText.Format($"（预计释放 {WallpaperDiskSize.FormatCompact(plan.EstimatedBytesFreed)}）")
            : "";
        body.Children.Add(new TextBlock
        {
            Text = UiText.Format($"将从当前 Steam 账号退订其余 {plan.ToUnsubscribe.Length:N0} 张壁纸") + freedText + "：",
            TextWrapping = TextWrapping.Wrap
        });
        body.Children.Add(new TextBlock { Text = previewList, TextWrapping = TextWrapping.Wrap, Opacity = 0.92 });

        if (plan.SkippedLocalCount > 0)
        {
            body.Children.Add(new TextBlock
            {
                Text = UiText.Format($"另含 {plan.SkippedLocalCount:N0} 张本地或第三方来源壁纸，不会被退订。"),
                TextWrapping = TextWrapping.Wrap,
                FontSize = 12,
                Opacity = 0.85
            });
        }
        if (plan.ReferencedWarnings.Length > 0)
        {
            body.Children.Add(new TextBlock
            {
                Text = UiText.Get("以下列表中的引用将失效：") + "\n" + string.Join("\n", plan.ReferencedWarnings.Select(r => $"• {r}")),
                TextWrapping = TextWrapping.Wrap,
                FontSize = 12,
                Foreground = _warnBrush
            });
        }
        body.Children.Add(new TextBlock
        {
            Text = UiText.Get("已保存的 AI 分类会保留。重新下载同一工坊 ID 时自动恢复。"),
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12,
            Opacity = 0.8
        });

        var dialog = new ContentDialog
        {
            XamlRoot = root,
            RequestedTheme = Root.RequestedTheme,
            Title = UiText.Get("确认保留此张并退订其余"),
            Content = body,
            PrimaryButtonText = UiText.Format($"从 Steam 退订其余 {plan.ToUnsubscribe.Length:N0} 张"),
            CloseButtonText = UiText.Get("取消"),
            DefaultButton = ContentDialogButton.Close
        };

        _isDialogOpen = true;
        try { return await dialog.ShowAsync() == ContentDialogResult.Primary; }
        catch (COMException) { return false; }
        finally { _isDialogOpen = false; }
    }

    private async Task<bool> ConfirmSingleUnsubscribeAsync(SimilarMemberSnapshot snapshot)
    {
        if (_isClosed || Root.XamlRoot is not { } root) return false;
        var body = new StackPanel { Spacing = 8, MaxWidth = 460 };
        body.Children.Add(new TextBlock
        {
            Text = UiText.Format($"将从当前 Steam 账号取消订阅：{snapshot.DisplayName}"),
            TextWrapping = TextWrapping.Wrap
        });
        if (snapshot.References.Length > 0)
        {
            body.Children.Add(new TextBlock
            {
                Text = UiText.Get("这张壁纸正被以下列表引用：") + "\n" + string.Join("\n", snapshot.References.Select(r => $"• {r}")),
                TextWrapping = TextWrapping.Wrap,
                Foreground = _warnBrush
            });
            body.Children.Add(new TextBlock
            {
                Text = UiText.Get("退订后这些列表中的条目将失效，确定继续退订吗？"),
                TextWrapping = TextWrapping.Wrap,
                Opacity = 0.88
            });
        }
        body.Children.Add(new TextBlock
        {
            Text = UiText.Get("已保存的 AI 分类会保留。重新下载同一工坊 ID 时自动恢复。"),
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12,
            Opacity = 0.8
        });

        var dialog = new ContentDialog
        {
            XamlRoot = root,
            RequestedTheme = Root.RequestedTheme,
            Title = UiText.Get("取消 Steam 工坊订阅"),
            Content = body,
            PrimaryButtonText = UiText.Get("取消订阅"),
            CloseButtonText = UiText.Get("返回"),
            DefaultButton = ContentDialogButton.Close
        };

        _isDialogOpen = true;
        try { return await dialog.ShowAsync() == ContentDialogResult.Primary; }
        catch (COMException) { return false; }
        finally { _isDialogOpen = false; }
    }

    private async Task ExecuteUnsubscribeAsync(IReadOnlyList<WallpaperInfo> targets, long estimatedFreedBytes)
    {
        if (_isClosed || _isBusy || targets.Count == 0) return;
        SetBusy(true, UiText.Format($"正在取消工坊订阅（0 / {targets.Count:N0}）…"));
        try
        {
            var progress = new Progress<string>(status =>
            {
                if (!_isClosed) SetStatus(status);
            });
            var result = await _options.UnsubscribeAsync(targets, progress, _windowCts.Token);
            if (_isClosed) return;

            var removedItems = targets
                .Where(w => result.Succeeded.Contains(WorkshopSubscriptions.IdOf(w)))
                .ToList();

            int recycledCount = 0;
            int recycleFailedCount = 0;
            var absentOrphans = targets
                .Select(w => (Wallpaper: w, Id: WorkshopSubscriptions.IdOf(w), Folder: WorkshopSubscriptions.TryResolveSafeOrphanWorkshopFolder(w)))
                .Where(item => item.Id != 0 && result.AlreadyAbsent.Contains(item.Id) && item.Folder is not null)
                .ToArray();
            if (absentOrphans.Length > 0 && Content.XamlRoot is not null && !_isDialogOpen)
            {
                string orphanPreview = string.Join("\n", absentOrphans.Take(4).Select(item => item.Wallpaper.ToString()));
                if (absentOrphans.Length > 4) orphanPreview += UiText.Format($"\n另有 {absentOrphans.Length - 4:N0} 张");
                var orphanDialog = new ContentDialog
                {
                    Title = UiText.Get("清理残留文件夹"),
                    Content = new TextBlock
                    {
                        Text = UiText.Format($"有 {absentOrphans.Length:N0} 项在 Steam 中早已退订，但本地仍有残留文件夹；是否将残留文件夹移入回收站并从画廊移除？\n\n{orphanPreview}"),
                        TextWrapping = TextWrapping.Wrap,
                        FontSize = 13
                    },
                    PrimaryButtonText = UiText.Get("移入回收站"),
                    CloseButtonText = UiText.Get("暂不清理"),
                    DefaultButton = ContentDialogButton.Close,
                    XamlRoot = Content.XamlRoot,
                    RequestedTheme = Root.RequestedTheme
                };
                _isDialogOpen = true;
                ContentDialogResult orphanChoice;
                try { orphanChoice = await orphanDialog.ShowAsync(); }
                catch (COMException) { orphanChoice = ContentDialogResult.None; }
                finally { _isDialogOpen = false; }

                if (orphanChoice == ContentDialogResult.Primary && !_isClosed)
                {
                    var recycledFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    var failedFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var orphan in absentOrphans)
                    {
                        string folder = orphan.Folder!;
                        if (!recycledFolders.Contains(folder) && !failedFolders.Contains(folder))
                        {
                            if (WorkshopSubscriptions.TryMoveOrphanFolderToRecycleBin(folder, orphan.Id, out _))
                                recycledFolders.Add(folder);
                            else
                                failedFolders.Add(folder);
                        }
                    }

                    recycledCount = recycledFolders.Count;
                    recycleFailedCount = failedFolders.Count;
                    foreach (var orphan in absentOrphans)
                    {
                        if (recycledFolders.Contains(orphan.Folder!))
                            removedItems.Add(orphan.Wallpaper);
                    }
                }
            }

            if (removedItems.Count > 0)
            {
                _options.OnWallpapersRemoved?.Invoke(removedItems);
                var removedPaths = new HashSet<string>(
                    removedItems.Select(w => w.ProjectJsonPath).OfType<string>(),
                    StringComparer.OrdinalIgnoreCase);
                var removedIds = new HashSet<ulong>(
                    removedItems.Select(WorkshopSubscriptions.IdOf).Where(id => id != 0));
                var prune = SimilarWallpaperCompareModel.PruneRemoved(
                    _groups,
                    w => w.ProjectJsonPath,
                    WorkshopSubscriptions.IdOf,
                    removedPaths,
                    removedIds,
                    _currentIndex);
                _currentIndex = prune.NextIndex;
                RebuildGroupPicker();
                RenderCurrentGroup();
            }

            string freedSuffix = estimatedFreedBytes > 0 && removedItems.Count == targets.Count
                ? " " + UiText.Format($"（预计释放 {WallpaperDiskSize.FormatCompact(estimatedFreedBytes)}）")
                : "";
            var summaryParts = new List<string>
            {
                UiText.Format($"Steam 已确认取消 {result.Succeeded.Count:N0} 项。") + freedSuffix
            };
            if (result.AlreadyAbsent.Count > 0)
                summaryParts.Add(UiText.Format($"{result.AlreadyAbsent.Count:N0} 项原本未订阅。"));
            if (recycledCount > 0)
                summaryParts.Add(UiText.Format($"已移入回收站并移除残留 {recycledCount:N0} 项。"));
            if (recycleFailedCount > 0)
                summaryParts.Add(UiText.Format($"{recycleFailedCount:N0} 项残留文件夹清理失败。"));
            if (result.Unconfirmed.Count > 0)
                summaryParts.Add(UiText.Format($"{result.Unconfirmed.Count:N0} 项未收到 Steam 的成功确认。"));
            if (result.NotAttempted.Count > 0)
                summaryParts.Add(UiText.Format($"{result.NotAttempted.Count:N0} 项未提交。"));

            string finalMessage = string.Concat(summaryParts);
            SetStatus(finalMessage);
            _options.ShowToast?.Invoke(UiText.Get("取消订阅结果"), finalMessage);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (!_isClosed)
            {
                SetStatus(ex.Message);
                _options.ShowToast?.Invoke(UiText.Get("取消订阅未完成"), ex.Message);
            }
        }
        finally
        {
            if (!_isClosed) SetBusy(false);
        }
    }

    private void SetBusy(bool busy, string? statusText = null)
    {
        _isBusy = busy;
        BusyRing.IsActive = busy;
        BusyRing.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        if (statusText is not null) StatusTextBlock.Text = statusText;
        UpdateNavButtons();
    }

    private void SetStatus(string text)
    {
        StatusTextBlock.Text = text;
        ToolTipService.SetToolTip(StatusTextBlock, text);
    }

    private static string BuildDiffHeadline(SimilarGroupDiffFlags diffs)
    {
        var items = new List<string>();
        if (diffs.SizeDiff) items.Add(UiText.Get("大小"));
        if (diffs.TypeDiff) items.Add(UiText.Get("类型"));
        if (diffs.ResolutionDiff) items.Add(UiText.Get("预览"));
        if (diffs.RatingDiff) items.Add(UiText.Get("分级"));
        if (diffs.ModifiedDiff) items.Add(UiText.Get("修改时间"));
        if (diffs.CategoryDiff) items.Add(UiText.Get("归属"));
        if (items.Count == 0)
            return UiText.Get("关键参数基本一致");
        string diffSummary = string.Join(" / ", items);
        return UiText.Format($"本组差异：{diffSummary}");
    }

    private static string FormatMatchSummary(SimilarGroupMatchSummary summary) => summary switch
    {
        SimilarGroupMatchSummary.FullFrame => UiText.Get("整图相似"),
        SimilarGroupMatchSummary.CroppedOrFramed => UiText.Get("裁切或黑边相似"),
        SimilarGroupMatchSummary.Mixed => UiText.Get("混合匹配"),
        _ => ""
    };

    private static string WallpaperTypeLabel(string? type) => (type ?? "").Trim().ToLowerInvariant() switch
    {
        "scene" => UiText.Get("场景"),
        "video" => UiText.Get("视频"),
        "web" => UiText.Get("网页"),
        "application" => UiText.Get("应用程序"),
        "preset" => UiText.Get("预设"),
        "image" => UiText.Get("图片"),
        _ => ""
    };

    private void OnAppWindowClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (args.Cancel) return;
        _isClosed = true;
        WindowMaterialHelper.ClearTitleBarSafely(this);
    }

    private void Window_Closed(object sender, WindowEventArgs args)
    {
        _isClosed = true;
        AppWindow.Closing -= OnAppWindowClosing;
        _renderGeneration++;
        try { _windowCts.Cancel(); } catch (ObjectDisposedException) { }

        _textShadowHelper?.Dispose();
        _textShadowHelper = null;
        ReleaseActiveCards();

        Root.Loaded -= Root_Loaded;
        Root.SizeChanged -= Root_SizeChanged;
        Root.PreviewKeyDown -= Root_PreviewKeyDown;
        CardsScrollViewer.SizeChanged -= CardsScrollViewer_SizeChanged;
        ThemeService.Active.ThemeChanged -= OnThemeChanged;
        RatingLabels.ModeChanged -= OnRatingModeChanged;
        Closed -= Window_Closed;

        // Mandatory per-HWND liquid-glass teardown (never affects MainWindow)
        WindowMaterialHelper.Detach(this, ref _backdrop);
        _windowCts.Dispose();
    }
}
