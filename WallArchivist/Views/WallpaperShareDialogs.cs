using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Media;
using WallArchivist.Classification;
using WallArchivist.Services;
using WallArchivist.ViewModels;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace WallArchivist.Views;

internal static class ShareDialogLayout
{
    internal static void ConfigureSizing(ResourceDictionary resources, XamlRoot root, double minWidth, double maxWidth)
    {
        double w = root.Size.Width;
        if (w < 380)
        {
            resources["ContentDialogMinWidth"] = Math.Max(220, w - 12);
            resources["ContentDialogMaxWidth"] = Math.Max(240, w - 8);
            resources["ContentDialogPadding"] = new Thickness(12);
        }
        else
        {
            double target = Math.Min(maxWidth, w - 36);
            resources["ContentDialogMinWidth"] = Math.Min(minWidth, target);
            resources["ContentDialogMaxWidth"] = target;
        }
    }

    internal static Grid RatingGrid(params CheckBox[] ratings)
    {
        var grid = new Grid { ColumnSpacing = 12, RowSpacing = 4 };
        for (int i = 0; i < 3; i++)
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        for (int i = 0; i < ratings.Length; i++)
        {
            if (i % 3 == 0) grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Grid.SetRow(ratings[i], i / 3);
            Grid.SetColumn(ratings[i], i % 3);
            grid.Children.Add(ratings[i]);
        }
        return grid;
    }
}

internal sealed class WallpaperShareExportDialog : ContentDialog
{
    private readonly MainViewModel _viewModel;
    private readonly IReadOnlyList<SharePackScopeOption> _scopes;

    private readonly ComboBox _scopeBox = new() { Header = UiText.Get("导出范围"), HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly TextBox _titleBox = new() { Header = UiText.Get("分享包名称"), PlaceholderText = UiText.Get("例如：鸣潮与碧蓝航线精选"), MaxLength = 120 };
    private readonly TextBox _noteBox = new() { Header = UiText.Get("备注说明（可选）"), PlaceholderText = UiText.Get("写一句简介，方便对方了解包含哪些风格或分辨率"), MaxLength = 240 };

    private readonly CheckBox _rateG = new() { IsChecked = true };
    private readonly CheckBox _ratePg13 = new() { IsChecked = true };
    private readonly CheckBox _rateNsfw = new() { IsChecked = false };
    private readonly CheckBox _rateR18 = new() { IsChecked = false };
    private readonly CheckBox _rateUnknown = new() { IsChecked = true };

    private readonly CheckBox _includeRulesCheck = new() { Content = UiText.Get("包含分类规则与标签（推荐）"), IsChecked = true };
    private readonly CheckBox _includeSetCheck = new() { Content = UiText.Get("保留壁纸集嵌套目录结构（仅导出壁纸集时生效）"), IsChecked = true };
    private readonly CheckBox _includeNamesCheck = new() { Content = UiText.Get("包含自定义显示名称（不含私人收藏与本地路径）"), IsChecked = false };
    private readonly CheckBox _exportLinksTxtCheck = new() { Content = UiText.Get("同时生成纯链接清单 TXT（方便发到群聊或评论区）"), IsChecked = false };
    private readonly CheckBox _openFolderCheck = new() { Content = UiText.Get("导出完成后打开所在文件夹"), IsChecked = true };

    private readonly TextBlock _summaryText = new() { FontSize = 12, LineHeight = 18, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
    private readonly TextBlock _feedbackText = new() { FontSize = 12, LineHeight = 18, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true, Visibility = Visibility.Collapsed };

    private readonly DialogGlassChrome _glassChrome = new();
    private readonly SolidColorBrush _secondaryBrush = new();
    private Grid? _glassHostGrid;
    private ScrollViewer? _contentScrollViewer;
    private bool _themeSubscribed;
    private bool _dialogClosed;
    private bool _titleTouched;
    private bool _updatingTitle;

    public string? ResultToastTitle { get; private set; }
    public string? ResultToastMessage { get; private set; }

    public WallpaperShareExportDialog(MainViewModel viewModel, IReadOnlyList<SharePackScopeOption> scopes, XamlRoot root)
    {
        _viewModel = viewModel;
        _scopes = scopes;

        Title = UiText.Get("导出壁纸分享包");
        XamlRoot = root;
        RequestedTheme = ThemeService.Active.Mode;
        PrimaryButtonText = UiText.Get("保存分享包文件…");
        SecondaryButtonText = UiText.Get("复制到剪贴板");
        CloseButtonText = UiText.Get("取消");
        DefaultButton = ContentDialogButton.Primary;

        ShareDialogLayout.ConfigureSizing(Resources, root, 480, 600);
        InitializeControls();
        Microsoft.UI.Xaml.Documents.Typography.SetNumeralAlignment(_summaryText, FontNumeralAlignment.Tabular);
        Microsoft.UI.Xaml.Documents.Typography.SetNumeralAlignment(_feedbackText, FontNumeralAlignment.Tabular);
        _contentScrollViewer = BuildContent(root);
        _glassHostGrid = _glassChrome.WrapDialogContent(
            this,
            _contentScrollViewer,
            shadowTargets: null,
            scrollViewer: _contentScrollViewer,
            scrolledTargets: [_summaryText, _feedbackText]);
        Content = _glassHostGrid;
        ApplyGlassTheme();
        Opened += (_, _) =>
        {
            if (!_themeSubscribed && !_dialogClosed)
            {
                _themeSubscribed = true;
                ThemeService.Active.ThemeChanged += OnThemeChanged;
                ApplyGlassTheme();
            }
        };
        Closed += (_, _) =>
        {
            _dialogClosed = true;
            if (_themeSubscribed)
            {
                _themeSubscribed = false;
                ThemeService.Active.ThemeChanged -= OnThemeChanged;
            }
            _glassChrome.Clear();
        };
        WireEvents();

        _scopeBox.ItemsSource = _scopes;
        _scopeBox.SelectedIndex = 0;
        OnScopeChanged();
    }

    private void OnThemeChanged(object? sender, EventArgs e)
    {
        if (_dialogClosed) return;
        if (DispatcherQueue is { HasThreadAccess: false } queue)
        {
            queue.TryEnqueue(() => OnThemeChanged(sender, e));
            return;
        }
        ApplyGlassTheme();
    }

    private void ApplyGlassTheme()
    {
        if (_dialogClosed || _glassHostGrid is null) return;
        var palette = _glassChrome.ApplyToContentDialog(
            this,
            _glassHostGrid,
            shadowTargets: null,
            scrollViewer: _contentScrollViewer,
            scrolledTargets: [_summaryText, _feedbackText]);
        WindowMaterialHelper.SetBrushColor(_secondaryBrush, ThemeService.Active.IsHighContrast ? palette.TextPrimary : palette.TextSecondary);
        _summaryText.Foreground = _secondaryBrush;
        if (Application.Current.Resources.TryGetValue("ErrorBrush", out var err) && err is Brush errBrush)
            _feedbackText.Foreground = errBrush;
    }

    private void InitializeControls()
    {
        ToolTipService.SetToolTip(_scopeBox, UiText.Get("选择要打包分享的壁纸来源：指定文件夹、当前筛选、整个壁纸库或已有壁纸集。"));
        ToolTipService.SetToolTip(_titleBox, UiText.Get("用作分享包标题、默认文件名以及对方导入壁纸集时的默认名称。"));
        ToolTipService.SetToolTip(_noteBox, UiText.Get("可选备注，对方打开分享包预览时会看到这段说明。"));
        ToolTipService.SetToolTip(_rateG, RatingLabels.Name(ArchiveRating.Safe));
        ToolTipService.SetToolTip(_ratePg13, RatingLabels.Name(ArchiveRating.Mild));
        ToolTipService.SetToolTip(_rateNsfw, RatingLabels.Name(ArchiveRating.Nsfw));
        ToolTipService.SetToolTip(_rateR18, RatingLabels.Name(ArchiveRating.Adult));
        ToolTipService.SetToolTip(_rateUnknown, UiText.Get("导出未标明年龄分级的壁纸。"));
        ToolTipService.SetToolTip(_includeRulesCheck, UiText.Get("仅打包这批壁纸涉及的作品、角色、景色与自定义标签（含你的手动修正），不含未导出的其他壁纸规则。"));
        ToolTipService.SetToolTip(_includeSetCheck, UiText.Get("当导出范围为壁纸集时，原样保留其中的多级子文件夹结构。"));
        ToolTipService.SetToolTip(_includeNamesCheck, UiText.Get("附带你修改过的壁纸自定义显示名；永远不会导出你的收藏、本地路径或 Steam 账号信息。"));
        ToolTipService.SetToolTip(_exportLinksTxtCheck, UiText.Get("保存文件时同目录额外生成一份按作品分组的纯文本链接清单，方便直接贴到聊天群。"));
        ToolTipService.SetToolTip(_openFolderCheck, UiText.Get("保存分享包后自动在资源管理器中定位文件。"));

        if (Application.Current.Resources.TryGetValue("TextSecondaryBrush", out var sec) && sec is Brush secBrush)
            _summaryText.Foreground = secBrush;
        if (Application.Current.Resources.TryGetValue("ErrorBrush", out var err) && err is Brush errBrush)
            _feedbackText.Foreground = errBrush;
    }

    private ScrollViewer BuildContent(XamlRoot root)
    {
        var panel = new StackPanel { Spacing = 10 };
        panel.Children.Add(_scopeBox);
        panel.Children.Add(_titleBox);
        panel.Children.Add(_noteBox);

        var ratingHeaderRow = new Grid { ColumnSpacing = 8 };
        ratingHeaderRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        ratingHeaderRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        ratingHeaderRow.Children.Add(new TextBlock
        {
            Text = UiText.Get("选择要导出的年龄分级（当场现选）"),
            FontWeight = FontWeights.SemiBold,
            FontSize = 13,
            VerticalAlignment = VerticalAlignment.Center
        });
        var safeOnlyLink = new HyperlinkButton
        {
            Content = UiText.Get("仅全年龄（安全分享）"),
            FontSize = 12,
            Padding = new Thickness(4, 0, 4, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        safeOnlyLink.Click += (_, _) =>
        {
            _rateG.IsChecked = true;
            _ratePg13.IsChecked = false;
            _rateNsfw.IsChecked = false;
            _rateR18.IsChecked = false;
            _rateUnknown.IsChecked = false;
            UpdatePreviewSummary();
        };
        Grid.SetColumn(safeOnlyLink, 1);
        ratingHeaderRow.Children.Add(safeOnlyLink);
        panel.Children.Add(ratingHeaderRow);

        panel.Children.Add(ShareDialogLayout.RatingGrid(_rateG, _ratePg13, _rateNsfw, _rateR18, _rateUnknown));

        var optPanel = new StackPanel { Spacing = 4 };
        optPanel.Children.Add(_includeRulesCheck);
        optPanel.Children.Add(_includeSetCheck);
        optPanel.Children.Add(_includeNamesCheck);
        optPanel.Children.Add(_exportLinksTxtCheck);
        optPanel.Children.Add(_openFolderCheck);
        panel.Children.Add(optPanel);

        panel.Children.Add(_summaryText);
        panel.Children.Add(_feedbackText);

        return new ScrollViewer
        {
            Content = panel,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            MaxHeight = Math.Clamp(root.Size.Height - 200, 220, 540)
        };
    }

    private void WireEvents()
    {
        _scopeBox.SelectionChanged += (_, _) => OnScopeChanged();
        _titleBox.TextChanged += (_, _) => { if (!_updatingTitle) _titleTouched = true; };
        _rateG.Checked += (_, _) => UpdatePreviewSummary();
        _rateG.Unchecked += (_, _) => UpdatePreviewSummary();
        _ratePg13.Checked += (_, _) => UpdatePreviewSummary();
        _ratePg13.Unchecked += (_, _) => UpdatePreviewSummary();
        _rateNsfw.Checked += (_, _) => UpdatePreviewSummary();
        _rateNsfw.Unchecked += (_, _) => UpdatePreviewSummary();
        _rateR18.Checked += (_, _) => UpdatePreviewSummary();
        _rateR18.Unchecked += (_, _) => UpdatePreviewSummary();
        _rateUnknown.Checked += (_, _) => UpdatePreviewSummary();
        _rateUnknown.Unchecked += (_, _) => UpdatePreviewSummary();

        PrimaryButtonClick += OnSaveFileClick;
        SecondaryButtonClick += OnCopyClipboardClick;
    }

    private SharePackScopeOption? SelectedScope => _scopeBox.SelectedItem as SharePackScopeOption;

    private WallpaperRatingFilter SelectedRatings()
    {
        var filter = WallpaperRatingFilter.None;
        if (_rateG.IsChecked == true) filter |= WallpaperRatingFilter.Everyone;
        if (_ratePg13.IsChecked == true) filter |= WallpaperRatingFilter.Questionable;
        if (RatingLabels.IsWeNative)
        {
            if (_rateR18.IsChecked == true)
                filter |= WallpaperRatingFilter.Nsfw | WallpaperRatingFilter.Mature;
        }
        else
        {
            if (_rateNsfw.IsChecked == true) filter |= WallpaperRatingFilter.Nsfw;
            if (_rateR18.IsChecked == true) filter |= WallpaperRatingFilter.Mature;
        }
        if (_rateUnknown.IsChecked == true) filter |= WallpaperRatingFilter.Unknown;
        return filter;
    }

    private void OnScopeChanged()
    {
        if (SelectedScope is not { } scope) return;
        if (!_titleTouched)
        {
            _updatingTitle = true;
            _titleBox.Text = scope.SuggestedTitle;
            _updatingTitle = false;
        }
        _includeSetCheck.Visibility = scope.SetTree is not null ? Visibility.Visible : Visibility.Collapsed;
        UpdatePreviewSummary();
    }

    private void UpdatePreviewSummary()
    {
        _feedbackText.Visibility = Visibility.Collapsed;
        if (SelectedScope is not { } scope) return;

        var workshopItems = scope.Wallpapers
            .Where(w => WorkshopSubscriptions.IdOf(w) != 0)
            .DistinctBy(w => WorkshopSubscriptions.IdOf(w))
            .ToArray();

        int gCount = workshopItems.Count(w => w.EffectiveArchiveRating == ArchiveRating.Safe);
        int pgCount = workshopItems.Count(w => w.EffectiveArchiveRating == ArchiveRating.Mild);
        int nsfwCount = workshopItems.Count(w => w.EffectiveArchiveRating == ArchiveRating.Nsfw);
        int r18Count = workshopItems.Count(w => w.EffectiveArchiveRating == ArchiveRating.Adult);
        int unkCount = workshopItems.Count(w => w.EffectiveArchiveRating == ArchiveRating.Unknown);

        static string FormatRatingCount(string label, int count) =>
            UiText.IsEnglish ? $"{label} ({count:N0})" : $"{label}（{count:N0}）";
        bool weNative = RatingLabels.IsWeNative;
        _rateNsfw.Visibility = weNative ? Visibility.Collapsed : Visibility.Visible;
        _rateG.Content = FormatRatingCount(RatingLabels.Name(ArchiveRating.Safe), gCount);
        _ratePg13.Content = FormatRatingCount(RatingLabels.Name(ArchiveRating.Mild), pgCount);
        _rateNsfw.Content = FormatRatingCount(RatingLabels.Name(ArchiveRating.Nsfw), nsfwCount);
        _rateR18.Content = FormatRatingCount(RatingLabels.Name(ArchiveRating.Adult), weNative ? nsfwCount + r18Count : r18Count);
        _rateUnknown.Content = FormatRatingCount(RatingLabels.Name(ArchiveRating.Unknown), unkCount);

        var filter = SelectedRatings();
        var eligible = workshopItems.Where(w => filter.Allows(w.EffectiveArchiveRating)).ToArray();
        long totalBytes = _viewModel.TotalDiskSizeOf(eligible);
        int count = eligible.Length;
        string sizeStr = totalBytes > 0 ? WallpaperDiskSize.FormatCompact(totalBytes) : UiText.Get("大小未知");
        _summaryText.Text = count > 0
            ? UiText.Format($"将导出 {count:N0} 张工坊壁纸 · 预计总大小 {sizeStr}")
            : UiText.Get("当前勾选的分级下没有可导出的工坊壁纸。");
        IsPrimaryButtonEnabled = count > 0;
        IsSecondaryButtonEnabled = count > 0;
    }

    private async void OnSaveFileClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        var deferral = args.GetDeferral();
        try
        {
            if (SelectedScope is not { } scope) { args.Cancel = true; return; }
            string title = string.IsNullOrWhiteSpace(_titleBox.Text) ? scope.SuggestedTitle : _titleBox.Text.Trim();
            string? note = string.IsNullOrWhiteSpace(_noteBox.Text) ? null : _noteBox.Text.Trim();
            var ratings = SelectedRatings();
            bool includeRules = _includeRulesCheck.IsChecked == true;
            bool includeNames = _includeNamesCheck.IsChecked == true;
            bool includeSet = _includeSetCheck.IsChecked == true;
            var pack = await Task.Run(() => _viewModel.CreateSharePack(
                scope,
                title,
                note,
                ratings,
                includeRules,
                includeNames,
                includeSet));

            string safeFileName = SanitizeFileName(pack.Title) + ".wallshare";
            var picker = new FileSavePicker { SuggestedFileName = safeFileName };
            picker.FileTypeChoices.Add(UiText.Get("WallArchivist 壁纸分享包"), [".json"]);
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(App.Current.MainWindow));
            var file = await picker.PickSaveFileAsync();
            if (file is null)
            {
                args.Cancel = true;
                return;
            }

            string json = pack.ToJson();
            await File.WriteAllTextAsync(file.Path, json, new UTF8Encoding(false));

            bool wroteTxt = false;
            if (_exportLinksTxtCheck.IsChecked == true)
            {
                string dir = Path.GetDirectoryName(file.Path) ?? ".";
                string stem = Path.GetFileNameWithoutExtension(file.Path);
                string txtPath = Path.Combine(dir, stem + "-links.txt");
                await File.WriteAllTextAsync(txtPath, pack.BuildReadableLinkListText(), new UTF8Encoding(false));
                wroteTxt = true;
            }

            if (_openFolderCheck.IsChecked == true)
                WallpaperItem.OpenWallpaperLocation(file.Path);

            int exported = pack.Items.Length;
            ResultToastTitle = UiText.Get("已导出壁纸分享包");
            ResultToastMessage = wroteTxt
                ? UiText.Format($"已保存 {exported:N0} 张壁纸及分类信息（含纯链接清单 TXT）。")
                : UiText.Format($"已保存 {exported:N0} 张壁纸及分类信息。");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or InvalidDataException or COMException)
        {
            args.Cancel = true;
            _feedbackText.Text = UiText.Format($"导出失败。{ex.Message}");
            _feedbackText.Visibility = Visibility.Visible;
        }
        finally
        {
            deferral.Complete();
        }
    }

    private async void OnCopyClipboardClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        var deferral = args.GetDeferral();
        try
        {
            if (SelectedScope is not { } scope) { args.Cancel = true; return; }
            string title = string.IsNullOrWhiteSpace(_titleBox.Text) ? scope.SuggestedTitle : _titleBox.Text.Trim();
            string? note = string.IsNullOrWhiteSpace(_noteBox.Text) ? null : _noteBox.Text.Trim();
            var ratings = SelectedRatings();
            bool includeRules = _includeRulesCheck.IsChecked == true;
            bool includeNames = _includeNamesCheck.IsChecked == true;
            bool includeSet = _includeSetCheck.IsChecked == true;
            var pack = await Task.Run(() => _viewModel.CreateSharePack(
                scope,
                title,
                note,
                ratings,
                includeRules,
                includeNames,
                includeSet));

            string json = pack.ToJson();
            var pkg = new DataPackage();
            pkg.SetText(json);
            Clipboard.SetContent(pkg);
            Clipboard.Flush();

            int exported = pack.Items.Length;
            ResultToastTitle = UiText.Get("已复制壁纸分享包");
            ResultToastMessage = UiText.Format($"已复制 {exported:N0} 张壁纸的分享包到剪贴板，对方可通过「从剪贴板导入分享包」导入。");
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or InvalidDataException or COMException)
        {
            args.Cancel = true;
            _feedbackText.Text = UiText.Format($"复制失败。{ex.Message}");
            _feedbackText.Visibility = Visibility.Visible;
        }
        finally
        {
            deferral.Complete();
        }
    }

    private static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars().ToHashSet();
        var cleaned = new string(name.Select(ch => invalid.Contains(ch) ? '_' : ch).ToArray()).Trim();
        return cleaned.Length > 0 ? cleaned : "wallarchivist-share";
    }
}

internal sealed class WallpaperShareImportDialog : ContentDialog
{
    private readonly MainViewModel _viewModel;
    private readonly string? _engineExecutable;
    private readonly WallpaperSharePack _pack;
    private readonly Action _onLibraryUpdated;
    private readonly Action _onWallpaperSetsUpdated;

    private readonly TextBlock _headerInfoText = new() { FontSize = 12, LineHeight = 18, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
    private readonly TextBlock _noteText = new() { FontSize = 12, LineHeight = 18, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true, Visibility = Visibility.Collapsed };

    private readonly CheckBox _rateG = new();
    private readonly CheckBox _ratePg13 = new();
    private readonly CheckBox _rateNsfw = new();
    private readonly CheckBox _rateR18 = new();
    private readonly CheckBox _rateUnknown = new();

    private readonly Button _selectAllWorksButton = new() { Content = UiText.Get("全选"), Height = 32, Padding = new Thickness(12, 0, 12, 0), VerticalContentAlignment = VerticalAlignment.Center, CornerRadius = new CornerRadius(6) };
    private readonly Button _selectMissingWorksButton = new() { Content = UiText.Get("仅选含未入库项"), Height = 32, Padding = new Thickness(12, 0, 12, 0), VerticalContentAlignment = VerticalAlignment.Center, CornerRadius = new CornerRadius(6) };
    private readonly Button _clearWorksButton = new() { Content = UiText.Get("清空"), Height = 32, Padding = new Thickness(12, 0, 12, 0), VerticalContentAlignment = VerticalAlignment.Center, CornerRadius = new CornerRadius(6) };
    private readonly StackPanel _workListPanel = new() { Spacing = 4 };
    private readonly TextBlock _selectionSummaryText = new() { FontSize = 12, LineHeight = 18, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };

    private readonly CheckBox _subscribeMissingCheck = new() { Content = UiText.Get("向 Steam 订阅并高优先级下载所选缺失壁纸"), IsChecked = true };
    private readonly CheckBox _mergeRulesCheck = new() { Content = UiText.Get("增量合并作品/角色/景色分类规则（保留我原有的规则与手动标签）"), IsChecked = true };
    private readonly CheckBox _createSetCheck = new() { Content = UiText.Get("在「壁纸集」中创建独立文件夹收纳这批壁纸"), IsChecked = true };
    private readonly TextBox _setNameBox = new() { PlaceholderText = UiText.Get("输入要创建的壁纸集名称"), MaxLength = 120 };
    private readonly CheckBox _applyNamesCheck = new() { Content = UiText.Get("应用分享包附带的自定义显示名称（不覆盖我已改过的名称）"), IsChecked = true };
    private readonly CheckBox _autoRefreshCheck = new() { Content = UiText.Get("下载完成后自动刷新入库"), IsChecked = true };

    private readonly StackPanel _statusRow = new() { Orientation = Orientation.Horizontal, Spacing = 8, Visibility = Visibility.Collapsed };
    private readonly ProgressRing _busyRing = new() { Width = 16, Height = 16, IsActive = false, Visibility = Visibility.Collapsed };
    private readonly TextBlock _statusText = new() { FontSize = 12, LineHeight = 18, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true, VerticalAlignment = VerticalAlignment.Center };

    private readonly Dictionary<string, CheckBox> _workChecks = new(StringComparer.Ordinal);
    private SharePackWorkGroup[] _visibleGroups = [];
    private HashSet<ulong> _installedIds = [];
    private readonly HashSet<ulong> _trackedDownloads = [];
    private readonly HashSet<ulong> _completedDownloads = [];
    private readonly DispatcherTimer _pollTimer = new() { Interval = TimeSpan.FromMilliseconds(1200) };
    private readonly CancellationTokenSource _dialogLifetimeCts = new();
    private CancellationTokenSource? _opCts;
    private readonly DialogGlassChrome _glassChrome = new();
    private readonly SolidColorBrush _workListBgBrush = new();
    private readonly SolidColorBrush _workListBorderBrush = new();
    private readonly SolidColorBrush _secondaryBrush = new();
    private LinearGradientBrush? _workListRimBrush;
    private Border? _workListBorder;
    private Grid? _glassHostGrid;
    private ScrollViewer? _contentScrollViewer;
    private bool _themeSubscribed;
    private bool _isRunning;
    private bool _polling;
    private bool _dialogClosed;

    public bool LibraryRefreshed { get; private set; }
    public bool HasUnrefreshedDownloads { get; private set; }

    public WallpaperShareImportDialog(
        MainViewModel viewModel,
        IWallpaperService? wallpaperService,
        WallpaperSharePack pack,
        XamlRoot root,
        Action onLibraryUpdated,
        Action onWallpaperSetsUpdated)
    {
        _viewModel = viewModel;
        _engineExecutable = wallpaperService?.GetWallpaperEnginePath();
        _pack = pack;
        _onLibraryUpdated = onLibraryUpdated;
        _onWallpaperSetsUpdated = onWallpaperSetsUpdated;

        Title = UiText.Format($"导入壁纸分享包：{pack.Title}");
        XamlRoot = root;
        RequestedTheme = ThemeService.Active.Mode;
        PrimaryButtonText = UiText.Get("订阅并导入分类");
        CloseButtonText = UiText.Get("关闭");
        DefaultButton = ContentDialogButton.Primary;

        ShareDialogLayout.ConfigureSizing(Resources, root, 540, 680);
        RefreshInstalledSet();
        InitializeControls();
        Microsoft.UI.Xaml.Documents.Typography.SetNumeralAlignment(_headerInfoText, FontNumeralAlignment.Tabular);
        Microsoft.UI.Xaml.Documents.Typography.SetNumeralAlignment(_selectionSummaryText, FontNumeralAlignment.Tabular);
        Microsoft.UI.Xaml.Documents.Typography.SetNumeralAlignment(_statusText, FontNumeralAlignment.Tabular);
        _contentScrollViewer = BuildContent(root);
        _glassHostGrid = _glassChrome.WrapDialogContent(
            this,
            _contentScrollViewer,
            shadowTargets: null,
            scrollViewer: _contentScrollViewer,
            scrolledTargets: [_headerInfoText, _noteText, _selectionSummaryText, _statusText]);
        Content = _glassHostGrid;
        ApplyGlassTheme();
        WireEvents();
        RebuildWorkChecklist(selectAll: true);
    }

    private void OnThemeChanged(object? sender, EventArgs e)
    {
        if (_dialogClosed) return;
        if (DispatcherQueue is { HasThreadAccess: false } queue)
        {
            queue.TryEnqueue(() => OnThemeChanged(sender, e));
            return;
        }
        ApplyGlassTheme();
    }

    private void ApplyGlassTheme()
    {
        if (_dialogClosed || _glassHostGrid is null) return;
        var palette = _glassChrome.ApplyToContentDialog(
            this,
            _glassHostGrid,
            shadowTargets: null,
            scrollViewer: _contentScrollViewer,
            scrolledTargets: [_headerInfoText, _noteText, _selectionSummaryText, _statusText]);
        WindowMaterialHelper.SetBrushColor(_workListBgBrush, palette.PanelSubtle);
        WindowMaterialHelper.SetBrushColor(_workListBorderBrush, palette.BorderHairline);
        WindowMaterialHelper.SetBrushColor(_secondaryBrush, ThemeService.Active.IsHighContrast ? palette.TextPrimary : palette.TextSecondary);
        if (_workListBorder is not null)
        {
            _workListBorder.Background = _workListBgBrush;
            _workListBorder.BorderBrush = ThemeService.Active.IsHighContrast
                ? _workListBorderBrush
                : WindowMaterialHelper.UpdateGlassRimBrush(ref _workListRimBrush, palette.IsTranslucent, palette.IsLight, _workListBorderBrush);
        }
        _headerInfoText.Foreground = _secondaryBrush;
        _noteText.Foreground = _secondaryBrush;
        _selectionSummaryText.Foreground = _secondaryBrush;
        _statusText.Foreground = _secondaryBrush;
    }

    private void RefreshInstalledSet()
    {
        _installedIds = _pack.Items
            .Select(i => i.NumericId)
            .Where(id => id != 0 && _viewModel.FindInstalledWallpaperByWorkshopId(id) is not null)
            .ToHashSet();
    }

    private void InitializeControls()
    {
        int total = _pack.Items.Length;
        int installed = _installedIds.Count;
        int missing = Math.Max(0, total - installed);
        long missingBytes = _pack.Items.Where(i => !_installedIds.Contains(i.NumericId)).Sum(i => Math.Max(0L, i.SizeBytes));
        string sizeStr = missingBytes > 0 ? MetricFormat.Size(missingBytes).FullText : UiText.Get("大小未知");
        string dateText = _pack.CreatedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
        _headerInfoText.Text = UiText.Format($"创建时间：{dateText} · 包内共 {total:N0} 张 · 本地已有 {installed:N0} 张 · 待下载 {missing:N0} 张（预计 {sizeStr}）");

        if (!string.IsNullOrWhiteSpace(_pack.Note))
        {
            string note = _pack.Note;
            _noteText.Text = UiText.Format($"分享备注：{note}");
            _noteText.Visibility = Visibility.Visible;
        }

        int gCount = _pack.Items.Count(i => WallpaperSharePack.ParseArchiveRating(i.Rating) == ArchiveRating.Safe);
        int pgCount = _pack.Items.Count(i => WallpaperSharePack.ParseArchiveRating(i.Rating) == ArchiveRating.Mild);
        int nsfwCount = _pack.Items.Count(i => WallpaperSharePack.ParseArchiveRating(i.Rating) == ArchiveRating.Nsfw);
        int r18Count = _pack.Items.Count(i => WallpaperSharePack.ParseArchiveRating(i.Rating) == ArchiveRating.Adult);
        int unkCount = _pack.Items.Count(i => WallpaperSharePack.ParseArchiveRating(i.Rating) == ArchiveRating.Unknown);

        bool weNative = RatingLabels.IsWeNative;
        static string FormatCount(string label, int count) =>
            UiText.IsEnglish ? $"{label} ({count:N0})" : $"{label}（{count:N0}）";
        int matureTotal = weNative ? nsfwCount + r18Count : r18Count;
        _rateNsfw.Visibility = weNative ? Visibility.Collapsed : Visibility.Visible;
        SetupRatingCheck(_rateG, FormatCount(RatingLabels.Name(ArchiveRating.Safe), gCount), gCount, defaultChecked: gCount > 0, RatingLabels.Name(ArchiveRating.Safe));
        SetupRatingCheck(_ratePg13, FormatCount(RatingLabels.Name(ArchiveRating.Mild), pgCount), pgCount, defaultChecked: pgCount > 0, RatingLabels.Name(ArchiveRating.Mild));
        SetupRatingCheck(_rateNsfw, FormatCount(RatingLabels.Name(ArchiveRating.Nsfw), nsfwCount), nsfwCount, defaultChecked: !weNative && nsfwCount > 0, RatingLabels.Name(ArchiveRating.Nsfw));
        SetupRatingCheck(_rateR18, FormatCount(RatingLabels.Name(ArchiveRating.Adult), matureTotal), matureTotal, defaultChecked: matureTotal > 0, RatingLabels.Name(ArchiveRating.Adult));
        SetupRatingCheck(_rateUnknown, FormatCount(RatingLabels.Name(ArchiveRating.Unknown), unkCount), unkCount, defaultChecked: unkCount > 0, RatingLabels.Name(ArchiveRating.Unknown));

        bool hasRules = _pack.Rules is not null
            || _pack.Items.Any(i => (i.WorkIds?.Length ?? 0) > 0 || (i.Characters?.Length ?? 0) > 0
                || (i.SceneryIds?.Length ?? 0) > 0 || (i.CustomTags?.Length ?? 0) > 0);
        _mergeRulesCheck.IsEnabled = hasRules;
        _mergeRulesCheck.IsChecked = hasRules;

        _setNameBox.Text = _pack.Title;
        bool hasCustomNames = _pack.Items.Any(i => !string.IsNullOrWhiteSpace(i.CustomDisplayName));
        _applyNamesCheck.Visibility = hasCustomNames ? Visibility.Visible : Visibility.Collapsed;
        _applyNamesCheck.IsChecked = hasCustomNames;

        ToolTipService.SetToolTip(_selectAllWorksButton, UiText.Get("勾选当前分级下的全部作品分组。"));
        ToolTipService.SetToolTip(_selectMissingWorksButton, UiText.Get("只勾选包含本地尚未下载壁纸的作品分组。"));
        ToolTipService.SetToolTip(_clearWorksButton, UiText.Get("取消勾选全部作品分组。"));
        ToolTipService.SetToolTip(_subscribeMissingCheck, UiText.Get("向本机已登录的 Steam 账号批量订阅缺少的壁纸，并触发高优先级下载。"));
        ToolTipService.SetToolTip(_mergeRulesCheck, UiText.Get("以增量补丁方式合并所选壁纸的作品、角色、景色与自定义标签，自动备份你原有的规则，绝不覆盖手动标签。"));
        ToolTipService.SetToolTip(_createSetCheck, UiText.Get("在壁纸集里新建一个独立文件夹收纳这次导入的壁纸；下载完成前先显示占位，下完自动点亮封面。"));
        ToolTipService.SetToolTip(_setNameBox, UiText.Get("自定义导入后在「壁纸集」里显示的文件夹名称。"));
        ToolTipService.SetToolTip(_applyNamesCheck, UiText.Get("写入分享包里对方整理好的自定义显示名称；你本地已经改过名字的壁纸不会被覆盖。"));
        ToolTipService.SetToolTip(_autoRefreshCheck, UiText.Get("Steam 下载完成后自动扫描入库，让新壁纸立即出现在分类目录和壁纸集里。"));

        if (Application.Current.Resources.TryGetValue("GlassCompactButtonStyle", out var compactObj) && compactObj is Style compactStyle)
        {
            _selectAllWorksButton.Style = compactStyle;
            _selectMissingWorksButton.Style = compactStyle;
            _clearWorksButton.Style = compactStyle;
        }
        _headerInfoText.Foreground = _secondaryBrush;
        _noteText.Foreground = _secondaryBrush;
        _selectionSummaryText.Foreground = _secondaryBrush;
        _statusText.Foreground = _secondaryBrush;
    }

    private static void SetupRatingCheck(CheckBox box, string text, int count, bool defaultChecked, string tooltip)
    {
        box.Content = text;
        box.IsEnabled = count > 0;
        box.IsChecked = defaultChecked;
        ToolTipService.SetToolTip(box, tooltip);
    }

    private ScrollViewer BuildContent(XamlRoot root)
    {
        var panel = new StackPanel { Spacing = 10 };
        panel.Children.Add(_headerInfoText);
        panel.Children.Add(_noteText);

        var ratingHeader = new TextBlock
        {
            Text = UiText.Get("选择要导入的年龄分级（当场现选）"),
            FontWeight = FontWeights.SemiBold,
            FontSize = 13
        };
        panel.Children.Add(ratingHeader);

        panel.Children.Add(ShareDialogLayout.RatingGrid(_rateG, _ratePg13, _rateNsfw, _rateR18, _rateUnknown));

        var worksHeaderRow = new Grid { ColumnSpacing = 6 };
        worksHeaderRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        worksHeaderRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        worksHeaderRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        worksHeaderRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        worksHeaderRow.Children.Add(new TextBlock
        {
            Text = UiText.Get("按作品 / 分类勾选要导入的内容"),
            FontWeight = FontWeights.SemiBold,
            FontSize = 13,
            VerticalAlignment = VerticalAlignment.Center
        });
        Grid.SetColumn(_selectAllWorksButton, 1);
        Grid.SetColumn(_selectMissingWorksButton, 2);
        Grid.SetColumn(_clearWorksButton, 3);
        worksHeaderRow.Children.Add(_selectAllWorksButton);
        worksHeaderRow.Children.Add(_selectMissingWorksButton);
        worksHeaderRow.Children.Add(_clearWorksButton);
        panel.Children.Add(worksHeaderRow);

        _workListBorder = new Border
        {
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(8, 6, 8, 6),
            Background = _workListBgBrush,
            BorderBrush = _workListBorderBrush,
            Child = new ScrollViewer
            {
                Content = _workListPanel,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                MaxHeight = 168
            }
        };
        panel.Children.Add(_workListBorder);

        var optionsPanel = new StackPanel { Spacing = 4 };
        optionsPanel.Children.Add(_subscribeMissingCheck);
        optionsPanel.Children.Add(_mergeRulesCheck);
        optionsPanel.Children.Add(_createSetCheck);
        optionsPanel.Children.Add(_setNameBox);
        optionsPanel.Children.Add(_applyNamesCheck);
        optionsPanel.Children.Add(_autoRefreshCheck);
        panel.Children.Add(optionsPanel);

        panel.Children.Add(_selectionSummaryText);

        _statusRow.Children.Add(_busyRing);
        _statusRow.Children.Add(_statusText);
        panel.Children.Add(_statusRow);

        return new ScrollViewer
        {
            Content = panel,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            MaxHeight = Math.Clamp(root.Size.Height - 170, 240, 600)
        };
    }

    private void WireEvents()
    {
        void OnRatingChanged() => RebuildWorkChecklist(selectAll: true);
        _rateG.Checked += (_, _) => OnRatingChanged();
        _rateG.Unchecked += (_, _) => OnRatingChanged();
        _ratePg13.Checked += (_, _) => OnRatingChanged();
        _ratePg13.Unchecked += (_, _) => OnRatingChanged();
        _rateNsfw.Checked += (_, _) => OnRatingChanged();
        _rateNsfw.Unchecked += (_, _) => OnRatingChanged();
        _rateR18.Checked += (_, _) => OnRatingChanged();
        _rateR18.Unchecked += (_, _) => OnRatingChanged();
        _rateUnknown.Checked += (_, _) => OnRatingChanged();
        _rateUnknown.Unchecked += (_, _) => OnRatingChanged();

        _selectAllWorksButton.Click += (_, _) => SetWorkChecks(g => true);
        _selectMissingWorksButton.Click += (_, _) => SetWorkChecks(g => g.InstalledCount < g.TotalCount);
        _clearWorksButton.Click += (_, _) => SetWorkChecks(g => false);

        _createSetCheck.Checked += (_, _) => _setNameBox.IsEnabled = true;
        _createSetCheck.Unchecked += (_, _) => _setNameBox.IsEnabled = false;
        _subscribeMissingCheck.Checked += (_, _) => UpdateSelectionSummary();
        _subscribeMissingCheck.Unchecked += (_, _) => UpdateSelectionSummary();

        PrimaryButtonClick += (sender, args) =>
        {
            args.Cancel = true;
            _ = ExecuteImportSafeAsync();
        };
        _pollTimer.Tick += OnPollTimerTick;
        Opened += (_, _) =>
        {
            if (!_themeSubscribed && !_dialogClosed)
            {
                _themeSubscribed = true;
                ThemeService.Active.ThemeChanged += OnThemeChanged;
                ApplyGlassTheme();
            }
        };
        Closed += (_, _) =>
        {
            _dialogClosed = true;
            if (_themeSubscribed)
            {
                _themeSubscribed = false;
                ThemeService.Active.ThemeChanged -= OnThemeChanged;
            }
            _workListRimBrush = null;
            _glassChrome.Clear();
            _pollTimer.Stop();
            _pollTimer.Tick -= OnPollTimerTick;
            try { _opCts?.Cancel(); }
            catch (ObjectDisposedException ex) { System.Diagnostics.Debug.WriteLine($"Share dialog CTS already disposed: {ex.Message}"); }
            _opCts?.Dispose();
            _opCts = null;
            try { _dialogLifetimeCts.Cancel(); }
            catch (ObjectDisposedException) { }
            _dialogLifetimeCts.Dispose();
        };
    }

    private async Task ExecuteImportSafeAsync()
    {
        try { await ExecuteImportAsync(); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine($"Share pack import failed: {ex.Message}");
        }
    }

    private async void OnPollTimerTick(object? sender, object e)
    {
        if (_dialogClosed) return;
        try { await PollDownloadsAsync(); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine($"Share pack download poll failed: {ex.Message}");
        }
    }

    private WallpaperRatingFilter SelectedRatings()
    {
        var filter = WallpaperRatingFilter.None;
        if (_rateG.IsChecked == true) filter |= WallpaperRatingFilter.Everyone;
        if (_ratePg13.IsChecked == true) filter |= WallpaperRatingFilter.Questionable;
        if (RatingLabels.IsWeNative)
        {
            if (_rateR18.IsChecked == true)
                filter |= WallpaperRatingFilter.Nsfw | WallpaperRatingFilter.Mature;
        }
        else
        {
            if (_rateNsfw.IsChecked == true) filter |= WallpaperRatingFilter.Nsfw;
            if (_rateR18.IsChecked == true) filter |= WallpaperRatingFilter.Mature;
        }
        if (_rateUnknown.IsChecked == true) filter |= WallpaperRatingFilter.Unknown;
        return filter;
    }

    private void RebuildWorkChecklist(bool selectAll)
    {
        _workListPanel.Children.Clear();
        _workChecks.Clear();

        _visibleGroups = _pack.SummarizeWorkGroups(_installedIds, SelectedRatings());
        if (_visibleGroups.Length == 0)
        {
            var empty = new TextBlock
            {
                Text = UiText.Get("当前勾选的分级下没有匹配的壁纸。"),
                FontSize = 12,
                LineHeight = 18,
                TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = true,
                Foreground = _secondaryBrush
            };
            _workListPanel.Children.Add(empty);
            UpdateSelectionSummary();
            return;
        }

        foreach (var group in _visibleGroups)
        {
            string name = group.WorkName;
            int total = group.TotalCount;
            int inst = group.InstalledCount;
            string sizeStr = group.TotalBytes > 0 ? WallpaperDiskSize.FormatCompact(group.TotalBytes) : UiText.Get("大小未知");
            string label = inst > 0
                ? UiText.Format($"{name}（{total:N0} 张 · 本地已有 {inst:N0} 张 · {sizeStr}）")
                : UiText.Format($"{name}（{total:N0} 张 · {sizeStr}）");
            var cb = new CheckBox
            {
                Content = label,
                IsChecked = selectAll,
                MinHeight = 32
            };
            if (group.SampleTitles.Length > 0)
            {
                string samples = string.Join("\n", group.SampleTitles.Select(t => "• " + t));
                ToolTipService.SetToolTip(cb, UiText.Format($"包含壁纸示例：\n{samples}"));
            }
            cb.Checked += (_, _) => UpdateSelectionSummary();
            cb.Unchecked += (_, _) => UpdateSelectionSummary();
            _workChecks[group.WorkId] = cb;
            _workListPanel.Children.Add(cb);
        }

        UpdateSelectionSummary();
    }

    private void SetWorkChecks(Func<SharePackWorkGroup, bool> predicate)
    {
        foreach (var group in _visibleGroups)
        {
            if (_workChecks.TryGetValue(group.WorkId, out var cb))
                cb.IsChecked = predicate(group);
        }
        UpdateSelectionSummary();
    }

    private HashSet<ulong> CollectSelectedIds()
    {
        var ids = new HashSet<ulong>();
        foreach (var group in _visibleGroups)
        {
            if (_workChecks.TryGetValue(group.WorkId, out var cb) && cb.IsChecked == true)
                ids.UnionWith(group.WorkshopIds);
        }
        return ids;
    }

    private void UpdateSelectionSummary()
    {
        var ids = CollectSelectedIds();
        int totalSelected = ids.Count;
        int missingCount = ids.Count(id => !_installedIds.Contains(id));
        long missingBytes = _pack.Items
            .Where(i => ids.Contains(i.NumericId) && !_installedIds.Contains(i.NumericId))
            .Sum(i => Math.Max(0L, i.SizeBytes));
        string sizeStr = missingBytes > 0 ? WallpaperDiskSize.FormatCompact(missingBytes) : UiText.Get("大小未知");

        if (totalSelected == 0)
        {
            _selectionSummaryText.Text = UiText.Get("尚未勾选任何要导入的壁纸。");
            IsPrimaryButtonEnabled = false;
            return;
        }

        if (_subscribeMissingCheck.IsChecked == true && missingCount > 0)
            _selectionSummaryText.Text = UiText.Format($"已选 {totalSelected:N0} 张壁纸，其中 {missingCount:N0} 张将通过 Steam 订阅下载（预计 {sizeStr}）。");
        else
            _selectionSummaryText.Text = UiText.Format($"已选 {totalSelected:N0} 张壁纸（均已本地入库或仅同步分类信息，无需下载）。");
        IsPrimaryButtonEnabled = !_isRunning;
    }

    private void SetRunning(bool running, string? message = null)
    {
        _isRunning = running;
        _busyRing.IsActive = running;
        _busyRing.Visibility = running ? Visibility.Visible : Visibility.Collapsed;
        if (message is not null) ShowStatus(message);

        bool weNative = RatingLabels.IsWeNative;
        _rateG.IsEnabled = !running && _pack.Items.Any(i => WallpaperSharePack.ParseArchiveRating(i.Rating) == ArchiveRating.Safe);
        _ratePg13.IsEnabled = !running && _pack.Items.Any(i => WallpaperSharePack.ParseArchiveRating(i.Rating) == ArchiveRating.Mild);
        _rateNsfw.IsEnabled = !running && !weNative && _pack.Items.Any(i => WallpaperSharePack.ParseArchiveRating(i.Rating) == ArchiveRating.Nsfw);
        _rateR18.IsEnabled = !running && _pack.Items.Any(i =>
        {
            var r = WallpaperSharePack.ParseArchiveRating(i.Rating);
            return weNative ? r is ArchiveRating.Nsfw or ArchiveRating.Adult : r == ArchiveRating.Adult;
        });
        _rateUnknown.IsEnabled = !running && _pack.Items.Any(i => WallpaperSharePack.ParseArchiveRating(i.Rating) == ArchiveRating.Unknown);
        _selectAllWorksButton.IsEnabled = !running;
        _selectMissingWorksButton.IsEnabled = !running;
        _clearWorksButton.IsEnabled = !running;
        _subscribeMissingCheck.IsEnabled = !running;
        _createSetCheck.IsEnabled = !running;
        _setNameBox.IsEnabled = !running && _createSetCheck.IsChecked == true;
        _applyNamesCheck.IsEnabled = !running;
        IsPrimaryButtonEnabled = !running && CollectSelectedIds().Count > 0;
    }

    private void ShowStatus(string text)
    {
        _statusText.Text = text;
        _statusRow.Visibility = string.IsNullOrWhiteSpace(text) ? Visibility.Collapsed : Visibility.Visible;
    }

    private async Task ExecuteImportAsync()
    {
        if (_isRunning || _dialogClosed) return;
        var selectedIds = CollectSelectedIds();
        if (selectedIds.Count == 0) return;

        _opCts?.Cancel();
        _opCts?.Dispose();
        _opCts = new CancellationTokenSource();
        var ct = _opCts.Token;

        SetRunning(true, UiText.Get("正在增量合并分类规则与配置…"));
        var summaryParts = new List<string>();
        try
        {
            // 1. Merge filtered classification rules delta
            if (_mergeRulesCheck.IsChecked == true)
            {
                string? patchJson = await Task.Run(() => _pack.BuildRulesPatchJsonForSelection(selectedIds), ct);
                if (_dialogClosed || ct.IsCancellationRequested) return;
                if (!string.IsNullOrEmpty(patchJson))
                {
                    var mergeSummary = await _viewModel.MergeClassificationRulesAsync(patchJson);
                    LibraryRefreshed = true;
                    _onLibraryUpdated();
                    if (_dialogClosed || ct.IsCancellationRequested) return;
                    int worksAdded = mergeSummary.AddedWorks;
                    int charsAdded = mergeSummary.AddedCharacters;
                    int itemsUpserted = mergeSummary.UpsertedItems;
                    summaryParts.Add(UiText.Format($"已合并分类规则（+{worksAdded:N0} 作品、+{charsAdded:N0} 角色、{itemsUpserted:N0} 条归类）"));
                }
            }

            // 2. Import Wallpaper Set tree
            if (_createSetCheck.IsChecked == true)
            {
                string setName = string.IsNullOrWhiteSpace(_setNameBox.Text) ? _pack.Title : _setNameBox.Text.Trim();
                var tree = await Task.Run(() => _pack.BuildWallpaperSetForSelection(selectedIds, setName), ct);
                if (_dialogClosed || ct.IsCancellationRequested) return;
                if (tree is not null)
                {
                    var created = await Task.Run(() => _viewModel.ImportSharePackWallpaperSet(tree), ct);
                    _onWallpaperSetsUpdated();
                    if (_dialogClosed || ct.IsCancellationRequested) return;
                    string createdName = created.Name;
                    summaryParts.Add(UiText.Format($"已创建壁纸集「{createdName}」"));
                }
            }

            // 3. Apply optional non-destructive display names
            if (_applyNamesCheck.Visibility == Visibility.Visible && _applyNamesCheck.IsChecked == true)
            {
                int renamed = await Task.Run(() => _viewModel.ApplySharePackDisplayNames(_pack, selectedIds, overwriteExisting: false), ct);
                if (renamed > 0)
                {
                    LibraryRefreshed = true;
                    _onLibraryUpdated();
                    summaryParts.Add(UiText.Format($"已同步 {renamed:N0} 个自定义显示名称"));
                }
                if (_dialogClosed || ct.IsCancellationRequested) return;
            }

            // 4. Subscribe missing wallpapers via Steam and trigger high-priority downloads
            var missingIds = selectedIds.Where(id => !_installedIds.Contains(id)).ToArray();
            if (_subscribeMissingCheck.IsChecked == true && missingIds.Length > 0)
            {
                int missTotal = missingIds.Length;
                ShowStatus(UiText.Format($"正在向 Steam 订阅 {missTotal:N0} 张缺失壁纸…"));
                var progress = new Progress<int>(done =>
                {
                    if (!_dialogClosed)
                        ShowStatus(UiText.Format($"正在提交 Steam 订阅：已处理 {done:N0} / {missTotal:N0} 项…"));
                });
                var subResult = await WorkshopSubscriptions.SubscribeAsync(
                    _engineExecutable, missingIds, expandCollections: false, triggerDownload: true, progress, ct);

                var active = subResult.Succeeded.Concat(subResult.DownloadTriggered).Distinct().ToArray();
                if (active.Length > 0)
                {
                    _viewModel.UnmarkRemovedWorkshopIds(active);
                    foreach (ulong id in active) _trackedDownloads.Add(id);
                }

                if (_dialogClosed || ct.IsCancellationRequested)
                {
                    if (active.Length > 0) HasUnrefreshedDownloads = true;
                    return;
                }

                int subOk = subResult.Succeeded.Count;
                int subAlready = subResult.AlreadySubscribed.Count;
                int subDl = subResult.DownloadTriggered.Count;
                if (subOk > 0) summaryParts.Add(UiText.Format($"Steam 已确认新订阅 {subOk:N0} 项"));
                if (subAlready > 0) summaryParts.Add(UiText.Format($"{subAlready:N0} 项原本已订阅"));
                if (subDl > 0) summaryParts.Add(UiText.Format($"已触发 {subDl:N0} 项高优先级下载"));
                if (subResult.Unconfirmed.Count > 0)
                {
                    int unconfirmed = subResult.Unconfirmed.Count;
                    summaryParts.Add(UiText.Format($"{unconfirmed:N0} 项未收到 Steam 确认"));
                }
            }

            if (_dialogClosed || ct.IsCancellationRequested) return;

            string doneMsg = summaryParts.Count > 0
                ? string.Join("，", summaryParts) + "。"
                : UiText.Get("已完成导入处理。");
            ShowStatus(doneMsg);

            if (!_dialogClosed && _trackedDownloads.Count > _completedDownloads.Count)
            {
                CloseButtonText = UiText.Get("后台继续下载并关闭");
                _pollTimer.Start();
                await PollDownloadsAsync();
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!_dialogClosed)
            {
                string msg = ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException
                    ? UiText.Get("无法加载 Wallpaper Engine 的 Steam 接口。请在 Steam 中验证 Wallpaper Engine 文件。")
                    : ex.Message;
                ShowStatus(UiText.Format($"导入未完全完成。{msg}"));
            }
        }
        finally
        {
            if (_dialogClosed) _isRunning = false;
            else SetRunning(false);
        }
    }

    private async Task PollDownloadsAsync()
    {
        if (_dialogClosed || _polling)
        {
            if (_dialogClosed) _pollTimer.Stop();
            return;
        }
        var pending = _trackedDownloads.Where(id => !_completedDownloads.Contains(id)).ToArray();
        if (pending.Length == 0)
        {
            _pollTimer.Stop();
            return;
        }

        CancellationToken pollCt;
        try
        {
            pollCt = _dialogLifetimeCts.Token;
        }
        catch (ObjectDisposedException)
        {
            _pollTimer.Stop();
            return;
        }
        if (pollCt.IsCancellationRequested)
        {
            _pollTimer.Stop();
            return;
        }

        _polling = true;
        try
        {
            var statuses = await WorkshopSubscriptions.GetDownloadStatusesAsync(_engineExecutable, pending, pollCt);
            if (_dialogClosed || pollCt.IsCancellationRequested)
            {
                _pollTimer.Stop();
                return;
            }
            var newlyFinished = new List<ulong>();
            ulong activeDown = 0, activeTotal = 0;

            foreach (var (id, st) in statuses)
            {
                if (st.IsInstalled && !st.IsDownloading && !st.IsDownloadPending)
                {
                    if (_completedDownloads.Add(id)) newlyFinished.Add(id);
                }
                else if (st.IsDownloading && st.BytesTotal > 0)
                {
                    activeDown += st.BytesDownloaded;
                    activeTotal += st.BytesTotal;
                }
            }

            if (newlyFinished.Count > 0)
            {
                HasUnrefreshedDownloads = true;
                if (!_dialogClosed && _autoRefreshCheck.IsChecked == true && !_viewModel.IsLoading)
                {
                    try
                    {
                        _viewModel.UnmarkRemovedWorkshopIds(newlyFinished);
                        await _viewModel.CheckNewSubscriptionsAsync();
                        LibraryRefreshed = true;
                        HasUnrefreshedDownloads = false;
                        if (_dialogClosed)
                        {
                            _pollTimer.Stop();
                            return;
                        }
                        RefreshInstalledSet();
                        _onLibraryUpdated();
                        _onWallpaperSetsUpdated();
                    }
                    catch (Exception ex)
                    {
                        System.Diagnostics.Debug.WriteLine($"Share pack auto-refresh failed: {ex.Message}");
                    }
                }
            }

            if (_dialogClosed)
            {
                _pollTimer.Stop();
                return;
            }

            int doneCount = _completedDownloads.Count;
            int allCount = _trackedDownloads.Count;
            if (doneCount >= allCount)
            {
                _pollTimer.Stop();
                CloseButtonText = UiText.Get("关闭");
                ShowStatus(_autoRefreshCheck.IsChecked == true
                    ? UiText.Format($"全部 {allCount:N0} 项已由 Steam 下载完成，并已刷新入库。")
                    : UiText.Format($"全部 {allCount:N0} 项已由 Steam 下载完成。"));
            }
            else if (activeTotal > 0)
            {
                string dText = WallpaperDiskSize.FormatCompact((long)Math.Min(activeDown, long.MaxValue));
                string tText = WallpaperDiskSize.FormatCompact((long)Math.Min(activeTotal, long.MaxValue));
                ShowStatus(UiText.Format($"Steam 正在下载：已完成 {doneCount:N0} / {allCount:N0} 项（当前 {dText} / {tText}）"));
            }
            else
            {
                ShowStatus(UiText.Format($"Steam 正在队列下载：已完成 {doneCount:N0} / {allCount:N0} 项…"));
            }
        }
        catch (OperationCanceledException)
        {
            _pollTimer.Stop();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Share pack poll error: {ex.Message}");
        }
        finally
        {
            _polling = false;
        }
    }
}
