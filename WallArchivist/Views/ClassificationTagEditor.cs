using System.IO;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using WallArchivist.Classification;
using WallArchivist.Services;
using WallArchivist.ViewModels;
using Windows.System;

namespace WallArchivist.Views;

internal sealed class ClassificationTagEditor
{
    private const double CoverSize = 240;
    private const double CoverMaxHeight = 220;
    private const double BatchThumbSize = 48;
    private const int MaxBatchThumbs = 6;

    private sealed record KindChoice(FacetKind Kind)
    {
        public override string ToString() => MainPage.FacetName(Kind);
    }

    private readonly MainViewModel _viewModel;
    private readonly WallpaperInfo[] _wallpapers;
    private readonly bool _batch;
    private readonly bool _isReviewMode;
    private readonly List<WallpaperInfo> _reviewQueue;
    private readonly IImageCacheService? _imageCache;
    private readonly Dictionary<FacetKey, ClassificationTag> _catalog;
    private readonly Dictionary<FacetKey, ClassificationTag> _selected = [];
    private readonly HashSet<FacetKey> _original = [];
    private readonly ContentDialog _dialog;
    private readonly XamlRoot _root;
    private readonly ListView _current = TagList();
    private readonly ListView _results = TagList();
    private readonly Border _currentFrame;
    private readonly Border _resultsFrame;
    private readonly TextBlock _currentHeading = new() { FontSize = 13, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold };
    private readonly TextBlock _empty = new() { FontSize = 12, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _noResults = new() { Text = UiText.Get("没有可加入的匹配标签"), FontSize = 12, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _error = new() { FontSize = 12, LineHeight = 18, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true, Visibility = Visibility.Collapsed };
    private readonly TextBox _search = new() { Header = UiText.Get("搜索标签"), PlaceholderText = UiText.Get("名称或别名"), MaxLength = 200 };
    private readonly Button _create = new() { Content = UiText.Get("新建标签…"), Visibility = Visibility.Collapsed };
    private readonly Button _reset = new() { Content = UiText.Get("恢复自动标签") };
    private readonly StackPanel _createPanel = new() { Spacing = 8, Visibility = Visibility.Collapsed };
    private readonly ComboBox _newKind = new() { Header = UiText.Get("新标签分类"), HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly ComboBox _parent = new()
    {
        Header = UiText.Get("角色所属作品"), DisplayMemberPath = nameof(ClassificationTag.Name), HorizontalAlignment = HorizontalAlignment.Stretch
    };
    private readonly TextBlock _nameText = new() { FontSize = 14, LineHeight = 20, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, MaxLines = 2, TextTrimming = TextTrimming.CharacterEllipsis, IsTextSelectionEnabled = true };
    private readonly TextBlock _metaText = new() { FontSize = 12, LineHeight = 18, TextWrapping = TextWrapping.Wrap, MaxLines = 2, TextTrimming = TextTrimming.CharacterEllipsis, IsTextSelectionEnabled = true };
    private readonly TextBlock _ratingOriginText = new() { FontSize = 12, LineHeight = 18, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true, Visibility = Visibility.Collapsed };
    private readonly Border _ratingSuggestionBanner = new() { CornerRadius = new CornerRadius(6), Padding = new Thickness(10, 8, 10, 8), Visibility = Visibility.Collapsed };
    private readonly TextBlock _ratingSuggestionText = new() { FontSize = 12, LineHeight = 18, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
    private readonly CheckBox _acceptRatingSuggestion = new() { MinWidth = 0, FontSize = 12 };
    private PendingRatingSuggestion? _activeRatingSuggestion;
    private readonly Image _coverImage = new() { Stretch = Stretch.Uniform, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
    private readonly FontIcon _coverPlaceholder = new() { Glyph = "\uEB9F", FontSize = 30, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
    private readonly List<Image> _batchImages = [];
    private readonly List<CancellationTokenSource> _batchCts = [];
    private readonly TextBlock? _progressText;
    private readonly Button? _prevButton;
    private readonly Button? _nextButton;
    private CancellationTokenSource? _previewCts;
    private WallpaperInfo _activeWallpaper;
    private string? _reviewRevision;
    private int _reviewIndex;
    private bool _hasOverrides;
    private bool _resetRequested;
    private bool _closed;

    public ClassificationTagEditor(MainViewModel viewModel, WallpaperInfo wallpaper, XamlRoot root, string? reviewRevision = null)
        : this(viewModel, [wallpaper], root, batch: false, reviewRevision) { }

    public ClassificationTagEditor(MainViewModel viewModel, WallpaperInfo[] wallpapers, XamlRoot root)
        : this(viewModel, wallpapers, root, batch: true) { }

    private ClassificationTagEditor(MainViewModel viewModel, WallpaperInfo[] wallpapers, XamlRoot root, bool batch,
        string? reviewRevision = null)
    {
        _viewModel = viewModel;
        _wallpapers = wallpapers;
        _batch = batch;
        _root = root;
        _isReviewMode = reviewRevision is not null;
        _reviewRevision = reviewRevision;
        _activeWallpaper = wallpapers[0];
        _imageCache = App.Current.Services.GetService(typeof(IImageCacheService)) as IImageCacheService;
        _reviewQueue = BuildReviewQueue(_viewModel, _activeWallpaper, _isReviewMode, out _reviewIndex);

        bool CanChoose(ClassificationTag tag) => _isReviewMode
            ? ReviewLabel.IsReviewable(tag.Key)
            : WallpaperTagOverrides.CanEdit(tag.Key);
        _catalog = viewModel.WallpaperTagChoices().Where(CanChoose).ToDictionary(tag => tag.Key);

        var secondaryBrush = ReviewSetVisuals.ResolveSecondaryMetaBrush();
        _empty.Foreground = secondaryBrush;
        _noResults.Foreground = secondaryBrush;
        _metaText.Foreground = secondaryBrush;
        _ratingOriginText.Foreground = secondaryBrush;
        _coverPlaceholder.Foreground = secondaryBrush;
        _ratingSuggestionBanner.Background = ReviewSetVisuals.ResolveCardBrush();
        _ratingSuggestionBanner.BorderBrush = ReviewSetVisuals.ResolveHoverBorderBrush();
        _ratingSuggestionBanner.BorderThickness = new Thickness(1);
        _ratingSuggestionBanner.Child = new StackPanel
        {
            Spacing = 4,
            Children = { _ratingSuggestionText, _acceptRatingSuggestion }
        };

        if (batch) _empty.Text = UiText.Get("搜索并加入要添加的标签");
        else if (_isReviewMode) _empty.Text = UiText.Get("暂无匹配标签。可以补标签，也可以确认留空。");
        else _empty.Text = UiText.Get("暂无可编辑的标签");

        AutomationProperties.SetName(_current, UiText.Get("当前标签"));
        AutomationProperties.SetName(_results, UiText.Get("可加入的标签"));
        AutomationProperties.SetLiveSetting(_error, AutomationLiveSetting.Polite);

        _currentFrame = WrapTagList(_current);
        _resultsFrame = WrapTagList(_results);

        var currentSection = new StackPanel { Spacing = 5 };
        currentSection.Children.Add(_currentHeading);
        currentSection.Children.Add(_currentFrame);
        currentSection.Children.Add(_empty);

        var searchSection = new StackPanel { Spacing = 5 };
        searchSection.Children.Add(_search);
        searchSection.Children.Add(_resultsFrame);
        searchSection.Children.Add(_noResults);
        searchSection.Children.Add(_create);
        searchSection.Children.Add(_createPanel);

        var editorColumn = new StackPanel { Spacing = 12 };
        editorColumn.Children.Add(_ratingSuggestionBanner);
        editorColumn.Children.Add(currentSection);
        editorColumn.Children.Add(searchSection);
        editorColumn.Children.Add(_error);
        editorColumn.Children.Add(_reset);

        FrameworkElement body;
        if (batch)
        {
            var stack = new StackPanel { Spacing = 14 };
            stack.Children.Add(BuildBatchHeader(wallpapers, secondaryBrush));
            stack.Children.Add(editorColumn);
            body = stack;
        }
        else
        {
            body = BuildSingleLayout(root.Size.Width < 540, editorColumn);
        }

        object titleContent;
        if (_isReviewMode)
        {
            var (header, progressText, prevButton, nextButton) = BuildReviewHeader();
            titleContent = header;
            _progressText = progressText;
            _prevButton = prevButton;
            _nextButton = nextButton;
        }
        else
        {
            titleContent = batch ? UiText.Get("批量补标签") : UiText.Get("编辑标签");
        }

        _dialog = new ContentDialog
        {
            Title = titleContent,
            XamlRoot = root,
            RequestedTheme = ThemeService.Active.Mode,
            Content = new ScrollViewer
            {
                MaxHeight = Math.Max(180, Math.Min(500, root.Size.Height - 150)),
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Content = body
            },
            PrimaryButtonText = _isReviewMode ? UiText.Get("确认并下一张") : UiText.Get("保存"),
            SecondaryButtonText = _isReviewMode ? UiText.Get("跳过") : "",
            CloseButtonText = UiText.Get("取消"),
            DefaultButton = ContentDialogButton.Primary,
            IsPrimaryButtonEnabled = false
        };

        double targetMaxWidth = batch ? 560 : 760;
        if (root.Size.Width < 360)
        {
            _dialog.Resources["ContentDialogMinWidth"] = Math.Max(210, root.Size.Width - 12);
            _dialog.Resources["ContentDialogPadding"] = new Thickness(12);
        }
        else if (root.Size.Width >= 560)
        {
            _dialog.Resources["ContentDialogMaxWidth"] = Math.Min(targetMaxWidth, root.Size.Width - 32);
            _dialog.Resources["ContentDialogMinWidth"] = Math.Min(batch ? 440 : 580, root.Size.Width - 32);
        }

        if (_isReviewMode)
        {
            _dialog.PrimaryButtonStyle = WithButtonTip(_dialog.PrimaryButtonStyle, UiText.Get("保存标签修改，把这张壁纸移出待确认区。"));
            _dialog.SecondaryButtonStyle = WithButtonTip(_dialog.SecondaryButtonStyle, UiText.Get("跳过当前壁纸，继续审核下一张。"));
            _dialog.CloseButtonStyle = WithButtonTip(_dialog.CloseButtonStyle, UiText.Get("放弃本次修改，这张壁纸会继续等待确认。"));
        }

        _dialog.Opened += OnDialogOpened;
        _dialog.Closed += OnDialogClosed;
        _dialog.PrimaryButtonClick += Save;
        _dialog.SecondaryButtonClick += OnSkipClick;
        _dialog.PreviewKeyDown += OnDialogPreviewKeyDown;

        _search.TextChanged += OnSearchTextChanged;
        _search.KeyDown += OnSearchKeyDown;
        ApplyButtonChrome(_create, "\uE710", UiText.Get("新建标签…"), isAccent: false);
        _create.Click += OnCreateToggleClick;
        ToolTipService.SetToolTip(_create, UiText.Get("用搜索框里的名称创建一个新标签。"));
        _newKind.ItemsSource = new[] { FacetKind.Custom, FacetKind.Work, FacetKind.Character, FacetKind.Scenery }
            .Select(kind => new KindChoice(kind)).ToArray();
        _newKind.SelectedIndex = 0;
        _newKind.SelectionChanged += OnNewKindSelectionChanged;

        var addNew = new Button { CornerRadius = new CornerRadius(6) };
        ApplyButtonChrome(addNew, "\uE710", UiText.Get("加入新标签"), isAccent: true);
        ToolTipService.SetToolTip(addNew, UiText.Get("把新建标签加入当前选择。"));
        addNew.Click += (_, _) => CreateTag();
        _createPanel.Children.Add(_newKind);
        _createPanel.Children.Add(_parent);
        _createPanel.Children.Add(addNew);

        ApplyButtonChrome(_reset, "\uE7A7", UiText.Get("恢复自动标签"), isAccent: false);
        ToolTipService.SetToolTip(_reset, UiText.Get("恢复规则匹配出的标签，保存后生效。"));
        _reset.Click += OnResetClick;

        LoadActiveItem(_activeWallpaper, _reviewRevision);
    }

    public async Task ShowAsync() => await _dialog.ShowAsync();
    public int AddedToCount { get; private set; }

    private static List<WallpaperInfo> BuildReviewQueue(MainViewModel viewModel, WallpaperInfo current, bool isReviewMode, out int index)
    {
        if (!isReviewMode)
        {
            index = 0;
            return [];
        }
        var visible = viewModel.VisiblePendingReviews();
        int match = visible.FindIndex(item => ReferenceEquals(item, current) || Equals(item, current)
            || (!string.IsNullOrEmpty(current.WorkshopId) && item.WorkshopId == current.WorkshopId));
        if (match < 0)
        {
            index = 0;
            return [current];
        }
        index = match;
        return visible;
    }

    private (Grid Header, TextBlock Progress, Button Prev, Button Next) BuildReviewHeader()
    {
        var header = new Grid { ColumnSpacing = 8 };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var titleText = new TextBlock
        {
            Text = UiText.Get("确认分类标签"),
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        header.Children.Add(titleText);

        var progressText = new TextBlock
        {
            FontSize = 12,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = ReviewSetVisuals.ResolveCoverBadgeForegroundBrush(),
            VerticalAlignment = VerticalAlignment.Center
        };
        Typography.SetNumeralAlignment(progressText, FontNumeralAlignment.Tabular);
        var progressPill = new Border
        {
            CornerRadius = ReviewSetVisuals.ResolveBadgeCornerRadius(),
            Background = ReviewSetVisuals.ResolveCoverBadgeBackgroundBrush(),
            Padding = new Thickness(8, 3, 8, 3),
            VerticalAlignment = VerticalAlignment.Center,
            Child = progressText
        };

        var prev = NavButton("\uE76B", UiText.Get("上一张（←）"));
        var next = NavButton("\uE76C", UiText.Get("下一张（→）"));
        prev.Click += (_, _) => NavigateReview(-1);
        next.Click += (_, _) => NavigateReview(1);

        var controls = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        controls.Children.Add(progressPill);
        controls.Children.Add(prev);
        controls.Children.Add(next);
        header.Children.Add(controls);
        Grid.SetColumn(controls, 1);
        return (header, progressText, prev, next);
    }

    private static Border WrapTagList(ListView list)
    {
        var border = new Border
        {
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(4, 2, 4, 2),
            Child = list
        };
        if (Application.Current.Resources.TryGetValue("GlassInputBgBrush", out var bg) && bg is Brush bgBrush)
            border.Background = bgBrush;
        if (Application.Current.Resources.TryGetValue("GlassInputBorderBrush", out var brd) && brd is Brush brdBrush)
            border.BorderBrush = brdBrush;
        return border;
    }

    private static void ApplyButtonChrome(Button button, string glyph, string label, bool isAccent)
    {
        string styleKey = isAccent ? "AccentButtonStyle" : "GlassGhostButtonStyle";
        if (Application.Current.Resources.TryGetValue(styleKey, out var st) && st is Style style)
            button.Style = style;
        button.Height = 32;
        button.CornerRadius = new CornerRadius(6);
        button.Content = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            Children =
            {
                new FontIcon { Glyph = glyph, FontSize = 13 },
                new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center }
            }
        };
    }

    private static Button NavButton(string glyph, string label)
    {
        var button = new Button
        {
            Width = 30,
            Height = 30,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(6),
            Content = new FontIcon { Glyph = glyph, FontSize = 12 }
        };
        if (Application.Current.Resources.TryGetValue("GlassGhostButtonStyle", out var ghost) && ghost is Style ghostStyle)
            button.Style = ghostStyle;
        AutomationProperties.SetName(button, label);
        ToolTipService.SetToolTip(button, label);
        return button;
    }

    private FrameworkElement BuildSingleLayout(bool stacked, StackPanel editorColumn)
    {
        var coverFrame = new Border
        {
            Width = stacked ? double.NaN : CoverSize,
            Height = stacked ? double.NaN : CoverMaxHeight,
            MinHeight = stacked ? 135 : 0,
            MaxHeight = CoverMaxHeight,
            CornerRadius = ReviewSetVisuals.ResolveCardCornerRadius(),
            Background = ReviewSetVisuals.ResolveCardBrush(),
            BorderBrush = ReviewSetVisuals.ResolveHoverBorderBrush(),
            BorderThickness = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        var coverInner = new Grid();
        coverInner.Children.Add(_coverPlaceholder);
        coverInner.Children.Add(_coverImage);
        coverFrame.Child = coverInner;

        var leftPane = new StackPanel
        {
            Spacing = 8,
            Width = stacked ? double.NaN : CoverSize,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        leftPane.Children.Add(coverFrame);
        leftPane.Children.Add(_nameText);
        leftPane.Children.Add(_metaText);
        leftPane.Children.Add(_ratingOriginText);

        if (stacked)
        {
            var stack = new StackPanel { Spacing = 14 };
            stack.Children.Add(leftPane);
            stack.Children.Add(editorColumn);
            return stack;
        }

        var grid = new Grid { ColumnSpacing = 16 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(CoverSize) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.Children.Add(leftPane);
        grid.Children.Add(editorColumn);
        Grid.SetColumn(editorColumn, 1);
        return grid;
    }

    private StackPanel BuildBatchHeader(WallpaperInfo[] wallpapers, Brush secondaryBrush)
    {
        var header = new StackPanel { Spacing = 8 };
        var strip = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var cardBg = ReviewSetVisuals.ResolveCardBrush();
        int shown = Math.Min(MaxBatchThumbs, wallpapers.Length);

        for (int i = 0; i < shown; i++)
        {
            var thumbImage = new Image { Stretch = Stretch.Uniform };
            var placeholder = new FontIcon { Glyph = "\uEB9F", FontSize = 18, Foreground = secondaryBrush };
            var inner = new Grid();
            inner.Children.Add(placeholder);
            inner.Children.Add(thumbImage);

            var tile = new Border
            {
                Width = BatchThumbSize,
                Height = BatchThumbSize,
                CornerRadius = new CornerRadius(6),
                Background = cardBg,
                BorderBrush = cardBg,
                BorderThickness = new Thickness(1.5),
                Margin = i == 0 ? new Thickness(0) : new Thickness(-12, 0, 0, 0),
                Child = inner
            };
            Canvas.SetZIndex(tile, shown - i);
            strip.Children.Add(tile);
            _batchImages.Add(thumbImage);
            LoadBatchThumb(thumbImage, placeholder, wallpapers[i].PreviewPath);
        }

        if (wallpapers.Length > shown)
        {
            var moreBadge = new Border
            {
                CornerRadius = ReviewSetVisuals.ResolveBadgeCornerRadius(),
                Background = ReviewSetVisuals.ResolveCoverBadgeBackgroundBrush(),
                Padding = new Thickness(7, 3, 7, 3),
                Margin = new Thickness(8, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = $"+{wallpapers.Length - shown:N0}",
                    FontSize = 12,
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                    Foreground = ReviewSetVisuals.ResolveCoverBadgeForegroundBrush()
                }
            };
            strip.Children.Add(moreBadge);
        }

        _nameText.Text = UiText.Format($"将为 {wallpapers.Length:N0} 张壁纸添加标签");
        ToolTipService.SetToolTip(_nameText, _nameText.Text);
        header.Children.Add(strip);
        header.Children.Add(_nameText);
        return header;
    }

    private async void LoadBatchThumb(Image image, FontIcon placeholder, string? previewPath)
    {
        if (_closed || string.IsNullOrWhiteSpace(previewPath)) return;
        using var cts = new CancellationTokenSource();
        var token = cts.Token;
        _batchCts.Add(cts);
        try
        {
            int decodePx = ReviewSetVisuals.ComputeDecodeWidth(BatchThumbSize, _root, minPx: 80, maxPx: 144);
            bool ok = await ReviewSetVisuals.LoadSquareThumbnailAsync(
                image, previewPath, decodePx, token, _imageCache, () => !_closed);
            if (!_closed && !token.IsCancellationRequested)
                placeholder.Visibility = ok ? Visibility.Collapsed : Visibility.Visible;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine($"ClassificationTagEditor batch thumb skipped: {ex.Message}");
        }
        finally
        {
            _batchCts.Remove(cts);
        }
    }

    private void LoadActiveItem(WallpaperInfo wallpaper, string? reviewRevision)
    {
        _activeWallpaper = wallpaper;
        _reviewRevision = reviewRevision;
        _resetRequested = false;
        _hasOverrides = !_isReviewMode && !_batch && _viewModel.HasWallpaperTagOverrides(wallpaper);

        bool CanChoose(ClassificationTag tag) => _isReviewMode
            ? ReviewLabel.IsReviewable(tag.Key)
            : WallpaperTagOverrides.CanEdit(tag.Key);

        _selected.Clear();
        if (!_batch)
        {
            foreach (var tag in _viewModel.ClassificationTags(wallpaper).Where(CanChoose))
                _selected[tag.Key] = tag;
        }
        _original.Clear();
        foreach (var key in _selected.Keys) _original.Add(key);

        if (!_batch)
        {
            _nameText.Text = wallpaper.DisplayName;
            ToolTipService.SetToolTip(_nameText, _nameText.Text);
            string meta = ReviewSetVisuals.FormatWallpaperMeta(wallpaper);
            _metaText.Text = meta;
            _metaText.Visibility = meta.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            string? origin = WallpaperContentRatings.FormatOriginNote(wallpaper);
            _ratingOriginText.Text = origin ?? "";
            _ratingOriginText.Visibility = origin is null ? Visibility.Collapsed : Visibility.Visible;
            _activeRatingSuggestion = _isReviewMode ? _viewModel.RatingSuggestionOf(wallpaper) : null;
            if (_activeRatingSuggestion is { } rs)
            {
                _ratingSuggestionText.Text = rs.IsManualConflict
                    ? UiText.Format($"AI 分级建议：{rs.Reason}（当前手动：{WallpaperContentRatings.DisplayName(rs.WorkshopMappedRating)} → 建议：{WallpaperContentRatings.DisplayName(rs.ProposedRating)}）")
                    : UiText.Format($"分级降级建议：{rs.Reason}");
                _acceptRatingSuggestion.Content = UiText.Format($"采纳建议分级（{WallpaperContentRatings.DisplayName(rs.ProposedRating)}）");
                _acceptRatingSuggestion.IsChecked = false;
                _ratingSuggestionBanner.Visibility = Visibility.Visible;
            }
            else
            {
                _acceptRatingSuggestion.IsChecked = false;
                _ratingSuggestionBanner.Visibility = Visibility.Collapsed;
            }
            LoadSingleCoverAsync(wallpaper.PreviewPath);
        }

        _search.Text = "";
        _createPanel.Visibility = Visibility.Collapsed;
        _reset.Visibility = _hasOverrides ? Visibility.Visible : Visibility.Collapsed;
        ShowError(null);
        UpdateReviewChrome();
        Refresh();
    }

    private async void LoadSingleCoverAsync(string? previewPath)
    {
        CancelPreviewLoads();
        _coverImage.Source = null;
        _coverImage.Stretch = Stretch.Uniform;
        _coverPlaceholder.Visibility = Visibility.Visible;

        if (_closed || string.IsNullOrWhiteSpace(previewPath)) return;
        using var cts = new CancellationTokenSource();
        var token = cts.Token;
        _previewCts = cts;
        try
        {
            int decodePx = ReviewSetVisuals.ComputeDecodeWidth(CoverSize, _root, minPx: 160, maxPx: 400);
            bool ok = await ReviewSetVisuals.LoadSquareThumbnailAsync(
                _coverImage, previewPath, decodePx, token, _imageCache, () => !_closed && ReferenceEquals(_previewCts, cts));
            if (!_closed && ReferenceEquals(_previewCts, cts) && !token.IsCancellationRequested)
                _coverPlaceholder.Visibility = ok ? Visibility.Collapsed : Visibility.Visible;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine($"ClassificationTagEditor cover load skipped: {ex.Message}");
        }
        finally
        {
            if (ReferenceEquals(_previewCts, cts))
                _previewCts = null;
        }
    }

    private void UpdateReviewChrome()
    {
        if (!_isReviewMode || _progressText is null || _prevButton is null || _nextButton is null)
            return;
        int total = Math.Max(1, _reviewQueue.Count);
        int displayIndex = Math.Clamp(_reviewIndex + 1, 1, total);
        _progressText.Text = $"{displayIndex} / {total}";
        _prevButton.IsEnabled = _reviewIndex > 0;
        _nextButton.IsEnabled = _reviewIndex < _reviewQueue.Count - 1;
        _dialog.PrimaryButtonText = _reviewQueue.Count > 1
            ? UiText.Get("确认并下一张")
            : UiText.Get("确认标签");
    }

    private void NavigateReview(int delta)
    {
        if (!_isReviewMode || _reviewQueue.Count <= 1) return;
        int target = Math.Clamp(_reviewIndex + delta, 0, _reviewQueue.Count - 1);
        if (target == _reviewIndex) return;

        int step = delta < 0 ? -1 : 1;
        for (int i = target; i >= 0 && i < _reviewQueue.Count; i += step)
        {
            var candidate = _reviewQueue[i];
            if (_viewModel.ReviewRevisionOf(candidate) is { } rev)
            {
                _reviewIndex = i;
                LoadActiveItem(candidate, rev);
                _search.Focus(FocusState.Programmatic);
                return;
            }
        }
    }

    private bool AdvanceAfterRemoveCurrent()
    {
        if (_reviewQueue.Count == 0) return false;
        _reviewIndex = Math.Clamp(_reviewIndex, 0, _reviewQueue.Count - 1);
        for (int i = _reviewIndex; i < _reviewQueue.Count; i++)
        {
            var candidate = _reviewQueue[i];
            if (_viewModel.ReviewRevisionOf(candidate) is { } rev)
            {
                _reviewIndex = i;
                LoadActiveItem(candidate, rev);
                _search.Focus(FocusState.Programmatic);
                return true;
            }
        }
        for (int i = Math.Min(_reviewIndex - 1, _reviewQueue.Count - 1); i >= 0; i--)
        {
            var candidate = _reviewQueue[i];
            if (_viewModel.ReviewRevisionOf(candidate) is { } rev)
            {
                _reviewIndex = i;
                LoadActiveItem(candidate, rev);
                _search.Focus(FocusState.Programmatic);
                return true;
            }
        }
        return false;
    }

    private void OnDialogOpened(ContentDialog sender, ContentDialogOpenedEventArgs args) =>
        _search.Focus(FocusState.Programmatic);

    private void OnDialogClosed(ContentDialog sender, ContentDialogClosedEventArgs args)
    {
        _closed = true;
        CancelPreviewLoads();
        _coverImage.Source = null;
        foreach (var img in _batchImages)
            ReviewSetVisuals.CancelAndClearImage(img);
        _batchImages.Clear();
        _current.Items.Clear();
        _results.Items.Clear();

        _dialog.Opened -= OnDialogOpened;
        _dialog.Closed -= OnDialogClosed;
        _dialog.PrimaryButtonClick -= Save;
        _dialog.SecondaryButtonClick -= OnSkipClick;
        _dialog.PreviewKeyDown -= OnDialogPreviewKeyDown;
        _search.TextChanged -= OnSearchTextChanged;
        _search.KeyDown -= OnSearchKeyDown;
        _create.Click -= OnCreateToggleClick;
        _newKind.SelectionChanged -= OnNewKindSelectionChanged;
        _reset.Click -= OnResetClick;
    }

    private void OnDialogPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (!_isReviewMode || e.Key is not (VirtualKey.Left or VirtualKey.Right)) return;
        bool altDown = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Menu)
            .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
        var focused = FocusManager.GetFocusedElement(_root);
        bool inEditable = focused is TextBox or ComboBox or ComboBoxItem or ListViewItem;
        if (!altDown && inEditable) return;

        e.Handled = true;
        NavigateReview(e.Key == VirtualKey.Left ? -1 : 1);
    }

    private void OnSkipClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        if (!_isReviewMode || _reviewQueue.Count <= 1 || _reviewIndex >= _reviewQueue.Count - 1)
            return;
        args.Cancel = true;
        NavigateReview(1);
    }

    private void OnSearchTextChanged(object sender, TextChangedEventArgs e)
    {
        ShowError(null);
        _createPanel.Visibility = Visibility.Collapsed;
        RefreshResults();
    }

    private void OnSearchKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter) return;
        string query = TextKey.Normalize(_search.Text);
        if (query.Length == 0) return;

        var topMatch = _catalog.Values
            .Where(tag => !_selected.ContainsKey(tag.Key) && WallpaperTagOverrides.Matches(tag, query))
            .OrderByDescending(tag => WallpaperTagOverrides.MatchesName(tag, query))
            .ThenBy(tag => tag.Key.Kind)
            .ThenBy(tag => tag.Name)
            .FirstOrDefault();

        if (topMatch is not null)
        {
            e.Handled = true;
            _search.Text = "";
            Add(topMatch);
        }
        else if (_create.Visibility == Visibility.Visible)
        {
            e.Handled = true;
            _createPanel.Visibility = Visibility.Visible;
            _newKind.Focus(FocusState.Programmatic);
        }
    }

    private void OnCreateToggleClick(object sender, RoutedEventArgs e)
    {
        _createPanel.Visibility = _createPanel.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
        if (_createPanel.Visibility == Visibility.Visible) _newKind.Focus(FocusState.Programmatic);
    }

    private void OnNewKindSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        ShowError(null);
        RefreshParentChoices();
    }

    private void OnResetClick(object sender, RoutedEventArgs e)
    {
        _selected.Clear();
        foreach (var tag in _viewModel.AutomaticWallpaperTags(_activeWallpaper)) _selected[tag.Key] = tag;
        _resetRequested = true;
        ShowError(null);
        Refresh();
    }

    private void CancelPreviewLoads()
    {
        if (_previewCts is { } cts)
        {
            _previewCts = null;
            SafeCancel(cts);
        }
        if (_batchCts.Count > 0)
        {
            var snapshot = _batchCts.ToArray();
            _batchCts.Clear();
            foreach (var batchCts in snapshot)
                SafeCancel(batchCts);
        }
    }

    private static void SafeCancel(CancellationTokenSource cts)
    {
        try { cts.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    private void Refresh()
    {
        _currentHeading.Text = _batch
            ? UiText.Format($"要添加的标签（{_selected.Count}）")
            : UiText.Format($"当前标签（{_selected.Count}）");
        SetRows(_current, _selected.Values.OrderBy(tag => tag.Key.Kind).ThenBy(tag => tag.Name),
            UiText.Get("移除"), Remove, isAdd: false, showEvidence: _isReviewMode);
        _currentFrame.Visibility = _selected.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        _empty.Visibility = _selected.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        _reset.IsEnabled = !_resetRequested;
        _dialog.IsPrimaryButtonEnabled = _isReviewMode || _resetRequested || !_original.SetEquals(_selected.Keys);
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
        SetRows(_results, results, UiText.Get("加入"), Add, isAdd: true);
        _resultsFrame.Visibility = results.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        FitTagRows(_current);
        FitTagRows(_results);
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
            ShowError(UiText.Get("请选择角色所属作品。可先搜索并加入作品。"));
            return;
        }
        if (_catalog.Values.Any(tag => tag.Key.Kind == choice.Kind && WallpaperTagOverrides.MatchesName(tag, normalized)
            && (choice.Kind != FacetKind.Character || WallpaperTagOverrides.ParentWork(tag.Key) == work?.Key)))
        {
            ShowError(UiText.Get("已有这个标签，可从搜索结果加入或在当前标签中查看。"));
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
        try
        {
            if (_isReviewMode && _reviewRevision is not null)
            {
                ArchiveRating? acceptedRating = _activeRatingSuggestion is { } rs && _acceptRatingSuggestion.IsChecked == true
                    ? rs.ProposedRating
                    : null;
                _viewModel.ConfirmWallpaperReview(_activeWallpaper, _reviewRevision, _original, _selected, acceptedRating);
                if (_reviewIndex >= 0 && _reviewIndex < _reviewQueue.Count)
                    _reviewQueue.RemoveAt(_reviewIndex);
                if (AdvanceAfterRemoveCurrent())
                    args.Cancel = true;
            }
            else if (_batch) AddedToCount = _viewModel.AddWallpaperTags(_wallpapers, _selected.Values);
            else _viewModel.SaveWallpaperTags(_activeWallpaper, _original, _selected, _resetRequested);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException)
        {
            args.Cancel = true;
            ShowError(UiText.Format($"保存失败。{ex.Message}"));
        }
    }

    private void ShowError(string? message)
    {
        _error.Text = message ?? "";
        _error.Visibility = message is null ? Visibility.Collapsed : Visibility.Visible;
        if (message is not null) _error.StartBringIntoView();
    }

    private static ListView TagList() => new()
    {
        SelectionMode = ListViewSelectionMode.None,
        Padding = new Thickness(0)
    };

    // A long label or review evidence can wrap. Measure only the first page,
    // using the row minimum until WinUI has arranged those containers.
    private void FitTagRows(ListView list)
    {
        int count = Math.Min(list.Items.Count, DialogLayout.TagRowLimit(_results.Items.Count > 0));
        Span<double> heights = stackalloc double[count];
        for (int i = 0; i < heights.Length; i++)
            heights[i] = ((ListViewItem)list.Items[i]).ActualHeight;
        double height = DialogLayout.TagListHeight(heights);
        if (list.MaxHeight != height) list.MaxHeight = height;
    }

    private void OnTagRowSizeChanged(object sender, SizeChangedEventArgs args)
    {
        if (_closed || Math.Max(args.PreviousSize.Height, DialogLayout.TagRowHeight) ==
                       Math.Max(args.NewSize.Height, DialogLayout.TagRowHeight)) return;
        if (ItemsControl.ItemsControlFromItemContainer((ListViewItem)sender) is ListView list)
            FitTagRows(list);
    }

    private static Style WithButtonTip(Style? baseStyle, string description)
    {
        var style = new Style(typeof(Button)) { BasedOn = baseStyle };
        style.Setters.Add(new Setter(ToolTipService.ToolTipProperty, description));
        return style;
    }

    private void SetRows(ListView list, IEnumerable<ClassificationTag> tags, string action, Action<ClassificationTag> apply,
        bool isAdd, bool showEvidence = false)
    {
        list.Items.Clear();
        int firstPage = DialogLayout.TagRowLimit(sharingSpace: isAdd);
        Brush secondary = ReviewSetVisuals.ResolveSecondaryMetaBrush();
        foreach (var tag in tags)
        {
            var label = new TextBlock
            {
                Text = tag.Name,
                FontSize = 13,
                TextWrapping = TextWrapping.Wrap,
                MaxLines = 2,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            ToolTipService.SetToolTip(label, tag.Name);
            string kind = MainPage.FacetName(tag.Key.Kind);
            var type = new TextBlock
            {
                Text = showEvidence && !string.IsNullOrWhiteSpace(tag.Evidence) ? $"{kind} · {tag.Evidence}" : kind,
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                Foreground = secondary
            };
            var text = new StackPanel { Spacing = 1 };
            text.Children.Add(label);
            text.Children.Add(type);
            var button = new Button { Content = action, VerticalAlignment = VerticalAlignment.Center };
            AutomationProperties.SetName(button, $"{action}「{tag.Name}」");
            ToolTipService.SetToolTip(button, (isAdd, tag.Key.Kind) switch
            {
                (true, FacetKind.Character) => UiText.Get("加上此角色及其所属作品的标签。"),
                (false, FacetKind.Work) => UiText.Get("移除此作品及其角色标签。"),
                (true, _) => UiText.Get("把这个标签加到当前选择。"),
                _ => UiText.Get("从当前选择移除这个标签。")
            });
            button.Click += (_, _) => apply(tag);

            var row = new Grid { ColumnSpacing = 8, Padding = new Thickness(0, 3, 0, 3) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.Children.Add(text);
            row.Children.Add(button);
            Grid.SetColumn(button, 1);
            var item = new ListViewItem
            {
                Content = row,
                MinHeight = DialogLayout.TagRowHeight,
                Margin = new Thickness(0),
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Padding = new Thickness(0, 0, 4, 0),
                IsTabStop = false
            };
            if (list.Items.Count < firstPage) item.SizeChanged += OnTagRowSizeChanged;
            list.Items.Add(item);
        }
    }
}
