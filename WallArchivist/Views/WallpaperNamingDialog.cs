using System.IO;
using System.Text.Json;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using WallArchivist.Classification;
using WallArchivist.Services;
using WallArchivist.ViewModels;

namespace WallArchivist.Views;

internal sealed record WallpaperNamingScope(string Name, IReadOnlyList<WallpaperInfo> Wallpapers, string? Hint = null)
{
    public override string ToString() => UiText.Format($"{Name}（{Wallpapers.Count:N0} 张）");
}

internal sealed class WallpaperNamingDialog : ContentDialog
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
        new(FacetKind.Scenery), new(FacetKind.Custom), new(FacetKind.WorkshopTag), new(FacetKind.Preference),
        new(FacetKind.TitleKeyword), new(FacetKind.ColorTone), new(FacetKind.Brightness),
        new(FacetKind.Complexity), new(FacetKind.Mood), new(FacetKind.StyleScale)
    ];

    internal static List<FacetKind> FilterSupportedKinds(IEnumerable<FacetKind> kinds) =>
        kinds.Where(k => Enum.IsDefined(k) && Array.Exists(TagChoices, choice => choice.Kind == k))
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
        new(WallpaperDisplayContext.RootSingle, UiText.Get("根层单张壁纸（作品层）")),
        new(WallpaperDisplayContext.WorkSingle, UiText.Get("作品文件夹内单张（角色层）")),
        new(WallpaperDisplayContext.InsideCharacterFolder, UiText.Get("角色文件夹内")),
        new(WallpaperDisplayContext.FlatView, UiText.Get("全部壁纸 / 平铺视图"))
    ];
    private const int PreviewLimit = 5;

    private readonly MainViewModel _viewModel;
    private readonly IReadOnlyList<WallpaperNamingScope> _scopes;
    private readonly ComboBox _section = Picker(UiText.Get("功能切换"));

    // Auto prefix settings controls
    private readonly StackPanel _prefixPanel = new() { Spacing = 12 };
    private readonly ComboBox _prefixMode = Picker(UiText.Get("自动前缀策略"));
    private readonly ComboBox _contextSlot = Picker(UiText.Get("配置层级"));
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
    private readonly StackPanel _prefixPreviewList = new() { Spacing = 6 };

    private readonly Dictionary<WallpaperDisplayContext, List<FacetKind>> _contextKinds;
    private List<FacetKind> _uniformKinds;
    private bool _initializingPrefixUi;

    // Batch physical rename controls
    private readonly StackPanel _batchPanel = new() { Spacing = 16 };
    private readonly ComboBox _scope = Picker(UiText.Get("应用范围"));
    private readonly ComboBox _mode = Picker(UiText.Get("命名方式"));
    private readonly ComboBox _separator = Picker(UiText.Get("连接符"));
    private readonly TextBox _customSeparator = new()
    {
        Header = UiText.Get("自定义连接符"), PlaceholderText = UiText.Get("可以包含空格"), MaxLength = 16
    };
    private readonly List<FacetKind> _kinds = [FacetKind.Character];
    private readonly StackPanel _tagSettings = new() { Spacing = 8 };
    private readonly StackPanel _tagRows = new() { Spacing = 4 };
    private readonly DropDownButton _addKind = new() { Content = UiText.Get("添加标签类别") };
    private readonly CheckBox _requireAll = new() { Content = UiText.Get("每个所选类别都要有标签"), IsChecked = true };
    private readonly CheckBox _batchSkipTitle = new() { Content = UiText.Get("原标题已含同名标签时自动免加"), IsChecked = true };
    private readonly CheckBox _overwrite = new() { Content = UiText.Get("覆盖已有自定义名称") };
    private readonly TextBlock _scopeHint = Label("", 12);
    private readonly TextBlock _summary = Label("");
    private readonly TextBlock _error = Label("");
    private readonly StackPanel _samples = new() { Spacing = 8 };
    private readonly TextBlock _sampleCount = Label("", 12);
    private WallpaperNamingPreview _preview = new([], 0, 0, 0);

    public WallpaperNamingDialog(MainViewModel viewModel, XamlRoot root, string title,
        IReadOnlyList<WallpaperNamingScope> scopes, bool startInBatchTab = false)
    {
        _viewModel = viewModel;
        _scopes = scopes;
        XamlRoot = root;
        Title = title;
        CloseButtonText = UiText.Get("取消");
        ToolTipService.SetToolTip(_addKind, UiText.Get("选择要加入显示名的标签类别，并调整类别顺序。"));
        DefaultButton = ContentDialogButton.Primary;

        var current = WallpaperDisplayPrefixSettings.Normalize(_viewModel.DisplayPrefixSettings);
        _contextKinds = new()
        {
            [WallpaperDisplayContext.RootSingle] = FilterSupportedKinds(current.RootSingleKinds),
            [WallpaperDisplayContext.WorkSingle] = FilterSupportedKinds(current.WorkSingleKinds),
            [WallpaperDisplayContext.InsideCharacterFolder] = FilterSupportedKinds(current.InsideCharacterFolderKinds),
            [WallpaperDisplayContext.FlatView] = FilterSupportedKinds(current.FlatViewKinds)
        };
        _uniformKinds = FilterSupportedKinds(current.UniformKinds);

        _section.ItemsSource = new[]
        {
            UiText.Get("自动显示前缀规则（随文件夹自动切换）"),
            UiText.Get("批量写入或恢复固定显示名")
        };
        _section.SelectedIndex = startInBatchTab ? 1 : 0;

        BuildPrefixPanel(current);
        BuildBatchPanel(scopes);

        AutomationProperties.SetLiveSetting(_summary, AutomationLiveSetting.Polite);
        AutomationProperties.SetLiveSetting(_error, AutomationLiveSetting.Assertive);
        _error.Visibility = Visibility.Collapsed;

        var rootBody = new StackPanel { Spacing = 14 };
        rootBody.Children.Add(_section);
        rootBody.Children.Add(_prefixPanel);
        rootBody.Children.Add(_batchPanel);

        Content = new Grid
        {
            RowSpacing = 6,
            RowDefinitions =
            {
                new RowDefinition { Height = new GridLength(1, GridUnitType.Star) },
                new RowDefinition { Height = GridLength.Auto }
            },
            Children =
            {
                new ScrollViewer
                {
                    MaxHeight = Math.Clamp(root.Size.Height - 150, 128, 620),
                    Padding = new Thickness(0, 0, 10, 0),
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                    Content = rootBody
                },
                _error
            }
        };
        Grid.SetRow(_error, 1);

        _section.SelectionChanged += (_, _) => RefreshActiveSection();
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
    private bool IsPrefixTab => _section.SelectedIndex == 0;

    private void BuildPrefixPanel(WallpaperDisplayPrefixSettings current)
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

        var previewHeading = Label(UiText.Get("规则效果预览"));
        previewHeading.FontWeight = FontWeights.SemiBold;

        _prefixPanel.Children.Add(_prefixMode);
        _prefixPanel.Children.Add(_prefixSlotOverview);
        _prefixPanel.Children.Add(_contextSlot);
        _prefixPanel.Children.Add(_prefixKindBox);
        _prefixPanel.Children.Add(_prefixStyle);
        _prefixPanel.Children.Add(_prefixCustomSeparator);
        _prefixPanel.Children.Add(_prefixSkipTitle);
        _prefixPanel.Children.Add(_prefixSkipAliases);
        _prefixPanel.Children.Add(_prefixSkipFolder);
        _prefixPanel.Children.Add(_prefixSkipUniform);
        _prefixPanel.Children.Add(_prefixSkipTopic);
        _prefixPanel.Children.Add(_prefixResetDefault);
        _prefixPanel.Children.Add(previewHeading);
        _prefixPanel.Children.Add(_prefixPreviewList);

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
            if (!_initializingPrefixUi) RefreshPrefixPreview();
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
            _prefixKindRows.Children.Add(Label(UiText.Get("当前不添加任何前缀（显示干净原名）"), 12));
        }
        else
        {
            for (int i = 0; i < list.Count; i++)
            {
                int index = i;
                var kind = list[index];
                var available = TagChoices.Where(choice => choice.Kind == kind || !list.Contains(choice.Kind)).ToArray();
                var selectedChoice = available.FirstOrDefault(choice => choice.Kind == kind) ?? available.FirstOrDefault();
                if (selectedChoice is null) continue;
                var picker = Picker(null);
                picker.ItemsSource = available;
                picker.SelectedItem = selectedChoice;
                AutomationProperties.SetName(picker, UiText.Format($"第 {index + 1} 个前缀标签"));
                picker.SelectionChanged += (_, _) =>
                {
                    if (picker.SelectedItem is not TagChoice selected || list[index] == selected.Kind) return;
                    list[index] = selected.Kind;
                    RefreshPrefixKindRows();
                    RefreshPrefixPreview();
                };

                var row = new Grid { ColumnSpacing = 4 };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.Children.Add(picker);

                var up = TagButton(Symbol.Up, UiText.Format($"上移{MainPage.FacetName(kind)}"));
                up.IsEnabled = index > 0;
                up.Click += (_, _) =>
                {
                    (list[index - 1], list[index]) = (list[index], list[index - 1]);
                    RefreshPrefixKindRows();
                    RefreshPrefixPreview();
                };
                var remove = TagButton(Symbol.Remove, UiText.Format($"移除{MainPage.FacetName(kind)}"));
                remove.Click += (_, _) =>
                {
                    list.RemoveAt(index);
                    RefreshPrefixKindRows();
                    RefreshPrefixPreview();
                };
                Grid.SetColumn(up, 1);
                Grid.SetColumn(remove, 2);
                row.Children.Add(up);
                row.Children.Add(remove);
                _prefixKindRows.Children.Add(row);
            }
        }

        var menu = new MenuFlyout();
        foreach (var choice in TagChoices.Where(choice => !list.Contains(choice.Kind)))
        {
            var add = new MenuFlyoutItem { Text = choice.ToString() };
            add.Click += (_, _) =>
            {
                list.Add(choice.Kind);
                RefreshPrefixKindRows();
                RefreshPrefixPreview();
            };
            menu.Items.Add(add);
        }
        _prefixAddKind.Flyout = menu;
        _prefixAddKind.Visibility = menu.Items.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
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
                $"{UiText.Get("根层单张")}{colon}{Describe(settings.RootSingleKinds)}",
                $"{UiText.Get("作品内单张")}{colon}{Describe(settings.WorkSingleKinds)}",
                $"{UiText.Get("角色夹内")}{colon}{Describe(settings.InsideCharacterFolderKinds)}",
                $"{UiText.Get("平铺视图")}{colon}{Describe(settings.FlatViewKinds)}");
        }

        _prefixPreviewList.Children.Clear();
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
        var charFilters = new FacetKey[] { new(FacetKind.Work, "echocalypse"), new(FacetKind.Character, "echocalypse/nightingale") };

        AddPreviewLine(UiText.Get("根层单张"), settings.FormatDisplayTitle(cleanSample, sampleTags, WallpaperDisplayContext.RootSingle, []));
        AddPreviewLine(UiText.Get("作品内单张"), settings.FormatDisplayTitle(cleanSample, sampleTags, WallpaperDisplayContext.WorkSingle, workFilter));
        AddPreviewLine(UiText.Get("全为同一角色时（如初音文件夹内）"), settings.FormatDisplayTitle(cleanSample, sampleTags, WallpaperDisplayContext.WorkSingle, workFilter, new HashSet<FacetKey> { sampleTags[1].Key }));
        AddPreviewLine(UiText.Get("角色文件夹内"), settings.FormatDisplayTitle(cleanSample, sampleTags, WallpaperDisplayContext.InsideCharacterFolder, charFilters));
        AddPreviewLine(UiText.Get("标题已含角色名（作品内）"), settings.FormatDisplayTitle(dupSample, sampleTags, WallpaperDisplayContext.WorkSingle, workFilter));

        if (IsPrefixTab)
        {
            PrimaryButtonText = UiText.Get("保存前缀规则");
            IsPrimaryButtonEnabled = true;
            _error.Visibility = Visibility.Collapsed;
        }
    }

    private void AddPreviewLine(string caption, string rendered)
    {
        var row = new StackPanel { Spacing = 1 };
        row.Children.Add(Label(caption, 12));
        row.Children.Add(Label($"→ {rendered}", 13, maxLines: 2));
        _prefixPreviewList.Children.Add(row);
    }

    private void BuildBatchPanel(IReadOnlyList<WallpaperNamingScope> scopes)
    {
        _scope.ItemsSource = scopes;
        _scope.SelectedIndex = 0;
        _mode.ItemsSource = new[] { UiText.Get("标签加在原名之前"), UiText.Get("用标签替换名称"), UiText.Get("恢复原名") };
        _mode.SelectedIndex = 0;
        _separator.ItemsSource = Separators;
        _separator.SelectedIndex = 0;

        var settings = new StackPanel { Spacing = 12 };
        if (scopes.Count > 1) settings.Children.Add(_scope);
        else settings.Children.Add(Label(scopes[0].ToString()));
        settings.Children.Add(_scopeHint);
        settings.Children.Add(_mode);
        _tagSettings.Children.Add(Label(UiText.Get("标签顺序")));
        _tagSettings.Children.Add(_tagRows);
        _tagSettings.Children.Add(_addKind);
        _tagSettings.Children.Add(_separator);
        _tagSettings.Children.Add(_customSeparator);
        _tagSettings.Children.Add(_requireAll);
        _tagSettings.Children.Add(_batchSkipTitle);
        _tagSettings.Children.Add(_overwrite);
        settings.Children.Add(_tagSettings);

        var previewTitle = Label(UiText.Get("改名预览"));
        previewTitle.FontWeight = FontWeights.SemiBold;
        var previewPanel = new StackPanel { Spacing = 6 };
        previewPanel.Children.Add(previewTitle);
        previewPanel.Children.Add(_summary);
        previewPanel.Children.Add(_sampleCount);
        previewPanel.Children.Add(_samples);

        _batchPanel.Children.Add(settings);
        _batchPanel.Children.Add(previewPanel);

        _scope.SelectionChanged += (_, _) => RefreshBatchPreview();
        _mode.SelectionChanged += (_, _) => RefreshBatchPreview();
        _separator.SelectionChanged += (_, _) => RefreshBatchPreview();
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
        _error.Visibility = Visibility.Collapsed;
        if (IsPrefixTab) RefreshPrefixPreview();
        else RefreshBatchPreview();
    }

    private void RefreshTagRows()
    {
        _tagRows.Children.Clear();
        for (int i = 0; i < _kinds.Count; i++)
        {
            int index = i;
            var kind = _kinds[index];
            var available = TagChoices.Where(choice => choice.Kind == kind || !_kinds.Contains(choice.Kind)).ToArray();
            var selectedChoice = available.FirstOrDefault(choice => choice.Kind == kind) ?? available.FirstOrDefault();
            if (selectedChoice is null) continue;
            var picker = Picker(null);
            picker.ItemsSource = available;
            picker.SelectedItem = selectedChoice;
            AutomationProperties.SetName(picker, UiText.Format($"第 {index + 1} 个标签类别"));
            picker.SelectionChanged += (_, _) =>
            {
                if (picker.SelectedItem is not TagChoice selected || _kinds[index] == selected.Kind) return;
                _kinds[index] = selected.Kind;
                UpdateTagSelection(index);
            };

            var row = new Grid { ColumnSpacing = 4 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.Children.Add(picker);
            if (_kinds.Count > 1)
            {
                var up = TagButton(Symbol.Up, UiText.Format($"上移{MainPage.FacetName(kind)}"));
                up.IsEnabled = index > 0;
                up.Click += (_, _) =>
                {
                    (_kinds[index - 1], _kinds[index]) = (_kinds[index], _kinds[index - 1]);
                    UpdateTagSelection(index - 1);
                };
                var remove = TagButton(Symbol.Remove, UiText.Format($"移除{MainPage.FacetName(kind)}"));
                remove.Click += (_, _) =>
                {
                    _kinds.RemoveAt(index);
                    UpdateTagSelection(Math.Min(index, _kinds.Count - 1));
                };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                Grid.SetColumn(up, 1);
                Grid.SetColumn(remove, 2);
                row.Children.Add(up);
                row.Children.Add(remove);
            }
            _tagRows.Children.Add(row);
        }

        var menu = new MenuFlyout();
        foreach (var choice in TagChoices.Where(choice => !_kinds.Contains(choice.Kind)))
        {
            var add = new MenuFlyoutItem { Text = choice.ToString() };
            add.Click += (_, _) =>
            {
                _kinds.Add(choice.Kind);
                UpdateTagSelection(_kinds.Count - 1);
            };
            menu.Items.Add(add);
        }
        _addKind.Flyout = menu;
        _addKind.Visibility = menu.Items.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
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
        if (_scope.SelectedItem is not WallpaperNamingScope scope) return;
        var mode = (WallpaperNamingMode)_mode.SelectedIndex;
        bool restore = mode == WallpaperNamingMode.Restore;
        var separator = (SeparatorChoice)_separator.SelectedItem;
        _tagSettings.Visibility = restore ? Visibility.Collapsed : Visibility.Visible;
        _customSeparator.Visibility = separator.Value is null ? Visibility.Visible : Visibility.Collapsed;
        _requireAll.Visibility = _kinds.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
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
        _sampleCount.Text = UiText.Format($"预览前 {PreviewLimit} 张");
        _sampleCount.Visibility = count > PreviewLimit ? Visibility.Visible : Visibility.Collapsed;
        _samples.Children.Clear();
        foreach (var change in _preview.Changes.Take(PreviewLimit))
        {
            var names = new StackPanel { Spacing = 2 };
            names.Children.Add(Label(change.Before, 12, maxLines: 2));
            names.Children.Add(Label($"→ {change.After}", maxLines: 2));
            _samples.Children.Add(names);
        }
    }

    private static ComboBox Picker(string? header) => new()
    {
        Header = header, MinWidth = 0, HorizontalAlignment = HorizontalAlignment.Stretch
    };

    private static TextBlock Label(string text, double size = 14, int maxLines = 0)
    {
        var label = new TextBlock
        {
            Text = text, FontSize = size, TextWrapping = TextWrapping.Wrap, MaxLines = maxLines,
            TextTrimming = maxLines > 0 ? TextTrimming.CharacterEllipsis : TextTrimming.None
        };
        if (maxLines > 0) ToolTipService.SetToolTip(label, text);
        return label;
    }

    private static Button TagButton(Symbol symbol, string label)
    {
        var button = new Button { Content = new SymbolIcon(symbol), Width = 32, Height = 32, Padding = new Thickness(0) };
        AutomationProperties.SetName(button, label);
        ToolTipService.SetToolTip(button, label);
        return button;
    }
}
