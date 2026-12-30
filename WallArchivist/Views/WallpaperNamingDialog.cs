using System.IO;
using System.Text.Json;
using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using WallArchivist.Classification;
using WallArchivist.Services;
using WallArchivist.ViewModels;

namespace WallArchivist.Views;

internal sealed record WallpaperNamingScope(string Name, IReadOnlyList<WallpaperInfo> Wallpapers, string? Hint = null)
{
    public override string ToString() => UiText.Format($"{Name}（{Wallpapers.Count:N0} 张）");
}

internal sealed partial class WallpaperNamingDialog : ContentDialog
{
    private sealed record TagChoice(FacetKind Kind)
    {
        public override string ToString() => MainPage.FacetName(Kind);
    }

    private sealed record SeparatorChoice(string Label, string? Value)
    {
        public override string ToString() => Label;
    }

    private sealed record PrefixStyleChoice(string Label, WallpaperPrefixFormat Format, string? Separator)
    {
        public override string ToString() => Label;
    }

    private sealed record ContextSlotChoice(WallpaperDisplayContext Context, string Label)
    {
        public override string ToString() => Label;
    }

    private static readonly TagChoice[] TagChoices =
    [
        new(FacetKind.Character), new(FacetKind.Work), new(FacetKind.Author), new(FacetKind.Type),
        new(FacetKind.Scenery), new(FacetKind.ObjectElement), new(FacetKind.Custom), new(FacetKind.WorkshopTag), new(FacetKind.Preference),
        new(FacetKind.TitleKeyword), new(FacetKind.ColorTone), new(FacetKind.Brightness),
        new(FacetKind.Complexity), new(FacetKind.StyleScale), new(FacetKind.Rating)
    ];

    internal static List<FacetKind> FilterSupportedKinds(IEnumerable<FacetKind> kinds) =>
        kinds.Where(k => ClassificationFolderPath.IsActiveFacetKind(k) && Array.Exists(TagChoices, choice => choice.Kind == k))
            .Distinct()
            .ToList();

    private static readonly SeparatorChoice[] Separators =
    [
        new(UiText.Get("中点（ · ）"), " · "), new(UiText.Get("短横线（ - ）"), " - "), new(UiText.Get("斜线（ / ）"), " / "),
        new(UiText.Get("竖线（ | ）"), " | "), new(UiText.Get("空格"), " "), new(UiText.Get("直接拼接"), ""), new(UiText.Get("自定义"), null)
    ];

    private static readonly PrefixStyleChoice[] PrefixStyles =
    [
        new(UiText.Get("中点（作品 · 角色 · 原名）"), WallpaperPrefixFormat.Separator, " · "),
        new(UiText.Get("方括号（【作品 · 角色】原名）"), WallpaperPrefixFormat.FullwidthBrackets, " · "),
        new(UiText.Get("半角括号（[作品 / 角色] 原名）"), WallpaperPrefixFormat.AsciiBrackets, " / "),
        new(UiText.Get("短横线（作品 - 角色 - 原名）"), WallpaperPrefixFormat.Separator, " - "),
        new(UiText.Get("斜线（作品 / 角色 / 原名）"), WallpaperPrefixFormat.Separator, " / "),
        new(UiText.Get("竖线（作品 | 角色 | 原名）"), WallpaperPrefixFormat.Separator, " | "),
        new(UiText.Get("空格（作品 角色 原名）"), WallpaperPrefixFormat.Separator, " "),
        new(UiText.Get("自定义连接符"), WallpaperPrefixFormat.Separator, null)
    ];

    private static readonly ContextSlotChoice[] ContextSlots =
    [
        new(WallpaperDisplayContext.RootSingle, UiText.Get("根层单张壁纸")),
        new(WallpaperDisplayContext.WorkSingle, UiText.Get("作品文件夹内单张")),
        new(WallpaperDisplayContext.InsideCharacterFolder, UiText.Get("角色文件夹内")),
        new(WallpaperDisplayContext.FlatView, UiText.Get("平铺视图"))
    ];

    private readonly MainViewModel _viewModel;
    private readonly IReadOnlyList<WallpaperNamingScope> _scopes;

    private readonly SelectorBar _sectionBar = new();
    private readonly SelectorBarItem _batchTabItem = new() { Text = UiText.Get("批量改名") };
    private readonly SelectorBarItem _prefixTabItem = new() { Text = UiText.Get("前缀管理") };
    private readonly Button _helpButton = new()
    {
        Content = new FontIcon { Glyph = "\uE897", FontSize = 14 },
        Width = 32,
        Height = 32,
        MinWidth = 32,
        Padding = new Thickness(0),
        CornerRadius = new CornerRadius(6),
        VerticalAlignment = VerticalAlignment.Center,
        VerticalContentAlignment = VerticalAlignment.Center
    };
    private readonly DialogGlassChrome _glassChrome = new();
    private Grid? _glassHostGrid;
    private ScrollViewer? _contentScroller;
    private Border? _prefixPreviewCard;
    private Border? _batchPreviewCard;
    private bool _themeSubscribed;
    private readonly TextBlock _tabScopeHint = Label("", 12);

    // Auto prefix settings controls (left: max 5 persistent items; extras inside Expander)
    private readonly Grid _prefixPanel = new() { ColumnSpacing = 16, RowSpacing = 12 };
    private readonly ComboBox _prefixMode = Picker(UiText.Get("自动前缀策略"));
    private readonly ComboBox _contextSlot = Picker(UiText.Get("编辑哪一层级的规则（4 层同时生效）"));
    private readonly StackPanel _prefixKindBox = new() { Spacing = 6 };
    private readonly TextBlock _prefixKindHeader = Label(UiText.Get("当前层级前缀标签组合"));
    private readonly StackPanel _prefixKindRows = new() { Spacing = 4 };
    private readonly DropDownButton _prefixAddKind = new() { Content = UiText.Get("添加前缀标签") };
    private readonly TextBlock _prefixSlotOverview = Label("", 12);
    private readonly ComboBox _prefixStyle = Picker(UiText.Get("前缀样式"));
    private readonly TextBox _prefixCustomSeparator = new()
    {
        Header = UiText.Get("自定义连接符"), PlaceholderText = UiText.Get("可以包含空格"), MaxLength = 16
    };
    private readonly CheckBox _prefixSkipTitle = new() { Content = UiText.Get("原标题已含同名标签时自动免加前缀") };
    private readonly CheckBox _prefixSkipAliases = new() { Content = UiText.Get("原标题含外文名或别名时也免加前缀") };
    private readonly CheckBox _prefixSkipFolder = new() { Content = UiText.Get("自动省去当前所在文件夹的同类标签") };
    private readonly CheckBox _prefixSkipUniform = new() { Content = UiText.Get("当前范围全部为同一角色或标签时免加该前缀") };
    private readonly CheckBox _prefixSkipTopic = new() { Content = UiText.Get("跳过泛题材占位作品（如动漫人物）") };
    private readonly Button _prefixResetDefault = new() { Content = UiText.Get("恢复推荐默认") };
    private readonly Expander _prefixMoreExpander;
    private readonly TextBlock _prefixPreviewHint = Label("", 12);
    private readonly StackPanel _prefixPreviewList = new() { Spacing = 8 };

    private readonly Dictionary<WallpaperDisplayContext, List<FacetKind>> _contextKinds;
    private List<FacetKind> _uniformKinds;
    private bool _initializingPrefixUi;

    // Batch physical rename controls (left: max 5 persistent items; extras inside Expander)
    private readonly Grid _batchPanel = new() { ColumnSpacing = 16, RowSpacing = 12 };
    private readonly ComboBox _scope = Picker(UiText.Get("应用范围"));
    private readonly ComboBox _mode = Picker(UiText.Get("命名方式"));
    private readonly ComboBox _separator = Picker(UiText.Get("连接符"));
    private readonly TextBox _customSeparator = new()
    {
        Header = UiText.Get("自定义连接符"), PlaceholderText = UiText.Get("可以包含空格"), MaxLength = 16
    };
    private readonly List<FacetKind> _kinds = [FacetKind.Character];
    private readonly StackPanel _tagOrderBox = new() { Spacing = 6 };
    private readonly StackPanel _tagRows = new() { Spacing = 4 };
    private readonly DropDownButton _addKind = new() { Content = UiText.Get("添加标签类别") };
    private readonly CheckBox _requireAll = new() { Content = UiText.Get("每个所选类别都要有标签"), IsChecked = true };
    private readonly CheckBox _batchSkipTitle = new() { Content = UiText.Get("原标题已含同名标签时自动免加"), IsChecked = true };
    private readonly CheckBox _overwrite = new() { Content = UiText.Get("覆盖已有自定义名称") };
    private readonly TextBlock _scopeHint = Label("", 12);
    private readonly Expander _batchMoreExpander;
    private readonly TextBlock _summary = Label("", 12);
    private readonly TextBlock _error = Label("", 12);
    private readonly StackPanel _samples = new() { Spacing = 8 };
    private WallpaperNamingPreview _preview = new([], 0, 0, 0);

    public WallpaperNamingDialog(MainViewModel viewModel, XamlRoot root, string title,
        IReadOnlyList<WallpaperNamingScope> scopes, bool startInBatchTab = false)
    {
        _viewModel = viewModel;
        _scopes = scopes;
        XamlRoot = root;
        Title = title;
        CloseButtonText = UiText.Get("取消");
        DefaultButton = ContentDialogButton.Primary;
        ToolTipService.SetToolTip(_addKind, UiText.Get("选择要加入显示名的标签类别，并调整类别顺序。"));
        ToolTipService.SetToolTip(_prefixMode, UiText.Get("选择自动前缀方式：按层级、全局统一或关闭。"));
        ToolTipService.SetToolTip(_contextSlot, UiText.Get("切换只改变正在编辑的层级，4 层规则同时保存并生效。"));
        ToolTipService.SetToolTip(_prefixAddKind, UiText.Get("为当前层级添加要显示的前缀标签。"));
        ToolTipService.SetToolTip(_prefixStyle, UiText.Get("选择前缀与原标题之间的符号或括号样式。"));
        ToolTipService.SetToolTip(_prefixCustomSeparator, UiText.Get("输入前缀和原标题之间的自定义连接符。"));
        ToolTipService.SetToolTip(_prefixSkipTitle, UiText.Get("原标题已包含同名标签时跳过，避免重复。"));
        ToolTipService.SetToolTip(_prefixSkipAliases, UiText.Get("原标题含外文名或别名时也自动跳过前缀。"));
        ToolTipService.SetToolTip(_prefixSkipFolder, UiText.Get("当前文件夹名已包含的标签不再重复加前缀。"));
        ToolTipService.SetToolTip(_prefixSkipUniform, UiText.Get("当前列表全为同一标签时省去重复前缀。"));
        ToolTipService.SetToolTip(_prefixSkipTopic, UiText.Get("跳过泛题材占位作品名，保持标题清爽。"));
        ToolTipService.SetToolTip(_prefixResetDefault, UiText.Get("将 4 层前缀规则恢复为推荐默认值。"));
        ToolTipService.SetToolTip(_scope, UiText.Get("选择本次批量改名要处理的壁纸范围。"));
        ToolTipService.SetToolTip(_mode, UiText.Get("加前缀、替换名称，或恢复 project.json 原名。"));
        ToolTipService.SetToolTip(_separator, UiText.Get("选择标签与原标题之间的连接符号。"));
        ToolTipService.SetToolTip(_customSeparator, UiText.Get("输入标签之间的自定义连接符。"));
        ToolTipService.SetToolTip(_requireAll, UiText.Get("勾选后仅修改同时具备全部所选标签的壁纸。"));
        ToolTipService.SetToolTip(_batchSkipTitle, UiText.Get("原标题已含同名标签时跳过该标签。"));
        ToolTipService.SetToolTip(_overwrite, UiText.Get("勾选后会覆盖你之前手动改过的自定义名称。"));
        ToolTipService.SetToolTip(_helpButton, UiText.Get("查看本页说明与示例"));
        AutomationProperties.SetName(_helpButton, UiText.Get("查看本页说明与示例"));
        if (Application.Current?.Resources.TryGetValue("GlassGhostButtonStyle", out var helpStyleObj) == true && helpStyleObj is Style helpStyle)
            _helpButton.Style = helpStyle;
        if (Application.Current?.Resources.TryGetValue("GlassCompactButtonStyle", out var compactStyleObj) == true && compactStyleObj is Style compactStyle)
            _prefixResetDefault.Style = compactStyle;
        _helpButton.Click += (_, _) => ShowTabHelpFlyout();

        double maxDialogWidth = Math.Clamp(root.Size.Width - 48, 360, 860);
        Resources["ContentDialogMaxWidth"] = maxDialogWidth;
        bool stacked = maxDialogWidth < 680;

        RefreshThemeTokens();
        _tabScopeHint.Foreground = _secondaryBrush;
        _tabScopeHint.IsTextSelectionEnabled = true;
        _tabScopeHint.LineHeight = 18;
        _prefixSlotOverview.Foreground = _secondaryBrush;
        _prefixSlotOverview.IsTextSelectionEnabled = true;
        _prefixSlotOverview.LineHeight = 18;
        Microsoft.UI.Xaml.Documents.Typography.SetNumeralAlignment(_prefixSlotOverview, FontNumeralAlignment.Tabular);
        _prefixPreviewHint.Foreground = _secondaryBrush;
        _prefixPreviewHint.IsTextSelectionEnabled = true;
        _prefixPreviewHint.LineHeight = 18;
        _scopeHint.Foreground = _secondaryBrush;
        _scopeHint.IsTextSelectionEnabled = true;
        _scopeHint.LineHeight = 18;
        Microsoft.UI.Xaml.Documents.Typography.SetNumeralAlignment(_scopeHint, FontNumeralAlignment.Tabular);
        _summary.Foreground = _secondaryBrush;
        _summary.IsTextSelectionEnabled = true;
        _summary.LineHeight = 18;
        Microsoft.UI.Xaml.Documents.Typography.SetNumeralAlignment(_summary, FontNumeralAlignment.Tabular);
        _error.Foreground = ThemeService.Brush("ErrorBrush");
        _error.IsTextSelectionEnabled = true;
        _error.LineHeight = 18;

        var current = WallpaperDisplayPrefixSettings.Normalize(_viewModel.DisplayPrefixSettings);
        _contextKinds = new()
        {
            [WallpaperDisplayContext.RootSingle] = FilterSupportedKinds(current.RootSingleKinds),
            [WallpaperDisplayContext.WorkSingle] = FilterSupportedKinds(current.WorkSingleKinds),
            [WallpaperDisplayContext.InsideCharacterFolder] = FilterSupportedKinds(current.InsideCharacterFolderKinds),
            [WallpaperDisplayContext.FlatView] = FilterSupportedKinds(current.FlatViewKinds)
        };
        _uniformKinds = FilterSupportedKinds(current.UniformKinds);

        _sectionBar.Items.Add(_batchTabItem);
        _sectionBar.Items.Add(_prefixTabItem);
        _sectionBar.SelectedItem = startInBatchTab ? _batchTabItem : _prefixTabItem;

        _prefixMoreExpander = CreateMoreExpander();
        _batchMoreExpander = CreateMoreExpander();

        BuildPrefixPanel(current, stacked);
        BuildBatchPanel(scopes, stacked);

        AutomationProperties.SetLiveSetting(_summary, AutomationLiveSetting.Polite);
        AutomationProperties.SetLiveSetting(_error, AutomationLiveSetting.Assertive);
        _error.Visibility = Visibility.Collapsed;

        var bodyGrid = new Grid { RowSpacing = 10 };
        bodyGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        bodyGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        bodyGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        bodyGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var headerRow = new Grid { ColumnSpacing = 8 };
        headerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        headerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(_helpButton, 1);
        headerRow.Children.Add(_sectionBar);
        headerRow.Children.Add(_helpButton);
        bodyGrid.Children.Add(headerRow);

        Grid.SetRow(_tabScopeHint, 1);
        bodyGrid.Children.Add(_tabScopeHint);

        var scrollHost = new StackPanel { Spacing = 0 };
        scrollHost.Children.Add(_batchPanel);
        scrollHost.Children.Add(_prefixPanel);
        var scroller = new ScrollViewer
        {
            MaxHeight = Math.Clamp(root.Size.Height - 210, 180, 540),
            Padding = new Thickness(0, 0, 8, 0),
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = scrollHost
        };
        _contentScroller = scroller;
        Grid.SetRow(scroller, 2);
        bodyGrid.Children.Add(scroller);

        Grid.SetRow(_error, 3);
        bodyGrid.Children.Add(_error);
        _glassHostGrid = _glassChrome.WrapDialogContent(
            this,
            bodyGrid,
            shadowTargets: [_tabScopeHint, _error],
            scrollViewer: _contentScroller,
            scrolledTargets: [_prefixPreviewHint, _summary]);
        Content = _glassHostGrid;

        _sectionBar.SelectionChanged += (_, _) => RefreshActiveSection();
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
            if (_themeSubscribed)
            {
                _themeSubscribed = false;
                ThemeService.Active.ThemeChanged -= OnThemeChanged;
            }
            _glassChrome.Clear();
            DisposePreviewResources();
        };
        PrimaryButtonClick += (_, args) =>
        {
            try
            {
                if (IsPrefixTab)
                {
                    _viewModel.SaveDisplayPrefixSettings(BuildCurrentPrefixSettings());
                    SavedPrefixSettings = true;
                }
                else
                {
                    SaveLastBatchRule();
                    _viewModel.SaveWallpaperNames(_preview.Changes);
                    SavedCount = _preview.Changes.Count;
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException
                or InvalidOperationException or InvalidDataException or JsonException)
            {
                args.Cancel = true;
                _error.Text = UiText.Format($"保存失败。{error.Message}");
                _error.Visibility = Visibility.Visible;
            }
        };

        RefreshTagRows();
        RefreshPrefixKindRows();
        RefreshActiveSection();
    }

    public int SavedCount { get; private set; }
    public bool SavedPrefixSettings { get; private set; }
    private bool IsPrefixTab => ReferenceEquals(_sectionBar.SelectedItem, _prefixTabItem);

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
        RefreshThemeTokens();
        ApplyNamingPresetBarTheme();
        _error.Foreground = ThemeService.Brush("ErrorBrush");
        if (_prefixPreviewCard is not null)
            _prefixPreviewCard.BorderBrush = _cardBorderBrush ?? _borderBrush;
        if (_batchPreviewCard is not null)
            _batchPreviewCard.BorderBrush = _cardBorderBrush ?? _borderBrush;
        _glassChrome.ApplyToContentDialog(
            this,
            _glassHostGrid,
            shadowTargets: [_tabScopeHint, _error],
            scrollViewer: _contentScroller,
            scrolledTargets: [_prefixPreviewHint, _summary]);
    }

    private static Expander CreateMoreExpander() => new()
    {
        Header = UiText.Get("更多选项"),
        HorizontalAlignment = HorizontalAlignment.Stretch,
        HorizontalContentAlignment = HorizontalAlignment.Stretch,
        IsExpanded = false
    };

    private static void ConfigureSplitColumns(Grid grid, bool stacked)
    {
        if (stacked)
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        }
        else
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = 260 });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.15, GridUnitType.Star), MinWidth = 280 });
        }
    }

    private static void PlaceSplitChildren(Grid grid, FrameworkElement left, FrameworkElement right, bool stacked)
    {
        grid.Children.Add(left);
        grid.Children.Add(right);
        if (stacked) Grid.SetRow(right, 1);
        else Grid.SetColumn(right, 1);
    }

    private void BuildPrefixPanel(WallpaperDisplayPrefixSettings current, bool stacked)
    {
        _initializingPrefixUi = true;
        try
        {
            _prefixMode.ItemsSource = new[]
            {
                UiText.Get("智能按层级（推荐）"),
                UiText.Get("全局统一前缀"),
                UiText.Get("关闭自动前缀")
            };
            _prefixMode.SelectedIndex = (int)current.Mode;
            _contextSlot.ItemsSource = ContextSlots;
            _contextSlot.SelectedIndex = 0;
            _prefixStyle.ItemsSource = PrefixStyles;
            int styleIndex = Array.FindIndex(PrefixStyles, style =>
                style.Format == current.Format && style.Separator == current.Separator);
            _prefixStyle.SelectedIndex = styleIndex >= 0 ? styleIndex : PrefixStyles.Length - 1;
            _prefixCustomSeparator.Text = current.Separator;
            _prefixSkipTitle.IsChecked = current.SkipTitleMatches;
            _prefixSkipAliases.IsChecked = current.SkipAliasMatches;
            _prefixSkipFolder.IsChecked = current.SkipCurrentFolderFacets;
            _prefixSkipUniform.IsChecked = current.SkipUniformScopeTags;
            _prefixSkipTopic.IsChecked = current.SkipTopicWorks;
        }
        finally { _initializingPrefixUi = false; }

        _prefixKindBox.Children.Add(_prefixKindHeader);
        _prefixKindBox.Children.Add(_prefixKindRows);
        _prefixKindBox.Children.Add(_prefixAddKind);

        var moreContent = new StackPanel { Spacing = 10 };
        moreContent.Children.Add(_prefixCustomSeparator);
        moreContent.Children.Add(_prefixSkipTitle);
        moreContent.Children.Add(_prefixSkipAliases);
        moreContent.Children.Add(_prefixSkipFolder);
        moreContent.Children.Add(_prefixSkipUniform);
        moreContent.Children.Add(_prefixSkipTopic);
        moreContent.Children.Add(_prefixResetDefault);
        _prefixMoreExpander.Content = moreContent;

        // Keep the 4-slot overview always visible directly below the slot switcher so users
        // immediately see all 4 layers are saved and active simultaneously.
        var left = new StackPanel { Spacing = 10 };
        left.Children.Add(_prefixMode);
        left.Children.Add(_contextSlot);
        left.Children.Add(_prefixSlotOverview);
        left.Children.Add(_prefixKindBox);
        left.Children.Add(_prefixStyle);
        left.Children.Add(_prefixMoreExpander);

        _prefixPreviewCard = BuildPreviewCard(Label(UiText.Get("当前预览"), 13), _prefixPreviewHint, _prefixPreviewList);
        ConfigureSplitColumns(_prefixPanel, stacked);
        PlaceSplitChildren(_prefixPanel, left, _prefixPreviewCard, stacked);

        _prefixMode.SelectionChanged += (_, _) =>
        {
            if (_initializingPrefixUi) return;
            RefreshPrefixKindRows();
            RefreshPrefixPreview();
        };
        _contextSlot.SelectionChanged += (_, _) =>
        {
            if (_initializingPrefixUi) return;
            RefreshPrefixKindRows();
            RefreshPrefixPreview();
        };
        _prefixStyle.SelectionChanged += (_, _) =>
        {
            if (_initializingPrefixUi) return;
            if ((_prefixStyle.SelectedItem as PrefixStyleChoice)?.Separator is null)
                _prefixMoreExpander.IsExpanded = true;
            RefreshPrefixPreview();
        };
        _prefixCustomSeparator.TextChanged += (_, _) =>
        {
            if (!_initializingPrefixUi) RefreshPrefixPreview();
        };
        foreach (var check in new[] { _prefixSkipTitle, _prefixSkipAliases, _prefixSkipFolder, _prefixSkipUniform, _prefixSkipTopic })
        {
            check.Checked += (_, _) => { if (!_initializingPrefixUi) RefreshPrefixPreview(); };
            check.Unchecked += (_, _) => { if (!_initializingPrefixUi) RefreshPrefixPreview(); };
        }
        _prefixResetDefault.Click += (_, _) => ResetPrefixDefaults();
    }

    private void ResetPrefixDefaults()
    {
        var defaults = WallpaperDisplayPrefixSettings.Default;
        _initializingPrefixUi = true;
        try
        {
            _contextKinds[WallpaperDisplayContext.RootSingle] = [.. defaults.RootSingleKinds];
            _contextKinds[WallpaperDisplayContext.WorkSingle] = [.. defaults.WorkSingleKinds];
            _contextKinds[WallpaperDisplayContext.InsideCharacterFolder] = [.. defaults.InsideCharacterFolderKinds];
            _contextKinds[WallpaperDisplayContext.FlatView] = [.. defaults.FlatViewKinds];
            _uniformKinds = [.. defaults.UniformKinds];
            _prefixMode.SelectedIndex = (int)defaults.Mode;
            _prefixStyle.SelectedIndex = 0;
            _prefixCustomSeparator.Text = defaults.Separator;
            _prefixSkipTitle.IsChecked = defaults.SkipTitleMatches;
            _prefixSkipAliases.IsChecked = defaults.SkipAliasMatches;
            _prefixSkipFolder.IsChecked = defaults.SkipCurrentFolderFacets;
            _prefixSkipUniform.IsChecked = defaults.SkipUniformScopeTags;
            _prefixSkipTopic.IsChecked = defaults.SkipTopicWorks;
        }
        finally { _initializingPrefixUi = false; }
        RefreshPrefixKindRows();
        RefreshPrefixPreview();
    }

    private List<FacetKind> ActivePrefixKindList()
    {
        var mode = (WallpaperDisplayPrefixMode)Math.Max(0, _prefixMode.SelectedIndex);
        if (mode == WallpaperDisplayPrefixMode.Uniform) return _uniformKinds;
        var slot = _contextSlot.SelectedItem is ContextSlotChoice choice
            ? choice.Context : WallpaperDisplayContext.RootSingle;
        return _contextKinds[slot];
    }

    private void RefreshPrefixKindRows()
    {
        var list = ActivePrefixKindList();
        _prefixKindRows.Children.Clear();
        if (list.Count == 0)
        {
            _prefixKindRows.Children.Add(new TextBlock
            {
                Text = UiText.Get("当前不添加任何前缀（显示干净原名）"),
                FontSize = 12,
                LineHeight = 18,
                Foreground = _secondaryBrush,
                TextWrapping = TextWrapping.Wrap
            });
        }
        BuildKindRows(list, _prefixKindRows, _prefixAddKind, prefix: true);
    }

    private WallpaperDisplayPrefixSettings BuildCurrentPrefixSettings()
    {
        var mode = (WallpaperDisplayPrefixMode)Math.Max(0, _prefixMode.SelectedIndex);
        var style = _prefixStyle.SelectedItem as PrefixStyleChoice ?? PrefixStyles[0];
        return WallpaperDisplayPrefixSettings.Normalize(new WallpaperDisplayPrefixSettings
        {
            Mode = mode,
            RootSingleKinds = [.. _contextKinds[WallpaperDisplayContext.RootSingle]],
            WorkSingleKinds = [.. _contextKinds[WallpaperDisplayContext.WorkSingle]],
            InsideCharacterFolderKinds = [.. _contextKinds[WallpaperDisplayContext.InsideCharacterFolder]],
            FlatViewKinds = [.. _contextKinds[WallpaperDisplayContext.FlatView]],
            UniformKinds = [.. _uniformKinds],
            Format = style.Format,
            Separator = style.Separator ?? _prefixCustomSeparator.Text,
            SkipTitleMatches = _prefixSkipTitle.IsChecked == true,
            SkipAliasMatches = _prefixSkipAliases.IsChecked == true,
            SkipCurrentFolderFacets = _prefixSkipFolder.IsChecked == true,
            SkipUniformScopeTags = _prefixSkipUniform.IsChecked == true,
            SkipTopicWorks = _prefixSkipTopic.IsChecked == true,
            RespectCustomDisplayName = true
        });
    }

    private void RefreshPrefixPreview()
    {
        var settings = BuildCurrentPrefixSettings();
        bool isOff = settings.Mode == WallpaperDisplayPrefixMode.Off;
        bool isSmart = settings.Mode == WallpaperDisplayPrefixMode.SmartByContext;
        var style = _prefixStyle.SelectedItem as PrefixStyleChoice ?? PrefixStyles[0];

        _contextSlot.Visibility = isSmart ? Visibility.Visible : Visibility.Collapsed;
        _prefixSlotOverview.Visibility = isSmart ? Visibility.Visible : Visibility.Collapsed;
        _prefixKindBox.Visibility = isOff ? Visibility.Collapsed : Visibility.Visible;
        _prefixStyle.Visibility = isOff ? Visibility.Collapsed : Visibility.Visible;
        _prefixCustomSeparator.Visibility = !isOff && style.Separator is null ? Visibility.Visible : Visibility.Collapsed;
        _prefixSkipTitle.Visibility = isOff ? Visibility.Collapsed : Visibility.Visible;
        _prefixSkipAliases.Visibility = !isOff && settings.SkipTitleMatches ? Visibility.Visible : Visibility.Collapsed;
        _prefixSkipFolder.Visibility = isOff ? Visibility.Collapsed : Visibility.Visible;
        _prefixSkipUniform.Visibility = isOff ? Visibility.Collapsed : Visibility.Visible;
        _prefixSkipTopic.Visibility = isOff ? Visibility.Collapsed : Visibility.Visible;

        _prefixKindHeader.Text = isSmart
            ? UiText.Get("当前层级前缀标签组合（清空即不加前缀）")
            : UiText.Get("全局统一前缀标签组合");

        if (isSmart)
        {
            static string Describe(IReadOnlyList<FacetKind> kinds) =>
                kinds.Count == 0 ? UiText.Get("无前缀") : string.Join(" + ", kinds.Select(MainPage.FacetName));
            string sep = UiText.IsEnglish ? " | " : " ｜ ";
            string colon = UiText.IsEnglish ? ": " : "：";
            _prefixSlotOverview.Text = string.Join(sep,
                $"{UiText.Get("根层单张壁纸")}{colon}{Describe(settings.RootSingleKinds)}",
                $"{UiText.Get("作品文件夹内单张")}{colon}{Describe(settings.WorkSingleKinds)}",
                $"{UiText.Get("角色文件夹内")}{colon}{Describe(settings.InsideCharacterFolderKinds)}",
                $"{UiText.Get("平铺视图")}{colon}{Describe(settings.FlatViewKinds)}");
        }

        var slotChoice = _contextSlot.SelectedItem as ContextSlotChoice ?? ContextSlots[0];
        var previewContext = isSmart ? slotChoice.Context : WallpaperDisplayContext.FlatView;
        _prefixPreviewHint.Text = isSmart ? slotChoice.Label : UiText.Get("全局统一前缀");

        var scopeWallpapers = _scopes.Count > 0 ? _scopes[0].Wallpapers : [];
        var rows = new List<(string? PreviewPath, string Before, string After)>();
        int totalCount = 0;

        if (scopeWallpapers.Count > 0)
        {
            var changed = new List<(string? PreviewPath, string Before, string After)>();
            var unchanged = new List<(string? PreviewPath, string Before, string After)>();
            foreach (var wp in scopeWallpapers)
            {
                var tags = _viewModel.ClassificationTags(wp);
                string before = wp.Title ?? wp.DisplayName;
                string after = settings.FormatDisplayTitle(wp, tags, previewContext, []);
                if (!string.Equals(before, after, StringComparison.Ordinal))
                    changed.Add((wp.PreviewPath, before, after));
                else if (unchanged.Count < PreviewLimit)
                    unchanged.Add((wp.PreviewPath, before, after));
            }
            if (changed.Count > 0)
            {
                totalCount = changed.Count;
                rows.AddRange(changed.Take(PreviewLimit));
            }
            else
            {
                totalCount = scopeWallpapers.Count;
                rows.AddRange(unchanged.Take(PreviewLimit));
            }
        }
        else
        {
            bool enSample = UiText.IsEnglish;
            var sampleTags = enSample
                ? new ClassificationTag[]
                {
                    new(new(FacetKind.Work, "echocalypse"), "Echocalypse", "", ["echocalypse", "绯色回响"]),
                    new(new(FacetKind.Character, "echocalypse/nightingale"), "Echocalypse › Nightingale", "", ["nightingale", "夜莺"], NameInWork: "Nightingale")
                }
                : new ClassificationTag[]
                {
                    new(new(FacetKind.Work, "echocalypse"), "绯色回响", "", ["绯色回响", "echocalypse"]),
                    new(new(FacetKind.Character, "echocalypse/nightingale"), "绯色回响 › 夜莺", "", ["夜莺", "nightingale"], NameInWork: "夜莺")
                };
            var cleanSample = new WallpaperInfo { Title = enSample ? "Covenant Overture" : "圣约奏章" };
            var dupSample = new WallpaperInfo { Title = enSample ? "Nightingale_Covenant Overture" : "夜莺_圣约奏章" };
            var workFilter = new FacetKey[] { new(FacetKind.Work, "echocalypse") };
            rows.Add((null, cleanSample.Title, settings.FormatDisplayTitle(cleanSample, sampleTags, WallpaperDisplayContext.RootSingle, [])));
            rows.Add((null, cleanSample.Title, settings.FormatDisplayTitle(cleanSample, sampleTags, WallpaperDisplayContext.WorkSingle, workFilter)));
            rows.Add((null, dupSample.Title, settings.FormatDisplayTitle(dupSample, sampleTags, WallpaperDisplayContext.WorkSingle, workFilter)));
            totalCount = rows.Count;
        }

        RenderPreviewRows(_prefixPreviewList, rows, totalCount);

        if (IsPrefixTab)
        {
            PrimaryButtonText = UiText.Get("保存前缀规则");
            IsPrimaryButtonEnabled = true;
            _error.Visibility = Visibility.Collapsed;
        }
    }

    private void BuildBatchPanel(IReadOnlyList<WallpaperNamingScope> scopes, bool stacked)
    {
        _scope.ItemsSource = scopes;
        _scope.SelectedIndex = 0;
        _mode.ItemsSource = new[] { UiText.Get("标签加在原名之前"), UiText.Get("用标签替换名称"), UiText.Get("恢复原名") };
        _mode.SelectedIndex = 0;
        _separator.ItemsSource = Separators;
        _separator.SelectedIndex = 0;

        _tagOrderBox.Children.Add(Label(UiText.Get("标签顺序"), 13));
        _tagOrderBox.Children.Add(_tagRows);
        _tagOrderBox.Children.Add(_addKind);

        var moreContent = new StackPanel { Spacing = 10 };
        moreContent.Children.Add(_scopeHint);
        moreContent.Children.Add(_customSeparator);
        moreContent.Children.Add(_requireAll);
        moreContent.Children.Add(_batchSkipTitle);
        moreContent.Children.Add(_overwrite);
        _batchMoreExpander.Content = moreContent;

        // Compact PresetBar above the 5 persistent controls in the left column.
        var left = new StackPanel { Spacing = 12 };
        left.Children.Add(InitializeNamingPresetBar());
        if (scopes.Count > 1) left.Children.Add(_scope);
        else
        {
            var singleScopeLabel = Label(scopes[0].ToString(), 13);
            singleScopeLabel.IsTextSelectionEnabled = true;
            Microsoft.UI.Xaml.Documents.Typography.SetNumeralAlignment(singleScopeLabel, FontNumeralAlignment.Tabular);
            left.Children.Add(singleScopeLabel);
        }
        left.Children.Add(_mode);
        left.Children.Add(_tagOrderBox);
        left.Children.Add(_separator);
        left.Children.Add(_batchMoreExpander);

        _batchPreviewCard = BuildPreviewCard(Label(UiText.Get("改名预览"), 13), _summary, _samples);
        ConfigureSplitColumns(_batchPanel, stacked);
        PlaceSplitChildren(_batchPanel, left, _batchPreviewCard, stacked);

        _scope.SelectionChanged += (_, _) => RefreshBatchPreview();
        _mode.SelectionChanged += (_, _) => RefreshBatchPreview();
        _separator.SelectionChanged += (_, _) =>
        {
            if ((_separator.SelectedItem as SeparatorChoice)?.Value is null)
                _batchMoreExpander.IsExpanded = true;
            RefreshBatchPreview();
        };
        _customSeparator.TextChanged += (_, _) => RefreshBatchPreview();
        _requireAll.Checked += (_, _) => RefreshBatchPreview();
        _requireAll.Unchecked += (_, _) => RefreshBatchPreview();
        _batchSkipTitle.Checked += (_, _) => RefreshBatchPreview();
        _batchSkipTitle.Unchecked += (_, _) => RefreshBatchPreview();
        _overwrite.Checked += (_, _) => RefreshBatchPreview();
        _overwrite.Unchecked += (_, _) => RefreshBatchPreview();
    }

    private void RefreshActiveSection()
    {
        _prefixPanel.Visibility = IsPrefixTab ? Visibility.Visible : Visibility.Collapsed;
        _batchPanel.Visibility = IsPrefixTab ? Visibility.Collapsed : Visibility.Visible;
        _tabScopeHint.Text = IsPrefixTab
            ? UiText.Get("仅改变画廊显示名称，不改 project.json 原文件。")
            : UiText.Get("直接修改本地壁纸 project.json 中的标题，可用「恢复原名」还原。");
        _error.Visibility = Visibility.Collapsed;
        if (IsPrefixTab) RefreshPrefixPreview();
        else RefreshBatchPreview();
    }

    private void ShowTabHelpFlyout()
    {
        var flyout = UiFlyouts.Decorate(new Flyout { Placement = FlyoutPlacementMode.BottomEdgeAlignedRight });
        var panel = new StackPanel { Width = 340, Spacing = 8, Padding = new Thickness(4) };
        if (IsPrefixTab)
        {
            panel.Children.Add(new TextBlock { Text = UiText.Get("前缀管理说明"), FontSize = 14, FontWeight = FontWeights.SemiBold });
            panel.Children.Add(new TextBlock { Text = UiText.Get("切换层级下拉框只是在编辑对应的那一层，4 层规则会同时保存并各自生效。"), FontSize = 13, LineHeight = 19, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true });
            panel.Children.Add(new TextBlock { Text = UiText.Get("• 根层单张壁纸：绯色回响 · 夜莺 · 圣约奏章\n• 作品文件夹内单张：夜莺 · 圣约奏章\n• 角色文件夹内：圣约奏章\n• 平铺视图：夜莺 · 圣约奏章"), FontSize = 12, LineHeight = 18, TextWrapping = TextWrapping.Wrap, Foreground = _secondaryBrush, IsTextSelectionEnabled = true });
            panel.Children.Add(new TextBlock { Text = UiText.Get("前缀只影响画廊显示名，不修改本地 project.json 文件。"), FontSize = 12, LineHeight = 18, TextWrapping = TextWrapping.Wrap, Foreground = _secondaryBrush, IsTextSelectionEnabled = true });
        }
        else
        {
            panel.Children.Add(new TextBlock { Text = UiText.Get("批量改名说明"), FontSize = 14, FontWeight = FontWeights.SemiBold });
            panel.Children.Add(new TextBlock { Text = UiText.Get("直接把组合后的标题写入本地壁纸的 project.json 文件，Wallpaper Engine 内也会同步看到新标题。"), FontSize = 13, LineHeight = 19, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true });
            panel.Children.Add(new TextBlock { Text = UiText.Get("随时可将「命名方式」切为「恢复原名」还原改动；若只想在画廊里动态显示标签，建议使用「前缀管理」。"), FontSize = 12, LineHeight = 18, TextWrapping = TextWrapping.Wrap, Foreground = _secondaryBrush, IsTextSelectionEnabled = true });
        }
        flyout.Content = panel;
        flyout.ShowAt(_helpButton);
    }

    private void RefreshTagRows()
    {
        _tagRows.Children.Clear();
        BuildKindRows(_kinds, _tagRows, _addKind, prefix: false);
    }

    private void BuildKindRows(List<FacetKind> kinds, StackPanel rows, DropDownButton addKind, bool prefix)
    {
        void Refresh(int focusIndex)
        {
            if (prefix)
            {
                RefreshPrefixKindRows();
                RefreshPrefixPreview();
            }
            else
            {
                UpdateTagSelection(focusIndex);
            }
        }

        for (int i = 0; i < kinds.Count; i++)
        {
            int index = i;
            var kind = kinds[index];
            var available = TagChoices.Where(choice => choice.Kind == kind || !kinds.Contains(choice.Kind)).ToArray();
            var selectedChoice = available.FirstOrDefault(choice => choice.Kind == kind) ?? available.FirstOrDefault();
            if (selectedChoice is null) continue;
            var picker = Picker(null);
            picker.ItemsSource = available;
            picker.SelectedItem = selectedChoice;
            AutomationProperties.SetName(picker, prefix
                ? UiText.Format($"第 {index + 1} 个前缀标签")
                : UiText.Format($"第 {index + 1} 个标签类别"));
            picker.SelectionChanged += (_, _) =>
            {
                if (picker.SelectedItem is not TagChoice selected || kinds[index] == selected.Kind) return;
                kinds[index] = selected.Kind;
                Refresh(index);
            };

            var row = new Grid { ColumnSpacing = 4 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.Children.Add(picker);
            if (prefix || kinds.Count > 1)
            {
                var up = TagButton(Symbol.Up, UiText.Format($"上移{MainPage.FacetName(kind)}"));
                up.IsEnabled = index > 0;
                up.Click += (_, _) =>
                {
                    (kinds[index - 1], kinds[index]) = (kinds[index], kinds[index - 1]);
                    Refresh(index - 1);
                };
                var remove = TagButton(Symbol.Remove, UiText.Format($"移除{MainPage.FacetName(kind)}"));
                remove.Click += (_, _) =>
                {
                    kinds.RemoveAt(index);
                    Refresh(Math.Min(index, kinds.Count - 1));
                };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                Grid.SetColumn(up, 1);
                Grid.SetColumn(remove, 2);
                row.Children.Add(up);
                row.Children.Add(remove);
            }
            rows.Children.Add(row);
        }

        var menu = UiFlyouts.CreateMenu();
        foreach (var choice in TagChoices.Where(choice => !kinds.Contains(choice.Kind)))
        {
            var add = new MenuFlyoutItem { Text = choice.ToString() };
            add.Click += (_, _) =>
            {
                kinds.Add(choice.Kind);
                Refresh(kinds.Count - 1);
            };
            menu.Items.Add(add);
        }
        addKind.Flyout = menu;
        addKind.Visibility = menu.Items.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void UpdateTagSelection(int focusIndex)
    {
        RefreshTagRows();
        RefreshBatchPreview();
        if (_tagRows.Children[focusIndex] is Grid row && row.Children[0] is ComboBox picker)
            picker.Focus(FocusState.Programmatic);
    }

    private void RefreshBatchPreview()
    {
        if (_initializingBatchUi) return;
        if (_scope.SelectedItem is not WallpaperNamingScope scope) return;
        var mode = (WallpaperNamingMode)_mode.SelectedIndex;
        bool restore = mode == WallpaperNamingMode.Restore;
        var separator = (SeparatorChoice)_separator.SelectedItem;
        _tagOrderBox.Visibility = restore ? Visibility.Collapsed : Visibility.Visible;
        _separator.Visibility = restore ? Visibility.Collapsed : Visibility.Visible;
        _customSeparator.Visibility = !restore && separator.Value is null ? Visibility.Visible : Visibility.Collapsed;
        _requireAll.Visibility = !restore && _kinds.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        _batchSkipTitle.Visibility = mode == WallpaperNamingMode.Prefix ? Visibility.Visible : Visibility.Collapsed;
        _scopeHint.Text = scope.Hint ?? "";
        _scopeHint.Visibility = scope.Hint is null ? Visibility.Collapsed : Visibility.Visible;
        _error.Visibility = Visibility.Collapsed;

        var rule = new WallpaperNamingRule(mode, _kinds, separator.Value ?? _customSeparator.Text,
            _requireAll.IsChecked == true, _overwrite.IsChecked == true,
            SkipTitleMatches: _batchSkipTitle.IsChecked == true);
        _preview = rule.Preview(scope.Wallpapers, _viewModel.ClassificationTags);
        int count = _preview.Changes.Count;
        if (!IsPrefixTab)
        {
            PrimaryButtonText = count == 0 ? UiText.Get("应用") : UiText.Format($"应用 {count:N0} 张");
            IsPrimaryButtonEnabled = count > 0;
        }

        var summary = new List<string> { count == 0 ? UiText.Get("没有需要改名的壁纸") : UiText.Format($"将改名 {count:N0} 张") };
        if (_preview.Preserved > 0) summary.Add(UiText.Format($"保留已有名称 {_preview.Preserved:N0} 张"));
        if (_preview.MissingTags > 0) summary.Add(UiText.Format($"缺少标签 {_preview.MissingTags:N0} 张"));
        if (_preview.Unchanged > 0) summary.Add(UiText.Format($"无需改名 {_preview.Unchanged:N0} 张"));
        _summary.Text = string.Join(" · ", summary);

        var pathMap = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var wp in scope.Wallpapers)
        {
            if (wp.ProjectJsonPath is { Length: > 0 } p)
                pathMap.TryAdd(p, wp.PreviewPath);
        }

        var rows = new List<(string? PreviewPath, string Before, string After)>(Math.Min(PreviewLimit, count));
        foreach (var change in _preview.Changes.Take(PreviewLimit))
        {
            pathMap.TryGetValue(change.Path, out string? previewPath);
            rows.Add((previewPath, change.Before, change.After));
        }
        RenderPreviewRows(_samples, rows, count);
        RefreshNamingPresetBar();
    }

    private static ComboBox Picker(string? header) => new()
    {
        Header = header, MinWidth = 0, HorizontalAlignment = HorizontalAlignment.Stretch
    };

    private static TextBlock Label(string text, double size = 14) => new()
    {
        Text = text,
        FontSize = size,
        LineHeight = size <= 12 ? 18 : size <= 13 ? 19 : 20,
        TextWrapping = TextWrapping.Wrap
    };

    private static Button TagButton(Symbol symbol, string label)
    {
        var button = new Button
        {
            Content = new SymbolIcon(symbol),
            Width = 32,
            Height = 32,
            MinWidth = 32,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(6)
        };
        if (Application.Current?.Resources.TryGetValue("GlassGhostButtonStyle", out var styleObj) == true && styleObj is Style style)
            button.Style = style;
        AutomationProperties.SetName(button, label);
        ToolTipService.SetToolTip(button, label);
        return button;
    }
}
