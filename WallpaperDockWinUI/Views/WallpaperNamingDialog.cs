using System.IO;
using System.Text.Json;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using WallpaperDockWinUI.Classification;
using WallpaperDockWinUI.Services;
using WallpaperDockWinUI.ViewModels;

namespace WallpaperDockWinUI.Views;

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

    private static readonly TagChoice[] TagChoices =
    [
        new(FacetKind.Character), new(FacetKind.Work), new(FacetKind.Author), new(FacetKind.Type),
        new(FacetKind.Scenery), new(FacetKind.Custom), new(FacetKind.WorkshopTag), new(FacetKind.Preference)
    ];
    private static readonly SeparatorChoice[] Separators =
    [
        new(UiText.Get("中点（ · ）"), " · "), new(UiText.Get("短横线（ - ）"), " - "), new(UiText.Get("斜线（ / ）"), " / "),
        new(UiText.Get("竖线（ | ）"), " | "), new(UiText.Get("空格"), " "), new(UiText.Get("直接拼接"), ""), new(UiText.Get("自定义"), null)
    ];
    private const int PreviewLimit = 5;

    private readonly MainViewModel _viewModel;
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
    private readonly CheckBox _overwrite = new() { Content = UiText.Get("覆盖已有自定义名称") };
    private readonly TextBlock _scopeHint = Label("", 12);
    private readonly TextBlock _summary = Label("");
    private readonly TextBlock _error = Label("");
    private readonly StackPanel _samples = new() { Spacing = 8 };
    private readonly TextBlock _sampleCount = Label("", 12);
    private WallpaperNamingPreview _preview = new([], 0, 0, 0);

    public WallpaperNamingDialog(MainViewModel viewModel, XamlRoot root, string title,
        IReadOnlyList<WallpaperNamingScope> scopes)
    {
        _viewModel = viewModel;
        XamlRoot = root;
        Title = title;
        CloseButtonText = UiText.Get("取消");
        ToolTipService.SetToolTip(_addKind, UiText.Get("选择要加入显示名的标签类别，并调整类别顺序。"));
        DefaultButton = ContentDialogButton.Close;

        _scope.ItemsSource = scopes;
        _scope.SelectedIndex = 0;
        _mode.ItemsSource = new[] { UiText.Get("标签加在原名之前"), UiText.Get("用标签替换名称"), UiText.Get("恢复原名") };
        _mode.SelectedIndex = 0;
        _separator.ItemsSource = Separators;
        _separator.SelectedIndex = 0;
        AutomationProperties.SetLiveSetting(_summary, AutomationLiveSetting.Polite);
        AutomationProperties.SetLiveSetting(_error, AutomationLiveSetting.Assertive);
        _error.Visibility = Visibility.Collapsed;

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
        _tagSettings.Children.Add(_overwrite);
        settings.Children.Add(_tagSettings);

        var previewTitle = Label(UiText.Get("改名预览"));
        previewTitle.FontWeight = FontWeights.SemiBold;
        var previewPanel = new StackPanel { Spacing = 6 };
        previewPanel.Children.Add(previewTitle);
        previewPanel.Children.Add(_summary);
        previewPanel.Children.Add(_sampleCount);
        previewPanel.Children.Add(_samples);
        var body = new StackPanel { Spacing = 16 };
        body.Children.Add(settings);
        body.Children.Add(previewPanel);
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
                    Content = body
                },
                _error
            }
        };
        Grid.SetRow(_error, 1);

        _scope.SelectionChanged += (_, _) => RefreshPreview();
        _mode.SelectionChanged += (_, _) => RefreshPreview();
        _separator.SelectionChanged += (_, _) => RefreshPreview();
        _customSeparator.TextChanged += (_, _) => RefreshPreview();
        _requireAll.Checked += (_, _) => RefreshPreview();
        _requireAll.Unchecked += (_, _) => RefreshPreview();
        _overwrite.Checked += (_, _) => RefreshPreview();
        _overwrite.Unchecked += (_, _) => RefreshPreview();
        PrimaryButtonClick += (_, args) =>
        {
            try
            {
                _viewModel.SaveWallpaperNames(_preview.Changes);
                SavedCount = _preview.Changes.Count;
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
        RefreshPreview();
    }

    public int SavedCount { get; private set; }

    private void RefreshTagRows()
    {
        _tagRows.Children.Clear();
        for (int i = 0; i < _kinds.Count; i++)
        {
            int index = i;
            var kind = _kinds[index];
            var available = TagChoices.Where(choice => choice.Kind == kind || !_kinds.Contains(choice.Kind)).ToArray();
            var picker = Picker(null);
            picker.ItemsSource = available;
            picker.SelectedItem = available.First(choice => choice.Kind == kind);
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
        RefreshPreview();
        if (_tagRows.Children[focusIndex] is Grid row && row.Children[0] is ComboBox picker)
            picker.Focus(FocusState.Programmatic);
    }

    private void RefreshPreview()
    {
        if (_scope.SelectedItem is not WallpaperNamingScope scope) return;
        var mode = (WallpaperNamingMode)_mode.SelectedIndex;
        bool restore = mode == WallpaperNamingMode.Restore;
        var separator = (SeparatorChoice)_separator.SelectedItem;
        _tagSettings.Visibility = restore ? Visibility.Collapsed : Visibility.Visible;
        _customSeparator.Visibility = separator.Value is null ? Visibility.Visible : Visibility.Collapsed;
        _requireAll.Visibility = _kinds.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        _scopeHint.Text = scope.Hint ?? "";
        _scopeHint.Visibility = scope.Hint is null ? Visibility.Collapsed : Visibility.Visible;
        _error.Visibility = Visibility.Collapsed;

        var rule = new WallpaperNamingRule(mode, _kinds, separator.Value ?? _customSeparator.Text,
            _requireAll.IsChecked == true, _overwrite.IsChecked == true);
        _preview = rule.Preview(scope.Wallpapers, _viewModel.ClassificationTags);
        int count = _preview.Changes.Count;
        PrimaryButtonText = count == 0 ? UiText.Get("应用") : UiText.Format($"应用 {count:N0} 张");
        IsPrimaryButtonEnabled = count > 0;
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
