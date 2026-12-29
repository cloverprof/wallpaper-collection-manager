using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI;
using Microsoft.UI.Composition;
using Microsoft.UI.Input;
using Microsoft.UI.Text;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using WallArchivist.Classification;
using WallArchivist.Services;
using Windows.Graphics;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using Windows.System;
using Windows.UI;
using WinRT.Interop;

namespace WallArchivist.Views;

internal sealed class RandomPickDeckOptions
{
    public required IReadOnlyList<WallpaperInfo> MainFilterPool { get; init; }
    public required Func<IReadOnlyList<WallpaperInfo>> GetEntireLibrary { get; init; }
    public required Func<ClassificationIndex?> GetClassificationIndex { get; init; }
    public required Func<IReadOnlyDictionary<string, VisualStyleEntry>?> GetVisualStyles { get; init; }
    public required Func<IReadOnlyList<(string Id, string Name, HashSet<string> MemberKeys)>> GetWallpaperSets { get; init; }
    public required string ScopeLabel { get; init; }
    public required bool IsFiltered { get; init; }
    public required RandomPickDeckService DeckService { get; init; }
    public required QuickPkSession PkSession { get; init; }
    public required Action<WallpaperInfo, int> ApplyWallpaper { get; init; }
    public required Func<WallpaperInfo, bool> ToggleFavorite { get; init; }
    public required Action<WallpaperInfo> LocateInMainList { get; init; }
    public required Func<IReadOnlyList<string>> GetGroups { get; init; }
    public required Action<WallpaperInfo, string> AddToGroup { get; init; }
    public required Func<IReadOnlyList<MonitorInfo>> GetMonitors { get; init; }
    public required Func<WallpaperInfo, string?> FormatSizeBadge { get; init; }
    public bool StartInPkMode { get; init; }
}

/// <summary>
/// Interactive Random Pick Deck &amp; Quick 1v1 PK Selector window ("壁纸盲盒 / 随机抽卡精选").
/// Enforces bounded preview decoding (640px for deck cards, 960px for PK duel cards)
/// and deterministically clears all Image.Source references on reroll, mode switch, and close.
/// </summary>
public sealed partial class RandomPickDeckWindow : Window
{
    private const int DeckDecodeWidth = 640;
    private const int PkDecodeWidth = 960;

    private readonly RandomPickDeckOptions _options;
    private readonly List<Image> _activeImages = [];
    private readonly List<(Grid Frame, double Ratio)> _aspectFrames = [];
    private readonly SolidColorBrush _transparentBrush = new(Colors.Transparent);
    // Unified cover corner badge spec: #B30A0F18, radius 4, white 11 SemiBold.
    private readonly SolidColorBrush _pillDarkBg = new(Color.FromArgb(0xB3, 0x0A, 0x0F, 0x18));
    private readonly SolidColorBrush _pillHairlineBorder = new(Color.FromArgb(0x40, 0xFF, 0xFF, 0xFF));
    private readonly SolidColorBrush _pillR18Bg = new(Color.FromArgb(0xD9, 0xB2, 0x2A, 0x3E));
    private readonly SolidColorBrush _pillUnplayedBg = new(Color.FromArgb(0xD9, 0x26, 0x80, 0x5C));
    private readonly SolidColorBrush _pillWhiteFg = new(Colors.White);
    private SystemBackdrop? _backdrop;
    private SecondaryThemeSignature? _lastThemeSignature;
    private TextShadowHelper? _textShadowHelper;
    private readonly SolidColorBrush _cardBrush = new(Color.FromArgb(81, 20, 27, 38));
    private readonly SolidColorBrush _cardHoverBrush = new(Color.FromArgb(108, 30, 40, 56));
    private readonly SolidColorBrush _cardSubtleBrush = new(Color.FromArgb(28, 255, 255, 255));
    private readonly SolidColorBrush _coverFallbackBrush = new(Color.FromArgb(180, 14, 18, 26));
    private readonly SolidColorBrush _cardBorderBrush = new(Color.FromArgb(52, 255, 255, 255));
    private readonly SolidColorBrush _hoverBorderBrush = new(WindowMaterialHelper.ToWinUiColor(CardLayoutSpec.HoverBorderDark));
    private readonly SolidColorBrush _textPrimaryBrush = new(Colors.White);
    private readonly SolidColorBrush _textSecondaryBrush = new(Color.FromArgb(230, 210, 218, 232));
    private LinearGradientBrush? _glassRimBrush;
    private LinearGradientBrush? _footerScrimBrush;
    private readonly SolidColorBrush _cardIconBtnBgBrush = new(Colors.Transparent);
    private CancellationTokenSource? _decodeCts;
    private InteractiveTourController? _tourController;
    private TourEntryChrome? _tourChrome;
    private int _renderGeneration;
    private int _poolRevision = 1;
    private int _deckPoolRevision;
    private int _pkPoolRevision;
    private int _deckRenderedBatchSize;
    private bool _isPkMode;
    private bool _unplayedFirst;
    private int _batchSize = RandomPickDeckService.DefaultBatchSize;
    private bool _isClosed;
    private bool _isHidden;
    private bool _allowRealClose;
    private bool _suppressPkHoverAnimation;

    internal bool IsHidden => _isHidden;
    private bool? _isTopStripTwoRows;
    private string _appliedFeedbackText = "";

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern nint SetWindowLongPtr(nint hwnd, int index, nint value);

    internal RandomPickDeckWindow(RandomPickDeckOptions options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _isPkMode = options.StartInPkMode;

        InitializeComponent();
        ConfigureWindowChrome();
        InitializeInteractiveTour();
        InitializePoolBuilderState();
        _currentPool = ResolveActivePool();
        ApplyLocalizedText();
        ApplyThemeResources();

        ThemeService.Active.ThemeChanged += OnThemeChanged;
        RatingLabels.ModeChanged -= OnRatingModeChanged;
        RatingLabels.ModeChanged += OnRatingModeChanged;
        Root.Loaded += Root_Loaded;
        Root.SizeChanged += Root_SizeChanged;
        TitleBarTourHost.SizeChanged += TitleBarTourHost_SizeChanged;
        Root.KeyDown += Root_KeyDown;
        AppWindow.Closing += OnAppWindowClosing;
        Closed += Window_Closed;

        UpdateModeVisuals();
        UpdateToggleStyles();
        UpdateScopeBadge();
        UpdateScopeButtonVisual();

        if (_currentPool.Count == 0)
        {
            _options.DeckService.PruneSlotsOutsidePool(_currentPool);
            _options.PkSession.Clear();
            ShowEmptyState();
        }
        else if (_isPkMode)
        {
            StartNewPk(playSound: false);
        }
        else
        {
            _options.DeckService.DrawInitial(_currentPool, _batchSize, _unplayedFirst);
            _deckPoolRevision = _poolRevision;
            _deckRenderedBatchSize = _batchSize;
            RenderDeck();
        }
    }

    private void InitializeInteractiveTour()
    {
        _tourController = new InteractiveTourController(
            Root,
            tourId: "random-pick-deck",
            profileDirectory: LocalDataPaths.ProfileDirectory,
            options: new InteractiveTourOptions(CaptionTopClearance: 44.0));
        _tourChrome = TourChromeHelper.CreateEntry(
            tourId: "random-pick-deck",
            profileDirectory: LocalDataPaths.ProfileDirectory,
            startTourAction: StartInteractiveTour,
            interactionDismissScope: Root,
            compact: false);
        _tourChrome.HintPill.SizeChanged += TitleBarTourHost_SizeChanged;
        TitleBarTourHost.Children.Add(_tourChrome.Root);
    }

    private void Root_Loaded(object sender, RoutedEventArgs e)
    {
        if (_isClosed) return;
        if (!ThemeService.Active.IsHighContrast)
            (_isPkMode ? PkModeButton : DeckModeButton).Focus(FocusState.Pointer);
        UpdateTitleBarPassthroughRects();
        _tourChrome?.ScheduleFirstVisitHintIfUnseen();
    }

    private void Root_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_isClosed) return;
        UpdateTitleBarPassthroughRects();
    }

    private void TitleBarTourHost_SizeChanged(object sender, SizeChangedEventArgs e) =>
        UpdateTitleBarPassthroughRects();

    private void UpdateTitleBarPassthroughRects()
    {
        if (_isClosed || _tourChrome is null || !Root.IsLoaded || Root.XamlRoot is null)
            return;
        try
        {
            var nonClient = InputNonClientPointerSource.GetForWindowId(AppWindow.Id);
            var rects = TourChromeHelper.ComputePassthroughRects(
                Root,
                Root.XamlRoot.RasterizationScale,
                ModeSwitchCard,
                _tourChrome.Root);
            nonClient.SetRegionRects(NonClientRegionKind.Passthrough, rects);
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or ArgumentException)
        {
            // Ignore transient window teardown or DPI transition errors
        }
    }

    private void StartInteractiveTour()
    {
        if (_isClosed || _tourController is null) return;
        _tourChrome?.DismissHint(markSeen: true);

        var steps = new InteractiveTourStep[]
        {
            new(
                Id: "deck-mode",
                Title: UiText.Get("选择模式与数量"),
                Body: UiText.Get("切换抽一批或二选一对比，并设定每次抽取数量。"),
                ResolveTarget: () => TopStripGroup1),
            new(
                Id: "deck-scope",
                Title: UiText.Get("限定抽取范围"),
                Body: UiText.Get("按作品、角色、壁纸集或色调与画风自由组合抽取范围。"),
                ResolveTarget: () => ScopeDrawerButton),
            new(
                Id: "deck-draw",
                Title: UiText.Get("锁定后换掉其余"),
                Body: UiText.Get("锁定喜欢的卡片后点击换一批，按空格或 R 也可快速重抽。"),
                ResolveTarget: () => PrimaryActionButton)
        };

        _tourController.Start(steps);
    }

    private static bool ArePoolsEquivalent(IReadOnlyList<WallpaperInfo> a, IReadOnlyList<WallpaperInfo> b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a.Count != b.Count) return false;
        var set = new HashSet<string>(a.Count, StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < a.Count; i++)
        {
            string key = WallpaperUsageHistoryStore.NormalizeKey(a[i]?.ProjectJsonPath);
            if (key.Length > 0) set.Add(key);
        }
        int matched = 0;
        var seenB = new HashSet<string>(b.Count, StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < b.Count; i++)
        {
            string key = WallpaperUsageHistoryStore.NormalizeKey(b[i]?.ProjectJsonPath);
            if (key.Length == 0 || !seenB.Add(key)) continue;
            if (!set.Contains(key)) return false;
            matched++;
        }
        return matched == set.Count;
    }

    private void EnsureDeckSyncedToPool(bool showPruneFeedback)
    {
        bool needsSync = _deckPoolRevision != _poolRevision
            || _options.DeckService.Slots.Count == 0
            || _deckRenderedBatchSize != _batchSize;
        if (!needsSync) return;

        if (_options.DeckService.Slots.Count > 0)
        {
            int prunedPins = _options.DeckService.PruneSlotsOutsidePool(_currentPool);
            _options.DeckService.RerollUnpinned(_currentPool, _batchSize, _unplayedFirst);
            if (showPruneFeedback && prunedPins > 0)
                _appliedFeedbackText = UiText.Format($"已移出 {prunedPins} 张不在新范围内的锁定壁纸");
        }
        else
        {
            _options.DeckService.DrawInitial(_currentPool, _batchSize, _unplayedFirst);
        }

        _deckPoolRevision = _poolRevision;
        _deckRenderedBatchSize = _batchSize;
    }

    private void EnsurePkSyncedToPool(bool restartIfComplete)
    {
        bool needsRestart = _pkPoolRevision != _poolRevision
            || _options.PkSession.IsEmpty
            || !_options.PkSession.IsConsistentWithPool(_currentPool)
            || (restartIfComplete && _options.PkSession.IsComplete);
        if (!needsRestart) return;

        _options.PkSession.Start(_currentPool, _unplayedFirst);
        _pkPoolRevision = _poolRevision;
    }

    internal void ShowAndRefresh(IReadOnlyList<WallpaperInfo> mainFilterPool, string scopeLabel, bool isFiltered, bool? switchToPk = null)
    {
        if (_isClosed) return;
        if (_isHidden)
        {
            _isHidden = false;
            RatingLabels.ModeChanged -= OnRatingModeChanged;
            RatingLabels.ModeChanged += OnRatingModeChanged;
            MemoryTrimHelper.RegisterWindowOpened();
            ApplyThemeResources();
            UpdatePool(mainFilterPool, scopeLabel, isFiltered, switchToPk);
            AppWindow.Show();
            WindowMaterialHelper.BringToFront(this);
            return;
        }
        UpdatePool(mainFilterPool, scopeLabel, isFiltered, switchToPk);
        WindowMaterialHelper.BringToFront(this);
    }

    private void HideForReuse()
    {
        if (_isClosed || _isHidden) return;
        _isHidden = true;
        RatingLabels.ModeChanged -= OnRatingModeChanged;
        ReleaseActiveImages();
        DeckGridHost.Children.Clear();
        PkLeftCardHost.Child = null;
        PkRightCardHost.Child = null;
        PkWinnerCardHost.Child = null;
        _poolContentHost?.Children.Clear();
        SetPoolDrawerOpen(false);
        _textShadowHelper?.Clear();
        WindowMaterialHelper.SuspendForHide(this);
        _lastThemeSignature = null;
        AppWindow.Hide();
        MemoryTrimHelper.RegisterWindowClosed(compactLoh: true);
    }

    internal void ForceClose()
    {
        _allowRealClose = true;
        if (_isClosed) return;
        try { Close(); }
        catch (Exception ex) when (ex is COMException or InvalidOperationException) { }
    }

    internal void UpdatePool(IReadOnlyList<WallpaperInfo> mainFilterPool, string scopeLabel, bool isFiltered, bool? switchToPk = null)
    {
        if (_isClosed) return;
        var previousPool = _currentPool;
        _mainFilterPool = mainFilterPool;
        _mainIsFiltered = isFiltered;
        _scopeLabel = scopeLabel;
        _isFiltered = _poolFilter.BaseMode == DeckPoolBaseMode.CurrentMainFilter
            ? _mainIsFiltered
            : _poolFilter.BaseMode == DeckPoolBaseMode.CustomPool && _poolFilter.HasAnyCustomSelection;
        RebuildPoolCatalog();
        _currentPool = ResolveActivePool();
        if (!ArePoolsEquivalent(previousPool, _currentPool))
            _poolRevision++;

        UpdateScopeBadge();
        UpdateScopeButtonVisual();
        if (_isPoolDrawerOpen) RefreshPoolDrawerContent();

        if (switchToPk is { } pk && pk != _isPkMode)
        {
            _isPkMode = pk;
            UpdateModeVisuals();
        }

        if (_currentPool.Count == 0)
        {
            _options.DeckService.PruneSlotsOutsidePool(_currentPool);
            _options.PkSession.Clear();
            ShowEmptyState();
            return;
        }

        EmptyStatePanel.Visibility = Visibility.Collapsed;
        DeckScrollViewer.Visibility = _isPkMode ? Visibility.Collapsed : Visibility.Visible;
        PkArenaPanel.Visibility = _isPkMode ? Visibility.Visible : Visibility.Collapsed;
        if (_isPkMode)
        {
            EnsurePkSyncedToPool(restartIfComplete: true);
            RenderPk();
        }
        else
        {
            EnsureDeckSyncedToPool(showPruneFeedback: true);
            RenderDeck();
        }
    }

    private IReadOnlyList<WallpaperInfo> _mainFilterPool = [];
    private IReadOnlyList<WallpaperInfo> _currentPool = [];
    private string _scopeLabel = "";
    private bool _mainIsFiltered;
    private bool _isFiltered;

    private void ConfigureWindowChrome()
    {
        Title = UiText.Get("随机抽选");
        _mainFilterPool = _options.MainFilterPool;
        _currentPool = _options.MainFilterPool;
        _scopeLabel = _options.ScopeLabel;
        _mainIsFiltered = _options.IsFiltered;
        _isFiltered = _options.IsFiltered;

        var owner = App.Current.MainWindow;
        var ownerHwnd = WindowNative.GetWindowHandle(owner);
        var hwnd = WindowNative.GetWindowHandle(this);

        // Finish presenter, icon, titlebar, owner HWND, and placement BEFORE attaching SystemBackdrop
        // (done once in ApplyThemeResources) so DWM creates the acrylic surface once with zero black frames.
        var presenter = OverlappedPresenter.Create();
        presenter.IsMinimizable = true;
        presenter.IsMaximizable = true;
        presenter.IsResizable = true;
        AppWindow.SetPresenter(presenter);
        AppWindow.IsShownInSwitchers = true;

        WindowMaterialHelper.ApplySharedIcon(this, App.AppIconPath);

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(TitleBarArea);

        // Keep window owned by main window (non-modal so "Locate in main list" works immediately).
        _ = SetWindowLongPtr(hwnd, -8, ownerHwnd);

        WindowMaterialHelper.PositionSecondaryWindow(
            this, owner,
            preferredWidthDip: 1120, preferredHeightDip: 740,
            minWidthDip: 820, minHeightDip: 560);
    }

    private void UpdateTitleBarCaptionColors() =>
        WindowMaterialHelper.ApplyTitleBarColors(this, _textPrimaryBrush.Color);

    private void ApplyLocalizedText()
    {
        WindowTitleText.Text = UiText.Get("随机抽选");
        DeckModeLabel.Text = UiText.Get("抽一批挑选");
        PkModeLabel.Text = UiText.Get("二选一对比");
        BatchSizeLabel.Text = UiText.Get("每次抽");
        UnplayedFirstLabel.Text = UiText.Get("未用优先");
        ToolTipService.SetToolTip(UnplayedFirstToggle, UiText.Get("优先抽取尚未使用或较久未使用的壁纸。"));
        ToolTipService.SetToolTip(CustomBatchSizeBox, UiText.Get("输入自定义数量（1–48），回车应用。"));
        PkSkipPairLabel.Text = UiText.Get("换一对 (S)");
        PkRestartLabel.Text = UiText.Get("重新开始 (R)");
        PkPlayAgainLabel.Text = UiText.Get("再来一轮");
        PkBackToDeckLabel.Text = UiText.Get("回到抽一批");
        PkWinnerHeading.Text = UiText.Get("最终入选壁纸");
        EmptyStateTitle.Text = UiText.Get("当前范围没有可抽取的壁纸");
        EmptyStateSubtitle.Text = UiText.Get("请放宽主界面筛选条件或切换文件夹后重试。");
        AutomationProperties.SetName(DeckModeButton, DeckModeLabel.Text);
        AutomationProperties.SetName(PkModeButton, PkModeLabel.Text);
        AutomationProperties.SetName(UnplayedFirstToggle, UnplayedFirstLabel.Text);
    }

    private void OnLiveGlassChanged()
    {
        if (_isClosed || _isHidden) return;
        // Owned surface brushes update in-place; never tear down and re-decode active deck/PK images on live-glass attach.
        ApplyThemeResources();
    }

    private bool ApplyThemeResources()
    {
        var theme = ThemeService.Active;
        var signature = WindowMaterialHelper.CaptureSecondaryThemeSignature(theme, this);
        if (_lastThemeSignature == signature)
            return false;

        WindowMaterialHelper.Sync(this, Root, ref _backdrop, OnLiveGlassChanged);
        signature = WindowMaterialHelper.CaptureSecondaryThemeSignature(theme, this);
        _lastThemeSignature = signature;
        var palette = WindowMaterialHelper.ComputeSurfacePalette(signature);
        WindowMaterialHelper.SetBrushColor(_cardBrush, palette.Card);
        WindowMaterialHelper.SetBrushColor(_cardHoverBrush, palette.CardHover);
        WindowMaterialHelper.SetBrushColor(_cardSubtleBrush, palette.PanelSubtle);
        WindowMaterialHelper.SetBrushColor(_cardIconBtnBgBrush, Colors.Transparent);
        WindowMaterialHelper.SetBrushColor(_coverFallbackBrush, palette.CoverFallback);
        WindowMaterialHelper.SetBrushColor(_cardBorderBrush, palette.BorderHairline);
        WindowMaterialHelper.SetBrushColor(_hoverBorderBrush, palette.IsLight ? CardLayoutSpec.HoverBorderLight : CardLayoutSpec.HoverBorderDark);
        WindowMaterialHelper.SetBrushColor(_textPrimaryBrush, palette.TextPrimary);
        WindowMaterialHelper.SetBrushColor(_textSecondaryBrush, palette.TextSecondary);

        if (theme.IsHighContrast)
        {
            var hcBg = ThemeService.Brush("BackgroundBrush").Color;
            var hcFg = ThemeService.Brush("TextPrimaryBrush").Color;
            var hcAccent = ThemeService.Brush("PrimaryBrush").Color;
            _pillDarkBg.Color = hcBg;
            _pillR18Bg.Color = hcAccent;
            _pillUnplayedBg.Color = hcAccent;
            _pillWhiteFg.Color = hcFg;
            _pillHairlineBorder.Color = hcFg;
        }
        else
        {
            _pillDarkBg.Color = Color.FromArgb(0xB3, 0x0A, 0x0F, 0x18);
            _pillR18Bg.Color = Color.FromArgb(0xD9, 0xB2, 0x2A, 0x3E);
            _pillUnplayedBg.Color = Color.FromArgb(0xD9, 0x26, 0x80, 0x5C);
            _pillWhiteFg.Color = Colors.White;
            _pillHairlineBorder.Color = Color.FromArgb(0x40, 0xFF, 0xFF, 0xFF);
        }

        Typography.SetNumeralAlignment(Root, FontNumeralAlignment.Tabular);

        var rim = WindowMaterialHelper.UpdateGlassRimBrush(
            ref _glassRimBrush, palette.IsTranslucent, palette.IsLight, _cardBorderBrush);
        TopStripCard.Background = _cardBrush;
        TopStripCard.BorderBrush = rim;
        ModeSwitchCard.Background = _cardSubtleBrush;
        ModeSwitchCard.BorderBrush = _cardBorderBrush;
        BatchSegmentTrack.Background = _cardSubtleBrush;
        BatchSegmentTrack.BorderBrush = _cardBorderBrush;
        ScopeBadge.Background = _cardSubtleBrush;
        ScopeBadge.BorderBrush = _cardBorderBrush;
        PkProgressBadge.Background = _cardSubtleBrush;
        PkProgressBadge.BorderBrush = _cardBorderBrush;
        PoolDrawerHost.Background = _cardBrush;
        PoolDrawerHost.BorderBrush = rim;
        PkVsBadge.Background = _cardBrush;

        WindowTitleText.Foreground = _textPrimaryBrush;
        ScopeBadgeText.Foreground = _textPrimaryBrush;
        PkProgressBadgeText.Foreground = _textPrimaryBrush;
        BatchSizeLabel.Foreground = _textSecondaryBrush;
        PkSubtitleText.Foreground = _textSecondaryBrush;
        EmptyStateIcon.Foreground = _textSecondaryBrush;
        EmptyStateTitle.Foreground = _textPrimaryBrush;
        EmptyStateSubtitle.Foreground = _textSecondaryBrush;
        PkWinnerHeading.Foreground = _textPrimaryBrush;
        PkRunnerUpText.Foreground = _textSecondaryBrush;
        FooterHintText.Foreground = _textSecondaryBrush;
        FooterStatsText.Foreground = _textSecondaryBrush;

        FooterStatusBar.Background = WindowMaterialHelper.UpdateAdaptiveTextScrimBrush(ref _footerScrimBrush, palette, bottomToTop: true) ?? _transparentBrush;
        FooterStatusBar.BorderThickness = new Thickness(0);
        FooterStatusBar.BorderBrush = _transparentBrush;

        var readability = WindowMaterialHelper.ComputeSecondaryReadability(theme, palette);
        WindowMaterialHelper.ApplyReadabilityTextShadows(
            ref _textShadowHelper,
            Root,
            "DeckTextShadowHost",
            readability,
            [WindowTitleText, ScopeBadgeText, FooterHintText, FooterStatsText, PkWinnerHeading, PkRunnerUpText, EmptyStateTitle, EmptyStateSubtitle]);
        if (Root.Children.OfType<Canvas>().FirstOrDefault(c => c.Name == "DeckTextShadowHost") is { } shadowHost)
            Grid.SetRowSpan(shadowHost, 5);

        UpdateTitleBarCaptionColors();
        _tourChrome?.UpdateTheme(_textPrimaryBrush.Color, ThemeService.Brush("PrimaryBrush"));
        UpdateToggleStyles();
        UpdateScopeButtonVisual();
        if (_isPoolDrawerOpen) RefreshPoolDrawerContent();
        return true;
    }

    private void OnThemeChanged(object? sender, EventArgs e)
    {
        if (_isClosed || _isHidden) return;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_isClosed || _isHidden) return;
            if (!ApplyThemeResources()) return;
            if (_currentPool.Count == 0) return;
            if (_isPkMode) RenderPk();
            else RenderDeck();
        });
    }

    private void OnRatingModeChanged()
    {
        if (_isClosed || _isHidden || _currentPool.Count == 0) return;
        if (_isPkMode) RenderPk();
        else RenderDeck();
    }

    private void UpdateScopeBadge()
    {
        int uniqueCount = _currentPool.Count;
        string badgeText = _poolFilter.BaseMode == DeckPoolBaseMode.CustomPool && _poolFilter.HasAnyCustomSelection
            ? UiText.Format($"自定义范围 ({_poolFilter.TotalSelectedCount}) · {uniqueCount:N0} 张")
            : _isFiltered
                ? UiText.Format($"当前筛选 · {uniqueCount:N0} 张")
                : UiText.Format($"全部壁纸 · {uniqueCount:N0} 张");
        ScopeBadgeText.Text = badgeText;
        ToolTipService.SetToolTip(ScopeBadge, badgeText);
    }

    private void UpdateModeVisuals()
    {
        DeckModeButton.IsChecked = !_isPkMode;
        PkModeButton.IsChecked = _isPkMode;
        BatchSizePanel.Visibility = _isPkMode ? Visibility.Collapsed : Visibility.Visible;
        PkHeaderStatus.Visibility = _isPkMode ? Visibility.Visible : Visibility.Collapsed;
        DeckScrollViewer.Visibility = _isPkMode ? Visibility.Collapsed : Visibility.Visible;
        PkArenaPanel.Visibility = _isPkMode ? Visibility.Visible : Visibility.Collapsed;
        UpdateToggleStyles();
        UpdatePrimaryActionLabel();
        UpdateFooterText();
    }

    private void UpdateToggleStyles()
    {
        var selectionBrush = ThemeService.Brush("SelectionBrush");
        var primaryBrush = ThemeService.Brush("PrimaryBrush");
        var transparent = _transparentBrush;
        var borderBrush = _cardBorderBrush;

        DeckModeButton.Background = !_isPkMode ? selectionBrush : transparent;
        DeckModeButton.BorderBrush = !_isPkMode ? primaryBrush : transparent;
        DeckModeButton.Foreground = !_isPkMode ? _textPrimaryBrush : _textSecondaryBrush;
        PkModeButton.Background = _isPkMode ? selectionBrush : transparent;
        PkModeButton.BorderBrush = _isPkMode ? primaryBrush : transparent;
        PkModeButton.Foreground = _isPkMode ? _textPrimaryBrush : _textSecondaryBrush;

        UnplayedFirstToggle.IsChecked = _unplayedFirst;
        UnplayedFirstToggle.Background = _unplayedFirst ? selectionBrush : transparent;
        UnplayedFirstToggle.BorderBrush = _unplayedFirst ? primaryBrush : borderBrush;
        UnplayedFirstToggle.Foreground = _textPrimaryBrush;

        foreach (var btn in BatchButtons())
        {
            bool active = btn.Tag is string s && int.TryParse(s, out int val) && val == _batchSize;
            btn.IsChecked = active;
            btn.Background = active ? selectionBrush : transparent;
            btn.BorderBrush = active ? primaryBrush : transparent;
            btn.Foreground = _textPrimaryBrush;
            btn.FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
        }
        bool isCustom = !RandomPickDeckService.SupportedBatchSizes.Contains(_batchSize);
        if (CustomBatchSizeBox is not null)
        {
            CustomBatchSizeBox.Text = isCustom ? _batchSize.ToString() : "";
            CustomBatchSizeBox.BorderBrush = isCustom ? primaryBrush : borderBrush;
        }
    }

    private ToggleButton[] BatchButtons() => [Batch3Button, Batch6Button, Batch9Button, Batch12Button];

    private void UpdatePrimaryActionLabel()
    {
        if (_isPkMode)
        {
            PrimaryActionGlyph.Glyph = "\uE72C";
            PrimaryActionLabel.Text = UiText.Get("重新开始");
            ToolTipService.SetToolTip(PrimaryActionButton, UiText.Get("重新抽取新一轮二选一对比（R / Space）"));
            return;
        }

        int pinned = _options.DeckService.PinnedCount;
        int total = _options.DeckService.Slots.Count;
        int rerollCount = Math.Max(0, total - pinned);
        PrimaryActionGlyph.Glyph = "\uE8B1";
        if (pinned > 0 && total > 0)
        {
            PrimaryActionLabel.Text = UiText.Format($"换掉未锁定 ({rerollCount})");
            ToolTipService.SetToolTip(PrimaryActionButton, UiText.Get("保留已锁定的壁纸，仅替换未锁定的卡片（Space / R）"));
        }
        else
        {
            PrimaryActionLabel.Text = UiText.Get("换一批");
            ToolTipService.SetToolTip(PrimaryActionButton, UiText.Get("从当前范围内重新抽取一批不重复壁纸（Space / R）"));
        }
    }

    private void UpdateFooterText()
    {
        FooterHintText.Text = _isPkMode
            ? UiText.Get("快捷键：← / → 二选一 · S 换一对 · R 重新开始 · Esc 关闭")
            : UiText.Get("快捷键：Space / R 换掉未锁定 · 点击图钉锁住喜欢的壁纸 · Esc 关闭");

        if (!string.IsNullOrEmpty(_appliedFeedbackText))
        {
            FooterStatsText.Text = _appliedFeedbackText;
            return;
        }

        if (_isPkMode)
        {
            var pk = _options.PkSession;
            FooterStatsText.Text = pk.IsEmpty
                ? ""
                : UiText.Format($"{pk.BracketSize} 张淘汰赛 · 已完成 {pk.TotalMatchesPlayed}/{pk.TotalMatchesInBracket} 场");
        }
        else
        {
            int pinned = _options.DeckService.PinnedCount;
            int seen = _options.DeckService.RecentHistoryCount;
            FooterStatsText.Text = pinned > 0
                ? UiText.Format($"已锁定 {pinned} 张 · 本次已避重 {seen} 张")
                : UiText.Format($"本次已避重 {seen} 张");
        }
    }

    private void ShowEmptyState()
    {
        ReleaseActiveImages();
        DeckGridHost.Children.Clear();
        PkLeftCardHost.Child = null;
        PkRightCardHost.Child = null;
        PkWinnerCardHost.Child = null;
        DeckScrollViewer.Visibility = Visibility.Collapsed;
        PkArenaPanel.Visibility = Visibility.Collapsed;
        EmptyStatePanel.Visibility = Visibility.Visible;
        PrimaryActionButton.IsEnabled = false;
        UpdateFooterText();
    }

    #region Image Loading & Memory Cleanup

    private void CancelPendingDecodes()
    {
        _renderGeneration++;
        if (_decodeCts is { } cts)
        {
            _decodeCts = null;
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
            try { cts.Dispose(); } catch (ObjectDisposedException) { }
        }
    }

    private void ReleaseActiveImages()
    {
        CancelPendingDecodes();
        foreach (var img in _activeImages)
        {
            img.Source = null;
        }
        _activeImages.Clear();
        _aspectFrames.Clear();
    }

    private CancellationToken BeginDecodeBatch(out int generation)
    {
        CancelPendingDecodes();
        generation = _renderGeneration;
        _decodeCts = new CancellationTokenSource();
        return _decodeCts.Token;
    }

    private void RegisterBoundedImage(Image image, UIElement placeholder, string? previewPath, int decodePixelWidth, int generation, CancellationToken token)
    {
        _activeImages.Add(image);
        if (string.IsNullOrWhiteSpace(previewPath) || !File.Exists(previewPath)) return;

        bool isGif = Path.GetExtension(previewPath).Equals(".gif", StringComparison.OrdinalIgnoreCase);
        if (!isGif)
        {
            try
            {
                var bitmap = new BitmapImage
                {
                    DecodePixelWidth = decodePixelWidth,
                    DecodePixelType = DecodePixelType.Physical,
                    CreateOptions = BitmapCreateOptions.IgnoreImageCache,
                    AutoPlay = false,
                    UriSource = new Uri(Path.GetFullPath(previewPath))
                };
                image.Source = bitmap;
            }
            catch (Exception ex) when (ex is ArgumentException or UriFormatException or IOException
                or UnauthorizedAccessException or COMException)
            {
                image.Source = null;
            }
            return;
        }

        // Decode animated GIFs as a single bounded frame so multi-frame native decoders never leak.
        _ = LoadGifFirstFrameAsync(image, placeholder, previewPath, decodePixelWidth, generation, token);
    }

    private async Task LoadGifFirstFrameAsync(Image target, UIElement placeholder, string path, int maxWidth, int generation, CancellationToken token)
    {
        try
        {
            var decoded = await Task.Run<(byte[]? Bytes, uint Width, uint Height)>(async () =>
            {
                token.ThrowIfCancellationRequested();
                using var ras = await ThemeArtwork.OpenNativeReadStreamAsync(path, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (!NativeImageStreamGuard.IsReadableSize(ras.Size, NativeImageStreamGuard.PreviewMaxImageBytes)) return (null, 0u, 0u);
                var decoder = await BitmapDecoder.CreateAsync(ras).AsTask().ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (decoder.PixelWidth == 0 || decoder.PixelHeight == 0) return (null, 0u, 0u);

                uint targetW = Math.Min((uint)maxWidth, decoder.PixelWidth);
                uint targetH = Math.Max(1u, (uint)Math.Round(decoder.PixelHeight * (targetW / (double)decoder.PixelWidth)));
                var transform = new BitmapTransform
                {
                    ScaledWidth = targetW,
                    ScaledHeight = targetH,
                    InterpolationMode = BitmapInterpolationMode.Fant
                };
                var pixelData = await decoder.GetPixelDataAsync(
                    BitmapPixelFormat.Bgra8,
                    BitmapAlphaMode.Premultiplied,
                    transform,
                    ExifOrientationMode.RespectExifOrientation,
                    ColorManagementMode.ColorManageToSRgb).AsTask().ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                return (pixelData.DetachPixelData(), targetW, targetH);
            }, token);

            if (_isClosed || token.IsCancellationRequested || generation != _renderGeneration) return;
            if (decoded.Bytes is not { Length: > 0 } bytes || decoded.Width == 0 || decoded.Height == 0) return;

            var wb = new WriteableBitmap((int)decoded.Width, (int)decoded.Height);
            using (var stream = wb.PixelBuffer.AsStream())
            {
                await stream.WriteAsync(bytes, token);
            }
            wb.Invalidate();
            if (_isClosed || token.IsCancellationRequested || generation != _renderGeneration) return;
            target.Source = wb;
            placeholder.Visibility = Visibility.Collapsed;
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or UnauthorizedAccessException
            or COMException or ArgumentException or NotSupportedException or InvalidOperationException)
        {
            // Leave placeholder visible on unreadable/corrupt GIF previews.
        }
    }

    #endregion

    #region Deck Grid Rendering

    private void RenderDeck()
    {
        if (_isClosed) return;
        ReleaseActiveImages();
        DeckGridHost.Children.Clear();
        DeckGridHost.RowDefinitions.Clear();
        DeckGridHost.ColumnDefinitions.Clear();
        PrimaryActionButton.IsEnabled = _currentPool.Count > 0;

        var slots = _options.DeckService.Slots;
        if (slots.Count == 0)
        {
            ShowEmptyState();
            return;
        }

        int columns = slots.Count switch
        {
            <= 3 => slots.Count,
            4 => 2,
            <= 9 => 3,
            _ => 4
        };
        columns = Math.Max(1, columns);
        int rows = (int)Math.Ceiling(slots.Count / (double)columns);

        for (int c = 0; c < columns; c++)
            DeckGridHost.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        for (int r = 0; r < rows; r++)
            DeckGridHost.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var token = BeginDecodeBatch(out int generation);
        var monitors = _options.GetMonitors();

        for (int i = 0; i < slots.Count; i++)
        {
            var slot = slots[i];
            var card = BuildDeckCard(slot, monitors, generation, token);
            Grid.SetRow(card, i / columns);
            Grid.SetColumn(card, i % columns);
            DeckGridHost.Children.Add(card);
        }

        UpdatePrimaryActionLabel();
        UpdateFooterText();
        DispatcherQueue.TryEnqueue(UpdateAspectFrames);
    }

    private Border BuildDeckCard(DeckSlot slot, IReadOnlyList<MonitorInfo> monitors, int generation, CancellationToken token)
    {
        var wp = slot.Wallpaper;
        bool isPinned = slot.IsPinned;
        var radius = Math.Clamp(ThemeService.Active.Current.Theme.Radius, 6, 12);
        var imageStretch = Stretch.Uniform;

        var cardBorder = new Border
        {
            CornerRadius = new CornerRadius(radius),
            Background = _cardBrush,
            BorderBrush = isPinned ? ThemeService.Brush("PrimaryBrush") : _cardBorderBrush,
            BorderThickness = new Thickness(isPinned ? 2 : 1),
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        AttachHoverElevation(cardBorder, isPinned);

        var cardStack = new Grid();
        cardStack.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        cardStack.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        // 1:1 Square Preview Container (prevents cropping square Workshop covers)
        var artHost = new Grid
        {
            Background = _coverFallbackBrush,
            CornerRadius = new CornerRadius(Math.Max(5, radius - 1), Math.Max(5, radius - 1), 0, 0)
        };
        _aspectFrames.Add((artHost, 1.0));

        var placeholder = new FontIcon
        {
            Glyph = "\uEB9F",
            FontSize = 28,
            Opacity = 0.45,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = _textSecondaryBrush
        };
        artHost.Children.Add(placeholder);

        var image = new Image
        {
            Stretch = imageStretch,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch
        };
        image.ImageOpened += (_, _) => placeholder.Visibility = Visibility.Collapsed;
        image.ImageFailed += (_, _) => placeholder.Visibility = Visibility.Visible;
        artHost.Children.Add(image);
        RegisterBoundedImage(image, placeholder, wp.PreviewPath, DeckDecodeWidth, generation, token);

        var topLeftBadges = BuildBadgeStrip(wp);
        topLeftBadges.HorizontalAlignment = HorizontalAlignment.Left;
        topLeftBadges.VerticalAlignment = VerticalAlignment.Top;
        topLeftBadges.Margin = new Thickness(8, 8, 8, 0);
        artHost.Children.Add(topLeftBadges);

        // Pin / Lock Toggle Button (top-right, unified #B30A0F18 radius 4 badge)
        var pinButton = new Button
        {
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 8, 8, 0),
            Padding = isPinned ? new Thickness(8, 3, 8, 3) : new Thickness(6, 4, 6, 4),
            CornerRadius = new CornerRadius(4),
            BorderThickness = new Thickness(1),
            Background = isPinned ? ThemeService.Brush("SelectionBrush") : _pillDarkBg,
            BorderBrush = isPinned ? ThemeService.Brush("PrimaryBrush") : _pillHairlineBorder
        };
        var pinForeground = isPinned ? ThemeService.Brush("PrimaryBrush") : _pillWhiteFg;
        var pinContent = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        pinContent.Children.Add(new FontIcon
        {
            Glyph = isPinned ? "\uE718" : "\uE840",
            FontSize = 11,
            Foreground = pinForeground
        });
        if (isPinned)
        {
            pinContent.Children.Add(new TextBlock
            {
                Text = UiText.Get("已锁定"),
                FontSize = 11,
                FontWeight = FontWeights.SemiBold,
                Foreground = pinForeground
            });
        }
        pinButton.Content = pinContent;
        string pinTip = isPinned ? UiText.Get("取消锁定（下次换一批将被替换）") : UiText.Get("锁住保留（换一批时保留在当前位置）");
        ToolTipService.SetToolTip(pinButton, pinTip);
        AutomationProperties.SetName(pinButton, pinTip);
        int capturedIndex = slot.Index;
        pinButton.Click += (_, _) =>
        {
            UiSoundService.Shared.Play(UiSoundCue.Tap);
            _options.DeckService.TogglePin(capturedIndex);
            RenderDeck();
        };
        artHost.Children.Add(pinButton);

        Grid.SetRow(artHost, 0);
        cardStack.Children.Add(artHost);

        // Footer: Title + Action Buttons
        var footer = new StackPanel { Padding = new Thickness(10, 8, 10, 9), Spacing = 7 };

        var titleText = new TextBlock
        {
            Text = wp.DisplayName,
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
            IsTextSelectionEnabled = true,
            Foreground = _textPrimaryBrush
        };
        ToolTipService.SetToolTip(titleText, BuildWallpaperTooltip(wp));
        footer.Children.Add(titleText);
        if (BuildStructuredMetaRow(wp) is { } deckMetaRow)
            footer.Children.Add(deckMetaRow);

        var actions = new Grid { ColumnSpacing = 5 };
        actions.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        actions.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        actions.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        actions.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var applyControl = BuildApplyControl(wp, compact: true, monitors);
        Grid.SetColumn(applyControl, 0);
        actions.Children.Add(applyControl);

        // Favorite toggle
        var favBtn = new Button
        {
            Width = 30,
            Height = 30,
            Padding = new Thickness(0),
            VerticalContentAlignment = VerticalAlignment.Center,
            CornerRadius = new CornerRadius(6),
            Background = wp.IsFavorite ? ThemeService.Brush("SelectionBrush") : _cardIconBtnBgBrush,
            BorderBrush = wp.IsFavorite ? ThemeService.Brush("PrimaryBrush") : _cardBorderBrush,
            BorderThickness = new Thickness(1)
        };
        var favGlyph = new FontIcon
        {
            Glyph = wp.IsFavorite ? "\uEB52" : "\uEB51",
            FontSize = 13,
            Foreground = wp.IsFavorite ? ThemeService.Brush("PrimaryBrush") : _textPrimaryBrush
        };
        favBtn.Content = favGlyph;
        ToolTipService.SetToolTip(favBtn, wp.IsFavorite ? UiText.Get("取消本地收藏") : UiText.Get("加入本地收藏"));
        AutomationProperties.SetName(favBtn, wp.IsFavorite ? UiText.Get("取消本地收藏") : UiText.Get("加入本地收藏"));
        favBtn.Click += (_, _) =>
        {
            UiSoundService.Shared.Play(UiSoundCue.Tap);
            bool nowFav = _options.ToggleFavorite(wp);
            favGlyph.Glyph = nowFav ? "\uEB52" : "\uEB51";
            favGlyph.Foreground = nowFav ? ThemeService.Brush("PrimaryBrush") : _textPrimaryBrush;
            favBtn.Background = nowFav ? ThemeService.Brush("SelectionBrush") : _cardIconBtnBgBrush;
            favBtn.BorderBrush = nowFav ? ThemeService.Brush("PrimaryBrush") : _cardBorderBrush;
            string nextTip = nowFav ? UiText.Get("取消本地收藏") : UiText.Get("加入本地收藏");
            ToolTipService.SetToolTip(favBtn, nextTip);
            AutomationProperties.SetName(favBtn, nextTip);
        };
        Grid.SetColumn(favBtn, 1);
        actions.Children.Add(favBtn);

        // Locate in main list
        var locateBtn = new Button
        {
            Width = 30,
            Height = 30,
            Padding = new Thickness(0),
            VerticalContentAlignment = VerticalAlignment.Center,
            CornerRadius = new CornerRadius(6),
            Background = _cardIconBtnBgBrush,
            BorderBrush = _cardBorderBrush,
            BorderThickness = new Thickness(1),
            Content = new FontIcon
            {
                Glyph = "\uE8A7",
                FontSize = 12,
                Foreground = _textPrimaryBrush
            }
        };
        ToolTipService.SetToolTip(locateBtn, UiText.Get("在主列表中定位此壁纸"));
        AutomationProperties.SetName(locateBtn, UiText.Get("在主列表中定位此壁纸"));
        locateBtn.Click += (_, _) =>
        {
            UiSoundService.Shared.Play(UiSoundCue.Tap);
            _options.LocateInMainList(wp);
        };
        Grid.SetColumn(locateBtn, 2);
        actions.Children.Add(locateBtn);

        // Add to group menu
        var groupBtn = new Button
        {
            Width = 30,
            Height = 30,
            Padding = new Thickness(0),
            VerticalContentAlignment = VerticalAlignment.Center,
            CornerRadius = new CornerRadius(6),
            Background = _cardIconBtnBgBrush,
            BorderBrush = _cardBorderBrush,
            BorderThickness = new Thickness(1),
            Content = new FontIcon
            {
                Glyph = "\uE710",
                FontSize = 12,
                Foreground = _textPrimaryBrush
            }
        };
        ToolTipService.SetToolTip(groupBtn, UiText.Get("加入分组 / 壁纸集"));
        AutomationProperties.SetName(groupBtn, UiText.Get("加入分组 / 壁纸集"));
        groupBtn.Click += (_, _) => ShowAddToGroupMenu(groupBtn, wp);
        Grid.SetColumn(groupBtn, 3);
        actions.Children.Add(groupBtn);

        footer.Children.Add(actions);
        Grid.SetRow(footer, 1);
        cardStack.Children.Add(footer);

        cardBorder.Child = cardStack;
        return cardBorder;
    }

    #endregion

    #region Quick 1v1 PK Rendering

    private void StartNewPk(bool playSound)
    {
        if (playSound) UiSoundService.Shared.Play(UiSoundCue.Tap);
        _appliedFeedbackText = "";
        _options.PkSession.Start(_currentPool, _unplayedFirst);
        _pkPoolRevision = _poolRevision;
        RenderPk();
    }

    private void RenderPk()
    {
        if (_isClosed) return;
        ReleaseActiveImages();
        PkLeftCardHost.Child = null;
        PkRightCardHost.Child = null;
        PkWinnerCardHost.Child = null;

        var pk = _options.PkSession;
        PrimaryActionButton.IsEnabled = _currentPool.Count > 0;
        if (pk.IsEmpty)
        {
            ShowEmptyState();
            return;
        }

        PkProgressBadgeText.Text = pk.ProgressLabel;
        PkSubtitleText.Text = pk.IsComplete
            ? UiText.Get("点击下方按钮应用壁纸或重新开始")
            : UiText.Get("点击更喜欢的那一张（或按 ← / →）");

        var token = BeginDecodeBatch(out int generation);

        if (pk.IsComplete && pk.Winner is { } winner)
        {
            PkMatchStage.Visibility = Visibility.Collapsed;
            PkWinnerStage.Visibility = Visibility.Visible;
            PkWinnerCardHost.Child = BuildPkWinnerCard(winner, generation, token);
            PkRunnerUpText.Text = pk.RunnerUp is { } runnerUp
                ? UiText.Format($"亚军：{runnerUp.DisplayName}")
                : "";
            PkRunnerUpText.Visibility = pk.RunnerUp is not null ? Visibility.Visible : Visibility.Collapsed;
        }
        else if (pk.CurrentLeft is { } left && pk.CurrentRight is { } right)
        {
            PkWinnerStage.Visibility = Visibility.Collapsed;
            PkMatchStage.Visibility = Visibility.Visible;
            PkLeftCardHost.Child = BuildPkDuelCard(left, isLeft: true, generation, token);
            PkRightCardHost.Child = BuildPkDuelCard(right, isLeft: false, generation, token);
            PkSkipPairButton.IsEnabled = RandomPickDeckService.DeduplicatePool(_currentPool).Count > pk.BracketSize;
        }

        UpdateFooterText();
        DispatcherQueue.TryEnqueue(UpdateAspectFrames);
    }

    private Border BuildPkDuelCard(WallpaperInfo wp, bool isLeft, int generation, CancellationToken token)
    {
        var radius = Math.Clamp(ThemeService.Active.Current.Theme.Radius + 2, 8, 12);
        var imageStretch = Stretch.Uniform;
        var card = new Border
        {
            CornerRadius = new CornerRadius(radius),
            Background = _cardBrush,
            BorderBrush = _cardBorderBrush,
            BorderThickness = new Thickness(1),
            HorizontalAlignment = isLeft ? HorizontalAlignment.Right : HorizontalAlignment.Left
        };
        AttachHoverElevation(card, isPinned: false);

        var stack = new Grid();
        stack.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        stack.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var artHost = new Grid
        {
            Background = _coverFallbackBrush,
            CornerRadius = new CornerRadius(radius - 1, radius - 1, 0, 0)
        };
        _aspectFrames.Add((artHost, 1.0));

        var placeholder = new FontIcon
        {
            Glyph = "\uEB9F",
            FontSize = 36,
            Opacity = 0.4,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = _textSecondaryBrush
        };
        artHost.Children.Add(placeholder);

        var image = new Image
        {
            Stretch = imageStretch,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch
        };
        image.ImageOpened += (_, _) => placeholder.Visibility = Visibility.Collapsed;
        image.ImageFailed += (_, _) => placeholder.Visibility = Visibility.Visible;
        artHost.Children.Add(image);
        RegisterBoundedImage(image, placeholder, wp.PreviewPath, PkDecodeWidth, generation, token);

        var badges = BuildBadgeStrip(wp);
        badges.HorizontalAlignment = HorizontalAlignment.Left;
        badges.VerticalAlignment = VerticalAlignment.Top;
        badges.Margin = new Thickness(10, 10, 10, 0);
        artHost.Children.Add(badges);

        // Unified corner badge key hint (#B30A0F18, radius 4, white 11 SemiBold)
        var keyPill = new Border
        {
            HorizontalAlignment = isLeft ? HorizontalAlignment.Left : HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(10),
            Padding = new Thickness(8, 3, 8, 3),
            CornerRadius = new CornerRadius(4),
            Background = _pillDarkBg,
            BorderBrush = _pillHairlineBorder,
            BorderThickness = new Thickness(1),
            Child = new TextBlock
            {
                Text = isLeft ? UiText.Get("← 选左边") : UiText.Get("选右边 →"),
                FontSize = 11,
                FontWeight = FontWeights.SemiBold,
                Foreground = _pillWhiteFg
            }
        };
        artHost.Children.Add(keyPill);

        Grid.SetRow(artHost, 0);
        stack.Children.Add(artHost);

        var footer = new StackPanel { Padding = new Thickness(14, 10, 14, 12), Spacing = 4 };
        footer.Children.Add(new TextBlock
        {
            Text = wp.DisplayName,
            FontSize = 15,
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
            IsTextSelectionEnabled = true,
            Foreground = _textPrimaryBrush
        });
        if (BuildStructuredMetaRow(wp) is { } pkMetaRow)
            footer.Children.Add(pkMetaRow);
        Grid.SetRow(footer, 1);
        stack.Children.Add(footer);

        card.Child = stack;
        ToolTipService.SetToolTip(card, BuildWallpaperTooltip(wp));
        card.Tapped += (_, _) => ChoosePkSide(isLeft);
        AutomationProperties.SetName(card, UiText.Format($"选择 {wp.DisplayName}"));
        return card;
    }

    private Border BuildPkWinnerCard(WallpaperInfo winner, int generation, CancellationToken token)
    {
        var radius = Math.Clamp(ThemeService.Active.Current.Theme.Radius + 2, 10, 12);
        var imageStretch = Stretch.Uniform;
        var card = new Border
        {
            CornerRadius = new CornerRadius(radius),
            Background = _cardBrush,
            BorderBrush = ThemeService.Brush("PrimaryBrush"),
            BorderThickness = new Thickness(2),
            HorizontalAlignment = HorizontalAlignment.Center
        };

        var stack = new Grid();
        stack.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        stack.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var artHost = new Grid
        {
            Background = _coverFallbackBrush,
            CornerRadius = new CornerRadius(radius - 2, radius - 2, 0, 0)
        };
        _aspectFrames.Add((artHost, 1.0));

        var placeholder = new FontIcon
        {
            Glyph = "\uEB9F",
            FontSize = 42,
            Opacity = 0.4,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = _textSecondaryBrush
        };
        artHost.Children.Add(placeholder);

        var image = new Image
        {
            Stretch = imageStretch,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch
        };
        image.ImageOpened += (_, _) => placeholder.Visibility = Visibility.Collapsed;
        image.ImageFailed += (_, _) => placeholder.Visibility = Visibility.Visible;
        artHost.Children.Add(image);
        RegisterBoundedImage(image, placeholder, winner.PreviewPath, PkDecodeWidth, generation, token);

        var badges = BuildBadgeStrip(winner);
        badges.HorizontalAlignment = HorizontalAlignment.Left;
        badges.VerticalAlignment = VerticalAlignment.Top;
        badges.Margin = new Thickness(12, 12, 12, 0);
        artHost.Children.Add(badges);

        Grid.SetRow(artHost, 0);
        stack.Children.Add(artHost);

        var footer = new Grid { Padding = new Thickness(16, 12, 16, 14), ColumnSpacing = 12 };
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var infoStack = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
        infoStack.Children.Add(new TextBlock
        {
            Text = winner.DisplayName,
            FontSize = 16,
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
            IsTextSelectionEnabled = true,
            Foreground = _textPrimaryBrush
        });
        if (BuildStructuredMetaRow(winner) is { } winnerMetaRow)
            infoStack.Children.Add(winnerMetaRow);
        Grid.SetColumn(infoStack, 0);
        footer.Children.Add(infoStack);

        var actionRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        actionRow.Children.Add(BuildApplyControl(winner, compact: false, _options.GetMonitors()));

        var locateBtn = new Button
        {
            Height = 36,
            Padding = new Thickness(12, 0, 12, 0),
            CornerRadius = new CornerRadius(6),
            Content = UiText.Get("定位到主列表")
        };
        if (Application.Current.Resources.TryGetValue("GlassCompactButtonStyle", out object? locateStyleObj) && locateStyleObj is Style locateStyle)
            locateBtn.Style = locateStyle;
        locateBtn.Click += (_, _) =>
        {
            UiSoundService.Shared.Play(UiSoundCue.Tap);
            _options.LocateInMainList(winner);
        };
        actionRow.Children.Add(locateBtn);

        Grid.SetColumn(actionRow, 1);
        footer.Children.Add(actionRow);

        Grid.SetRow(footer, 1);
        stack.Children.Add(footer);
        card.Child = stack;
        return card;
    }

    private void ChoosePkSide(bool isLeft)
    {
        var pk = _options.PkSession;
        if (pk.IsComplete) return;
        bool advanced = isLeft ? pk.ChooseLeft() : pk.ChooseRight();
        if (!advanced) return;
        UiSoundService.Shared.Play(pk.IsComplete ? UiSoundCue.Confirm : UiSoundCue.Tap);
        RenderPk();
    }

    #endregion

    #region Shared UI Helpers

    private FrameworkElement BuildApplyControl(WallpaperInfo wp, bool compact, IReadOnlyList<MonitorInfo> monitors)
    {
        var labelText = new TextBlock
        {
            Text = UiText.Get("设为壁纸"),
            FontSize = compact ? 12 : 13,
            FontWeight = FontWeights.SemiBold
        };

        if (monitors.Count > 1)
        {
            var split = new SplitButton
            {
                Height = compact ? 30 : 36,
                Padding = compact ? new Thickness(8, 0, 6, 0) : new Thickness(14, 0, 10, 0),
                CornerRadius = new CornerRadius(compact ? 7 : 8),
                HorizontalAlignment = compact ? HorizontalAlignment.Stretch : HorizontalAlignment.Left,
                Content = labelText
            };
            if (compact)
                AttachCompactApplyHoverAccent(split, labelText);
            split.Click += (_, _) => ApplyWithFeedback(wp, -1);

            var menu = UiFlyouts.CreateMenu();
            var allItem = new MenuFlyoutItem { Text = UiText.Get("应用到所有显示器") };
            allItem.Click += (_, _) => ApplyWithFeedback(wp, -1);
            menu.Items.Add(allItem);
            menu.Items.Add(new MenuFlyoutSeparator());
            foreach (var monitor in monitors)
            {
                int idx = monitor.Index;
                string label = string.IsNullOrWhiteSpace(monitor.Name)
                    ? UiText.Format($"应用到显示器 {idx + 1}")
                    : UiText.Format($"屏幕 {idx + 1} · {monitor.Name}");
                var item = new MenuFlyoutItem { Text = label };
                item.Click += (_, _) => ApplyWithFeedback(wp, idx);
                menu.Items.Add(item);
            }
            split.Flyout = menu;
            return split;
        }

        var btn = new Button
        {
            Height = compact ? 30 : 36,
            Padding = compact ? new Thickness(10, 0, 10, 0) : new Thickness(16, 0, 16, 0),
            CornerRadius = new CornerRadius(compact ? 7 : 8),
            HorizontalAlignment = compact ? HorizontalAlignment.Stretch : HorizontalAlignment.Left,
            Content = labelText
        };
        if (compact)
        {
            AttachCompactApplyHoverAccent(btn, labelText);
        }
        else
        {
            btn.Style = (Style)Application.Current.Resources["GlassPrimaryButtonStyle"];
        }
        btn.Click += (_, _) => ApplyWithFeedback(wp, -1);
        return btn;
    }

    private void AttachCompactApplyHoverAccent(Control control, TextBlock labelText)
    {
        bool hovered = false;
        bool focused = false;

        void RefreshVisual()
        {
            if (_isClosed) return;
            bool emphasize = hovered || focused;
            control.Background = emphasize ? _cardHoverBrush : _cardSubtleBrush;
            control.BorderBrush = emphasize ? _hoverBorderBrush : _cardBorderBrush;
            control.BorderThickness = new Thickness(1);
            control.Foreground = _textPrimaryBrush;
            labelText.Foreground = _textPrimaryBrush;
        }

        RefreshVisual();
        control.PointerEntered += (_, _) => { hovered = true; RefreshVisual(); };
        control.PointerExited += (_, _) => { hovered = false; RefreshVisual(); };
        control.GotFocus += (_, _) => { focused = true; RefreshVisual(); };
        control.LostFocus += (_, _) => { focused = false; RefreshVisual(); };
    }

    private void ApplyWithFeedback(WallpaperInfo wp, int monitorIndex)
    {
        _options.ApplyWallpaper(wp, monitorIndex);
        _appliedFeedbackText = UiText.Format($"已切换：{wp.DisplayName}");
        UpdateFooterText();
    }

    private void ShowAddToGroupMenu(FrameworkElement anchor, WallpaperInfo wp)
    {
        var groups = _options.GetGroups();
        var menu = UiFlyouts.CreateMenu();
        if (groups.Count == 0)
        {
            menu.Items.Add(new MenuFlyoutItem
            {
                Text = UiText.Get("暂无自定义分组"),
                IsEnabled = false
            });
        }
        else
        {
            foreach (string groupName in groups)
            {
                string captured = groupName;
                var item = new MenuFlyoutItem { Text = groupName };
                item.Click += (_, _) =>
                {
                    UiSoundService.Shared.Play(UiSoundCue.Tap);
                    _options.AddToGroup(wp, captured);
                    _appliedFeedbackText = UiText.Format($"已加入「{captured}」");
                    UpdateFooterText();
                };
                menu.Items.Add(item);
            }
        }
        menu.ShowAt(anchor);
    }

    private StackPanel BuildBadgeStrip(WallpaperInfo wp)
    {
        var strip = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 };

        string typeLabel = FormatTypeBadge(wp.WallpaperType);
        if (!string.IsNullOrEmpty(typeLabel))
            strip.Children.Add(MakePill(typeLabel, _pillDarkBg, _pillWhiteFg));

        if (CardLayoutSpec.FormatRatingText(wp.EffectiveArchiveRating) is { Length: > 0 } ratingBadge)
        {
            bool isMatureBadge = wp.EffectiveArchiveRating == ArchiveRating.Adult
                || (RatingLabels.IsWeNative && wp.EffectiveArchiveRating == ArchiveRating.Nsfw);
            strip.Children.Add(MakePill(ratingBadge, isMatureBadge ? _pillR18Bg : _pillDarkBg, _pillWhiteFg));
        }

        if (_options.FormatSizeBadge(wp) is { Length: > 0 } sizeBadge)
            strip.Children.Add(MakePill(sizeBadge, _pillDarkBg, _pillWhiteFg));

        if (_unplayedFirst && _options.DeckService.IsNeverApplied(wp))
            strip.Children.Add(MakePill(UiText.Get("未用过"), _pillUnplayedBg, _pillWhiteFg));

        return strip;
    }

    private static Border MakePill(string text, Brush bg, Brush fg) => new()
    {
        Background = bg,
        CornerRadius = new CornerRadius(4),
        Padding = new Thickness(6, 2, 6, 2),
        Child = new TextBlock
        {
            Text = text,
            FontSize = 11,
            FontWeight = FontWeights.SemiBold,
            Foreground = fg
        }
    };

    private static string FormatTypeBadge(string? rawType) => rawType?.Trim().ToLowerInvariant() switch
    {
        "video" => UiText.Get("视频"),
        "scene" => UiText.Get("场景"),
        "web" => UiText.Get("网页"),
        "application" => UiText.Get("应用程序"),
        _ => ""
    };

    private Grid? BuildStructuredMetaRow(WallpaperInfo wp)
    {
        string type = FormatTypeBadge(wp.WallpaperType);
        string author = wp.ProjectAuthor?.Trim() ?? "";
        string size = wp.CachedDiskBytes > 0
            ? MetricFormat.Size(wp.CachedDiskBytes).FullText
            : (_options.FormatSizeBadge(wp) ?? "");
        var ratingToken = MetricFormat.RatingToken(wp.EffectiveArchiveRating);
        if (type.Length == 0 && author.Length == 0 && size.Length == 0 && !ratingToken.HasValue)
            return null;

        var row = new Grid { ColumnSpacing = 10 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        if (type.Length > 0)
        {
            var typeBlock = new TextBlock
            {
                Text = type,
                FontSize = 12,
                LineHeight = 17,
                Foreground = _textSecondaryBrush,
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(typeBlock, 0);
            row.Children.Add(typeBlock);
        }

        if (author.Length > 0)
        {
            var authorBlock = new TextBlock
            {
                Text = author,
                FontSize = 12,
                LineHeight = 17,
                Foreground = _textSecondaryBrush,
                TextTrimming = TextTrimming.CharacterEllipsis,
                IsTextSelectionEnabled = true,
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(authorBlock, 1);
            row.Children.Add(authorBlock);
        }

        if (size.Length > 0)
        {
            var sizeBlock = new TextBlock
            {
                Text = size,
                FontSize = 12,
                LineHeight = 17,
                Foreground = _textSecondaryBrush,
                VerticalAlignment = VerticalAlignment.Center
            };
            Microsoft.UI.Xaml.Documents.Typography.SetNumeralAlignment(sizeBlock, FontNumeralAlignment.Tabular);
            Grid.SetColumn(sizeBlock, 2);
            row.Children.Add(sizeBlock);
        }

        if (ratingToken.HasValue)
        {
            var ratingBlock = new TextBlock { VerticalAlignment = VerticalAlignment.Center };
            Brush adultBrush = ThemeService.Brush("RatingAdultInkBrush");
            Brush matureBrush = ThemeService.Brush("RatingMatureInkBrush");
            Controls.CardMetricSlot.ApplyRatingToken(ratingBlock, ratingToken, adultBrush, matureBrush);
            Grid.SetColumn(ratingBlock, 3);
            row.Children.Add(ratingBlock);
        }

        return row;
    }

    private string BuildMetaLine(WallpaperInfo wp)
    {
        var parts = new List<string>(3);
        string type = FormatTypeBadge(wp.WallpaperType);
        if (!string.IsNullOrEmpty(type)) parts.Add(type);
        if (!string.IsNullOrWhiteSpace(wp.ProjectAuthor)) parts.Add(wp.ProjectAuthor);
        string size = wp.CachedDiskBytes > 0
            ? MetricFormat.Size(wp.CachedDiskBytes).FullText
            : (_options.FormatSizeBadge(wp) ?? "");
        if (size.Length > 0) parts.Add(size);
        return string.Join(" · ", parts);
    }

    private string BuildWallpaperTooltip(WallpaperInfo wp)
    {
        var parts = new List<string> { wp.DisplayName };
        string meta = BuildMetaLine(wp);
        if (!string.IsNullOrEmpty(meta)) parts.Add(meta);
        long lastMs = _options.DeckService.UsageHistory?.GetLastAppliedUnixMs(wp.ProjectJsonPath) ?? 0;
        if (lastMs > 0)
        {
            var local = DateTimeOffset.FromUnixTimeMilliseconds(lastMs).ToLocalTime();
            parts.Add(UiText.Format($"上次使用：{local:yyyy-MM-dd HH:mm}"));
        }
        else
        {
            parts.Add(UiText.Get("尚无使用记录"));
        }
        return string.Join("\n", parts);
    }

    private void AttachHoverElevation(Border card, bool isPinned)
    {
        bool animate = ThemeService.Active.Animations;
        if (animate)
            ElementCompositionPreview.SetIsTranslationEnabled(card, true);
        card.PointerEntered += (_, _) =>
        {
            if (_suppressPkHoverAnimation || _isClosed) return;
            if (!isPinned)
                card.BorderBrush = _hoverBorderBrush;
            if (!animate) return;
            var visual = ElementCompositionPreview.GetElementVisual(card);
            var anim = visual.Compositor.CreateVector3KeyFrameAnimation();
            anim.InsertKeyFrame(1f, new Vector3(0f, -2.5f, 0f));
            anim.Duration = TimeSpan.FromMilliseconds(120);
            visual.StartAnimation("Translation", anim);
        };
        card.PointerExited += (_, _) =>
        {
            if (_isClosed) return;
            card.BorderBrush = isPinned ? ThemeService.Brush("PrimaryBrush") : _cardBorderBrush;
            if (!animate) return;
            var visual = ElementCompositionPreview.GetElementVisual(card);
            var anim = visual.Compositor.CreateVector3KeyFrameAnimation();
            anim.InsertKeyFrame(1f, Vector3.Zero);
            anim.Duration = TimeSpan.FromMilliseconds(140);
            visual.StartAnimation("Translation", anim);
        };
    }

    private void DeckGridHost_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateAspectFrames();

    private void PkArenaPanel_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateAspectFrames();

    private void TopStripCard_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_isClosed || e.NewSize.Width <= 0) return;
        UpdateTopStripLayout(e.NewSize.Width);
    }

    private void UpdateTopStripLayout(double availableWidth)
    {
        double twoRowBreakpoint = UiText.IsEnglish ? 1020 : 920;
        bool twoRows = availableWidth < twoRowBreakpoint;
        if (_isTopStripTwoRows == twoRows) return;
        _isTopStripTwoRows = twoRows;

        if (twoRows)
        {
            TopStripGrid.RowSpacing = 8;
            Grid.SetRow(TopStripGroup1, 0);
            Grid.SetColumn(TopStripGroup1, 0);
            Grid.SetColumnSpan(TopStripGroup1, 2);

            Grid.SetRow(TopStripGroup2, 1);
            Grid.SetColumn(TopStripGroup2, 0);
            Grid.SetColumnSpan(TopStripGroup2, 2);

            TopStripSpacerLeft.Width = new GridLength(0);
            TopStripSpacerBetween.Width = new GridLength(1, GridUnitType.Star);
        }
        else
        {
            TopStripGrid.RowSpacing = 0;
            Grid.SetRow(TopStripGroup1, 0);
            Grid.SetColumn(TopStripGroup1, 0);
            Grid.SetColumnSpan(TopStripGroup1, 1);

            Grid.SetRow(TopStripGroup2, 0);
            Grid.SetColumn(TopStripGroup2, 1);
            Grid.SetColumnSpan(TopStripGroup2, 1);

            TopStripSpacerLeft.Width = new GridLength(1, GridUnitType.Star);
            TopStripSpacerBetween.Width = new GridLength(0);
        }
    }

    private void UpdateAspectFrames()
    {
        if (_isClosed) return;

        // Keep 1:1 PK cards cleanly bounded by available vertical stage height so nothing clips at 1120x740 or 820x560.
        if (_isPkMode && PkArenaPanel.ActualHeight > 120)
        {
            double arenaH = PkArenaPanel.ActualHeight;
            double arenaW = PkArenaPanel.ActualWidth;
            if (PkWinnerStage.Visibility == Visibility.Visible && PkWinnerCardHost.Child is Border winnerCard)
            {
                double maxWinnerDim = Math.Max(180, Math.Min(Math.Min(520, arenaW - 40), arenaH - 196));
                if (CardLayoutSpec.NeedsDimensionUpdate(winnerCard.Width, maxWinnerDim))
                    winnerCard.Width = maxWinnerDim;
                if (winnerCard.Child is Grid winnerGrid && winnerGrid.Children.Count > 0 && winnerGrid.Children[0] is Grid winnerArt)
                {
                    double artH = Math.Max(80, Math.Round(maxWinnerDim - 4));
                    if (CardLayoutSpec.NeedsDimensionUpdate(winnerArt.Height, artH))
                        winnerArt.Height = artH;
                }
            }
            else if (PkMatchStage.Visibility == Visibility.Visible)
            {
                double colW = arenaW > 120 ? Math.Max(180, (arenaW - 74) * 0.5) : 440;
                double maxDuelDim = Math.Max(180, Math.Min(colW, arenaH - 134));
                double artH = Math.Max(80, Math.Round(maxDuelDim - 2));
                ResizePkCard(PkLeftCardHost, maxDuelDim, artH);
                ResizePkCard(PkRightCardHost, maxDuelDim, artH);
            }
            return;
        }

        foreach (var (frame, ratio) in _aspectFrames)
        {
            double width = frame.ActualWidth;
            if (width <= 1) continue;
            double height = Math.Max(80, Math.Round(width * ratio));
            if (CardLayoutSpec.NeedsDimensionUpdate(frame.Height, height))
                frame.Height = height;
        }
    }

    private static void ResizePkCard(Border host, double cardWidth, double artHeight)
    {
        if (host.Child is not Border duelCard) return;
        if (CardLayoutSpec.NeedsDimensionUpdate(duelCard.Width, cardWidth))
            duelCard.Width = cardWidth;
        if (duelCard.Child is Grid duelGrid && duelGrid.Children.Count > 0 && duelGrid.Children[0] is Grid duelArt)
        {
            if (CardLayoutSpec.NeedsDimensionUpdate(duelArt.Height, artHeight))
                duelArt.Height = artHeight;
        }
    }

    #endregion

    #region Events & Shortcuts

    private void DeckModeButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_isPkMode) { DeckModeButton.IsChecked = true; return; }
        UiSoundService.Shared.Play(UiSoundCue.Tap);
        _isPkMode = false;
        _appliedFeedbackText = "";
        UpdateModeVisuals();
        if (_currentPool.Count == 0) { ShowEmptyState(); return; }
        EnsureDeckSyncedToPool(showPruneFeedback: true);
        RenderDeck();
    }

    private void PkModeButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isPkMode) { PkModeButton.IsChecked = true; return; }
        UiSoundService.Shared.Play(UiSoundCue.Tap);
        _isPkMode = true;
        _appliedFeedbackText = "";
        UpdateModeVisuals();
        if (_currentPool.Count == 0) { ShowEmptyState(); return; }
        EnsurePkSyncedToPool(restartIfComplete: false);
        RenderPk();
    }

    private void BatchSizeButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleButton { Tag: string tag } || !int.TryParse(tag, out int nextSize)) return;
        ApplyBatchSize(nextSize);
    }

    private void CustomBatchSizeBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter)
        {
            e.Handled = true;
            CommitCustomBatchSize();
        }
    }

    private void CustomBatchSizeBox_LostFocus(object sender, RoutedEventArgs e) => CommitCustomBatchSize();

    private void CommitCustomBatchSize()
    {
        string raw = CustomBatchSizeBox.Text?.Trim() ?? "";
        if (raw.Length == 0)
        {
            UpdateToggleStyles();
            return;
        }
        if (int.TryParse(raw, out int parsed) && parsed >= RandomPickDeckService.MinBatchSize)
        {
            ApplyBatchSize(parsed);
        }
        else
        {
            UpdateToggleStyles();
        }
    }

    private void ApplyBatchSize(int nextSize)
    {
        int normalized = RandomPickDeckService.NormalizeBatchSize(nextSize);
        if (normalized == _batchSize)
        {
            UpdateToggleStyles();
            return;
        }
        UiSoundService.Shared.Play(UiSoundCue.Tap);
        _batchSize = normalized;
        UpdateToggleStyles();
        if (!_isPkMode && _currentPool.Count > 0)
        {
            _appliedFeedbackText = "";
            _options.DeckService.RerollUnpinned(_currentPool, _batchSize, _unplayedFirst);
            _deckPoolRevision = _poolRevision;
            _deckRenderedBatchSize = _batchSize;
            RenderDeck();
        }
    }

    private void UnplayedFirstToggle_Click(object sender, RoutedEventArgs e)
    {
        UiSoundService.Shared.Play(UiSoundCue.Tap);
        _unplayedFirst = UnplayedFirstToggle.IsChecked == true;
        UpdateToggleStyles();
        if (_currentPool.Count == 0) return;
        if (_isPkMode) RenderPk();
        else RenderDeck();
    }

    private void PrimaryActionButton_Click(object sender, RoutedEventArgs e) => TriggerPrimaryAction();

    private void TriggerPrimaryAction()
    {
        if (_currentPool.Count == 0) return;
        _appliedFeedbackText = "";
        if (_isPkMode)
        {
            StartNewPk(playSound: true);
        }
        else
        {
            UiSoundService.Shared.Play(UiSoundCue.Tap);
            _options.DeckService.RerollUnpinned(_currentPool, _batchSize, _unplayedFirst);
            _deckPoolRevision = _poolRevision;
            _deckRenderedBatchSize = _batchSize;
            RenderDeck();
        }
    }

    private void PkSkipPairButton_Click(object sender, RoutedEventArgs e) => TriggerSkipPkPair();

    private void TriggerSkipPkPair()
    {
        if (!_isPkMode || _options.PkSession.IsComplete) return;
        UiSoundService.Shared.Play(UiSoundCue.Tap);
        bool swapped = _options.PkSession.SkipMatch(_currentPool, _unplayedFirst);
        _appliedFeedbackText = swapped ? "" : UiText.Get("当前范围没有更多可替换的壁纸了");
        RenderPk();
    }

    private void PkRestartButton_Click(object sender, RoutedEventArgs e) => StartNewPk(playSound: true);

    private void Root_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (_isClosed || _tourController?.IsActive == true) return;
        if (Content is FrameworkElement fe && fe.XamlRoot is { } root)
        {
            if (VisualTreeHelper.GetOpenPopupsForXamlRoot(root).Any(p => p.Child is not ToolTip))
                return;

            var focused = FocusManager.GetFocusedElement(root);
            // Leave horizontal keyboard navigation in the title strip to WinUI.
            if (e.Key is VirtualKey.Left or VirtualKey.Right &&
                focused is ToggleButton { FocusState: FocusState.Keyboard } tab &&
                (tab == DeckModeButton || tab == PkModeButton))
                return;
            if (focused is TextBox && e.Key != VirtualKey.Escape)
                return;
        }

        switch (e.Key)
        {
            case VirtualKey.F1:
                e.Handled = true;
                _ = ShortcutHelpDialog.ShowAsync((Content as FrameworkElement)?.XamlRoot, "随机抽选",
                [
                    ("Space / R", "换一批随机壁纸或立即应用胜出壁纸"),
                    ("← / →", "二选一 PK 时选择左侧或右侧壁纸"),
                    ("S", "二选一 PK 时跳过当前对决"),
                    ("Enter", "PK 完成后应用最终胜出壁纸"),
                    ("Esc", "关闭抽选范围抽屉或关闭窗口"),
                    ("F1", "打开本快捷键一览")
                ]);
                break;
            case VirtualKey.Escape:
                e.Handled = true;
                if (_isPoolDrawerOpen) SetPoolDrawerOpen(false);
                else HideForReuse();
                break;
            case VirtualKey.Space or VirtualKey.R:
                e.Handled = true;
                TriggerPrimaryAction();
                break;
            case VirtualKey.Left when _isPkMode && !_options.PkSession.IsComplete:
                e.Handled = true;
                ChoosePkSide(isLeft: true);
                break;
            case VirtualKey.Right when _isPkMode && !_options.PkSession.IsComplete:
                e.Handled = true;
                ChoosePkSide(isLeft: false);
                break;
            case VirtualKey.S when _isPkMode && !_options.PkSession.IsComplete:
                e.Handled = true;
                TriggerSkipPkPair();
                break;
            case VirtualKey.Enter when _isPkMode && _options.PkSession.IsComplete && _options.PkSession.Winner is { } winner:
                e.Handled = true;
                ApplyWithFeedback(winner, -1);
                break;
        }
    }

    private void OnAppWindowClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (args.Cancel) return;
        if (!_allowRealClose)
        {
            args.Cancel = true;
            HideForReuse();
            return;
        }
        _isClosed = true;
        WindowMaterialHelper.ClearTitleBarSafely(this);
    }

    private void Window_Closed(object sender, WindowEventArgs args)
    {
        _isClosed = true;
        Closed -= Window_Closed;
        AppWindow.Closing -= OnAppWindowClosing;
        _suppressPkHoverAnimation = true;
        try { _tourController?.Dispose(); } catch (Exception ex) when (ex is not OutOfMemoryException) { }
        _tourController = null;
        if (_tourChrome is not null)
        {
            try { _tourChrome.HintPill.SizeChanged -= TitleBarTourHost_SizeChanged; } catch (Exception ex) when (ex is not OutOfMemoryException) { }
            try { _tourChrome.Dispose(); } catch (Exception ex) when (ex is not OutOfMemoryException) { }
            _tourChrome = null;
        }
        ThemeService.Active.ThemeChanged -= OnThemeChanged;
        RatingLabels.ModeChanged -= OnRatingModeChanged;
        Root.Loaded -= Root_Loaded;
        Root.SizeChanged -= Root_SizeChanged;
        TitleBarTourHost.SizeChanged -= TitleBarTourHost_SizeChanged;
        Root.KeyDown -= Root_KeyDown;
        try { _textShadowHelper?.Dispose(); } catch (Exception ex) when (ex is not OutOfMemoryException) { }
        _textShadowHelper = null;
        ReleaseActiveImages();
        DeckGridHost.Children.Clear();
        PkLeftCardHost.Child = null;
        PkRightCardHost.Child = null;
        PkWinnerCardHost.Child = null;
        _poolContentHost?.Children.Clear();
        PoolDrawerHost.Child = null;
        _poolContentHost = null;
        _poolSearchBox = null;
        _poolTabRow = null;
        _poolSearchOwnRow = null;
        _poolCatalog = null;
        _setMembersById = null;
        WindowMaterialHelper.Detach(this, ref _backdrop);
    }

    #endregion
}
