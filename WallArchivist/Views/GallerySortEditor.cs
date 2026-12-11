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
        new(GallerySortField.SubscriptionTime, UiText.Get("订阅时间"))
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
            Text = UiText.Get("文件夹按其中最新的订阅时间排序。"),
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12
        };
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
        panel.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(87) });
        var field = new ComboBox { Header = label, MinWidth = 0, HorizontalAlignment = HorizontalAlignment.Stretch };
        var direction = new ComboBox { Header = UiText.Get("顺序"), MinWidth = 0, HorizontalAlignment = HorizontalAlignment.Stretch };
        Grid.SetColumn(direction, 1);
        panel.Children.Add(field);
        panel.Children.Add(direction);
        return new(panel, field, direction);
    }

    private GallerySortRule?[] ReadRows(int changedLevel = -1) =>
        _rows.Select((row, index) => row.Field.SelectedItem is SortChoice { Field: { } field }
            ? new GallerySortRule(field, index == changedLevel ? field != GallerySortField.Name : row.Direction.SelectedIndex == 1)
            : null).ToArray();

    private void UpdateRows(IReadOnlyList<GallerySortRule?> draft)
    {
        _updating = true;
        try
        {
            var used = new HashSet<GallerySortField>();
            bool enabled = true;
            for (int i = 0; i < _rows.Length; i++)
            {
                var row = _rows[i];
                row.Panel.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
                var available = new[] { new SortChoice(null, i == 0 ? UiText.Get("默认排序") : UiText.Get("不添加")) }
                    .Concat(Choices.Where(option => !used.Contains(option.Field!.Value))).ToArray();
                var rule = i < draft.Count && enabled ? draft[i] : null;
                if (rule is not null && !used.Add(rule.Field)) rule = null;
                row.Field.ItemsSource = available;
                row.Field.SelectedItem = available.First(choice => choice.Field == rule?.Field);
                row.Direction.ItemsSource = DirectionLabels(rule?.Field);
                row.Direction.IsEnabled = rule is not null;
                row.Direction.SelectedIndex = rule?.Descending == true ? 1 : 0;
                enabled = rule is not null;
            }
            bool hasSub = used.Contains(GallerySortField.SubscriptionTime);
            bool hasDisk = used.Contains(GallerySortField.DiskSize);
            _subscriptionHint.Text = (hasDisk, hasSub) switch
            {
                (true, true) => UiText.Get("文件夹按总占用大小和最新订阅时间排序，并在卡片角上显示大小。"),
                (true, false) => UiText.Get("文件夹按其中壁纸的总占用大小排序，并在卡片角上显示大小。"),
                _ => UiText.Get("文件夹按其中最新的订阅时间排序。")
            };
            _subscriptionHint.Visibility = hasSub || hasDisk ? Visibility.Visible : Visibility.Collapsed;
        }
        finally
        {
            _updating = false;
        }
    }

    private static string[] DirectionLabels(GallerySortField? field) => field switch
    {
        GallerySortField.WallpaperCount => [UiText.Get("少到多"), UiText.Get("多到少")],
        GallerySortField.DiskSize => [UiText.Get("小到大"), UiText.Get("大到小")],
        GallerySortField.Name => [UiText.Get("A 到 Z"), UiText.Get("Z 到 A")],
        GallerySortField.SubscriptionTime => [UiText.Get("早到晚"), UiText.Get("晚到早")],
        _ => [UiText.Get("正序"), UiText.Get("倒序")]
    };
}
