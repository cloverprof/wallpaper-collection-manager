using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using WallArchivist.Classification;
using WallArchivist.Services;
using WallArchivist.ViewModels;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.System;
using WinRT.Interop;

namespace WallArchivist.Views;

internal sealed partial class WorkshopSubscribeDialog : ContentDialog
{
    private enum DialogMode
    {
        Search,
        Links,
        Screenshot
    }
    private sealed record SortChoice(WorkshopSearchSort Sort, string Label)
    {
        public override string ToString() => Label;
    }

    private sealed record TypeChoice(string? Tag, string Label)
    {
        public override string ToString() => Label;
    }

    private sealed record SizeCapChoice(long? MaxBytes, string Label)
    {
        public override string ToString() => Label;
    }

    private sealed class CardBinding
    {
        public required WorkshopRemoteItem Item { get; init; }
        public required Border Root { get; init; }
        public required Image Cover { get; init; }
        public required TextBlock StatusBadgeText { get; init; }
        public required Border StatusBadge { get; init; }
        public required CheckBox SelectBox { get; init; }
        public required StackPanel ActionRow { get; init; }
        public required TextBlock TitleBlock { get; init; }
        public Button? DownloadButton { get; set; }
        public bool CanDownload { get; set; }
    }

    private readonly MainViewModel _viewModel;
    private readonly IWallpaperService? _wallpaperService;
    private readonly string? _engineExecutable;
    private readonly Action _onLibraryUpdated;
    private readonly Window _ownerWindow;
    private readonly bool _autoPasteOnOpen;
    private readonly IReadOnlyList<StorageFile>? _initialImageFiles;

    private readonly Button _searchTabButton = new() { Height = 32, Padding = new Thickness(12, 0, 12, 0), VerticalContentAlignment = VerticalAlignment.Center, CornerRadius = new CornerRadius(6) };
    private readonly Button _linksTabButton = new() { Height = 32, Padding = new Thickness(12, 0, 12, 0), VerticalContentAlignment = VerticalAlignment.Center, CornerRadius = new CornerRadius(6) };
    private readonly Button _screenshotTabButton = new() { Height = 32, Padding = new Thickness(12, 0, 12, 0), VerticalContentAlignment = VerticalAlignment.Center, CornerRadius = new CornerRadius(6) };
    private readonly StackPanel _searchPanel = new() { Spacing = 8 };
    private readonly StackPanel _linksPanel = new() { Spacing = 8, Visibility = Visibility.Collapsed };
    private readonly StackPanel _screenshotPanel = new() { Spacing = 8, Visibility = Visibility.Collapsed };
    private readonly StackPanel _sharedRatingRow = new() { Orientation = Orientation.Horizontal, Spacing = 10 };
    private readonly StackPanel _sharedBatchFilterRow = new() { Orientation = Orientation.Horizontal, Spacing = 8 };
    private readonly CheckBox _typeVideoCheck = new() { Content = UiText.Get("视频"), MinWidth = 0, IsChecked = true };
    private readonly CheckBox _typeSceneCheck = new() { Content = UiText.Get("场景"), MinWidth = 0, IsChecked = true };
    private readonly CheckBox _typeWebCheck = new() { Content = UiText.Get("网页"), MinWidth = 0, IsChecked = true };
    private readonly CheckBox _typeAppCheck = new() { Content = UiText.Get("应用程序"), MinWidth = 0, IsChecked = true };
    private readonly ComboBox _maxSizeBox = new() { MinWidth = 114 };
    private readonly CheckBox _autoPlayGifCheck = new() { Content = UiText.Get("GIF 动图封面"), MinWidth = 0, IsChecked = true };
    private readonly StackPanel _screenshotGroupsHost = new() { Spacing = 10, Visibility = Visibility.Collapsed };

    // Name search controls
    private readonly TextBox _searchInput = new()
    {
        PlaceholderText = UiText.Get("输入壁纸名称、作品或角色关键词，回车开始搜索…"),
        HorizontalAlignment = HorizontalAlignment.Stretch
    };
    private readonly Button _searchButton = new() { Content = UiText.Get("搜索比对"), Height = 32, Padding = new Thickness(14, 0, 14, 0), VerticalContentAlignment = VerticalAlignment.Center, CornerRadius = new CornerRadius(6) };
    private readonly Button _autoFirstButton = new() { Content = UiText.Get("自动订阅首项"), Height = 32, Padding = new Thickness(12, 0, 12, 0), VerticalContentAlignment = VerticalAlignment.Center, CornerRadius = new CornerRadius(6) };
    private readonly CheckBox _batchNamesCheck = new() { Content = UiText.Get("多行批量搜名") };
    private readonly ComboBox _sortBox = new() { MinWidth = 128 };
    private readonly ComboBox _typeBox = new() { MinWidth = 108 };
    private readonly CheckBox _ratingEveryone = new() { Content = RatingLabels.WorkshopName(WallpaperContentRating.Everyone), MinWidth = 0, IsChecked = true };
    private readonly CheckBox _ratingQuestionable = new() { Content = RatingLabels.WorkshopName(WallpaperContentRating.Questionable), MinWidth = 0, IsChecked = true };
    private readonly CheckBox _ratingMature = new() { Content = RatingLabels.WorkshopName(WallpaperContentRating.Mature), MinWidth = 0, IsChecked = false };
    private readonly CheckBox _ratingUnknown = new() { Content = RatingLabels.WorkshopName(WallpaperContentRating.Unknown), MinWidth = 0, IsChecked = true };
    private readonly CheckBox _hideInstalledCheck = new() { Content = UiText.Get("隐藏已入库") };

    // Batch link controls
    private readonly TextBox _linksInput = new()
    {
        AcceptsReturn = true,
        TextWrapping = TextWrapping.Wrap,
        Height = 96,
        PlaceholderText = UiText.Get("粘贴一个或多个 Steam 工坊链接、合集链接、steam:// 或工坊 ID（支持整段聊天记录直接粘贴，每行或任意分隔均可）")
    };
    private readonly Button _pasteClipboardButton = new() { Content = UiText.Get("粘贴剪贴板"), Height = 32, Padding = new Thickness(12, 0, 12, 0), VerticalContentAlignment = VerticalAlignment.Center, CornerRadius = new CornerRadius(6) };
    private readonly Button _importFileButton = new() { Content = UiText.Get("从文本文件导入…"), Height = 32, Padding = new Thickness(12, 0, 12, 0), VerticalContentAlignment = VerticalAlignment.Center, CornerRadius = new CornerRadius(6) };
    private readonly Button _openSharePackButton = new() { Content = UiText.Get("导入分享包…"), Height = 32, Padding = new Thickness(12, 0, 12, 0), VerticalContentAlignment = VerticalAlignment.Center, CornerRadius = new CornerRadius(6) };
    private readonly Button _clearLinksButton = new() { Content = UiText.Get("清空"), Height = 32, Padding = new Thickness(12, 0, 12, 0), VerticalContentAlignment = VerticalAlignment.Center, CornerRadius = new CornerRadius(6) };
    private readonly TextBlock _linksCountText = new() { FontSize = 12, VerticalAlignment = VerticalAlignment.Center, IsTextSelectionEnabled = true };
    private readonly Button _parseLinksButton = new() { Content = UiText.Get("解析封面与详情比对"), Height = 32, Padding = new Thickness(14, 0, 14, 0), VerticalContentAlignment = VerticalAlignment.Center, CornerRadius = new CornerRadius(6) };
    private readonly Button _directSubscribeButton = new() { Content = UiText.Get("直接订阅全部"), Height = 32, Padding = new Thickness(12, 0, 12, 0), VerticalContentAlignment = VerticalAlignment.Center, CornerRadius = new CornerRadius(6) };

    // Shared status, results & footer controls
    private readonly StackPanel _statusRow = new() { Orientation = Orientation.Horizontal, Spacing = 8, Visibility = Visibility.Collapsed };
    private readonly ProgressRing _busyRing = new() { Width = 16, Height = 16, IsActive = false, Visibility = Visibility.Collapsed };
    private readonly TextBlock _statusText = new() { FontSize = 12, LineHeight = 18, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center, IsTextSelectionEnabled = true };
    private readonly ScrollViewer _resultsScroll = new() { VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    private readonly Grid _cardsGrid = new() { ColumnSpacing = 10, RowSpacing = 10 };
    private readonly TextBlock _emptyHint = new() { FontSize = 13, LineHeight = 19, TextWrapping = TextWrapping.Wrap, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(12, 28, 12, 28), IsTextSelectionEnabled = true };

    private readonly Grid _paginationRow = new() { ColumnSpacing = 8, Visibility = Visibility.Collapsed };
    private readonly Button _prevPageButton = new() { Content = UiText.Get("上一页"), Height = 32, Padding = new Thickness(12, 0, 12, 0), VerticalContentAlignment = VerticalAlignment.Center, CornerRadius = new CornerRadius(6) };
    private readonly TextBlock _pageInfoText = new() { FontSize = 12, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center, IsTextSelectionEnabled = true };
    private readonly Button _nextPageButton = new() { Content = UiText.Get("下一页"), Height = 32, Padding = new Thickness(12, 0, 12, 0), VerticalContentAlignment = VerticalAlignment.Center, CornerRadius = new CornerRadius(6) };

    private readonly Button _selectAllUnsubButton = new() { Content = UiText.Get("全选未订阅"), Height = 32, Padding = new Thickness(12, 0, 12, 0), VerticalContentAlignment = VerticalAlignment.Center, CornerRadius = new CornerRadius(6) };
    private readonly Button _clearSelectionButton = new() { Content = UiText.Get("清空选择"), Height = 32, Padding = new Thickness(12, 0, 12, 0), VerticalContentAlignment = VerticalAlignment.Center, CornerRadius = new CornerRadius(6) };
    private readonly TextBlock _selectionSummaryText = new() { FontSize = 12, VerticalAlignment = VerticalAlignment.Center, IsTextSelectionEnabled = true };
    private readonly CheckBox _autoRefreshCheck = new() { Content = UiText.Get("下载完成后自动刷新入库并加入待确认分类"), IsChecked = true };
    private readonly CheckBox _autoApplySingleCheck = new() { Content = UiText.Get("单张下载完成后自动设为桌面壁纸"), IsChecked = false };
    private readonly Button _subscribeSelectedButton = new() { Content = UiText.Get("订阅并下载所选"), Height = 36, Padding = new Thickness(16, 0, 16, 0), VerticalContentAlignment = VerticalAlignment.Center, CornerRadius = new CornerRadius(6), IsEnabled = false };

    private readonly SortChoice[] _sortChoices =
    [
        new(WorkshopSearchSort.Relevance, UiText.Get("关键词相关")),
        new(WorkshopSearchSort.TrendingDay, UiText.Get("今日热门（近 1 天）")),
        new(WorkshopSearchSort.TrendingWeek, UiText.Get("本周热门（近 7 天）")),
        new(WorkshopSearchSort.TrendingMonth, UiText.Get("本月热门（近 30 天）")),
        new(WorkshopSearchSort.TrendingYear, UiText.Get("年度热门（近 365 天）")),
        new(WorkshopSearchSort.MostSubscribed, UiText.Get("最多订阅")),
        new(WorkshopSearchSort.TopRated, UiText.Get("最高评分")),
        new(WorkshopSearchSort.MostRecent, UiText.Get("最新发布")),
        new(WorkshopSearchSort.LastUpdated, UiText.Get("最近更新"))
    ];

    private readonly TypeChoice[] _typeChoices =
    [
        new(null, UiText.Get("全部类型")),
        new("Scene", UiText.Get("场景")),
        new("Video", UiText.Get("视频")),
        new("Web", UiText.Get("网页")),
        new("Application", UiText.Get("应用程序"))
    ];

    private readonly SizeCapChoice[] _sizeCapChoices =
    [
        new(null, UiText.Get("体积不限")),
        new(50L * 1024 * 1024, UiText.Get("≤ 50 MB")),
        new(100L * 1024 * 1024, UiText.Get("≤ 100 MB")),
        new(200L * 1024 * 1024, UiText.Get("≤ 200 MB")),
        new(500L * 1024 * 1024, UiText.Get("≤ 500 MB"))
    ];

    private readonly Dictionary<ulong, CardBinding> _cardBindings = new();
    private readonly HashSet<ulong> _selectedIds = new();
    private readonly HashSet<ulong> _trackedDownloads = new();
    private readonly HashSet<ulong> _completedDownloads = new();
    private readonly Dictionary<ulong, WorkshopDownloadStatus> _latestStatuses = new();

    private List<WorkshopRemoteItem> _currentItems = [];
    private WallpaperRatingFilter _ratingFilter;
    private DialogMode _mode = DialogMode.Search;
    private bool _isLinksMode => _mode == DialogMode.Links;
    private bool _isScreenshotMode => _mode == DialogMode.Screenshot;
    private bool _isSearchPagination;
    private string _lastSearchText = "";
    private uint _currentPage = 1;
    private uint _searchPageSize = 50u;
    private uint _totalMatching;
    private bool HasNextSearchPage => _isSearchPagination && _currentItems.Count > 0 && (_currentPage * Math.Max(1u, _searchPageSize) < _totalMatching);
    private bool _isBusy;
    private bool _dialogClosed;
    private bool _suppressSelectionEvents;
    private ulong _autoApplyTargetId;
    private bool _hasUnrefreshedDownloads;
    private readonly CancellationTokenSource _dialogLifetimeCts = new();
    private CancellationTokenSource? _activeOpCts;
    private CancellationTokenSource _previewCts = new();
    private readonly DispatcherTimer _downloadPollTimer = new() { Interval = TimeSpan.FromMilliseconds(1200) };
    private bool _pollingDownloads;
    private int _consecutiveDownloadPollFailures;
    private ulong _downloadLastBytesDown;
    private DateTimeOffset _downloadLastProgressUtc = DateTimeOffset.UtcNow;
    private Grid? _dialogRootGrid;
    private Grid? _glassHostGrid;
    private TextBlock? _dialogTitleText;
    private bool _scrollFormActive;
    private readonly DialogGlassChrome _glassChrome = new();
    private readonly SolidColorBrush _cardBrush = new();
    private readonly SolidColorBrush _borderHairlineBrush = new();
    private readonly SolidColorBrush _secondaryBrush = new();
    private readonly SolidColorBrush _badgeBgBrush = new();
    private readonly SolidColorBrush _badgeFgBrush = new();
    private readonly SolidColorBrush _warningBannerBgBrush = new();
    private readonly SolidColorBrush _warningBannerBorderBrush = new();
    private readonly SolidColorBrush _alertBannerBgBrush = new();
    private readonly SolidColorBrush _alertBannerBorderBrush = new();
    private readonly SolidColorBrush _reviewNoteFgBrush = new();
    private LinearGradientBrush? _cardRimBrush;
    private Brush _cardBorderBrush = null!;
    private FrameworkElement? _modeTabsHost;
    private InteractiveTourController? _tourController;
    private TourEntryChrome? _tourChrome;
    private bool _tourThemeSubscribed;

    public bool LibraryRefreshed { get; private set; }
    public bool HasUnrefreshedDownloads => _hasUnrefreshedDownloads;
    public bool RequestedSharePackImport { get; private set; }

    public WorkshopSubscribeDialog(
        MainViewModel viewModel,
        IWallpaperService? wallpaperService,
        XamlRoot root,
        Action onLibraryUpdated,
        bool startInScreenshotMode = false,
        Window? ownerWindow = null,
        bool autoPasteOnOpen = false,
        IReadOnlyList<StorageFile>? initialImageFiles = null)
    {
        _viewModel = viewModel;
        _wallpaperService = wallpaperService;
        _engineExecutable = wallpaperService?.GetWallpaperEnginePath();
        _onLibraryUpdated = onLibraryUpdated;
        _ownerWindow = ownerWindow ?? App.Current.MainWindow;
        _autoPasteOnOpen = autoPasteOnOpen;
        _initialImageFiles = initialImageFiles;
        _ratingFilter = WallpaperRatingFilter.Everyone | WallpaperRatingFilter.Questionable | WallpaperRatingFilter.Unknown;

        Title = null;
        AutomationProperties.SetName(this, UiText.Get("Steam 工坊搜索与批量订阅"));
        XamlRoot = root;
        CloseButtonText = UiText.Get("关闭");
        DefaultButton = ContentDialogButton.None;

        ConfigureSizing(root);
        InitializeControls();
        InitializeScreenshotControls();
        var layout = BuildLayout(root);
        var shadowTargets = BuildShadowTargets();
        _glassHostGrid = _scrollFormActive
            ? _glassChrome.WrapDialogContent(
                this,
                layout,
                shadowTargets: null,
                scrollViewer: _resultsScroll,
                scrolledTargets: shadowTargets)
            : _glassChrome.WrapDialogContent(
                this,
                layout,
                shadowTargets: shadowTargets);
        Content = _glassHostGrid;
        SyncDialogGlassTheme();
        WireEvents();
        WireScreenshotEvents();
        UpdateModeVisuals();
        UpdateLinksSummary();
        UpdateSelectionSummary();
        RenderEmptyState(UiText.Get("输入壁纸名称开始搜索比对，切换到“批量链接 / 合集订阅”，或点“从截图找壁纸”直接 Ctrl+V 粘贴截图。"));
        if (startInScreenshotMode)
            SwitchMode(DialogMode.Screenshot);
    }

    private void ConfigureSizing(XamlRoot root)
    {
        double w = root.Size.Width;
        if (w < 380)
        {
            Resources["ContentDialogMinWidth"] = Math.Max(220, w - 12);
            Resources["ContentDialogMaxWidth"] = Math.Max(240, w - 8);
            Resources["ContentDialogPadding"] = new Thickness(12);
        }
        else if (w < 680)
        {
            double target = Math.Max(340, w - 32);
            Resources["ContentDialogMinWidth"] = target;
            Resources["ContentDialogMaxWidth"] = target;
        }
        else
        {
            double target = Math.Min(1100, w - 36);
            Resources["ContentDialogMinWidth"] = Math.Min(820, target);
            Resources["ContentDialogMaxWidth"] = target;
        }
    }

    private void InitializeControls()
    {
        _searchTabButton.Content = UiText.Get("按名称搜索与比对");
        _linksTabButton.Content = UiText.Get("批量链接 / 合集订阅");
        _screenshotTabButton.Content = UiText.Get("从截图找壁纸");
        ToolTipService.SetToolTip(_searchTabButton, UiText.Get("按壁纸名称搜索工坊，支持订阅首项、封面比对或每行批量搜名。"));
        ToolTipService.SetToolTip(_linksTabButton, UiText.Get("批量粘贴工坊链接、合集链接或工坊 ID，识别后订阅下载。"));
        ToolTipService.SetToolTip(_screenshotTabButton, UiText.Get("粘贴 B 站等壁纸分享截图或选择本地图片，本地拆卡识别标题、比对封面后确认批量下载。"));

        ToolTipService.SetToolTip(_searchInput, UiText.Get("输入壁纸名称、角色或作品名；留空直接点搜索可浏览近期热门壁纸。"));
        ToolTipService.SetToolTip(_searchButton, UiText.Get("获取工坊封面、体积、评分与标签，方便逐张比对后勾选下载。"));
        ToolTipService.SetToolTip(_autoFirstButton, UiText.Get("搜索并自动订阅最匹配的第 1 张壁纸（多行模式则为每行自动订阅首项）。"));
        ToolTipService.SetToolTip(_batchNamesCheck, UiText.Get("开启后可每行输入一个壁纸名称，批量自动订阅首项或每行展开前 4 个候选比对。"));

        _sortBox.ItemsSource = _sortChoices;
        _sortBox.SelectedIndex = 0;
        AutomationProperties.SetName(_sortBox, UiText.Get("搜索排序"));
        ToolTipService.SetToolTip(_sortBox, UiText.Get("选择工坊搜索结果的排序方式。"));

        _typeBox.ItemsSource = _typeChoices;
        _typeBox.SelectedIndex = 0;
        AutomationProperties.SetName(_typeBox, UiText.Get("壁纸类型筛选"));
        ToolTipService.SetToolTip(_typeBox, UiText.Get("按壁纸类型（场景、视频、网页、应用）筛选搜索结果。"));

        _maxSizeBox.ItemsSource = _sizeCapChoices;
        _maxSizeBox.SelectedIndex = 0;
        AutomationProperties.SetName(_maxSizeBox, UiText.Get("体积上限筛选"));
        ToolTipService.SetToolTip(_maxSizeBox, UiText.Get("限制单张壁纸体积上限（如 ≤ 200 MB），超限项会自动标红并跳过批量勾选。"));
        ToolTipService.SetToolTip(_typeVideoCheck, UiText.Get("允许筛选与勾选视频类型壁纸。"));
        ToolTipService.SetToolTip(_typeSceneCheck, UiText.Get("允许筛选与勾选场景类型壁纸。"));
        ToolTipService.SetToolTip(_typeWebCheck, UiText.Get("允许筛选与勾选网页类型壁纸。"));
        ToolTipService.SetToolTip(_typeAppCheck, UiText.Get("允许筛选与勾选应用类型壁纸。"));
        ToolTipService.SetToolTip(_autoPlayGifCheck, UiText.Get("提前播放工坊 GIF 动态预览封面，方便下单前确认动态效果。"));

        ToolTipService.SetToolTip(_ratingEveryone, RatingLabels.WorkshopName(WallpaperContentRating.Everyone));
        ToolTipService.SetToolTip(_ratingQuestionable, RatingLabels.WorkshopName(WallpaperContentRating.Questionable));
        ToolTipService.SetToolTip(_ratingMature, RatingLabels.WorkshopName(WallpaperContentRating.Mature));
        ToolTipService.SetToolTip(_ratingUnknown, RatingLabels.WorkshopName(WallpaperContentRating.Unknown));

        ToolTipService.SetToolTip(_hideInstalledCheck, UiText.Get("在候选列表中隐藏本地壁纸库里已经存在的项目。"));

        ToolTipService.SetToolTip(_linksInput, UiText.Get("支持混合文本粘贴，自动过滤站外无关网址、分辨率和 17 位作者 ID，并自动展开工坊合集链接。"));
        ToolTipService.SetToolTip(_pasteClipboardButton, UiText.Get("将剪贴板内容追加粘贴到输入框并立即统计工坊 ID。"));
        ToolTipService.SetToolTip(_importFileButton, UiText.Get("从本地 .txt / .md / .csv 文件读取壁纸链接列表。"));
        ToolTipService.SetToolTip(_openSharePackButton, UiText.Get("打开 .wallshare.json 壁纸分享包，下载并导入分类。"));
        ToolTipService.SetToolTip(_clearLinksButton, UiText.Get("清空当前输入的链接内容。"));
        ToolTipService.SetToolTip(_parseLinksButton, UiText.Get("先从 Steam 拉取每条链接的封面、大小、评分与合集子项，核对后再决定订阅哪些。"));
        ToolTipService.SetToolTip(_directSubscribeButton, UiText.Get("跳过封面预览，直接展开合集并批量订阅所有未订阅项，同时触发 Steam 高优先级下载。"));

        ToolTipService.SetToolTip(_prevPageButton, UiText.Get("查看上一页搜索结果。"));
        ToolTipService.SetToolTip(_nextPageButton, UiText.Get("查看下一页搜索结果。"));
        ToolTipService.SetToolTip(_selectAllUnsubButton, UiText.Get("勾选当前列表中尚未订阅的壁纸。"));
        ToolTipService.SetToolTip(_clearSelectionButton, UiText.Get("取消勾选所有候选壁纸。"));
        ToolTipService.SetToolTip(_autoRefreshCheck, UiText.Get("Steam 下载完成后自动扫描新壁纸并加入待确认分类队列。"));
        ToolTipService.SetToolTip(_autoApplySingleCheck, UiText.Get("单张壁纸通过“自动订阅首项”或卡片“立即下载”下完后，自动切换为当前桌面壁纸。"));
        ToolTipService.SetToolTip(_subscribeSelectedButton, UiText.Get("向当前 Steam 账号提交订阅并立即请求高优先级下载。"));

        ApplyButtonStyle(_searchButton, "GlassPrimaryButtonStyle");
        ApplyButtonStyle(_autoFirstButton, "GlassCompactButtonStyle");
        ApplyButtonStyle(_pasteClipboardButton, "GlassCompactButtonStyle");
        ApplyButtonStyle(_importFileButton, "GlassCompactButtonStyle");
        ApplyButtonStyle(_openSharePackButton, "GlassCompactButtonStyle");
        ApplyButtonStyle(_clearLinksButton, "GlassCompactButtonStyle");
        ApplyButtonStyle(_parseLinksButton, "GlassPrimaryButtonStyle");
        ApplyButtonStyle(_directSubscribeButton, "GlassCompactButtonStyle");
        ApplyButtonStyle(_prevPageButton, "GlassCompactButtonStyle");
        ApplyButtonStyle(_nextPageButton, "GlassCompactButtonStyle");
        ApplyButtonStyle(_selectAllUnsubButton, "GlassCompactButtonStyle");
        ApplyButtonStyle(_clearSelectionButton, "GlassCompactButtonStyle");
        ApplyButtonStyle(_subscribeSelectedButton, "GlassHeroPrimaryButtonStyle");

        Microsoft.UI.Xaml.Documents.Typography.SetNumeralAlignment(_linksCountText, FontNumeralAlignment.Tabular);
        Microsoft.UI.Xaml.Documents.Typography.SetNumeralAlignment(_statusText, FontNumeralAlignment.Tabular);
        Microsoft.UI.Xaml.Documents.Typography.SetNumeralAlignment(_pageInfoText, FontNumeralAlignment.Tabular);
        Microsoft.UI.Xaml.Documents.Typography.SetNumeralAlignment(_selectionSummaryText, FontNumeralAlignment.Tabular);

        _linksCountText.Foreground = _secondaryBrush;
        _statusText.Foreground = _secondaryBrush;
        _emptyHint.Foreground = _secondaryBrush;
        _pageInfoText.Foreground = _secondaryBrush;
        _selectionSummaryText.Foreground = _secondaryBrush;
    }

    private static void ApplyButtonStyle(Button button, string styleKey)
    {
        if (Application.Current?.Resources.TryGetValue(styleKey, out var obj) == true && obj is Style style)
            button.Style = style;
    }

    private TextBlock[] BuildShadowTargets() => _dialogTitleText is not null
        ? [_dialogTitleText, _statusText, _selectionSummaryText, _pageInfoText, _linksCountText, _screenshotHintText]
        : [_statusText, _selectionSummaryText, _pageInfoText, _linksCountText, _screenshotHintText];

    private void SyncDialogGlassTheme()
    {
        if (_dialogClosed) return;
        var theme = ThemeService.Active;
        var shadowTargets = BuildShadowTargets();
        var palette = _glassHostGrid is not null
            ? (_scrollFormActive
                ? _glassChrome.ApplyToContentDialog(
                    this,
                    _glassHostGrid,
                    shadowTargets: null,
                    scrollViewer: _resultsScroll,
                    scrolledTargets: shadowTargets)
                : _glassChrome.ApplyToContentDialog(
                    this,
                    _glassHostGrid,
                    shadowTargets: shadowTargets))
            : WindowMaterialHelper.ComputeSurfacePalette(WindowMaterialHelper.CaptureSecondaryThemeSignature(theme));

        WindowMaterialHelper.SetBrushColor(_cardBrush, palette.Card);
        WindowMaterialHelper.SetBrushColor(_borderHairlineBrush, palette.BorderHairline);
        WindowMaterialHelper.SetBrushColor(_secondaryBrush, theme.IsHighContrast ? palette.TextPrimary : palette.TextSecondary);
        WindowMaterialHelper.SetBrushColor(_badgeBgBrush, ResolveCoverBadgeBackground());
        WindowMaterialHelper.SetBrushColor(_badgeFgBrush, ResolveCoverBadgeForeground());
        _cardBorderBrush = theme.IsHighContrast
            ? _borderHairlineBrush
            : WindowMaterialHelper.UpdateGlassRimBrush(ref _cardRimBrush, palette.IsTranslucent, palette.IsLight, _borderHairlineBrush);

        if (theme.IsHighContrast)
        {
            WindowMaterialHelper.SetBrushColor(_warningBannerBgBrush, palette.Panel);
            WindowMaterialHelper.SetBrushColor(_warningBannerBorderBrush, palette.BorderHairline);
            WindowMaterialHelper.SetBrushColor(_alertBannerBgBrush, palette.Panel);
            WindowMaterialHelper.SetBrushColor(_alertBannerBorderBrush, palette.BorderHairline);
            WindowMaterialHelper.SetBrushColor(_reviewNoteFgBrush, palette.TextPrimary);
        }
        else if (palette.IsLight)
        {
            WindowMaterialHelper.SetBrushColor(_warningBannerBgBrush, ColorHelper.FromArgb(34, 217, 119, 6));
            WindowMaterialHelper.SetBrushColor(_warningBannerBorderBrush, ColorHelper.FromArgb(132, 180, 83, 9));
            WindowMaterialHelper.SetBrushColor(_alertBannerBgBrush, ColorHelper.FromArgb(32, 234, 88, 12));
            WindowMaterialHelper.SetBrushColor(_alertBannerBorderBrush, ColorHelper.FromArgb(132, 194, 65, 12));
            WindowMaterialHelper.SetBrushColor(_reviewNoteFgBrush, ColorHelper.FromArgb(255, 143, 79, 0));
        }
        else
        {
            WindowMaterialHelper.SetBrushColor(_warningBannerBgBrush, ColorHelper.FromArgb(40, 217, 119, 6));
            WindowMaterialHelper.SetBrushColor(_warningBannerBorderBrush, ColorHelper.FromArgb(140, 217, 119, 6));
            WindowMaterialHelper.SetBrushColor(_alertBannerBgBrush, ColorHelper.FromArgb(36, 234, 88, 12));
            WindowMaterialHelper.SetBrushColor(_alertBannerBorderBrush, ColorHelper.FromArgb(140, 234, 88, 12));
            WindowMaterialHelper.SetBrushColor(_reviewNoteFgBrush, ColorHelper.FromArgb(255, 255, 200, 112));
        }

        foreach (var binding in _cardBindings.Values)
            binding.Root.BorderBrush = _cardBorderBrush;
        SyncScreenshotCardBorders();
    }

    private UIElement BuildLayout(XamlRoot root)
    {
        bool narrow = root.Size.Width < (UiText.IsEnglish ? 760 : 560);
        bool compactBatchFilter = narrow || (UiText.IsEnglish && root.Size.Width < 920);
        double height = DialogLayout.WorkshopHeight(root.Size.Height);
        bool scrollForm = DialogLayout.ScrollWorkshopForm(height, compactBatchFilter);
        _scrollFormActive = scrollForm;
        var container = new Grid { RowSpacing = 8, Height = scrollForm ? double.NaN : height };
        container.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        container.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        container.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _dialogRootGrid = container;

        _tourController = new InteractiveTourController(
            container,
            tourId: "workshop-subscribe",
            profileDirectory: LocalDataPaths.ProfileDirectory,
            options: new InteractiveTourOptions(CaptionTopClearance: 8.0));
        _tourChrome = TourChromeHelper.CreateEntry(
            "workshop-subscribe",
            LocalDataPaths.ProfileDirectory,
            StartWorkshopTour,
            interactionDismissScope: container,
            compact: narrow);

        var topStack = new StackPanel { Spacing = 8 };

        // Dialog header row (Title + Astra-spec ? tour entry & one-time 6s pill)
        var headerRow = new Grid { ColumnSpacing = 8 };
        headerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        headerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var dialogTitleText = new TextBlock
        {
            Text = UiText.Get("Steam 工坊搜索与批量订阅"),
            FontSize = 20,
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
            IsTextSelectionEnabled = true,
            VerticalAlignment = VerticalAlignment.Center
        };
        _dialogTitleText = dialogTitleText;
        headerRow.Children.Add(dialogTitleText);
        Grid.SetColumn(_tourChrome.Root, 1);
        headerRow.Children.Add(_tourChrome.Root);
        topStack.Children.Add(headerRow);

        // Mode tabs (wrap onto 2 rows when narrow so English tab labels never clip)
        if (narrow)
        {
            var tabsStack = new StackPanel { Spacing = 6 };
            var tabRow1 = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            tabRow1.Children.Add(_searchTabButton);
            tabRow1.Children.Add(_linksTabButton);
            var tabRow2 = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            tabRow2.Children.Add(_screenshotTabButton);
            tabsStack.Children.Add(tabRow1);
            tabsStack.Children.Add(tabRow2);
            _modeTabsHost = tabsStack;
            topStack.Children.Add(tabsStack);
        }
        else
        {
            var tabs = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            tabs.Children.Add(_searchTabButton);
            tabs.Children.Add(_linksTabButton);
            tabs.Children.Add(_screenshotTabButton);
            _modeTabsHost = tabs;
            topStack.Children.Add(tabs);
        }

        // Mode A: Name search panel
        var searchRow = new Grid { ColumnSpacing = 6, RowSpacing = 6 };
        if (narrow)
        {
            searchRow.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            searchRow.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            searchRow.Children.Add(_searchInput);
            var btns = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            btns.Children.Add(_searchButton);
            btns.Children.Add(_autoFirstButton);
            Grid.SetRow(btns, 1);
            searchRow.Children.Add(btns);
        }
        else
        {
            searchRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            searchRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            searchRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            searchRow.Children.Add(_searchInput);
            Grid.SetColumn(_searchButton, 1);
            Grid.SetColumn(_autoFirstButton, 2);
            searchRow.Children.Add(_searchButton);
            searchRow.Children.Add(_autoFirstButton);
        }
        _searchPanel.Children.Add(searchRow);

        var filterWrap = new StackPanel { Orientation = narrow ? Orientation.Vertical : Orientation.Horizontal, Spacing = 8 };
        var filterGroup1 = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        filterGroup1.Children.Add(_sortBox);
        filterGroup1.Children.Add(_typeBox);
        var filterGroup2 = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        filterGroup2.Children.Add(_batchNamesCheck);
        filterGroup2.Children.Add(_hideInstalledCheck);
        filterWrap.Children.Add(filterGroup1);
        filterWrap.Children.Add(filterGroup2);
        _searchPanel.Children.Add(filterWrap);

        var ratingLabel = new TextBlock { Text = UiText.Get("工坊分级："), FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Foreground = _secondaryBrush };
        _sharedRatingRow.Children.Add(ratingLabel);
        _sharedRatingRow.Children.Add(_ratingEveryone);
        _sharedRatingRow.Children.Add(_ratingQuestionable);
        _sharedRatingRow.Children.Add(_ratingMature);
        _sharedRatingRow.Children.Add(_ratingUnknown);
        topStack.Children.Add(_searchPanel);

        // Mode B: Batch links panel (wrapping toolbar + dedicated count row)
        _linksPanel.Children.Add(_linksInput);
        if (narrow)
        {
            var linksToolRow1 = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            linksToolRow1.Children.Add(_pasteClipboardButton);
            linksToolRow1.Children.Add(_importFileButton);
            var linksToolRow2 = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            linksToolRow2.Children.Add(_openSharePackButton);
            linksToolRow2.Children.Add(_clearLinksButton);
            var linksToolsStack = new StackPanel { Spacing = 6 };
            linksToolsStack.Children.Add(linksToolRow1);
            linksToolsStack.Children.Add(linksToolRow2);
            _linksPanel.Children.Add(linksToolsStack);
        }
        else
        {
            var linksToolRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            linksToolRow.Children.Add(_pasteClipboardButton);
            linksToolRow.Children.Add(_importFileButton);
            linksToolRow.Children.Add(_openSharePackButton);
            linksToolRow.Children.Add(_clearLinksButton);
            _linksPanel.Children.Add(linksToolRow);
        }
        _linksPanel.Children.Add(_linksCountText);

        var linksActionRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        linksActionRow.Children.Add(_parseLinksButton);
        linksActionRow.Children.Add(_directSubscribeButton);
        _linksPanel.Children.Add(linksActionRow);
        topStack.Children.Add(_linksPanel);

        // Mode C: Screenshot import panel
        BuildScreenshotPanel(narrow);
        topStack.Children.Add(_screenshotPanel);

        // Shared batch filter row split into 2 clean groups: types group + size/GIF group
        var typeLabel = new TextBlock { Text = UiText.Get("类型与体积："), FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Foreground = _secondaryBrush };
        var typeGroup = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        typeGroup.Children.Add(typeLabel);
        typeGroup.Children.Add(_typeVideoCheck);
        typeGroup.Children.Add(_typeSceneCheck);
        typeGroup.Children.Add(_typeWebCheck);
        typeGroup.Children.Add(_typeAppCheck);
        var sizeGifGroup = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        sizeGifGroup.Children.Add(_maxSizeBox);
        sizeGifGroup.Children.Add(_autoPlayGifCheck);
        _sharedBatchFilterRow.Orientation = compactBatchFilter ? Orientation.Vertical : Orientation.Horizontal;
        _sharedBatchFilterRow.Children.Add(typeGroup);
        _sharedBatchFilterRow.Children.Add(sizeGifGroup);
        topStack.Children.Add(_sharedBatchFilterRow);

        // Shared rating filter row (visible in Search & Screenshot modes)
        topStack.Children.Add(_sharedRatingRow);

        // Status bar
        _statusRow.Children.Add(_busyRing);
        _statusRow.Children.Add(_statusText);
        topStack.Children.Add(_statusRow);
        container.Children.Add(topStack);

        // Results scroll area fills remaining height cleanly so the footer is never clipped
        var resultsHost = new StackPanel { Spacing = 8 };
        resultsHost.Children.Add(_cardsGrid);
        resultsHost.Children.Add(_screenshotGroupsHost);
        resultsHost.Children.Add(_emptyHint);
        if (!scrollForm) _resultsScroll.Content = resultsHost;
        FrameworkElement results = scrollForm ? resultsHost : _resultsScroll;
        Grid.SetRow(results, 1);
        container.Children.Add(results);

        var bottomStack = new StackPanel { Spacing = 8 };

        // Pagination row
        _paginationRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _paginationRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _paginationRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _paginationRow.Children.Add(_prevPageButton);
        Grid.SetColumn(_pageInfoText, 1);
        _paginationRow.Children.Add(_pageInfoText);
        Grid.SetColumn(_nextPageButton, 2);
        _paginationRow.Children.Add(_nextPageButton);
        bottomStack.Children.Add(_paginationRow);

        // Options + footer action row
        var optionsPanel = new StackPanel { Orientation = narrow ? Orientation.Vertical : Orientation.Horizontal, Spacing = 10 };
        optionsPanel.Children.Add(_autoRefreshCheck);
        optionsPanel.Children.Add(_autoApplySingleCheck);
        bottomStack.Children.Add(optionsPanel);

        var footer = new Grid { ColumnSpacing = 8, RowSpacing = 6 };
        if (narrow)
        {
            footer.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            footer.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var selRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            selRow.Children.Add(_selectAllUnsubButton);
            selRow.Children.Add(_clearSelectionButton);
            selRow.Children.Add(_selectionSummaryText);
            footer.Children.Add(selRow);
            Grid.SetRow(_subscribeSelectedButton, 1);
            _subscribeSelectedButton.HorizontalAlignment = HorizontalAlignment.Stretch;
            footer.Children.Add(_subscribeSelectedButton);
        }
        else
        {
            footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            footer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            footer.Children.Add(_selectAllUnsubButton);
            Grid.SetColumn(_clearSelectionButton, 1);
            footer.Children.Add(_clearSelectionButton);
            Grid.SetColumn(_selectionSummaryText, 2);
            footer.Children.Add(_selectionSummaryText);
            Grid.SetColumn(_subscribeSelectedButton, 3);
            footer.Children.Add(_subscribeSelectedButton);
        }
        bottomStack.Children.Add(footer);
        Grid.SetRow(bottomStack, 2);
        container.Children.Add(bottomStack);

        if (!scrollForm) return container;
        _resultsScroll.MaxHeight = height;
        _resultsScroll.Content = container;
        return _resultsScroll;
    }
}
