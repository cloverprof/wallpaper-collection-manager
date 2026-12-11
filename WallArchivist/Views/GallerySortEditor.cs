using WallArchivist.Services;
using WallArchivist.Classification;

namespace WallArchivist.Views;

internal sealed class GallerySortEditor : StackPanel
{
    private sealed record SortChoice(GallerySortField? Field, string Label)
    {
        public override string ToString() => Label;
    }

    private sealed record SortRow(Grid Panel, ComboBox Field, ComboBox Direction);

    private static readonly SortChoice[] Choices =
    [
        new(GallerySortField.WallpaperCount, UiText.Get("文件夹壁纸数量")),
        new(GallerySortField.DiskSize, UiText.Get("壁纸占用大小")),
        new(GallerySortField.Name, UiText.Get("字母 / 拼音")),
        new(GallerySortField.SubscriptionTime, UiText.Get("订阅时间")),
        new(GallerySortField.CreationTime, UiText.Get("创建时间（发布日期）")),
        new(GallerySortField.UpdateTime, UiText.Get("修改时间（最后更新）")),
        new(GallerySortField.WorkshopSubscribers, UiText.Get("工坊订阅量")),
        new(GallerySortField.WorkshopFavorites, UiText.Get("工坊收藏量")),
        new(GallerySortField.WorkshopScore, UiText.Get("工坊好评评分")),
        new(GallerySortField.ApprovedTrophy, UiText.Get("绿色奖杯（精选认证）")),
        new(GallerySortField.Random, UiText.Get("随机排序"))
    ];
    private readonly SortRow[] _rows;
    private readonly TextBlock _subscriptionHint;
    private bool _updating;

    public Button ApplyButton { get; } = new() { Content = UiText.Get("应用排序"), HorizontalAlignment = HorizontalAlignment.Right };
    public GallerySortRule[] Rules => GallerySortRule.Normalize(ReadRows().OfType<GallerySortRule>());

    public GallerySortEditor(IReadOnlyList<GallerySortRule> initial)
    {
        Spacing = 10;
        _rows = new[] { UiText.Get("优先排序"), UiText.Get("同值时再按"), UiText.Get("仍同值时再按") }.Select(CreateRow).ToArray();
        foreach (var row in _rows) Children.Add(row.Panel);
        _subscriptionHint = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12
        };
        if (Application.Current.Resources.TryGetValue("TextSecondaryBrush", out var sec) && sec is Microsoft.UI.Xaml.Media.Brush secBrush)
            _subscriptionHint.Foreground = secBrush;
        Children.Add(_subscriptionHint);
        ToolTipService.SetToolTip(ApplyButton, UiText.Get("保存排序顺序，并重新排列当前文件夹和壁纸。"));
        Children.Add(ApplyButton);
        UpdateRows(initial.ToArray());

        for (int i = 0; i < _rows.Length; i++)
        {
            int level = i;
            _rows[i].Field.SelectionChanged += (_, _) =>
            {
                if (!_updating) UpdateRows(ReadRows(level));
            };
        }
    }

    private static SortRow CreateRow(string label)
    {
        var panel = new Grid { ColumnSpacing = 8 };
        panel.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        panel.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(108) });
        var field = new ComboBox { Header = label, MinWidth = 0, HorizontalAlignment = HorizontalAlignment.Stretch };
        var direction = new ComboBox { Header = UiText.Get("顺序"), MinWidth = 0, HorizontalAlignment = HorizontalAlignment.Stretch };
        ToolTipService.SetToolTip(field, UiText.Get("选择排序维度，可按最多三级依次决胜。"));
        ToolTipService.SetToolTip(direction, UiText.Get("选择正序或倒序排列方向。"));
        Grid.SetColumn(direction, 1);
        panel.Children.Add(field);
        panel.Children.Add(direction);
        return new(panel, field, direction);
    }

    private GallerySortRule?[] ReadRows(int changedLevel = -1) =>
        _rows.Select((row, index) => row.Field.SelectedItem is SortChoice { Field: { } field }
            ? new GallerySortRule(field, index == changedLevel ? DefaultDescending(field) : row.Direction.SelectedIndex == 1)
            : null).ToArray();

    private static bool DefaultDescending(GallerySortField field) =>
        field is not (GallerySortField.Name or GallerySortField.Random);

    private void UpdateRows(IReadOnlyList<GallerySortRule?> draft)
    {
        _updating = true;
        try
        {
            var used = new HashSet<GallerySortField>();
            var activeList = new List<GallerySortField>();
            bool enabled = true;
            for (int i = 0; i < _rows.Length; i++)
            {
                var row = _rows[i];
                row.Panel.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
                var available = new[] { new SortChoice(null, i == 0 ? UiText.Get("默认排序") : UiText.Get("不添加")) }
                    .Concat(Choices.Where(option => !used.Contains(option.Field!.Value))).ToArray();
                var rule = i < draft.Count && enabled ? draft[i] : null;
                if (rule is not null && !used.Add(rule.Field)) rule = null;
                if (rule is not null) activeList.Add(rule.Field);
                row.Field.ItemsSource = available;
                row.Field.SelectedItem = available.First(choice => choice.Field == rule?.Field);
                row.Direction.ItemsSource = DirectionLabels(rule?.Field);
                row.Direction.IsEnabled = rule is not null;
                row.Direction.SelectedIndex = rule?.Descending == true ? 1 : 0;
                enabled = rule is not null;
            }
            string? hint = BuildHint(activeList);
            _subscriptionHint.Text = hint ?? "";
            _subscriptionHint.Visibility = string.IsNullOrEmpty(hint) ? Visibility.Collapsed : Visibility.Visible;
        }
        finally
        {
            _updating = false;
        }
    }

    private static string? BuildHint(List<GallerySortField> active)
    {
        foreach (var field in active)
        {
            switch (field)
            {
                case GallerySortField.DiskSize:
                    return UiText.Get("文件夹按其中壁纸的总占用大小排序，并在卡片右上角显示体积角标。");
                case GallerySortField.WorkshopSubscribers:
                    return UiText.Get("按 Steam 工坊总订阅量排序（文件夹按其中最高订阅壁纸排序），卡片角标同步显示订阅数。");
                case GallerySortField.WorkshopFavorites:
                    return UiText.Get("按 Steam 工坊收藏量排序（文件夹按其中最高收藏壁纸排序），卡片角标同步显示收藏数。");
                case GallerySortField.WorkshopScore:
                    return UiText.Get("按 Steam 工坊好评评分排序（同分时按赞数决胜），卡片角标同步显示好评率。");
                case GallerySortField.ApprovedTrophy:
                    return UiText.Get("绿色奖杯即 Wallpaper Engine 官方精选认证（project.json approved / 精选绿标），文件夹按精选张数排序。");
                case GallerySortField.CreationTime:
                    return UiText.Get("按工坊首次发布时间排序（离线或本地壁纸回退到文件创建时间），卡片角标显示年月。");
                case GallerySortField.UpdateTime:
                    return UiText.Get("按工坊最后更新时间排序（离线或本地壁纸回退到文件修改时间），卡片角标显示年月。");
                case GallerySortField.SubscriptionTime:
                    return UiText.Get("按 Steam 订阅时间排序（文件夹按其中最新订阅时间排序），卡片角标显示日期。");
                case GallerySortField.Random:
                    return UiText.Get("每次点击「应用排序」都会重新随机洗牌。");
            }
        }
        return null;
    }

    private static string[] DirectionLabels(GallerySortField? field) => field switch
    {
        GallerySortField.WallpaperCount => [UiText.Get("少到多"), UiText.Get("多到少")],
        GallerySortField.DiskSize => [UiText.Get("小到大"), UiText.Get("大到小")],
        GallerySortField.Name => [UiText.Get("A 到 Z"), UiText.Get("Z 到 A")],
        GallerySortField.SubscriptionTime => [UiText.Get("早到晚"), UiText.Get("晚到早")],
        GallerySortField.CreationTime => [UiText.Get("早到晚"), UiText.Get("晚到早")],
        GallerySortField.UpdateTime => [UiText.Get("早到晚"), UiText.Get("晚到早")],
        GallerySortField.WorkshopSubscribers => [UiText.Get("少到多"), UiText.Get("多到少")],
        GallerySortField.WorkshopFavorites => [UiText.Get("少到多"), UiText.Get("多到少")],
        GallerySortField.WorkshopScore => [UiText.Get("低到高"), UiText.Get("高到低")],
        GallerySortField.ApprovedTrophy => [UiText.Get("非精选优先"), UiText.Get("精选绿标优先")],
        GallerySortField.Random => [UiText.Get("随机洗牌"), UiText.Get("反向洗牌")],
        _ => [UiText.Get("正序"), UiText.Get("倒序")]
    };
}
