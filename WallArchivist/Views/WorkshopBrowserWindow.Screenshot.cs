using System.IO;
using System.Runtime.InteropServices;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using WallArchivist.Services;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace WallArchivist.Views;

public sealed partial class WorkshopBrowserWindow
{
    private static readonly HashSet<string> SupportedScreenshotImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".bmp", ".webp", ".gif"
    };

    private sealed record ScreenshotSortChoice(WorkshopSearchSort Sort, string Label)
    {
        public override string ToString() => Label;
    }

    private sealed record ScreenshotSizeLimitChoice(long MaxBytes, string Label)
    {
        public override string ToString() => Label;
    }

    private const int MaxSourceCoverBitmaps = 24;

    private readonly Button _pasteScreenshotButton = new() { Height = 32, Padding = new Thickness(12, 0, 12, 0), VerticalContentAlignment = VerticalAlignment.Center, CornerRadius = new CornerRadius(6) };
    private readonly Button _pickScreenshotsButton = new() { Height = 32, Padding = new Thickness(12, 0, 12, 0), VerticalContentAlignment = VerticalAlignment.Center, CornerRadius = new CornerRadius(6) };
    private readonly Button _batchSearchScreenshotsButton = new() { Height = 32, Padding = new Thickness(14, 0, 14, 0), VerticalContentAlignment = VerticalAlignment.Center, CornerRadius = new CornerRadius(6), IsEnabled = false };
    private readonly Button _cancelScreenshotOpButton = new() { Height = 32, Padding = new Thickness(12, 0, 12, 0), VerticalContentAlignment = VerticalAlignment.Center, CornerRadius = new CornerRadius(6), Visibility = Visibility.Collapsed };
    private readonly Button _clearScreenshotsButton = new() { Height = 32, Padding = new Thickness(12, 0, 12, 0), VerticalContentAlignment = VerticalAlignment.Center, CornerRadius = new CornerRadius(6), IsEnabled = false };

    private readonly ComboBox _screenshotSortBox = new() { MinWidth = 118, Height = 32, VerticalAlignment = VerticalAlignment.Center };
    private readonly ComboBox _screenshotMaxSizeBox = new() { MinWidth = 112, Height = 32, VerticalAlignment = VerticalAlignment.Center };
    private readonly CheckBox _screenshotTypeSceneCheck = new() { IsChecked = true, MinWidth = 0, VerticalAlignment = VerticalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center, Padding = new Thickness(6, 0, 8, 0) };
    private readonly CheckBox _screenshotTypeVideoCheck = new() { IsChecked = true, MinWidth = 0, VerticalAlignment = VerticalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center, Padding = new Thickness(6, 0, 8, 0) };
    private readonly CheckBox _screenshotTypeWebCheck = new() { IsChecked = true, MinWidth = 0, VerticalAlignment = VerticalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center, Padding = new Thickness(6, 0, 8, 0) };
    private readonly CheckBox _screenshotTypeAppCheck = new() { IsChecked = true, MinWidth = 0, VerticalAlignment = VerticalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center, Padding = new Thickness(6, 0, 8, 0) };

    private readonly TextBlock _screenshotHintText = new() { FontSize = 12, LineHeight = 22, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
    private readonly TextBlock _screenshotStatusText = new() { FontSize = 12, LineHeight = 18, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true, Visibility = Visibility.Collapsed };
    private readonly Border _ocrWarningBanner = new()
    {
        CornerRadius = new CornerRadius(6),
        Padding = new Thickness(10, 6, 10, 6),
        BorderThickness = new Thickness(1),
        Visibility = Visibility.Collapsed
    };
    private readonly TextBlock _ocrWarningText = new() { FontSize = 12, LineHeight = 18, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
    private readonly Border _unmatchedAlertBanner = new()
    {
        CornerRadius = new CornerRadius(6),
        Padding = new Thickness(10, 8, 10, 8),
        BorderThickness = new Thickness(1),
        Visibility = Visibility.Collapsed
    };
    private readonly TextBlock _unmatchedAlertText = new() { FontSize = 12, LineHeight = 18, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
    private readonly Button _copyCollageButton = new() { Height = 32, Padding = new Thickness(12, 0, 12, 0), VerticalContentAlignment = VerticalAlignment.Center, FontSize = 12, CornerRadius = new CornerRadius(6) };
    private readonly Button _saveCollageButton = new() { Height = 32, Padding = new Thickness(12, 0, 12, 0), VerticalContentAlignment = VerticalAlignment.Center, FontSize = 12, CornerRadius = new CornerRadius(6) };
    private readonly Button _copyUnmatchedTextButton = new() { Height = 32, Padding = new Thickness(12, 0, 12, 0), VerticalContentAlignment = VerticalAlignment.Center, FontSize = 12, CornerRadius = new CornerRadius(6) };

    private readonly StackPanel _screenshotGroupsHost = new() { Spacing = 10 };
    private readonly Button _screenshotSelectHighBtn = new() { Height = 32, Padding = new Thickness(12, 0, 12, 0), VerticalContentAlignment = VerticalAlignment.Center, CornerRadius = new CornerRadius(6) };
    private readonly Button _screenshotClearSelBtn = new() { Height = 32, Padding = new Thickness(12, 0, 12, 0), VerticalContentAlignment = VerticalAlignment.Center, CornerRadius = new CornerRadius(6) };
    private readonly TextBlock _screenshotSelectionSummaryText = new() { FontSize = 12, LineHeight = 18, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
    private readonly Button _screenshotSubscribeBtn = new() { Height = 32, Padding = new Thickness(14, 0, 14, 0), VerticalContentAlignment = VerticalAlignment.Center, CornerRadius = new CornerRadius(6), IsEnabled = false };
    private Border? _screenshotFooterBar;

    private ScreenshotImportCoordinator? _screenshotCoordinator;
    private readonly Dictionary<string, BitmapImage> _sourceCoverBitmaps = new(StringComparer.Ordinal);
    private readonly LinkedList<string> _sourceCoverLru = new();
    private readonly Dictionary<string, LinkedListNode<string>> _sourceCoverLruNodes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, IReadOnlyList<(WallpaperInfo Wallpaper, float VisualScore)>> _localMatchResults = new(StringComparer.Ordinal);
    private readonly List<(Control Control, bool CanEnableWhenIdle)> _screenshotRowControls = [];
    private readonly List<Border> _screenshotCardBorders = [];
    private readonly List<Image> _boundScreenshotPreviewImages = [];
    private readonly Dictionary<ulong, BitmapImage> _screenshotCandidateBitmaps = [];
    private readonly HashSet<ulong> _screenshotAnimatedPreviewIds = [];
    private Flyout? _activeScreenshotFlyout;

    private CancellationTokenSource? _screenshotOpCts;
    private CancellationTokenSource? _screenshotRenderCts;
    private DispatcherTimer? _screenshotRedrawTimer;
    private bool _screenshotRedrawPending;
    private bool _screenshotBusy;
    private bool _screenshotInputBusy;
    private bool _ocrProbed;
    private bool _screenshotInitialized;

    private ScreenshotImportCoordinator EnsureScreenshotCoordinator()
    {
        if (_screenshotCoordinator is null)
            _screenshotCoordinator = new ScreenshotImportCoordinator(_options.Gateway);
        _screenshotCoordinator.SetFilter(BuildScreenshotCandidateFilter());
        return _screenshotCoordinator;
    }

    private static StackPanel MakeScreenshotButtonContent(string glyph, string label, bool semiBold = false) => new()
    {
        Orientation = Orientation.Horizontal,
        Spacing = 6,
        VerticalAlignment = VerticalAlignment.Center,
        Children =
        {
            new FontIcon { Glyph = glyph, FontSize = 13, VerticalAlignment = VerticalAlignment.Center },
            new TextBlock
            {
                Text = label,
                FontSize = 12,
                FontWeight = semiBold ? FontWeights.SemiBold : FontWeights.Normal,
                VerticalAlignment = VerticalAlignment.Center
            }
        }
    };

    private static void ApplyGlassToolbarButtonStyle(Button button)
    {
        ApplyScreenshotButtonStyle(button, "GlassCompactButtonStyle");
        button.Height = 32;
        button.Padding = new Thickness(12, 0, 12, 0);
        button.VerticalContentAlignment = VerticalAlignment.Center;
        button.CornerRadius = new CornerRadius(6);
    }

    private static void ApplyScreenshotButtonStyle(Button button, string key)
    {
        if (Application.Current?.Resources.TryGetValue(key, out var styleObj) == true && styleObj is Style style)
            button.Style = style;
    }

    private void InitializeScreenshotView()
    {
        if (_screenshotInitialized) return;
        _screenshotInitialized = true;

        _pasteScreenshotButton.Content = MakeScreenshotButtonContent("\uE77F", UiText.Get("粘贴截图 (Ctrl+V)"));
        _pickScreenshotsButton.Content = MakeScreenshotButtonContent("\uE8B9", UiText.Get("选择本地图片…"));
        _batchSearchScreenshotsButton.Content = MakeScreenshotButtonContent("\uE721", UiText.Get("批量搜索"), semiBold: true);
        _cancelScreenshotOpButton.Content = MakeScreenshotButtonContent("\uE711", UiText.Get("取消"));
        _clearScreenshotsButton.Content = MakeScreenshotButtonContent("\uE74D", UiText.Get("清空截图"));

        ApplyGlassToolbarButtonStyle(_pasteScreenshotButton);
        ApplyGlassToolbarButtonStyle(_pickScreenshotsButton);
        ApplyScreenshotButtonStyle(_batchSearchScreenshotsButton, "GlassPrimaryButtonStyle");
        ApplyGlassToolbarButtonStyle(_cancelScreenshotOpButton);
        ApplyGlassToolbarButtonStyle(_clearScreenshotsButton);

        ToolTipService.SetToolTip(_pasteScreenshotButton, UiText.Get("从剪贴板读取截图并立即本地拆卡识别；继续粘贴会追加并保留前面已确认的结果。"));
        ToolTipService.SetToolTip(_pickScreenshotsButton, UiText.Get("选择一张或多张本地截图（PNG / JPG / WebP / BMP）并追加到识别列表。"));
        ToolTipService.SetToolTip(_batchSearchScreenshotsButton, UiText.Get("核对识别出的封面与搜索词后，向 Steam 创意工坊发送必要的搜索词或工坊 ID 并按封面比对候选。"));
        ToolTipService.SetToolTip(_cancelScreenshotOpButton, UiText.Get("中止当前正在进行的识别或搜索请求。"));
        ToolTipService.SetToolTip(_clearScreenshotsButton, UiText.Get("清空当前所有截图识别卡片与选择。"));

        _screenshotSortBox.ItemsSource = new[]
        {
            new ScreenshotSortChoice(WorkshopSearchSort.Relevance, UiText.Get("按相关度")),
            new ScreenshotSortChoice(WorkshopSearchSort.MostSubscribed, UiText.Get("按最多订阅")),
            new ScreenshotSortChoice(WorkshopSearchSort.TrendingWeek, UiText.Get("按近期热门")),
            new ScreenshotSortChoice(WorkshopSearchSort.MostRecent, UiText.Get("按最新发布"))
        };
        _screenshotSortBox.SelectedIndex = 0;

        _screenshotMaxSizeBox.ItemsSource = new[]
        {
            new ScreenshotSizeLimitChoice(0, UiText.Get("不限体积")),
            new ScreenshotSizeLimitChoice(100L * 1024 * 1024, "≤ 100 MB"),
            new ScreenshotSizeLimitChoice(300L * 1024 * 1024, "≤ 300 MB"),
            new ScreenshotSizeLimitChoice(500L * 1024 * 1024, "≤ 500 MB"),
            new ScreenshotSizeLimitChoice(1024L * 1024 * 1024, "≤ 1 GB")
        };
        _screenshotMaxSizeBox.SelectedIndex = 0;

        _screenshotTypeSceneCheck.Content = UiText.Get("场景");
        _screenshotTypeVideoCheck.Content = UiText.Get("视频");
        _screenshotTypeWebCheck.Content = UiText.Get("网页");
        _screenshotTypeAppCheck.Content = UiText.Get("应用程序");

        _screenshotHintText.Text = UiText.Get("在窗口任意位置按 Ctrl+V 粘贴 B 站等壁纸分享截图（文本输入框仍照常粘贴文本）。先本地识别核对，点“批量搜索”后再查询 Steam。");
        _screenshotHintText.Foreground = _textSecondaryBrush;
        _screenshotStatusText.Foreground = _textSecondaryBrush;

        _ocrWarningBanner.Background = _warnAmberBgBrush;
        _ocrWarningBanner.BorderBrush = _warnAmberBrush;
        _ocrWarningText.Foreground = _textPrimaryBrush;
        _ocrWarningBanner.Child = _ocrWarningText;

        _copyCollageButton.Content = UiText.Get("复制未匹配拼图给 AI");
        _saveCollageButton.Content = UiText.Get("保存拼图 + 失败清单…");
        _copyUnmatchedTextButton.Content = UiText.Get("复制失败清单与提示词");
        ApplyScreenshotButtonStyle(_copyCollageButton, "GlassCompactButtonStyle");
        ApplyScreenshotButtonStyle(_saveCollageButton, "GlassCompactButtonStyle");
        ApplyScreenshotButtonStyle(_copyUnmatchedTextButton, "GlassCompactButtonStyle");
        Typography.SetNumeralAlignment(_unmatchedAlertText, FontNumeralAlignment.Tabular);
        Typography.SetNumeralAlignment(_screenshotSelectionSummaryText, FontNumeralAlignment.Tabular);
        ToolTipService.SetToolTip(_copyCollageButton, UiText.Get("把所有未自动匹配或识别失败的壁纸封面拼成一张带编号的大图复制到剪贴板，直接粘贴发给你的 AI 识图。"));
        ToolTipService.SetToolTip(_saveCollageButton, UiText.Get("将未匹配壁纸拼图 PNG 与配套编号文字清单保存到本地。"));
        ToolTipService.SetToolTip(_copyUnmatchedTextButton, UiText.Get("复制带编号与失败原因的文字清单和 AI 搜词提示词到剪贴板。"));

        _unmatchedAlertBanner.Background = _dangerRedBgBrush;
        _unmatchedAlertBanner.BorderBrush = _dangerRedBrush;
        _unmatchedAlertText.Foreground = _textPrimaryBrush;
        var alertStack = new StackPanel { Spacing = 6 };
        alertStack.Children.Add(_unmatchedAlertText);
        var alertBtns = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        alertBtns.Children.Add(_copyCollageButton);
        alertBtns.Children.Add(_saveCollageButton);
        alertBtns.Children.Add(_copyUnmatchedTextButton);
        alertStack.Children.Add(alertBtns);
        _unmatchedAlertBanner.Child = alertStack;

        _screenshotSelectHighBtn.Content = UiText.Get("全选高可信项");
        _screenshotClearSelBtn.Content = UiText.Get("清空勾选");
        _screenshotSubscribeBtn.Content = UiText.Get("订阅并下载所选");
        ApplyGlassToolbarButtonStyle(_screenshotSelectHighBtn);
        ApplyGlassToolbarButtonStyle(_screenshotClearSelBtn);
        ApplyScreenshotButtonStyle(_screenshotSubscribeBtn, "GlassPrimaryButtonStyle");
        _screenshotSelectionSummaryText.Foreground = _textSecondaryBrush;

        // Compose root grid inside ScreenshotHostGrid
        var layout = new Grid { RowSpacing = 10 };
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var headerStack = new StackPanel { Spacing = 8 };

        var actionButtons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        actionButtons.Children.Add(_pasteScreenshotButton);
        actionButtons.Children.Add(_pickScreenshotsButton);
        actionButtons.Children.Add(_batchSearchScreenshotsButton);
        actionButtons.Children.Add(_cancelScreenshotOpButton);
        actionButtons.Children.Add(_clearScreenshotsButton);

        var filterBar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        filterBar.Children.Add(_screenshotTypeSceneCheck);
        filterBar.Children.Add(_screenshotTypeVideoCheck);
        filterBar.Children.Add(_screenshotTypeWebCheck);
        filterBar.Children.Add(_screenshotTypeAppCheck);
        filterBar.Children.Add(_screenshotMaxSizeBox);
        filterBar.Children.Add(_screenshotSortBox);

        headerStack.Children.Add(actionButtons);
        headerStack.Children.Add(filterBar);
        headerStack.Children.Add(_screenshotHintText);
        layout.Children.Add(headerStack);

        var bannersStack = new StackPanel { Spacing = 6 };
        bannersStack.Children.Add(_screenshotStatusText);
        bannersStack.Children.Add(_ocrWarningBanner);
        bannersStack.Children.Add(_unmatchedAlertBanner);
        Grid.SetRow(bannersStack, 1);
        layout.Children.Add(bannersStack);

        var scroll = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Padding = new Thickness(0, 0, 4, 0),
            Content = _screenshotGroupsHost
        };
        Grid.SetRow(scroll, 2);
        layout.Children.Add(scroll);

        var footerGrid = new Grid { ColumnSpacing = 8 };
        footerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        footerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        footerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        footerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        footerGrid.Children.Add(_screenshotSelectHighBtn);
        Grid.SetColumn(_screenshotClearSelBtn, 1);
        footerGrid.Children.Add(_screenshotClearSelBtn);
        Grid.SetColumn(_screenshotSelectionSummaryText, 2);
        footerGrid.Children.Add(_screenshotSelectionSummaryText);
        Grid.SetColumn(_screenshotSubscribeBtn, 3);
        footerGrid.Children.Add(_screenshotSubscribeBtn);

        _screenshotFooterBar = new Border
        {
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(10, 8, 10, 8),
            Background = _panelSubtleBrush,
            BorderBrush = _borderHairlineBrush,
            Child = footerGrid
        };
        Grid.SetRow(_screenshotFooterBar, 3);
        layout.Children.Add(_screenshotFooterBar);

        ScreenshotHostGrid.Children.Clear();
        ScreenshotHostGrid.Children.Add(layout);

        ScreenshotModePanel.AllowDrop = true;
        ScreenshotModePanel.DragOver += ScreenshotModePanel_DragOver;
        ScreenshotModePanel.Drop += ScreenshotModePanel_Drop;

        WireScreenshotEvents();
        AssignScreenshotAutomationIds();
        RenderScreenshotGroups();
        UpdateScreenshotSelectionSummary();
    }

    private void AssignScreenshotAutomationIds()
    {
        AutomationProperties.SetAutomationId(_pasteScreenshotButton, "WsScreenshotPasteButton");
        AutomationProperties.SetAutomationId(_pickScreenshotsButton, "WsScreenshotPickButton");
        AutomationProperties.SetAutomationId(_batchSearchScreenshotsButton, "WsScreenshotBatchSearchButton");
        AutomationProperties.SetAutomationId(_cancelScreenshotOpButton, "WsScreenshotCancelButton");
        AutomationProperties.SetAutomationId(_clearScreenshotsButton, "WsScreenshotClearButton");
        AutomationProperties.SetAutomationId(_screenshotTypeSceneCheck, "WsScreenshotTypeSceneCheck");
        AutomationProperties.SetAutomationId(_screenshotTypeVideoCheck, "WsScreenshotTypeVideoCheck");
        AutomationProperties.SetAutomationId(_screenshotTypeWebCheck, "WsScreenshotTypeWebCheck");
        AutomationProperties.SetAutomationId(_screenshotTypeAppCheck, "WsScreenshotTypeAppCheck");
        AutomationProperties.SetAutomationId(_screenshotMaxSizeBox, "WsScreenshotMaxSizeBox");
        AutomationProperties.SetAutomationId(_screenshotSortBox, "WsScreenshotSortBox");
        AutomationProperties.SetAutomationId(_screenshotHintText, "WsScreenshotHintText");
        AutomationProperties.SetAutomationId(_screenshotStatusText, "WsScreenshotStatusText");
        AutomationProperties.SetAutomationId(_ocrWarningBanner, "WsScreenshotOcrWarningBanner");
        AutomationProperties.SetAutomationId(_unmatchedAlertBanner, "WsScreenshotUnmatchedBanner");
        AutomationProperties.SetAutomationId(_copyCollageButton, "WsScreenshotCopyCollageButton");
        AutomationProperties.SetAutomationId(_saveCollageButton, "WsScreenshotSaveCollageButton");
        AutomationProperties.SetAutomationId(_copyUnmatchedTextButton, "WsScreenshotCopyUnmatchedTextButton");
        AutomationProperties.SetAutomationId(_screenshotGroupsHost, "WsScreenshotGroupsHost");
        AutomationProperties.SetAutomationId(_screenshotSelectHighBtn, "WsScreenshotSelectHighBtn");
        AutomationProperties.SetAutomationId(_screenshotClearSelBtn, "WsScreenshotClearSelBtn");
        AutomationProperties.SetAutomationId(_screenshotSelectionSummaryText, "WsScreenshotSelectionSummaryText");
        AutomationProperties.SetAutomationId(_screenshotSubscribeBtn, "WsScreenshotSubscribeBtn");
    }

    private void WireScreenshotEvents()
    {
        _pasteScreenshotButton.Click += OnPasteScreenshotButtonClick;
        _pickScreenshotsButton.Click += OnPickScreenshotsButtonClick;
        _batchSearchScreenshotsButton.Click += OnBatchSearchScreenshotsButtonClick;
        _cancelScreenshotOpButton.Click += OnCancelScreenshotOpButtonClick;
        _clearScreenshotsButton.Click += OnClearScreenshotsButtonClick;
        _copyCollageButton.Click += OnCopyCollageButtonClick;
        _saveCollageButton.Click += OnSaveCollageButtonClick;
        _copyUnmatchedTextButton.Click += OnCopyUnmatchedTextButtonClick;

        _screenshotSelectHighBtn.Click += OnScreenshotSelectHighClick;
        _screenshotClearSelBtn.Click += OnScreenshotClearSelClick;
        _screenshotSubscribeBtn.Click += OnScreenshotSubscribeClick;

        _screenshotTypeSceneCheck.Click += OnScreenshotFilterChanged;
        _screenshotTypeVideoCheck.Click += OnScreenshotFilterChanged;
        _screenshotTypeWebCheck.Click += OnScreenshotFilterChanged;
        _screenshotTypeAppCheck.Click += OnScreenshotFilterChanged;
        _screenshotMaxSizeBox.SelectionChanged += OnScreenshotMaxSizeChanged;
    }

    private void OnScreenshotFilterChanged(object sender, RoutedEventArgs e) => SyncScreenshotFilter();
    private void OnScreenshotMaxSizeChanged(object sender, SelectionChangedEventArgs e) => SyncScreenshotFilter();
    private async void OnPasteScreenshotButtonClick(object sender, RoutedEventArgs e) => await PasteScreenshotFromClipboardAsync(invokedFromShortcut: false);
    private async void OnPickScreenshotsButtonClick(object sender, RoutedEventArgs e) => await PickScreenshotFilesAsync();
    private async void OnBatchSearchScreenshotsButtonClick(object sender, RoutedEventArgs e) => await RunBatchScreenshotSearchAsync();
    private void OnCancelScreenshotOpButtonClick(object sender, RoutedEventArgs e) => CancelActiveScreenshotOperation();
    private void OnClearScreenshotsButtonClick(object sender, RoutedEventArgs e) => ClearAllScreenshots();
    private async void OnCopyCollageButtonClick(object sender, RoutedEventArgs e) => await CopyUnmatchedCollageToClipboardAsync();
    private async void OnSaveCollageButtonClick(object sender, RoutedEventArgs e) => await SaveUnmatchedCollageAndReportAsync();
    private void OnCopyUnmatchedTextButtonClick(object sender, RoutedEventArgs e) => CopyUnmatchedReportTextToClipboard();
    private void OnScreenshotSelectHighClick(object sender, RoutedEventArgs e) => SelectAllHighConfidenceScreenshot();
    private void OnScreenshotClearSelClick(object sender, RoutedEventArgs e) => ClearScreenshotSelections();
    private void OnScreenshotSubscribeClick(object sender, RoutedEventArgs e) => SubscribeScreenshotSelected();

    private void ScreenshotModePanel_DragOver(object sender, DragEventArgs e)
    {
        if (_screenshotBusy || IsClosingOrHidden) return;
        if (e.DataView.Contains(StandardDataFormats.StorageItems))
            e.AcceptedOperation = DataPackageOperation.Copy;
    }

    private async void ScreenshotModePanel_Drop(object sender, DragEventArgs e)
    {
        if (_screenshotBusy || _screenshotInputBusy || IsClosingOrHidden) return;
        if (!e.DataView.Contains(StandardDataFormats.StorageItems)) return;
        try
        {
            var items = await e.DataView.GetStorageItemsAsync();
            if (IsClosingOrHidden) return;
            var imageFiles = items.OfType<StorageFile>()
                .Where(f => SupportedScreenshotImageExtensions.Contains(Path.GetExtension(f.Name)))
                .ToArray();
            if (imageFiles.Length > 0)
                await LoadScreenshotImageFilesAsync(imageFiles);
            else
                ShowScreenshotStatus(UiText.Get("未检测到支持的图片文件（PNG / JPG / WebP / BMP / GIF）。"));
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or IOException)
        {
            if (!IsClosingOrHidden)
                ShowScreenshotStatus(UiText.Format($"读取拖拽图片失败。{ex.Message}"));
        }
    }

    private WorkshopCandidateFilter BuildScreenshotCandidateFilter()
    {
        var allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (_screenshotTypeSceneCheck.IsChecked == true) allowed.Add("scene");
        if (_screenshotTypeVideoCheck.IsChecked == true) allowed.Add("video");
        if (_screenshotTypeWebCheck.IsChecked == true) allowed.Add("web");
        if (_screenshotTypeAppCheck.IsChecked == true) allowed.Add("application");
        long maxBytes = (_screenshotMaxSizeBox.SelectedItem as ScreenshotSizeLimitChoice)?.MaxBytes ?? 0;
        return new WorkshopCandidateFilter(allowed, maxBytes);
    }

    private void SyncScreenshotFilter()
    {
        if (!_screenshotInitialized || IsClosingOrHidden) return;
        _screenshotCoordinator?.SetFilter(BuildScreenshotCandidateFilter());
        if (_activeTab == WorkshopBrowserTab.Screenshot)
        {
            RenderScreenshotGroups();
            UpdateScreenshotSelectionSummary();
        }
    }

    private void ShowScreenshotStatus(string message)
    {
        if (IsClosingOrHidden) return;
        _screenshotStatusText.Text = message;
        _screenshotStatusText.Visibility = string.IsNullOrWhiteSpace(message) ? Visibility.Collapsed : Visibility.Visible;
    }

    private void SetScreenshotBusy(bool busy, string? status = null)
    {
        _screenshotBusy = busy;
        if (status is not null) ShowScreenshotStatus(status);
        if (IsClosingOrHidden) return;
        int activeCount = _screenshotCoordinator?.Cards.Count(c => !c.IsSkipped) ?? 0;
        bool hasCards = (_screenshotCoordinator?.Cards.Count ?? 0) > 0;
        _pasteScreenshotButton.IsEnabled = !busy;
        _pickScreenshotsButton.IsEnabled = !busy;
        _batchSearchScreenshotsButton.IsEnabled = !busy && activeCount > 0;
        _clearScreenshotsButton.IsEnabled = !busy && hasCards;
        _copyCollageButton.IsEnabled = !busy;
        _saveCollageButton.IsEnabled = !busy;
        _copyUnmatchedTextButton.IsEnabled = !busy;
        _screenshotSelectHighBtn.IsEnabled = !busy && activeCount > 0;
        _screenshotClearSelBtn.IsEnabled = !busy && hasCards;
        _cancelScreenshotOpButton.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        _cancelScreenshotOpButton.IsEnabled = busy;
        foreach (var (control, canEnableWhenIdle) in _screenshotRowControls)
            control.IsEnabled = !busy && canEnableWhenIdle;
        UpdateScreenshotSelectionSummary();
    }

    private void CancelActiveScreenshotOperation()
    {
        try { _screenshotOpCts?.Cancel(); }
        catch (ObjectDisposedException) { }
        ShowScreenshotStatus(UiText.Get("已取消当前操作，保留已有识别与选择。"));
    }

    private async Task RunInitialScreenshotInputAsync(IReadOnlyList<StorageFile>? files, bool autoPaste)
    {
        try
        {
            if (IsClosingOrHidden) return;
            if (files is { Count: > 0 })
                await LoadScreenshotImageFilesAsync(files);
            else if (autoPaste)
                await PasteScreenshotFromClipboardAsync(invokedFromShortcut: true);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine($"Initial screenshot input failed: {ex.Message}");
        }
    }

    private async void TryHandleScreenshotCtrlVAsync(bool focusedInTextBox)
    {
        try
        {
            var data = Clipboard.GetContent();
            bool hasBitmap = data.Contains(StandardDataFormats.Bitmap);
            bool hasImageFiles = false;
            if (!hasBitmap && data.Contains(StandardDataFormats.StorageItems))
            {
                var items = await data.GetStorageItemsAsync();
                if (IsClosingOrHidden) return;
                hasImageFiles = items.OfType<StorageFile>()
                    .Any(f => SupportedScreenshotImageExtensions.Contains(Path.GetExtension(f.Name)));
            }

            if (hasBitmap || hasImageFiles)
            {
                if (_screenshotBusy) return;
                if (_activeTab != WorkshopBrowserTab.Screenshot)
                    SwitchTab(WorkshopBrowserTab.Screenshot);
                await PasteScreenshotFromClipboardAsync(invokedFromShortcut: true);
                return;
            }

            if (focusedInTextBox) return;
            if (_activeTab == WorkshopBrowserTab.Screenshot && data.Contains(StandardDataFormats.Text))
                ShowScreenshotStatus(UiText.Get("剪贴板当前是文本内容，可直接点击某行搜索框粘贴，或切到“探索与搜索”/“批量链接与合集”标签。"));
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or UnauthorizedAccessException or OperationCanceledException)
        {
            System.Diagnostics.Debug.WriteLine($"Screenshot clipboard probe failed: {ex.GetType().Name}");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine($"Screenshot Ctrl+V failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private async Task PasteScreenshotFromClipboardAsync(bool invokedFromShortcut)
    {
        if (_screenshotBusy || _screenshotInputBusy || IsClosingOrHidden) return;
        _screenshotInputBusy = true;
        int hideEpoch = Volatile.Read(ref _hideEpoch);
        try
        {
            var data = Clipboard.GetContent();
            if (data.Contains(StandardDataFormats.Bitmap))
            {
                var ct = _windowCts.Token;
                var streamRef = await data.GetBitmapAsync();
                if (IsClosingOrHidden || Volatile.Read(ref _hideEpoch) != hideEpoch || ct.IsCancellationRequested) return;
                using var stream = await streamRef.OpenReadAsync();
                if (IsClosingOrHidden || Volatile.Read(ref _hideEpoch) != hideEpoch || ct.IsCancellationRequested) return;
                var decoded = await ScreenshotOcrService.DecodeImageStreamAsync(stream, ct);
                if (IsClosingOrHidden || Volatile.Read(ref _hideEpoch) != hideEpoch || ct.IsCancellationRequested) return;
                if (decoded is null)
                {
                    ShowScreenshotStatus(UiText.Get("无法读取剪贴板中的图片内容，请重新截图后再试。"));
                    return;
                }
                await ProcessDecodedScreenshotsAsync([(UiText.Get("剪贴板截图"), decoded)]);
                return;
            }

            if (data.Contains(StandardDataFormats.StorageItems))
            {
                var items = await data.GetStorageItemsAsync();
                if (IsClosingOrHidden || Volatile.Read(ref _hideEpoch) != hideEpoch) return;
                var imageFiles = items.OfType<StorageFile>()
                    .Where(f => SupportedScreenshotImageExtensions.Contains(Path.GetExtension(f.Name)))
                    .ToArray();
                if (imageFiles.Length > 0)
                {
                    await LoadScreenshotImageFilesAsync(imageFiles);
                    return;
                }
            }

            if (!invokedFromShortcut && !IsClosingOrHidden)
            {
                ShowScreenshotStatus(data.Contains(StandardDataFormats.Text)
                    ? UiText.Get("剪贴板当前为文本而非图片。请截图后再粘贴，或切到“批量链接与合集”粘贴文本。")
                    : UiText.Get("剪贴板中没有图片内容。"));
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or IOException)
        {
            if (!IsClosingOrHidden)
                ShowScreenshotStatus(UiText.Format($"无法读取剪贴板图片。{ex.Message}"));
        }
        finally
        {
            _screenshotInputBusy = false;
        }
    }

    private async Task PickScreenshotFilesAsync()
    {
        if (_screenshotBusy || _screenshotInputBusy || IsClosingOrHidden) return;
        _screenshotInputBusy = true;
        try
        {
            var picker = new FileOpenPicker();
            foreach (string ext in SupportedScreenshotImageExtensions)
                picker.FileTypeFilter.Add(ext);
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
            var files = await picker.PickMultipleFilesAsync();
            if (IsClosingOrHidden || files is null || files.Count == 0) return;
            await LoadScreenshotImageFilesAsync(files.ToArray());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or COMException)
        {
            if (!IsClosingOrHidden)
                ShowScreenshotStatus(UiText.Format($"选择本地图片失败。{ex.Message}"));
        }
        finally
        {
            _screenshotInputBusy = false;
        }
    }

    private async Task LoadScreenshotImageFilesAsync(IReadOnlyList<StorageFile> files)
    {
        if (IsClosingOrHidden || files.Count == 0) return;
        var ct = _windowCts.Token;
        int hideEpoch = Volatile.Read(ref _hideEpoch);
        int cappedCount = Math.Min(files.Count, ScreenshotOcrService.MaxBatchImageFiles);
        bool truncated = files.Count > cappedCount;
        int skippedTooLarge = 0;

        var decodedList = new List<(string Label, DecodedImageBuffer Image)>(cappedCount);
        try
        {
            for (int i = 0; i < cappedCount; i++)
            {
                if (IsClosingOrHidden || Volatile.Read(ref _hideEpoch) != hideEpoch || ct.IsCancellationRequested) return;
                var file = files[i];
                if (!string.IsNullOrWhiteSpace(file.Path))
                {
                    try
                    {
                        var fi = new FileInfo(file.Path);
                        if (fi.Exists && fi.Length > ScreenshotOcrService.MaxImageFileBytes)
                        {
                            skippedTooLarge++;
                            continue;
                        }
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
                    {
                        continue;
                    }
                }

                var decoded = await ScreenshotOcrService.DecodeImageFileAsync(file.Path, ct);
                if (IsClosingOrHidden || Volatile.Read(ref _hideEpoch) != hideEpoch || ct.IsCancellationRequested) return;
                if (decoded is not null)
                    decodedList.Add((file.Name, decoded));
            }
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (IsClosingOrHidden || Volatile.Read(ref _hideEpoch) != hideEpoch || ct.IsCancellationRequested) return;
        if (decodedList.Count == 0)
        {
            ShowScreenshotStatus(skippedTooLarge > 0
                ? UiText.Get("部分或全部图片超过 32 MB 体积上限，已自动跳过。")
                : UiText.Get("所选文件均无法作为图片读取。"));
            return;
        }

        await ProcessDecodedScreenshotsAsync(decodedList);
        if (!IsClosingOrHidden && (truncated || skippedTooLarge > 0))
        {
            string note = truncated && skippedTooLarge > 0
                ? UiText.Get("已达到单次最多 16 张截图上限，仅加载前 16 张。") + " " + UiText.Get("部分或全部图片超过 32 MB 体积上限，已自动跳过。")
                : truncated
                    ? UiText.Get("已达到单次最多 16 张截图上限，仅加载前 16 张。")
                    : UiText.Get("部分或全部图片超过 32 MB 体积上限，已自动跳过。");
            ShowScreenshotStatus(string.IsNullOrWhiteSpace(_screenshotStatusText.Text) ? note : $"{_screenshotStatusText.Text} {note}");
        }
    }

    private async Task ProcessDecodedScreenshotsAsync(IReadOnlyList<(string Label, DecodedImageBuffer Image)> images)
    {
        if (_screenshotBusy || IsClosingOrHidden) return;
        ReplaceScreenshotOpCts(out var localCts);
        var ct = localCts.Token;
        int hideEpoch = Volatile.Read(ref _hideEpoch);

        var coord = EnsureScreenshotCoordinator();
        try
        {
            int imgCount = images.Count;
            SetScreenshotBusy(true, UiText.Format($"正在本地识别 {imgCount:N0} 张截图（不上传图片、不发 Steam 请求）…"));

            int totalNewCards = 0;
            OcrAvailabilityStatus? latestOcrStatus = null;

            foreach (var (label, image) in images)
            {
                ct.ThrowIfCancellationRequested();
                var recognized = await Task.Run(() => ScreenshotOcrService.RecognizeScreenshotAsync(image, label, ct), ct);
                if (IsClosingOrHidden || Volatile.Read(ref _hideEpoch) != hideEpoch || ct.IsCancellationRequested) return;
                latestOcrStatus = recognized.OcrStatus;

                var added = coord.AppendRecognizedBatch(label, recognized.Cards);
                totalNewCards += added.Count;

                foreach (var card in added)
                {
                    if (IsClosingOrHidden || Volatile.Read(ref _hideEpoch) != hideEpoch || ct.IsCancellationRequested) return;
                    if (card.CoverBgra.Length > 0 && card.CoverWidth > 0 && card.CoverHeight > 0)
                    {
                        byte[] pngBytes = await ScreenshotOcrService.EncodeBgraToPngBytesAsync(card.CoverBgra, card.CoverWidth, card.CoverHeight);
                        if (IsClosingOrHidden || Volatile.Read(ref _hideEpoch) != hideEpoch || ct.IsCancellationRequested) return;
                        if (pngBytes.Length > 0)
                        {
                            using var ras = await ThemeArtwork.ToNativeMemoryStreamAsync(pngBytes);
                            if (IsClosingOrHidden || Volatile.Read(ref _hideEpoch) != hideEpoch || ct.IsCancellationRequested) return;
                            var bmp = new BitmapImage { DecodePixelHeight = 140, DecodePixelType = DecodePixelType.Physical };
                            await bmp.SetSourceAsync(ras);
                            if (IsClosingOrHidden || Volatile.Read(ref _hideEpoch) != hideEpoch || ct.IsCancellationRequested) return;
                            CacheSourceCoverBitmap(card.Key, bmp);
                        }
                    }
                }
            }

            if (IsClosingOrHidden || Volatile.Read(ref _hideEpoch) != hideEpoch || ct.IsCancellationRequested) return;
            if (latestOcrStatus is not null)
                UpdateOcrBanner(latestOcrStatus);

            RenderScreenshotGroups();
            UpdateScreenshotSelectionSummary();

            int allCards = coord.Cards.Count;
            ShowScreenshotStatus(totalNewCards > 0
                ? UiText.Format($"本次本地拆出 {totalNewCards:N0} 张卡片（当前共 {allCards:N0} 张）。请核对封面与搜索词，再点“批量搜索”。")
                : UiText.Get("未在截图中定位到可识别的卡片，请尝试截取完整卡片区域。"));
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (!IsClosingOrHidden)
                ShowScreenshotStatus(UiText.Format($"本地识别截图失败。{ex.Message}"));
        }
        finally
        {
            if (ReferenceEquals(_screenshotOpCts, localCts))
                SetScreenshotBusy(false);
        }
    }

    private void ReplaceScreenshotOpCts(out CancellationTokenSource next)
    {
        if (_screenshotOpCts is { } old)
        {
            try { old.Cancel(); } catch (ObjectDisposedException) { }
            old.Dispose();
        }
        next = CancellationTokenSource.CreateLinkedTokenSource(_windowCts.Token);
        _screenshotOpCts = next;
    }

    private void UpdateOcrBanner(OcrAvailabilityStatus status)
    {
        _ocrProbed = true;
        if (!string.IsNullOrWhiteSpace(status.WarningMessage))
        {
            _ocrWarningText.Text = status.WarningMessage;
            _ocrWarningBanner.Visibility = Visibility.Visible;
        }
        else
        {
            _ocrWarningBanner.Visibility = Visibility.Collapsed;
        }
    }

    private void CacheSourceCoverBitmap(string key, BitmapImage bitmap)
    {
        if (_sourceCoverLruNodes.TryGetValue(key, out var existingNode))
        {
            _sourceCoverLru.Remove(existingNode);
            _sourceCoverLruNodes.Remove(key);
        }
        while (_sourceCoverBitmaps.Count >= MaxSourceCoverBitmaps && _sourceCoverLru.First is { } oldest)
        {
            string evictKey = oldest.Value;
            _sourceCoverLru.RemoveFirst();
            _sourceCoverLruNodes.Remove(evictKey);
            _sourceCoverBitmaps.Remove(evictKey);
        }
        var node = _sourceCoverLru.AddLast(key);
        _sourceCoverLruNodes[key] = node;
        _sourceCoverBitmaps[key] = bitmap;
    }

    private void RemoveSourceCoverBitmap(string key)
    {
        if (_sourceCoverLruNodes.TryGetValue(key, out var node))
        {
            _sourceCoverLru.Remove(node);
            _sourceCoverLruNodes.Remove(key);
        }
        _sourceCoverBitmaps.Remove(key);
    }

    private void ClearSourceCoverBitmaps()
    {
        _sourceCoverBitmaps.Clear();
        _sourceCoverLru.Clear();
        _sourceCoverLruNodes.Clear();
    }

    private void ClearAllScreenshots()
    {
        _screenshotCoordinator?.ClearAll();
        ClearSourceCoverBitmaps();
        _screenshotCandidateBitmaps.Clear();
        _screenshotAnimatedPreviewIds.Clear();
        _localMatchResults.Clear();
        RenderScreenshotGroups();
        UpdateScreenshotSelectionSummary();
        ShowScreenshotStatus(UiText.Get("已清空截图识别列表。"));
    }

    private void OnScreenshotRedrawTimerTick(object? sender, object e)
    {
        _screenshotRedrawTimer?.Stop();
        if (IsClosingOrHidden || !_screenshotRedrawPending) return;
        _screenshotRedrawPending = false;
        RenderScreenshotGroups();
        UpdateScreenshotSelectionSummary();
    }

    private void ScheduleScreenshotRedraw()
    {
        if (IsClosingOrHidden || _activeTab != WorkshopBrowserTab.Screenshot) return;
        _screenshotRedrawPending = true;
        if (_screenshotRedrawTimer is null)
        {
            _screenshotRedrawTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
            _screenshotRedrawTimer.Tick += OnScreenshotRedrawTimerTick;
        }
        if (!_screenshotRedrawTimer.IsEnabled)
            _screenshotRedrawTimer.Start();
    }

    private void CleanupScreenshotForHide()
    {
        _screenshotRedrawTimer?.Stop();
        _screenshotRedrawPending = false;
        if (_screenshotOpCts is { } opCts)
        {
            try { opCts.Cancel(); } catch (ObjectDisposedException) { }
            opCts.Dispose();
            _screenshotOpCts = null;
        }
        if (_screenshotRenderCts is { } renderCts)
        {
            try { renderCts.Cancel(); } catch (ObjectDisposedException) { }
            renderCts.Dispose();
            _screenshotRenderCts = null;
        }
        _screenshotBusy = false;
        _screenshotInputBusy = false;
        TryHideFlyout(_activeScreenshotFlyout);
        _activeScreenshotFlyout = null;
        DetachScreenshotPreviewImages();
        _screenshotGroupsHost.Children.Clear();
        _screenshotRowControls.Clear();
        _screenshotCardBorders.Clear();
        _screenshotCandidateBitmaps.Clear();
        _screenshotAnimatedPreviewIds.Clear();
        ClearSourceCoverBitmaps();
        _localMatchResults.Clear();
        _screenshotCoordinator?.ClearAll();
    }

    private void DisposeScreenshotOnClose()
    {
        ScreenshotModePanel.DragOver -= ScreenshotModePanel_DragOver;
        ScreenshotModePanel.Drop -= ScreenshotModePanel_Drop;

        if (_screenshotRedrawTimer is not null)
        {
            _screenshotRedrawTimer.Stop();
            _screenshotRedrawTimer.Tick -= OnScreenshotRedrawTimerTick;
            _screenshotRedrawTimer = null;
        }
        CleanupScreenshotForHide();
        _screenshotCoordinator?.Dispose();
        _screenshotCoordinator = null;
    }
}
