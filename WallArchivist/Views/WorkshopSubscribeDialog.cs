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

    private void WireEvents()
    {
        _searchTabButton.Click += (_, _) => SwitchMode(DialogMode.Search);
        _linksTabButton.Click += (_, _) => SwitchMode(DialogMode.Links);
        _screenshotTabButton.Click += (_, _) => SwitchMode(DialogMode.Screenshot);

        _batchNamesCheck.Checked += (_, _) => UpdateSearchBoxMode();
        _batchNamesCheck.Unchecked += (_, _) => UpdateSearchBoxMode();
        _searchInput.KeyDown += async (_, args) =>
        {
            if (args.Key == VirtualKey.Enter && _batchNamesCheck.IsChecked != true && !_isBusy)
            {
                args.Handled = true;
                await RunNameSearchAsync(page: 1, autoSubscribeFirst: false);
            }
        };
        _searchButton.Click += async (_, _) => await RunNameSearchAsync(page: 1, autoSubscribeFirst: false);
        _autoFirstButton.Click += async (_, _) => await RunNameSearchAsync(page: 1, autoSubscribeFirst: true);
        _hideInstalledCheck.Checked += (_, _) => RenderCards();
        _hideInstalledCheck.Unchecked += (_, _) => RenderCards();

        void SyncRatings()
        {
            var next = WallpaperRatingFilter.None;
            if (_ratingEveryone.IsChecked == true) next |= WallpaperRatingFilter.Everyone;
            if (_ratingQuestionable.IsChecked == true) next |= WallpaperRatingFilter.Questionable;
            if (_ratingMature.IsChecked == true) next |= WallpaperRatingFilter.Mature;
            if (_ratingUnknown.IsChecked == true) next |= WallpaperRatingFilter.Unknown;
            if (next == WallpaperRatingFilter.None)
            {
                next = WallpaperRatingFilter.Everyone;
                _ratingEveryone.IsChecked = true;
            }
            _ratingFilter = next;
        }
        _ratingEveryone.Checked += (_, _) => SyncRatings();
        _ratingEveryone.Unchecked += (_, _) => SyncRatings();
        _ratingQuestionable.Checked += (_, _) => SyncRatings();
        _ratingQuestionable.Unchecked += (_, _) => SyncRatings();
        _ratingMature.Checked += (_, _) => SyncRatings();
        _ratingMature.Unchecked += (_, _) => SyncRatings();
        _ratingUnknown.Checked += (_, _) => SyncRatings();
        _ratingUnknown.Unchecked += (_, _) => SyncRatings();

        void SyncBatchFilter()
        {
            var filter = BuildActiveCandidateFilter();
            _screenshotCoordinator?.SetFilter(filter);
            if (!_isScreenshotMode)
            {
                _selectedIds.RemoveWhere(id =>
                {
                    var found = _currentItems.FirstOrDefault(i => i.Id == id);
                    return found is not null && !filter.Allows(found);
                });
                RenderCards();
            }
            else
            {
                RenderScreenshotGroups();
            }
            UpdateSelectionSummary();
        }
        _typeVideoCheck.Checked += (_, _) => SyncBatchFilter();
        _typeVideoCheck.Unchecked += (_, _) => SyncBatchFilter();
        _typeSceneCheck.Checked += (_, _) => SyncBatchFilter();
        _typeSceneCheck.Unchecked += (_, _) => SyncBatchFilter();
        _typeWebCheck.Checked += (_, _) => SyncBatchFilter();
        _typeWebCheck.Unchecked += (_, _) => SyncBatchFilter();
        _typeAppCheck.Checked += (_, _) => SyncBatchFilter();
        _typeAppCheck.Unchecked += (_, _) => SyncBatchFilter();
        _maxSizeBox.SelectionChanged += (_, _) => SyncBatchFilter();
        _autoPlayGifCheck.Checked += (_, _) => RefreshGifPlayback();
        _autoPlayGifCheck.Unchecked += (_, _) => RefreshGifPlayback();

        _linksInput.TextChanged += (_, _) => UpdateLinksSummary();
        _pasteClipboardButton.Click += async (_, _) => await PasteLinksFromClipboardAsync();
        _importFileButton.Click += async (_, _) => await ImportLinksFromFileAsync();
        _openSharePackButton.Click += (_, _) => { RequestedSharePackImport = true; Hide(); };
        _clearLinksButton.Click += (_, _) => { _linksInput.Text = ""; UpdateLinksSummary(); };
        _parseLinksButton.Click += async (_, _) => await ParseAndPreviewLinksAsync();
        _directSubscribeButton.Click += async (_, _) => await DirectSubscribeLinksAsync();

        _prevPageButton.Click += async (_, _) =>
        {
            if (_currentPage > 1 && !_isBusy) await RunNameSearchAsync(page: _currentPage - 1, autoSubscribeFirst: false, overrideQuery: _lastSearchText);
        };
        _nextPageButton.Click += async (_, _) =>
        {
            if (!_isBusy) await RunNameSearchAsync(page: _currentPage + 1, autoSubscribeFirst: false, overrideQuery: _lastSearchText);
        };

        _selectAllUnsubButton.Click += (_, _) =>
        {
            if (_isScreenshotMode) SelectAllHighConfidenceScreenshot();
            else SelectAllUnsubscribed();
        };
        _clearSelectionButton.Click += (_, _) =>
        {
            if (_isScreenshotMode) ClearScreenshotSelections();
            else ClearSelection();
        };
        _subscribeSelectedButton.Click += async (_, _) =>
        {
            if (_isScreenshotMode) await SubscribeScreenshotSelectedAsync();
            else await SubscribeSelectedAsync();
        };

        _downloadPollTimer.Tick += async (_, _) => await PollActiveDownloadsAsync();
        Opened += (_, _) =>
        {
            if (!_tourThemeSubscribed && !_dialogClosed)
            {
                _tourThemeSubscribed = true;
                ThemeService.Active.ThemeChanged += OnTourThemeChanged;
            }
            _tourChrome?.ScheduleFirstVisitHintIfUnseen();
            if (_isScreenshotMode && (_autoPasteOnOpen || _initialImageFiles is { Count: > 0 }))
                _ = RunInitialScreenshotInputAsync();
        };
        Closed += (_, _) => CleanupOnClose();
    }

    private async Task RunInitialScreenshotInputAsync()
    {
        try
        {
            if (_dialogClosed) return;
            if (_initialImageFiles is { Count: > 0 } files)
                await LoadImageFilesAsync(files);
            else if (_autoPasteOnOpen)
                await PasteScreenshotFromClipboardAsync(invokedFromShortcut: true);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine($"Initial screenshot input failed: {ex.Message}");
        }
    }

    private void OnTourThemeChanged(object? sender, EventArgs e)
    {
        if (_dialogClosed) return;
        if (DispatcherQueue is { HasThreadAccess: false } queue)
        {
            queue.TryEnqueue(() => OnTourThemeChanged(sender, e));
            return;
        }
        SyncDialogGlassTheme();
        _tourChrome?.UpdateTheme(ThemeService.Brush("TextPrimaryBrush").Color, ThemeService.Brush("PrimaryBrush"));
    }

    private void StartWorkshopTour()
    {
        if (_dialogClosed || _tourController is null || _dialogRootGrid is null) return;
        InteractiveTourStep[] steps =
        [
            new(
                Id: "mode-tabs",
                Title: UiText.Get("切换订阅方式"),
                Body: UiText.Get("支持按名称搜索工坊、批量粘贴链接或合集，以及粘贴截图识图找壁纸。"),
                ResolveTarget: () => _modeTabsHost,
                PreferredPlacement: TourPlacementSide.Bottom,
                SpotlightPadding: TourSpotlightMath.DenseToolbarSpotlightPadding),
            new(
                Id: "active-input",
                Title: UiText.Get("搜索或粘贴来源"),
                Body: UiText.Get("输入壁纸关键词、粘贴工坊链接，或按 Ctrl+V 粘贴截图开始匹配。"),
                ResolveTarget: () => _mode switch
                {
                    DialogMode.Links => _linksInput,
                    DialogMode.Screenshot => _screenshotToolbarHost ?? _pasteScreenshotButton,
                    _ => _searchInput
                },
                PreferredPlacement: TourPlacementSide.Bottom,
                SpotlightPadding: 6),
            new(
                Id: "filters-subscribe",
                Title: UiText.Get("筛选并批量订阅"),
                Body: UiText.Get("可按类型、体积和分级筛选候选，核对封面后一键订阅并由 Steam 自动下载。"),
                ResolveTarget: () => _subscribeSelectedButton,
                PreferredPlacement: TourPlacementSide.Top,
                SpotlightPadding: 6)
        ];

        _tourController.Start(steps);
    }

    internal void CleanupOnClose()
    {
        if (_dialogClosed) return;
        _dialogClosed = true;
        _cardRimBrush = null;
        _glassChrome.Clear();
        if (_tourThemeSubscribed)
        {
            _tourThemeSubscribed = false;
            ThemeService.Active.ThemeChanged -= OnTourThemeChanged;
        }
        _tourController?.Dispose();
        _tourController = null;
        _tourChrome?.Dispose();
        _tourChrome = null;
        _downloadPollTimer.Stop();
        try { _activeOpCts?.Cancel(); }
        catch (ObjectDisposedException ex) { System.Diagnostics.Debug.WriteLine($"Workshop op CTS already disposed: {ex.Message}"); }
        try { _previewCts.Cancel(); }
        catch (ObjectDisposedException ex) { System.Diagnostics.Debug.WriteLine($"Workshop preview CTS already disposed: {ex.Message}"); }
        try { _dialogLifetimeCts.Cancel(); }
        catch (ObjectDisposedException) { }
        CleanupScreenshotOnClose();
        _activeOpCts?.Dispose();
        _activeOpCts = null;
        _previewCts.Dispose();
        _dialogLifetimeCts.Dispose();
        DetachAllBoundPreviewImages();
        _cardsGrid.Children.Clear();
        _screenshotGroupsHost.Children.Clear();
        ClearPreviewCache();
        DisposePreviewGate();
        _cardBindings.Clear();
        DispatcherQueue?.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            _ = Task.Run(() => App.ReclaimMemory(compactLoh: true, trimWorkingSet: false)));
    }

    private void SwitchMode(DialogMode nextMode)
    {
        if (_mode == nextMode) return;
        _mode = nextMode;
        UpdateModeVisuals();
    }

    private void UpdateModeVisuals()
    {
        _searchPanel.Visibility = _mode == DialogMode.Search ? Visibility.Visible : Visibility.Collapsed;
        _linksPanel.Visibility = _mode == DialogMode.Links ? Visibility.Visible : Visibility.Collapsed;
        _screenshotPanel.Visibility = _mode == DialogMode.Screenshot ? Visibility.Visible : Visibility.Collapsed;
        _sharedRatingRow.Visibility = _mode == DialogMode.Links ? Visibility.Collapsed : Visibility.Visible;

        _cardsGrid.Visibility = _mode == DialogMode.Screenshot ? Visibility.Collapsed : Visibility.Visible;
        _screenshotGroupsHost.Visibility = _mode == DialogMode.Screenshot ? Visibility.Visible : Visibility.Collapsed;
        _paginationRow.Visibility = _mode == DialogMode.Search && _isSearchPagination && _totalMatching > 0
            ? Visibility.Visible : Visibility.Collapsed;
        _autoApplySingleCheck.Visibility = _mode == DialogMode.Screenshot ? Visibility.Collapsed : Visibility.Visible;

        _selectAllUnsubButton.Content = _mode == DialogMode.Screenshot
            ? UiText.Get("全选高可信项")
            : UiText.Get("全选未订阅");
        ToolTipService.SetToolTip(_selectAllUnsubButton, _mode == DialogMode.Screenshot
            ? UiText.Get("为每个高可信匹配的来源自动勾选首项（跳过已入库、已订阅与待确认项）。")
            : UiText.Get("勾选当前列表中尚未订阅的壁纸。"));

        ApplyTabStyle(_searchTabButton, _mode == DialogMode.Search);
        ApplyTabStyle(_linksTabButton, _mode == DialogMode.Links);
        ApplyTabStyle(_screenshotTabButton, _mode == DialogMode.Screenshot);

        if (_mode == DialogMode.Screenshot)
            RenderScreenshotGroups();
        else
            RenderCards();
        UpdateSelectionSummary();
    }

    private static void ApplyTabStyle(Button button, bool active)
    {
        button.ClearValue(BackgroundProperty);
        button.ClearValue(ForegroundProperty);
        ApplyButtonStyle(button, active ? "GlassPrimaryButtonStyle" : "GlassCompactButtonStyle");
    }

    private void UpdateSearchBoxMode()
    {
        bool batch = _batchNamesCheck.IsChecked == true;
        _searchInput.AcceptsReturn = batch;
        _searchInput.TextWrapping = batch ? TextWrapping.Wrap : TextWrapping.NoWrap;
        _searchInput.Height = batch ? 84 : double.NaN;
        _searchInput.PlaceholderText = batch
            ? UiText.Get("每行输入一个壁纸名称（最多 50 行），支持“搜索比对”展开候选或“自动订阅首项”批量下载…")
            : UiText.Get("输入壁纸名称、作品或角色关键词，回车开始搜索…");
    }

    private void UpdateLinksSummary()
    {
        var parsed = WorkshopSubscriptions.ParseWorkshopIds(_linksInput.Text);
        if (parsed.Ids.Length == 0)
        {
            _linksCountText.Text = UiText.Get("尚未检测到工坊 ID");
            _parseLinksButton.IsEnabled = false;
            _directSubscribeButton.IsEnabled = false;
            return;
        }
        int installedCount = parsed.Ids.Count(id => _viewModel.FindInstalledWallpaperByWorkshopId(id) is not null);
        int totalCount = parsed.Ids.Length;
        _linksCountText.Text = installedCount > 0
            ? UiText.Format($"已识别 {totalCount:N0} 个工坊 ID（本地已入库 {installedCount:N0} 个）")
            : UiText.Format($"已识别 {totalCount:N0} 个工坊 ID");
        _parseLinksButton.IsEnabled = !_isBusy;
        _directSubscribeButton.IsEnabled = !_isBusy;
    }

    private void SetBusy(bool busy, string? message = null)
    {
        _isBusy = busy;
        if (_dialogClosed) return;
        _busyRing.IsActive = busy;
        _busyRing.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        if (message is not null) ShowStatus(message);

        _searchButton.IsEnabled = !busy;
        _autoFirstButton.IsEnabled = !busy;
        _pasteClipboardButton.IsEnabled = !busy;
        _importFileButton.IsEnabled = !busy;
        _openSharePackButton.IsEnabled = !busy;
        _clearLinksButton.IsEnabled = !busy;
        _prevPageButton.IsEnabled = !busy && _isSearchPagination && _currentPage > 1;
        _nextPageButton.IsEnabled = !busy && HasNextSearchPage;
        foreach (var binding in _cardBindings.Values)
        {
            if (binding.DownloadButton is not null)
                binding.DownloadButton.IsEnabled = binding.CanDownload && !busy;
        }
        SetScreenshotBusy(busy);
        UpdateLinksSummary();
        UpdateSelectionSummary();
    }

    private void ShowStatus(string message)
    {
        _statusText.Text = message;
        _statusRow.Visibility = string.IsNullOrWhiteSpace(message) ? Visibility.Collapsed : Visibility.Visible;
    }

    private async Task PasteLinksFromClipboardAsync()
    {
        try
        {
            var data = Windows.ApplicationModel.DataTransfer.Clipboard.GetContent();
            if (!data.Contains(Windows.ApplicationModel.DataTransfer.StandardDataFormats.Text))
            {
                ShowStatus(UiText.Get("剪贴板中没有文本内容。"));
                return;
            }
            string clip = await data.GetTextAsync();
            if (string.IsNullOrWhiteSpace(clip)) return;
            _linksInput.Text = string.IsNullOrWhiteSpace(_linksInput.Text)
                ? clip.Trim()
                : _linksInput.Text.TrimEnd() + "\n" + clip.Trim();
            UpdateLinksSummary();
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException)
        {
            ShowStatus(UiText.Format($"无法读取剪贴板。{ex.Message}"));
        }
    }

    private async Task ImportLinksFromFileAsync()
    {
        try
        {
            var picker = new FileOpenPicker();
            picker.FileTypeFilter.Add(".txt");
            picker.FileTypeFilter.Add(".md");
            picker.FileTypeFilter.Add(".csv");
            picker.FileTypeFilter.Add(".json");
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(_ownerWindow));
            var file = await picker.PickSingleFileAsync();
            if (file is null) return;
            string content = await File.ReadAllTextAsync(file.Path);
            _linksInput.Text = string.IsNullOrWhiteSpace(_linksInput.Text)
                ? content.Trim()
                : _linksInput.Text.TrimEnd() + "\n" + content.Trim();
            UpdateLinksSummary();
            ShowStatus(UiText.Format($"已从文件读取链接：{file.Name}"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or COMException)
        {
            ShowStatus(UiText.Format($"读取文件失败。{ex.Message}"));
        }
    }

    private async Task RunNameSearchAsync(uint page, bool autoSubscribeFirst, string? overrideQuery = null)
    {
        if (_isBusy || _dialogClosed) return;
        var sort = (_sortBox.SelectedItem as SortChoice)?.Sort ?? WorkshopSearchSort.Relevance;
        var filter = BuildActiveCandidateFilter();
        string? typeTag = (_typeBox.SelectedItem as TypeChoice)?.Tag ?? filter.SingleRequiredTypeTag;
        bool batchMode = overrideQuery is null && _batchNamesCheck.IsChecked == true;

        _activeOpCts?.Cancel();
        _activeOpCts?.Dispose();
        var localCts = new CancellationTokenSource();
        _activeOpCts = localCts;
        var ct = localCts.Token;

        try
        {
            if (batchMode)
            {
                string[] queries = WorkshopSubscriptions.ParseBatchSearchQueries(_searchInput.Text);
                if (queries.Length == 0)
                {
                    ShowStatus(UiText.Get("请至少输入一行壁纸名称。"));
                    return;
                }
                if (autoSubscribeFirst)
                {
                    int perQuery = filter.HasRestrictions ? 4 : 1;
                    int queryCount = queries.Length;
                    SetBusy(true, UiText.Format($"正在批量搜索 {queryCount:N0} 个壁纸名称…"));
                    var progress = new Progress<string>(msg => { if (!_dialogClosed) ShowStatus(msg); });

                    if (filter.HasRestrictions)
                    {
                        var grouped = await WorkshopSubscriptions.BatchSearchGroupedAsync(
                            _engineExecutable, queries, perQuery, sort, typeTag, _ratingFilter, progress, ct);
                        if (_dialogClosed || ct.IsCancellationRequested) return;
                        var batchPick = WorkshopCandidateSelection.SelectCompliantFirstPerQuery(
                            grouped, queries, filter,
                            id => _viewModel.FindInstalledWallpaperByWorkshopId(id) is not null,
                            out var chosenItems);

                        _isSearchPagination = false;
                        _paginationRow.Visibility = Visibility.Collapsed;
                        _currentItems = chosenItems;
                        _selectedIds.Clear();
                        RenderCards();

                        if (batchPick.EligibleIds.Length == 0)
                        {
                            ShowStatus(batchPick.FilteredOutCount > 0
                                ? UiText.Format($"批量搜索找到候选，但有 {batchPick.FilteredOutCount:N0} 项被类型或体积上限筛选跳过。")
                                : batchPick.AlreadyOwnedCount > 0
                                    ? UiText.Get("批量搜索匹配到的壁纸均已入库或已订阅。")
                                    : UiText.Get("未找到符合条件的匹配壁纸。"));
                            return;
                        }
                        await ExecuteSubscribeIdsAsync(batchPick.EligibleIds, expandCollections: false, singleAutoApply: batchPick.EligibleIds.Length == 1, ct);
                        if (!_dialogClosed && batchPick.FilteredOutCount > 0)
                        {
                            int skipped = batchPick.FilteredOutCount;
                            ShowStatus($"{_statusText.Text} " + UiText.Format($"另有 {skipped:N0} 项因类型或体积超限被跳过。"));
                        }
                    }
                    else
                    {
                        var found = await WorkshopSubscriptions.BatchSearchByNamesAsync(
                            _engineExecutable, queries, candidatesPerQuery: 1, sort, typeTag, _ratingFilter, progress, ct);
                        if (_dialogClosed || ct.IsCancellationRequested) return;

                        _isSearchPagination = false;
                        _paginationRow.Visibility = Visibility.Collapsed;
                        _currentItems = found.ToList();
                        _selectedIds.Clear();
                        RenderCards();

                        var batchPick = WorkshopCandidateSelection.SelectCompliantBatch(
                            _currentItems, filter,
                            id => _viewModel.FindInstalledWallpaperByWorkshopId(id) is not null);
                        if (batchPick.EligibleIds.Length == 0)
                        {
                            ShowStatus(batchPick.AlreadyOwnedCount > 0
                                ? UiText.Get("批量搜索匹配到的壁纸均已入库或已订阅。")
                                : UiText.Get("未找到符合条件的匹配壁纸。"));
                            return;
                        }
                        await ExecuteSubscribeIdsAsync(batchPick.EligibleIds, expandCollections: false, singleAutoApply: batchPick.EligibleIds.Length == 1, ct);
                    }
                }
                else
                {
                    int perQuery = 4;
                    int queryCount = queries.Length;
                    SetBusy(true, UiText.Format($"正在批量搜索 {queryCount:N0} 个壁纸名称…"));
                    var progress = new Progress<string>(msg => { if (!_dialogClosed) ShowStatus(msg); });
                    var found = await WorkshopSubscriptions.BatchSearchByNamesAsync(
                        _engineExecutable, queries, perQuery, sort, typeTag, _ratingFilter, progress, ct);
                    if (_dialogClosed || ct.IsCancellationRequested) return;

                    _isSearchPagination = false;
                    _paginationRow.Visibility = Visibility.Collapsed;
                    _currentItems = found.ToList();
                    _selectedIds.Clear();
                    var filterBatch = BuildActiveCandidateFilter();
                    foreach (var item in _currentItems)
                    {
                        if (!IsLocallyInstalled(item) && filterBatch.Allows(item)) _selectedIds.Add(item.Id);
                    }
                    RenderCards();
                    int foundCount = _currentItems.Count;
                    ShowStatus(UiText.Format($"批量搜索完成：共找到 {foundCount:N0} 个候选壁纸，可核对封面后订阅。"));
                }
            }
            else
            {
                string queryText = (overrideQuery ?? _searchInput.Text ?? "").Trim();
                _lastSearchText = queryText;
                SetBusy(true, string.IsNullOrEmpty(queryText)
                    ? UiText.Get("正在获取 Steam 创意工坊近期热门壁纸…")
                    : UiText.Format($"正在搜索「{queryText}」…"));

                var result = await WorkshopSubscriptions.SearchWorkshopAsync(
                    _engineExecutable, queryText, sort, typeTag, _ratingFilter, page, ct);
                if (_dialogClosed || ct.IsCancellationRequested) return;

                _currentPage = result.Page;
                _totalMatching = result.TotalMatching;
                if (result.Page == 1)
                    _searchPageSize = (result.Items.Count > 0 && result.Items.Count < 50 && (uint)result.Items.Count < result.TotalMatching)
                        ? (uint)result.Items.Count
                        : 50u;
                _isSearchPagination = true;
                _currentItems = result.Items.ToList();
                _selectedIds.Clear();
                UpdatePaginationControls();
                RenderCards();

                if (autoSubscribeFirst)
                {
                    var pick = WorkshopCandidateSelection.SelectFirstCompliant(
                        _currentItems, filter,
                        id => _viewModel.FindInstalledWallpaperByWorkshopId(id) is not null);
                    if (pick.Selected is not { } chosen)
                    {
                        if (pick.FilteredOutCount > 0)
                        {
                            int skipped = pick.FilteredOutCount;
                            ShowStatus(UiText.Format($"当前结果均被类型或体积上限筛选排除（共 {skipped:N0} 项）。"));
                        }
                        else if (pick.AlreadyOwnedCount > 0)
                        {
                            ShowStatus(UiText.Get("当前结果中的壁纸均已入库或已订阅。"));
                        }
                        else
                        {
                            ShowStatus(UiText.Get("未找到匹配的壁纸，请尝试更换关键词或放宽分级筛选。"));
                        }
                        return;
                    }
                    await ExecuteSubscribeIdsAsync([chosen.Id], expandCollections: false, singleAutoApply: true, ct);
                }
                else
                {
                    int shown = _currentItems.Count;
                    uint total = _totalMatching;
                    ShowStatus(shown == 0
                        ? UiText.Get("未找到匹配的壁纸，请尝试更换关键词或放宽分级筛选。")
                        : UiText.Format($"本页返回 {shown:N0} 张（工坊共匹配 {total:N0} 条），悬停卡片可看完整详情。"));
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!_dialogClosed)
                ShowStatus(FormatSteamError(ex));
        }
        finally
        {
            if (ReferenceEquals(_activeOpCts, localCts))
                SetBusy(false);
        }
    }

    private async Task ParseAndPreviewLinksAsync()
    {
        if (_isBusy || _dialogClosed) return;
        var parsed = WorkshopSubscriptions.ParseWorkshopIds(_linksInput.Text);
        if (parsed.Ids.Length == 0)
        {
            ShowStatus(UiText.Get("未检测到有效的 Steam 工坊链接或 ID。"));
            return;
        }

        _activeOpCts?.Cancel();
        _activeOpCts?.Dispose();
        var localCts = new CancellationTokenSource();
        _activeOpCts = localCts;
        var ct = localCts.Token;

        try
        {
            int count = parsed.Ids.Length;
            SetBusy(true, UiText.Format($"正在从 Steam 解析 {count:N0} 个链接的封面与详情（合集会自动展开）…"));
            var progress = new Progress<string>(msg => { if (!_dialogClosed) ShowStatus(msg); });
            var lookup = await WorkshopSubscriptions.QueryItemsByIdsAsync(_engineExecutable, parsed.Ids, expandCollections: true, progress, ct);
            if (_dialogClosed || ct.IsCancellationRequested) return;

            _isSearchPagination = false;
            _paginationRow.Visibility = Visibility.Collapsed;
            _currentItems = lookup.Items.ToList();
            _selectedIds.Clear();
            var linkFilter = BuildActiveCandidateFilter();
            foreach (var item in _currentItems)
            {
                if (!item.IsSubscribedOnSteam && !IsLocallyInstalled(item) && linkFilter.Allows(item))
                    _selectedIds.Add(item.Id);
            }
            RenderCards();

            int validCount = _currentItems.Count;
            int colCount = lookup.ExpandedCollections;
            int badCount = lookup.UnavailableIds.Length;
            if (colCount > 0 && badCount > 0)
                ShowStatus(UiText.Format($"已解析 {validCount:N0} 张壁纸（含 {colCount:N0} 个展开合集），另有 {badCount:N0} 个无效或非 Wallpaper Engine 条目。"));
            else if (colCount > 0)
                ShowStatus(UiText.Format($"已解析 {validCount:N0} 张壁纸（已自动展开 {colCount:N0} 个工坊合集），勾选后点击订阅即可。"));
            else if (badCount > 0)
                ShowStatus(UiText.Format($"已解析 {validCount:N0} 张壁纸，另有 {badCount:N0} 个无效或已下架条目。"));
            else
                ShowStatus(UiText.Format($"已解析 {validCount:N0} 张壁纸，未订阅项已默认勾选，核对后即可下载。"));
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!_dialogClosed)
                ShowStatus(FormatSteamError(ex));
        }
        finally
        {
            if (ReferenceEquals(_activeOpCts, localCts))
                SetBusy(false);
        }
    }

    private async Task DirectSubscribeLinksAsync()
    {
        if (_isBusy || _dialogClosed) return;
        var parsed = WorkshopSubscriptions.ParseWorkshopIds(_linksInput.Text);
        if (parsed.Ids.Length == 0)
        {
            ShowStatus(UiText.Get("未检测到有效的 Steam 工坊链接或 ID。"));
            return;
        }

        _activeOpCts?.Cancel();
        _activeOpCts?.Dispose();
        var localCts = new CancellationTokenSource();
        _activeOpCts = localCts;
        var ct = localCts.Token;

        try
        {
            var filter = BuildActiveCandidateFilter();
            if (filter.HasRestrictions)
            {
                SetBusy(true, UiText.Get("正在展开合集并按类型与体积上限校验候选…"));
                var progress = new Progress<string>(msg => { if (!_dialogClosed) ShowStatus(msg); });
                var lookup = await WorkshopSubscriptions.QueryItemsByIdsAsync(
                    _engineExecutable, parsed.Ids, expandCollections: true, progress, ct);
                if (_dialogClosed || ct.IsCancellationRequested) return;

                _isSearchPagination = false;
                _paginationRow.Visibility = Visibility.Collapsed;
                _currentItems = lookup.Items.ToList();
                _selectedIds.Clear();
                RenderCards();

                var selection = WorkshopCandidateSelection.SelectCompliantBatch(
                    lookup.Items, filter,
                    id => _viewModel.FindInstalledWallpaperByWorkshopId(id) is not null);
                if (selection.EligibleIds.Length == 0)
                {
                    if (selection.FilteredOutCount > 0)
                    {
                        int skipped = selection.FilteredOutCount;
                        ShowStatus(UiText.Format($"已解析链接，但全部 {skipped:N0} 项未订阅壁纸均被类型或体积上限筛选跳过。"));
                    }
                    else
                    {
                        ShowStatus(UiText.Get("所有解析出的壁纸均已入库或已订阅，无需重复下载。"));
                    }
                    return;
                }

                await ExecuteSubscribeIdsAsync(selection.EligibleIds, expandCollections: false, singleAutoApply: selection.EligibleIds.Length == 1, ct);
                if (!_dialogClosed && selection.FilteredOutCount > 0)
                {
                    int skipped = selection.FilteredOutCount;
                    ShowStatus($"{_statusText.Text} " + UiText.Format($"另有 {skipped:N0} 项因类型或体积超限被跳过。"));
                }
            }
            else
            {
                SetBusy(true, UiText.Get("正在展开合集并向 Steam 批量提交订阅…"));
                await ExecuteSubscribeIdsAsync(parsed.Ids, expandCollections: true, singleAutoApply: parsed.Ids.Length == 1, ct);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!_dialogClosed)
                ShowStatus(FormatSteamError(ex));
        }
        finally
        {
            if (ReferenceEquals(_activeOpCts, localCts))
                SetBusy(false);
        }
    }

    private async Task SubscribeSelectedAsync()
    {
        if (_isBusy || _dialogClosed || _selectedIds.Count == 0) return;
        var targets = _selectedIds.ToArray();

        _activeOpCts?.Cancel();
        _activeOpCts?.Dispose();
        var localCts = new CancellationTokenSource();
        _activeOpCts = localCts;
        var ct = localCts.Token;

        try
        {
            SetBusy(true, UiText.Format($"正在订阅 {targets.Length:N0} 张壁纸…"));
            await ExecuteSubscribeIdsAsync(targets, expandCollections: false, singleAutoApply: targets.Length == 1, ct);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!_dialogClosed)
                ShowStatus(FormatSteamError(ex));
        }
        finally
        {
            if (ReferenceEquals(_activeOpCts, localCts))
                SetBusy(false);
        }
    }

    private async Task SubscribeSingleCardAsync(WorkshopRemoteItem item)
    {
        if (_isBusy || _dialogClosed) return;
        _activeOpCts?.Cancel();
        _activeOpCts?.Dispose();
        var localCts = new CancellationTokenSource();
        _activeOpCts = localCts;
        var ct = localCts.Token;

        try
        {
            string title = item.Title;
            SetBusy(true, UiText.Format($"正在订阅「{title}」…"));
            await ExecuteSubscribeIdsAsync([item.Id], expandCollections: false, singleAutoApply: true, ct);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!_dialogClosed)
                ShowStatus(FormatSteamError(ex));
        }
        finally
        {
            if (ReferenceEquals(_activeOpCts, localCts))
                SetBusy(false);
        }
    }

    private async Task ExecuteSubscribeIdsAsync(ulong[] ids, bool expandCollections, bool singleAutoApply, CancellationToken ct)
    {
        int totalCount = ids.Length;
        var progress = new Progress<int>(done =>
        {
            if (!_dialogClosed)
                ShowStatus(UiText.Format($"正在提交 Steam 订阅：已处理 {done:N0} / {totalCount:N0} 项…"));
        });

        var result = await WorkshopSubscriptions.SubscribeAsync(
            _engineExecutable, ids, expandCollections, triggerDownload: true, progress, ct);

        var activeIds = result.Succeeded.Concat(result.DownloadTriggered).Distinct().ToArray();
        if (activeIds.Length > 0)
        {
            _viewModel.UnmarkRemovedWorkshopIds(activeIds);
            foreach (ulong id in activeIds)
            {
                _trackedDownloads.Add(id);
                _selectedIds.Remove(id);
            }
            if (!_dialogClosed && singleAutoApply && _autoApplySingleCheck.IsChecked == true && activeIds.Length == 1)
                _autoApplyTargetId = activeIds[0];
        }

        if (_dialogClosed || ct.IsCancellationRequested)
        {
            if (activeIds.Length > 0) _hasUnrefreshedDownloads = true;
            return;
        }

        // Update cards immediately
        foreach (ulong id in result.Succeeded.Concat(result.AlreadySubscribed))
        {
            _selectedIds.Remove(id);
            RefreshSingleCardState(id);
        }
        if (_isScreenshotMode)
            RefreshScreenshotCandidateStates();
        UpdateSelectionSummary();

        var summaryParts = new List<string>();
        if (result.Succeeded.Count > 0)
        {
            int ok = result.Succeeded.Count;
            summaryParts.Add(UiText.Format($"Steam 已确认新订阅 {ok:N0} 项"));
        }
        if (result.AlreadySubscribed.Count > 0)
        {
            int exist = result.AlreadySubscribed.Count;
            summaryParts.Add(UiText.Format($"{exist:N0} 项原本已订阅"));
        }
        if (result.DownloadTriggered.Count > 0)
        {
            int dl = result.DownloadTriggered.Count;
            summaryParts.Add(UiText.Format($"已触发 {dl:N0} 项高优先级下载"));
        }
        if (result.ExpandedCollections > 0)
        {
            int col = result.ExpandedCollections;
            summaryParts.Add(UiText.Format($"已展开 {col:N0} 个合集"));
        }
        if (result.Unconfirmed.Count > 0)
        {
            int fail = result.Unconfirmed.Count;
            summaryParts.Add(UiText.Format($"{fail:N0} 项未收到 Steam 确认"));
        }

        string summaryMsg = summaryParts.Count > 0
            ? string.Join("，", summaryParts) + "。"
            : UiText.Get("未提交任何新的订阅请求。");
        ShowStatus(summaryMsg);

        if (!_dialogClosed && !ct.IsCancellationRequested && _trackedDownloads.Count > _completedDownloads.Count && !_downloadPollTimer.IsEnabled)
        {
            _consecutiveDownloadPollFailures = 0;
            _downloadLastBytesDown = 0;
            _downloadLastProgressUtc = DateTimeOffset.UtcNow;
            _downloadPollTimer.Start();
            await PollActiveDownloadsAsync();
        }
    }

    private async Task PollActiveDownloadsAsync()
    {
        if (_dialogClosed || _pollingDownloads)
        {
            if (_dialogClosed) _downloadPollTimer.Stop();
            return;
        }
        var pending = _trackedDownloads.Where(id => !_completedDownloads.Contains(id)).ToArray();
        if (pending.Length == 0)
        {
            _downloadPollTimer.Stop();
            return;
        }

        CancellationToken pollCt;
        try
        {
            pollCt = _dialogLifetimeCts.Token;
        }
        catch (ObjectDisposedException)
        {
            _downloadPollTimer.Stop();
            return;
        }
        if (pollCt.IsCancellationRequested)
        {
            _downloadPollTimer.Stop();
            return;
        }

        _pollingDownloads = true;
        try
        {
            var statuses = await WorkshopSubscriptions.GetDownloadStatusesAsync(_engineExecutable, pending, pollCt);
            _consecutiveDownloadPollFailures = 0;
            if (_dialogClosed || pollCt.IsCancellationRequested)
            {
                _downloadPollTimer.Stop();
                return;
            }
            var newlyFinished = new List<ulong>();
            ulong activeBytesDown = 0;
            ulong activeBytesTotal = 0;

            foreach (var (id, st) in statuses)
            {
                _latestStatuses[id] = st;
                if (st.IsInstalled && !st.IsDownloading && !st.IsDownloadPending)
                {
                    if (_completedDownloads.Add(id))
                        newlyFinished.Add(id);
                }
                else if (st.IsDownloading && st.BytesTotal > 0)
                {
                    activeBytesDown += st.BytesDownloaded;
                    activeBytesTotal += st.BytesTotal;
                }
                RefreshSingleCardState(id);
            }
            if (_isScreenshotMode)
                RefreshScreenshotCandidateStates();

            if (newlyFinished.Count > 0 || activeBytesDown > _downloadLastBytesDown)
            {
                _downloadLastBytesDown = activeBytesDown;
                _downloadLastProgressUtc = DateTimeOffset.UtcNow;
            }

            if (newlyFinished.Count > 0)
            {
                _hasUnrefreshedDownloads = true;
                if (!_dialogClosed && _autoRefreshCheck.IsChecked == true && !_viewModel.IsLoading)
                {
                    try
                    {
                        _viewModel.UnmarkRemovedWorkshopIds(newlyFinished);
                        await _viewModel.CheckNewSubscriptionsAsync();
                        LibraryRefreshed = true;
                        _hasUnrefreshedDownloads = false;
                        if (_dialogClosed)
                        {
                            _downloadPollTimer.Stop();
                            return;
                        }
                        _onLibraryUpdated();
                        foreach (ulong id in newlyFinished) RefreshSingleCardState(id);

                        if (_autoApplyTargetId != 0 && newlyFinished.Contains(_autoApplyTargetId))
                        {
                            var wp = _viewModel.FindInstalledWallpaperByWorkshopId(_autoApplyTargetId);
                            _autoApplyTargetId = 0;
                            if (wp?.ProjectJsonPath is { Length: > 0 } projectPath)
                                _wallpaperService?.SwitchWallpaper(projectPath);
                        }
                    }
                    catch (Exception ex)
                    {
                        System.Diagnostics.Debug.WriteLine($"Auto-refresh after download failed: {ex.Message}");
                    }
                }
            }

            if (_dialogClosed)
            {
                _downloadPollTimer.Stop();
                return;
            }

            int doneCount = _completedDownloads.Count;
            int allCount = _trackedDownloads.Count;
            if (doneCount >= allCount)
            {
                _downloadPollTimer.Stop();
                ShowStatus(_autoRefreshCheck.IsChecked == true
                    ? UiText.Format($"全部 {allCount:N0} 项已由 Steam 下载完成，并已刷新入库。")
                    : UiText.Format($"全部 {allCount:N0} 项已由 Steam 下载完成。"));
            }
            else if (activeBytesTotal > 0)
            {
                string downText = WallpaperDiskSize.FormatCompact((long)Math.Min(activeBytesDown, long.MaxValue));
                string totalText = WallpaperDiskSize.FormatCompact((long)Math.Min(activeBytesTotal, long.MaxValue));
                ShowStatus(UiText.Format($"Steam 正在下载：已完成 {doneCount:N0} / {allCount:N0} 项（当前 {downText} / {totalText}）"));
            }
            else if ((DateTimeOffset.UtcNow - _downloadLastProgressUtc) >= TimeSpan.FromSeconds(45))
            {
                var stalledDiag = WorkshopDiagnostics.SteamDownloadStalled(allCount - doneCount);
                ShowStatus(stalledDiag.FormatCompactLine());
            }
            else
            {
                ShowStatus(UiText.Format($"Steam 正在队列下载：已完成 {doneCount:N0} / {allCount:N0} 项…"));
            }
        }
        catch (OperationCanceledException)
        {
            _downloadPollTimer.Stop();
        }
        catch (Exception ex)
        {
            _consecutiveDownloadPollFailures++;
            var diag = WorkshopDiagnostics.Classify(ex);
            bool fatal = diag.Code is WorkshopErrorCodes.SteamNotRunning
                or WorkshopErrorCodes.SteamNotLoggedIn
                or WorkshopErrorCodes.WeNotInstalled
                or WorkshopErrorCodes.DiskFull;
            if (fatal || _consecutiveDownloadPollFailures >= 3)
            {
                _downloadPollTimer.Stop();
                if (!_dialogClosed)
                    ShowStatus(diag.FormatCompactLine());
            }
            System.Diagnostics.Debug.WriteLine($"Download poll error ({diag.Code}): {ex.Message}");
        }
        finally
        {
            _pollingDownloads = false;
        }
    }

    private void UpdatePaginationControls()
    {
        if (!_isSearchPagination || _totalMatching == 0)
        {
            _paginationRow.Visibility = Visibility.Collapsed;
            return;
        }
        _paginationRow.Visibility = Visibility.Visible;
        uint pageNum = _currentPage;
        uint total = _totalMatching;
        _pageInfoText.Text = UiText.Format($"第 {pageNum:N0} 页 · 共 {total:N0} 条匹配");
        _prevPageButton.IsEnabled = !_isBusy && _currentPage > 1;
        _nextPageButton.IsEnabled = !_isBusy && HasNextSearchPage;
    }

    private void RenderEmptyState(string text)
    {
        _cardsGrid.Children.Clear();
        _cardsGrid.RowDefinitions.Clear();
        _cardsGrid.ColumnDefinitions.Clear();
        _cardBindings.Clear();
        _emptyHint.Text = text;
        _emptyHint.Visibility = Visibility.Visible;
    }

    private void RenderCards()
    {
        try { _previewCts.Cancel(); }
        catch (ObjectDisposedException ex) { System.Diagnostics.Debug.WriteLine($"Workshop render preview CTS already disposed: {ex.Message}"); }
        _previewCts.Dispose();
        _previewCts = new CancellationTokenSource();

        _cardsGrid.Children.Clear();
        _cardsGrid.RowDefinitions.Clear();
        _cardsGrid.ColumnDefinitions.Clear();
        _cardBindings.Clear();

        bool hideInstalled = _hideInstalledCheck.IsChecked == true;
        var visible = _currentItems
            .Where(item => !hideInstalled || !IsLocallyInstalled(item))
            .ToArray();

        if (visible.Length == 0)
        {
            RenderEmptyState(_currentItems.Count > 0
                ? UiText.Get("当前结果中的壁纸都已在你的本地壁纸库中。")
                : UiText.Get("暂无可展示的候选壁纸。"));
            UpdateSelectionSummary();
            return;
        }

        _emptyHint.Visibility = Visibility.Collapsed;
        double rootWidth = XamlRoot?.Size.Width ?? 900;
        int columns = rootWidth >= 880 ? 3 : rootWidth >= 540 ? 2 : 1;
        for (int c = 0; c < columns; c++)
            _cardsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var cardBrush = _cardBrush;
        var borderBrush = _cardBorderBrush ?? _borderHairlineBrush;
        var secBrush = _secondaryBrush;
        var badgeBgBrush = _badgeBgBrush;
        var badgeFgBrush = _badgeFgBrush;
        var badgeRadius = ResolveBadgeCornerRadius();
        var previewStretch = FillPreviewStretch();

        for (int i = 0; i < visible.Length; i++)
        {
            if (i % columns == 0)
                _cardsGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            var item = visible[i];
            var binding = CreateCard(item, cardBrush, borderBrush, secBrush, badgeBgBrush, badgeFgBrush, badgeRadius, previewStretch);
            _cardBindings[item.Id] = binding;
            Grid.SetColumn(binding.Root, i % columns);
            Grid.SetRow(binding.Root, i / columns);
            _cardsGrid.Children.Add(binding.Root);

            _ = LoadWorkshopPreviewAsync(item, binding.Cover, decodeHeight: 180, preloadedBytes: null, _previewCts.Token);
        }

        UpdateSelectionSummary();
    }

    private CardBinding CreateCard(
        WorkshopRemoteItem item,
        Brush cardBrush,
        Brush? borderBrush,
        Brush secBrush,
        Brush badgeBgBrush,
        Brush badgeFgBrush,
        CornerRadius badgeRadius,
        Stretch previewStretch)
    {
        var coverImage = new Image
        {
            Height = 152,
            Stretch = previewStretch,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Center
        };
        if (TryGetCachedBitmap(item.Id, out var cachedImg))
            AttachCachedBitmap(item.Id, coverImage, cachedImg);

        var coverBox = new Grid
        {
            Height = 152,
            CornerRadius = new CornerRadius(6),
            Background = cardBrush
        };
        coverBox.Children.Add(coverImage);

        var statusBadgeText = new TextBlock
        {
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Foreground = badgeFgBrush
        };
        Microsoft.UI.Xaml.Documents.Typography.SetNumeralAlignment(statusBadgeText, FontNumeralAlignment.Tabular);
        var statusBadge = new Border
        {
            Background = badgeBgBrush,
            CornerRadius = badgeRadius,
            Padding = new Thickness(6, 2, 6, 2),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(6)
        };
        statusBadge.Child = statusBadgeText;
        coverBox.Children.Add(statusBadge);

        // Top-right overlay: Size + Age Rating (unified CoverBadge token)
        var rightOverlay = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 4,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(6)
        };
        var activeFilter = BuildActiveCandidateFilter();
        bool overSize = activeFilter.IsOverSizeLimit(item);
        bool typeExcluded = activeFilter.IsTypeExcluded(item);
        if (item.FileSizeBytes > 0)
        {
            string sizeLabel = overSize
                ? UiText.Format($"{WallpaperDiskSize.FormatCompact(item.FileSizeBytes)} 超限")
                : WallpaperDiskSize.FormatCompact(item.FileSizeBytes);
            rightOverlay.Children.Add(MakeOverlayPill(sizeLabel, badgeBgBrush, badgeFgBrush, badgeRadius));
        }
        if (typeExcluded)
        {
            rightOverlay.Children.Add(MakeOverlayPill(UiText.Get("类型不符"), badgeBgBrush, badgeFgBrush, badgeRadius));
        }
        if (_animatedPreviewIds.Contains(item.Id))
        {
            rightOverlay.Children.Add(MakeOverlayPill("GIF", badgeBgBrush, badgeFgBrush, badgeRadius));
        }
        string ratingShort = RatingLabels.WorkshopBadge(item.Rating);
        if (ratingShort.Length > 0)
        {
            rightOverlay.Children.Add(MakeOverlayPill(ratingShort, badgeBgBrush, badgeFgBrush, badgeRadius));
        }
        coverBox.Children.Add(rightOverlay);

        var selectBox = new CheckBox
        {
            MinWidth = 0,
            Padding = new Thickness(0),
            VerticalAlignment = VerticalAlignment.Top,
            IsChecked = _selectedIds.Contains(item.Id)
        };
        ToolTipService.SetToolTip(selectBox, UiText.Get("勾选此壁纸加入批量订阅队列。"));
        selectBox.Checked += (_, _) =>
        {
            if (_suppressSelectionEvents) return;
            _selectedIds.Add(item.Id);
            UpdateSelectionSummary();
        };
        selectBox.Unchecked += (_, _) =>
        {
            if (_suppressSelectionEvents) return;
            _selectedIds.Remove(item.Id);
            UpdateSelectionSummary();
        };

        var titleBlock = new TextBlock
        {
            Text = item.Title,
            FontWeight = FontWeights.SemiBold,
            FontSize = 13,
            LineHeight = 19,
            TextWrapping = TextWrapping.Wrap,
            MaxLines = 2,
            TextTrimming = TextTrimming.CharacterEllipsis,
            IsTextSelectionEnabled = true
        };

        var headerGrid = new Grid { ColumnSpacing = 4 };
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        headerGrid.Children.Add(selectBox);
        Grid.SetColumn(titleBlock, 1);
        headerGrid.Children.Add(titleBlock);

        var metaParts = new List<string>();
        string typeName = LocalizedTypeName(item.WallpaperType);
        if (typeName.Length > 0) metaParts.Add(typeName);
        if (!string.IsNullOrEmpty(item.Resolution)) metaParts.Add(item.Resolution);
        if (item.ApprovalPercent > 0)
        {
            int pct = item.ApprovalPercent;
            metaParts.Add(UiText.Format($"{pct}% 好评"));
        }
        if (item.Subscriptions > 0)
        {
            string subStr = FormatCompactCount(item.Subscriptions);
            metaParts.Add(UiText.Format($"{subStr} 订阅"));
        }
        var metaText = new TextBlock
        {
            Text = string.Join(" · ", metaParts),
            FontSize = 12,
            Foreground = secBrush,
            TextTrimming = TextTrimming.CharacterEllipsis,
            IsTextSelectionEnabled = true
        };
        Microsoft.UI.Xaml.Documents.Typography.SetNumeralAlignment(metaText, FontNumeralAlignment.Tabular);

        var actionRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };

        var cardPanel = new StackPanel { Spacing = 6 };
        cardPanel.Children.Add(coverBox);
        cardPanel.Children.Add(headerGrid);
        if (metaParts.Count > 0) cardPanel.Children.Add(metaText);
        if (!string.IsNullOrWhiteSpace(item.SourceHint))
        {
            string hintVal = item.SourceHint;
            var sourceBlock = new TextBlock
            {
                Text = _isLinksMode ? UiText.Format($"来自合集：{hintVal}") : UiText.Format($"匹配词：{hintVal}"),
                FontSize = 12,
                Foreground = secBrush,
                TextTrimming = TextTrimming.CharacterEllipsis,
                IsTextSelectionEnabled = true
            };
            cardPanel.Children.Add(sourceBlock);
        }
        cardPanel.Children.Add(actionRow);

        var cardBorder = new Border
        {
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(8),
            Background = cardBrush,
            Child = cardPanel
        };
        if (borderBrush is not null) cardBorder.BorderBrush = borderBrush;

        var binding = new CardBinding
        {
            Item = item,
            Root = cardBorder,
            Cover = coverImage,
            StatusBadge = statusBadge,
            StatusBadgeText = statusBadgeText,
            SelectBox = selectBox,
            ActionRow = actionRow,
            TitleBlock = titleBlock
        };
        ApplyCardStatusAndActions(binding);
        return binding;
    }

    private void RefreshSingleCardState(ulong id)
    {
        if (_cardBindings.TryGetValue(id, out var binding))
            ApplyCardStatusAndActions(binding);
    }

    private void ApplyCardStatusAndActions(CardBinding binding)
    {
        var item = binding.Item;
        var installedWp = _viewModel.FindInstalledWallpaperByWorkshopId(item.Id);
        _latestStatuses.TryGetValue(item.Id, out var live);

        bool locallyInstalled = installedWp is not null;
        bool steamInstalled = live?.IsInstalled == true || item.IsInstalledOnSteam;
        bool downloading = live?.IsDownloading == true;
        bool pending = live?.IsDownloadPending == true;
        bool subscribed = live?.IsSubscribed == true || item.IsSubscribedOnSteam || _trackedDownloads.Contains(item.Id);

        if (locallyInstalled || (steamInstalled && !downloading && !pending))
        {
            binding.StatusBadgeText.Text = UiText.Get("已入库");
            binding.StatusBadge.Visibility = Visibility.Visible;
        }
        else if (downloading)
        {
            if (live!.BytesTotal > 0)
            {
                int pct = Math.Clamp((int)Math.Round(live.BytesDownloaded * 100.0 / live.BytesTotal), 0, 100);
                binding.StatusBadgeText.Text = UiText.Format($"下载中 {pct}%");
            }
            else
            {
                binding.StatusBadgeText.Text = UiText.Get("正在下载");
            }
            binding.StatusBadge.Visibility = Visibility.Visible;
        }
        else if (pending || subscribed)
        {
            binding.StatusBadgeText.Text = pending ? UiText.Get("等待下载") : UiText.Get("已订阅");
            binding.StatusBadge.Visibility = Visibility.Visible;
        }
        else
        {
            binding.StatusBadge.Visibility = Visibility.Collapsed;
        }

        var cardFilter = BuildActiveCandidateFilter();
        bool blockedByFilter = !cardFilter.Allows(item);
        _suppressSelectionEvents = true;
        binding.SelectBox.IsChecked = _selectedIds.Contains(item.Id);
        binding.SelectBox.IsEnabled = !locallyInstalled && !subscribed && !blockedByFilter;
        _suppressSelectionEvents = false;

        binding.ActionRow.Children.Clear();
        if (installedWp?.ProjectJsonPath is { Length: > 0 } projectPath)
        {
            binding.DownloadButton = null;
            binding.CanDownload = false;
            var applyBtn = new Button { Content = UiText.Get("设为壁纸"), Height = 32, Padding = new Thickness(12, 0, 12, 0), VerticalContentAlignment = VerticalAlignment.Center, FontSize = 12, CornerRadius = new CornerRadius(6) };
            ApplyButtonStyle(applyBtn, "GlassCompactButtonStyle");
            ToolTipService.SetToolTip(applyBtn, UiText.Get("立即将这张已下载的壁纸设为桌面壁纸。"));
            applyBtn.Click += (_, _) => _wallpaperService?.SwitchWallpaper(projectPath);
            binding.ActionRow.Children.Add(applyBtn);

            var dirBtn = new Button { Content = UiText.Get("本地目录"), Height = 32, Padding = new Thickness(12, 0, 12, 0), VerticalContentAlignment = VerticalAlignment.Center, FontSize = 12, CornerRadius = new CornerRadius(6) };
            ApplyButtonStyle(dirBtn, "GlassCompactButtonStyle");
            ToolTipService.SetToolTip(dirBtn, UiText.Get("在文件资源管理器中定位这张壁纸的本地文件夹。"));
            dirBtn.Click += (_, _) => WallpaperItem.OpenWallpaperLocation(projectPath);
            binding.ActionRow.Children.Add(dirBtn);
        }
        else
        {
            var dlBtn = new Button
            {
                Content = subscribed ? UiText.Get("已提交下载") : UiText.Get("立即下载"),
                Height = 32,
                Padding = new Thickness(12, 0, 12, 0),
                VerticalContentAlignment = VerticalAlignment.Center,
                FontSize = 12,
                CornerRadius = new CornerRadius(6),
                IsEnabled = !subscribed && !_isBusy
            };
            ApplyButtonStyle(dlBtn, subscribed ? "GlassCompactButtonStyle" : "GlassPrimaryButtonStyle");
            binding.DownloadButton = dlBtn;
            binding.CanDownload = !subscribed;
            ToolTipService.SetToolTip(dlBtn, subscribed
                ? UiText.Get("已向 Steam 提交订阅并排队下载，请等待下载完成。")
                : UiText.Get("订阅这张壁纸并立即触发 Steam 高优先级下载。"));
            dlBtn.Click += async (_, _) => await SubscribeSingleCardAsync(item);
            binding.ActionRow.Children.Add(dlBtn);
        }

        var pageLink = new HyperlinkButton
        {
            Content = UiText.Get("工坊页"),
            Padding = new Thickness(4, 2, 4, 2),
            FontSize = 12,
            NavigateUri = new Uri($"https://steamcommunity.com/sharedfiles/filedetails/?id={item.Id}")
        };
        ToolTipService.SetToolTip(pageLink, UiText.Get("在浏览器中打开这张壁纸的 Steam 创意工坊页面。"));
        binding.ActionRow.Children.Add(pageLink);

        // Rich hover detail tooltip on the card & cover/title
        string detailTooltip = BuildItemDetailTooltip(item, locallyInstalled, subscribed, live);
        ToolTipService.SetToolTip(binding.Root, detailTooltip);
        ToolTipService.SetToolTip(binding.TitleBlock, detailTooltip);
    }

    private string BuildItemDetailTooltip(WorkshopRemoteItem item, bool locallyInstalled, bool subscribed, WorkshopDownloadStatus? live)
    {
        var lines = new List<string> { item.Title };
        string idText = item.Id.ToString(CultureInfo.InvariantCulture);
        lines.Add(UiText.Format($"工坊 ID：{idText}"));

        string stateText;
        if (locallyInstalled) stateText = UiText.Get("已下载并在本地壁纸库中");
        else if (live?.IsDownloading == true && live.BytesTotal > 0)
        {
            string d = WallpaperDiskSize.FormatCompact((long)Math.Min(live.BytesDownloaded, long.MaxValue));
            string t = WallpaperDiskSize.FormatCompact((long)Math.Min(live.BytesTotal, long.MaxValue));
            stateText = UiText.Format($"Steam 正在下载（{d} / {t}）");
        }
        else if (live?.IsDownloadPending == true) stateText = UiText.Get("已订阅，等待 Steam 开始下载");
        else if (subscribed) stateText = UiText.Get("已订阅");
        else stateText = UiText.Get("未订阅");
        lines.Add(UiText.Format($"当前状态：{stateText}"));

        var specParts = new List<string>();
        string typeName = LocalizedTypeName(item.WallpaperType);
        if (typeName.Length > 0) specParts.Add(typeName);
        if (!string.IsNullOrEmpty(item.Resolution)) specParts.Add(item.Resolution);
        specParts.Add(RatingLabels.WorkshopName(item.Rating));
        string sizeStr = item.FileSizeBytes > 0 ? WallpaperDiskSize.FormatCompact(item.FileSizeBytes) : UiText.Get("大小未知");
        specParts.Add(sizeStr);
        lines.Add(string.Join(" · ", specParts));

        ulong subs = item.Subscriptions;
        ulong favs = item.Favorites;
        uint up = item.VotesUp;
        uint down = item.VotesDown;
        int pct = item.ApprovalPercent;
        lines.Add(UiText.Format($"热度：{subs:N0} 订阅 · {favs:N0} 收藏 · {pct}% 好评（+{up:N0} / -{down:N0}）"));

        if (item.OwnerSteamId != 0)
        {
            string? authorName = _viewModel.CachedWorkshopAuthorName(item.OwnerSteamId);
            string ownerText = string.IsNullOrWhiteSpace(authorName)
                ? item.OwnerSteamId.ToString(CultureInfo.InvariantCulture)
                : $"{authorName} ({item.OwnerSteamId})";
            lines.Add(UiText.Format($"工坊作者：{ownerText}"));
        }

        if (item.CreatedUnix > 0)
        {
            string created = DateTimeOffset.FromUnixTimeSeconds(item.CreatedUnix).ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            if (item.UpdatedUnix > item.CreatedUnix)
            {
                string updated = DateTimeOffset.FromUnixTimeSeconds(item.UpdatedUnix).ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                lines.Add(UiText.Format($"发布：{created} · 更新：{updated}"));
            }
            else
            {
                lines.Add(UiText.Format($"发布日期：{created}"));
            }
        }

        if (item.Tags.Length > 0)
        {
            string joinedTags = string.Join(", ", item.Tags.Take(10));
            lines.Add(UiText.Format($"标签：{joinedTags}"));
        }

        if (!string.IsNullOrWhiteSpace(item.CleanDescription))
        {
            lines.Add("");
            lines.Add(item.CleanDescription);
        }
        return string.Join("\n", lines);
    }

    private void SelectAllUnsubscribed()
    {
        var filter = BuildActiveCandidateFilter();
        _selectedIds.Clear();
        foreach (var item in _currentItems)
        {
            if (!IsLocallyInstalled(item) && !item.IsSubscribedOnSteam && !_trackedDownloads.Contains(item.Id) && filter.Allows(item))
                _selectedIds.Add(item.Id);
        }
        foreach (var binding in _cardBindings.Values) ApplyCardStatusAndActions(binding);
        UpdateSelectionSummary();
    }

    private WorkshopCandidateFilter BuildActiveCandidateFilter()
    {
        var allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (_typeVideoCheck.IsChecked == true) allowed.Add("video");
        if (_typeSceneCheck.IsChecked == true) allowed.Add("scene");
        if (_typeWebCheck.IsChecked == true) allowed.Add("web");
        if (_typeAppCheck.IsChecked == true) allowed.Add("application");
        // If user unchecked all 4 or checked all 4, treat as unrestricted (or keep non-empty subset)
        IReadOnlySet<string>? types = allowed.Count is 0 or 4 ? null : allowed;
        long? maxBytes = (_maxSizeBox.SelectedItem as SizeCapChoice)?.MaxBytes;
        return new WorkshopCandidateFilter(types, maxBytes);
    }

    private void ClearSelection()
    {
        _selectedIds.Clear();
        foreach (var binding in _cardBindings.Values) ApplyCardStatusAndActions(binding);
        UpdateSelectionSummary();
    }

    private void UpdateSelectionSummary()
    {
        if (_isScreenshotMode)
        {
            UpdateScreenshotSelectionSummary();
            return;
        }
        int count = _selectedIds.Count;
        long totalBytes = _currentItems.Where(i => _selectedIds.Contains(i.Id)).Sum(i => Math.Max(0L, i.FileSizeBytes));
        if (count == 0)
        {
            _selectionSummaryText.Text = UiText.Get("未勾选候选壁纸");
            _subscribeSelectedButton.Content = UiText.Get("订阅并下载所选");
            _subscribeSelectedButton.IsEnabled = false;
        }
        else
        {
            if (totalBytes > 0)
            {
                string sizeStr = WallpaperDiskSize.FormatCompact(totalBytes);
                _selectionSummaryText.Text = UiText.Format($"已选 {count:N0} 项 · 预计下载 {sizeStr}");
            }
            else
            {
                _selectionSummaryText.Text = UiText.Format($"已选 {count:N0} 项");
            }
            _subscribeSelectedButton.Content = UiText.Format($"订阅并下载所选（{count:N0}）");
            _subscribeSelectedButton.IsEnabled = !_isBusy;
        }
    }

    private bool IsLocallyInstalled(WorkshopRemoteItem item) =>
        _viewModel.FindInstalledWallpaperByWorkshopId(item.Id) is not null;

    private static Windows.UI.Color ResolveCoverBadgeBackground()
    {
        if (Application.Current?.Resources.TryGetValue("CoverBadgeBackground", out var res) == true)
        {
            if (res is SolidColorBrush brush) return brush.Color;
            if (res is Windows.UI.Color color) return color;
        }
        return ColorHelper.FromArgb(0xB3, 0x0A, 0x0F, 0x18);
    }

    private static Windows.UI.Color ResolveCoverBadgeForeground()
    {
        if (Application.Current?.Resources.TryGetValue("CoverBadgeForeground", out var res) == true)
        {
            if (res is SolidColorBrush brush) return brush.Color;
            if (res is Windows.UI.Color color) return color;
        }
        return ColorHelper.FromArgb(0xFF, 0xF2, 0xF6, 0xFC);
    }

    private static CornerRadius ResolveBadgeCornerRadius()
    {
        if (Application.Current?.Resources.TryGetValue("BadgeCornerRadius", out var res) == true)
        {
            if (res is CornerRadius cr) return cr;
            if (res is double d) return new CornerRadius(d);
        }
        return new CornerRadius(4);
    }

    private static Stretch FillPreviewStretch() => Stretch.Uniform;

    private static Border MakeOverlayPill(string text, Brush background, Brush foreground, CornerRadius cornerRadius)
    {
        var label = new TextBlock
        {
            Text = text,
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Foreground = foreground
        };
        Microsoft.UI.Xaml.Documents.Typography.SetNumeralAlignment(label, FontNumeralAlignment.Tabular);
        return new Border
        {
            Background = background,
            CornerRadius = cornerRadius,
            Padding = new Thickness(6, 2, 6, 2),
            Child = label
        };
    }

    private static string LocalizedTypeName(string? type) => (type ?? "").ToLowerInvariant() switch
    {
        "scene" => UiText.Get("场景"),
        "video" => UiText.Get("视频"),
        "web" => UiText.Get("网页"),
        "application" => UiText.Get("应用程序"),
        "preset" => UiText.Get("预设"),
        _ => ""
    };

    private static string FormatCompactCount(ulong value)
    {
        if (UiText.IsEnglish)
        {
            if (value >= 1_000_000) return $"{value / 1_000_000.0:0.#}M";
            if (value >= 1_000) return $"{value / 1_000.0:0.#}K";
            return value.ToString("N0", CultureInfo.InvariantCulture);
        }
        if (value >= 10_000) return $"{value / 10_000.0:0.#}万";
        return value.ToString("N0", CultureInfo.InvariantCulture);
    }

    private static string FormatSteamError(Exception error) =>
        WorkshopDiagnostics.Classify(error).FormatCompactLine();
}
