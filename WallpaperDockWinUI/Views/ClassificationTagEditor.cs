using System.IO;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Media;
using WallpaperDockWinUI.Classification;
using WallpaperDockWinUI.Services;
using WallpaperDockWinUI.ViewModels;

namespace WallpaperDockWinUI.Views;

internal sealed class ClassificationTagEditor
{
    private sealed record KindChoice(FacetKind Kind)
    {
        public override string ToString() => MainPage.FacetName(Kind);
    }

    private readonly MainViewModel _viewModel;
    private readonly WallpaperInfo _wallpaper;
    private readonly Dictionary<FacetKey, ClassificationTag> _catalog;
    private readonly Dictionary<FacetKey, ClassificationTag> _selected;
    private readonly HashSet<FacetKey> _original;
    private readonly bool _hasOverrides;
    private readonly ContentDialog _dialog;
    private readonly ListView _current = TagList(132);
    private readonly ListView _results = TagList(164);
    private readonly TextBlock _currentHeading = new();
    private readonly TextBlock _empty = new() { Text = "暂无可编辑的标签" };
    private readonly TextBlock _noResults = new() { Text = "没有可加入的匹配标签", TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _error = new() { TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
    private readonly TextBox _search = new() { Header = "搜索标签", PlaceholderText = "名称或别名", MaxLength = 200 };
    private readonly Button _create = new() { Content = "新建标签…", Visibility = Visibility.Collapsed };
    private readonly Button _reset = new() { Content = "恢复自动标签" };
    private readonly StackPanel _createPanel = new() { Spacing = 8, Visibility = Visibility.Collapsed };
    private readonly ComboBox _newKind = new() { Header = "新标签分类", HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly ComboBox _parent = new()
    {
        Header = "角色所属作品", DisplayMemberPath = nameof(ClassificationTag.Name), HorizontalAlignment = HorizontalAlignment.Stretch
    };
    private bool _resetRequested;

    public ClassificationTagEditor(MainViewModel viewModel, WallpaperInfo wallpaper, XamlRoot root)
    {
        _viewModel = viewModel;
        _wallpaper = wallpaper;
        _catalog = viewModel.WallpaperTagChoices().ToDictionary(tag => tag.Key);
        _selected = viewModel.ClassificationTags(wallpaper).Where(tag => WallpaperTagOverrides.CanEdit(tag.Key))
            .ToDictionary(tag => tag.Key);
        _original = _selected.Keys.ToHashSet();
        _hasOverrides = viewModel.HasWallpaperTagOverrides(wallpaper);

        var name = new TextBlock
        {
            Text = wallpaper.Alias ?? wallpaper.Title ?? "壁纸", TextWrapping = TextWrapping.Wrap,
            MaxLines = 2, TextTrimming = TextTrimming.CharacterEllipsis
        };
        ToolTipService.SetToolTip(name, name.Text);
        var currentSection = new StackPanel { Spacing = 5 };
        currentSection.Children.Add(_currentHeading);
        currentSection.Children.Add(_current);
        currentSection.Children.Add(_empty);
        AutomationProperties.SetName(_current, "当前标签");
        AutomationProperties.SetName(_results, "可加入的标签");
        AutomationProperties.SetLiveSetting(_error, AutomationLiveSetting.Polite);

        var searchSection = new StackPanel { Spacing = 5 };
        searchSection.Children.Add(_search);
        searchSection.Children.Add(_results);
        searchSection.Children.Add(_noResults);
        searchSection.Children.Add(_create);
        searchSection.Children.Add(_createPanel);
        var body = new StackPanel { Spacing = 14 };
        body.Children.Add(name);
        body.Children.Add(currentSection);
        body.Children.Add(searchSection);
        body.Children.Add(_error);
        body.Children.Add(_reset);
        _dialog = new ContentDialog
        {
            Title = "编辑标签", XamlRoot = root,
            Content = new ScrollViewer
            {
                MaxHeight = Math.Max(150, Math.Min(470, root.Size.Height - 145)),
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = body
            },
            PrimaryButtonText = "保存", CloseButtonText = "取消", IsPrimaryButtonEnabled = false
        };
        if (root.Size.Width < 360)
        {
            _dialog.Resources["ContentDialogMinWidth"] = Math.Max(210, root.Size.Width - 12);
            _dialog.Resources["ContentDialogPadding"] = new Thickness(12);
        }
        _dialog.Opened += (_, _) => _search.Focus(FocusState.Programmatic);
        _dialog.PrimaryButtonClick += Save;
        _search.TextChanged += (_, _) =>
        {
            ShowError(null);
            _createPanel.Visibility = Visibility.Collapsed;
            RefreshResults();
        };
        _create.Click += (_, _) =>
        {
            _createPanel.Visibility = _createPanel.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
            if (_createPanel.Visibility == Visibility.Visible) _newKind.Focus(FocusState.Programmatic);
        };
        _newKind.ItemsSource = new[] { FacetKind.Custom, FacetKind.Work, FacetKind.Character, FacetKind.Scenery }
            .Select(kind => new KindChoice(kind)).ToArray();
        _newKind.SelectedIndex = 0;
        _newKind.SelectionChanged += (_, _) =>
        {
            ShowError(null);
            RefreshParentChoices();
        };
        var addNew = new Button { Content = "加入新标签" };
        addNew.Click += (_, _) => CreateTag();
        _createPanel.Children.Add(_newKind);
        _createPanel.Children.Add(_parent);
        _createPanel.Children.Add(addNew);
        _reset.Visibility = _hasOverrides ? Visibility.Visible : Visibility.Collapsed;
        _reset.Click += (_, _) =>
        {
            _selected.Clear();
            foreach (var tag in _viewModel.AutomaticWallpaperTags(_wallpaper)) _selected[tag.Key] = tag;
            _resetRequested = true;
            ShowError(null);
            Refresh();
        };
        Refresh();
    }

    public async Task ShowAsync() => await _dialog.ShowAsync();

    private void Refresh()
    {
        _currentHeading.Text = $"当前标签（{_selected.Count}）";
        SetRows(_current, _selected.Values.OrderBy(tag => tag.Key.Kind).ThenBy(tag => tag.Name), "移除", Remove);
        _empty.Visibility = _selected.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        _reset.IsEnabled = !_resetRequested;
        _dialog.IsPrimaryButtonEnabled = _resetRequested || !_original.SetEquals(_selected.Keys);
        RefreshResults();
        RefreshParentChoices();
    }

    private void RefreshResults()
    {
        string query = TextKey.Normalize(_search.Text);
        var results = query.Length == 0 ? [] : _catalog.Values
            .Where(tag => !_selected.ContainsKey(tag.Key) && WallpaperTagOverrides.Matches(tag, query))
            .OrderByDescending(tag => WallpaperTagOverrides.MatchesName(tag, query))
            .ThenBy(tag => tag.Key.Kind).ThenBy(tag => tag.Name).Take(28).ToArray();
        SetRows(_results, results, "加入", Add);
        _noResults.Visibility = query.Length > 0 && results.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        _create.Visibility = query.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RefreshParentChoices()
    {
        _parent.Visibility = _newKind.SelectedItem is KindChoice { Kind: FacetKind.Character }
            ? Visibility.Visible : Visibility.Collapsed;
        if (_parent.Visibility != Visibility.Visible) return;
        var previous = (_parent.SelectedItem as ClassificationTag)?.Key;
        var works = _selected.Values.Where(tag => tag.Key.Kind == FacetKind.Work).OrderBy(tag => tag.Name).ToArray();
        _parent.ItemsSource = works;
        _parent.SelectedItem = works.FirstOrDefault(tag => tag.Key == previous) ?? (works.Length == 1 ? works[0] : null);
    }

    private void Add(ClassificationTag tag)
    {
        if (WallpaperTagOverrides.ParentWork(tag.Key) is { } work && !_selected.ContainsKey(work)
            && _catalog.TryGetValue(work, out var parent))
            _selected[work] = parent;
        _selected[tag.Key] = tag;
        ShowError(null);
        Refresh();
        _search.Focus(FocusState.Programmatic);
    }

    private void Remove(ClassificationTag tag)
    {
        _selected.Remove(tag.Key);
        if (tag.Key.Kind == FacetKind.Work)
            foreach (var role in _selected.Keys.Where(key => WallpaperTagOverrides.ParentWork(key) == tag.Key).ToArray())
                _selected.Remove(role);
        ShowError(null);
        Refresh();
        _search.Focus(FocusState.Programmatic);
    }

    private void CreateTag()
    {
        if (_newKind.SelectedItem is not KindChoice choice) return;
        string name = _search.Text.Trim();
        string normalized = TextKey.Normalize(name);
        if (normalized.Length == 0) return;
        var work = _parent.SelectedItem as ClassificationTag;
        if (choice.Kind == FacetKind.Character && work is null)
        {
            ShowError("请选择角色所属作品。可先搜索并加入作品。");
            return;
        }
        if (_catalog.Values.Any(tag => tag.Key.Kind == choice.Kind && WallpaperTagOverrides.MatchesName(tag, normalized)
            && (choice.Kind != FacetKind.Character || WallpaperTagOverrides.ParentWork(tag.Key) == work?.Key)))
        {
            ShowError("已有这个标签，可从搜索结果加入或在当前标签中查看。");
            return;
        }

        string id = choice.Kind switch
        {
            FacetKind.Custom => normalized,
            FacetKind.Character => $"{work!.Key.Id}/local:{normalized}",
            _ => "local:" + normalized
        };
        var key = new FacetKey(choice.Kind, id);
        var tag = choice.Kind == FacetKind.Character
            ? new ClassificationTag(key, $"{work!.Name} › {name}", "", [normalized], name)
            : new ClassificationTag(key, name, "");
        _catalog[key] = tag;
        _createPanel.Visibility = Visibility.Collapsed;
        Add(tag);
    }

    private void Save(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        try { _viewModel.SaveWallpaperTags(_wallpaper, _original, _selected, _resetRequested); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException)
        {
            args.Cancel = true;
            ShowError($"保存失败。{ex.Message}");
        }
    }

    private void ShowError(string? message)
    {
        _error.Text = message ?? "";
        _error.Visibility = message is null ? Visibility.Collapsed : Visibility.Visible;
        if (message is not null) _error.StartBringIntoView();
    }

    private static ListView TagList(double height) => new() { MaxHeight = height, SelectionMode = ListViewSelectionMode.None };

    private static void SetRows(ListView list, IEnumerable<ClassificationTag> tags, string action, Action<ClassificationTag> apply)
    {
        list.Items.Clear();
        foreach (var tag in tags)
        {
            var label = new TextBlock
            {
                Text = tag.Name, TextWrapping = TextWrapping.Wrap, MaxLines = 2, TextTrimming = TextTrimming.CharacterEllipsis
            };
            ToolTipService.SetToolTip(label, tag.Name);
            var type = new TextBlock { Text = MainPage.FacetName(tag.Key.Kind), FontSize = 12 };
            if (Application.Current.Resources.TryGetValue("TextFillColorSecondaryBrush", out var brush) && brush is Brush secondary)
                type.Foreground = secondary;
            var text = new StackPanel { Spacing = 1 };
            text.Children.Add(label);
            text.Children.Add(type);
            var button = new Button { Content = action, VerticalAlignment = VerticalAlignment.Center };
            AutomationProperties.SetName(button, $"{action}「{tag.Name}」");
            button.Click += (_, _) => apply(tag);

            var row = new Grid { ColumnSpacing = 8, Padding = new Thickness(0, 3, 0, 3) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.Children.Add(text);
            row.Children.Add(button);
            Grid.SetColumn(button, 1);
            list.Items.Add(new ListViewItem
            {
                Content = row, HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Padding = new Thickness(0, 0, 4, 0), IsTabStop = false
            });
        }
        list.Visibility = list.Items.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
    }
}
