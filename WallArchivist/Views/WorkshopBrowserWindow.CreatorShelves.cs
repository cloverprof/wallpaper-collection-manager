using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using WallArchivist.Controls;
using WallArchivist.Services;

namespace WallArchivist.Views;

public sealed partial class WorkshopBrowserWindow
{
    private sealed class CreatorShelfViewModel
    {
        public required WorkshopCreatorSlice Slice { get; init; }
        public required IReadOnlyList<WorkshopBrowseItem> FilteredItems { get; init; }
        public required int HueIndex { get; init; }
        public required string ActiveKeyword { get; init; }
        public required bool IsExpanded { get; init; }
        public required int Columns { get; init; }
    }

    private sealed class CreatorShelfHolder
    {
        public required StackPanel Root { get; init; }
        public required Border SealBorder { get; init; }
        public required Grid MosaicGrid { get; init; }
        public required Image[] MosaicImages { get; init; }
        public required TextBlock SealMonogram { get; init; }
        public required TextBlock NameText { get; init; }
        public required Ellipse HueDot { get; init; }
        public required TextBlock MetaText { get; init; }
        public required Button ExpandButton { get; init; }
        public required TextBlock ExpandLabel { get; init; }
        public required FontIcon ExpandIcon { get; init; }
        public required Button OpenAuthorButton { get; init; }
        public required ItemsRepeater CardsRepeater { get; init; }
        public required FixedSquareGridLayout GridLayout { get; init; }
        public required BrowserCardFactory CardFactory { get; init; }
        public required ResettableObservableCollection<WorkshopBrowseItem> Items { get; init; }
        public required StackPanel StatePanel { get; init; }
        public required TextBlock StateText { get; init; }
        public required Button StateActionButton { get; init; }
        public CreatorShelfViewModel? BoundModel { get; set; }
        public DateTimeOffset? RateLimitReadyUtc { get; set; }
    }

    private sealed class CreatorShelfFactory(WorkshopBrowserWindow owner) : IElementFactory
    {
        private readonly Stack<CreatorShelfHolder> _pool = new();

        public UIElement GetElement(ElementFactoryGetArgs args)
        {
            var holder = _pool.TryPop(out var spare) ? spare : owner.CreateCreatorShelfElement();
            if (args.Data is CreatorShelfViewModel vm)
            {
                owner._realizedShelves.Add(holder);
                owner.BindCreatorShelf(holder, vm);
            }
            return holder.Root;
        }

        public void RecycleElement(ElementFactoryRecycleArgs args)
        {
            if (args.Element is not StackPanel { Tag: CreatorShelfHolder holder }) return;
            owner.DetachCreatorShelf(holder);
            owner._realizedShelves.Remove(holder);
            if (!owner._isClosed && _pool.Count < 5)
                _pool.Push(holder);
        }

        public void Clear()
        {
            foreach (var holder in _pool)
                owner.DetachCreatorShelf(holder);
            _pool.Clear();
        }
    }

    private readonly ResettableObservableCollection<CreatorShelfViewModel> _creatorShelves = [];
    private readonly HashSet<CreatorShelfHolder> _realizedShelves = [];
    private readonly Dictionary<ulong, DateTimeOffset> _rateLimitReadyByAuthor = [];
    private CreatorShelfFactory? _creatorShelfFactory;
    private ulong _expandedShelfAuthorId;
    private DispatcherTimer? _shelfRateLimitTimer;

    private IEnumerable<WorkshopBrowseItem> EnumerateVisibleFolderShelfItems()
    {
        for (int i = 0; i < _creatorShelves.Count; i++)
        {
            var vm = _creatorShelves[i];
            int take = vm.IsExpanded ? Math.Min(vm.FilteredItems.Count, 30) : Math.Min(vm.FilteredItems.Count, vm.Columns);
            for (int k = 0; k < take; k++)
                yield return vm.FilteredItems[k];
        }
    }

    private void InitializeCreatorShelves()
    {
        _creatorShelfFactory = new CreatorShelfFactory(this);
        CreatorShelvesRepeater.Layout = new StackLayout { Spacing = 24 };
        CreatorShelvesRepeater.ItemTemplate = _creatorShelfFactory;
        CreatorShelvesRepeater.ItemsSource = _creatorShelves;
    }

    private void ApplyCreatorShelvesTheme()
    {
        foreach (var holder in _realizedShelves)
        {
            holder.NameText.Foreground = _textPrimaryBrush;
            holder.MetaText.Foreground = _textSecondaryBrush;
            holder.ExpandButton.Foreground = _textPrimaryBrush;
            holder.OpenAuthorButton.Foreground = _textPrimaryBrush;
            holder.StateText.Foreground = _textSecondaryBrush;
            holder.StateActionButton.Background = _cardBrush;
            holder.StateActionButton.BorderBrush = _borderHairlineBrush;
            holder.StateActionButton.Foreground = _textPrimaryBrush;
        }
    }

    private void UpdateCreatorShelvesGeometry(int columns, double itemWidth, double itemHeight, double gap)
    {
        foreach (var holder in _realizedShelves)
        {
            holder.GridLayout.SetGeometry(columns, itemWidth, itemHeight, gap);
            if (holder.BoundModel is { } vm && vm.Columns != columns && !vm.IsExpanded)
            {
                var nextVisible = vm.FilteredItems.Take(columns).ToArray();
                holder.Items.ReplaceAll(nextVisible);
            }
        }
    }

    private void RenderCreatorShelves(WorkshopMultiCreatorPage multiPage)
    {
        // Ensure grid geometry reflects live viewport width even when CardsScrollViewer is collapsed (cold-start/resize/maximize).
        double liveWidth = ResolveGalleryAvailableWidth();
        if (liveWidth >= 1)
            UpdateCardGridLayout(liveWidth);

        int cols = _cardsLayout.Columns;
        string kw = (SearchInput.Text ?? "").Trim();
        var models = new List<CreatorShelfViewModel>(multiPage.Slices.Count);

        bool anyRateLimited = false;
        for (int i = 0; i < multiPage.Slices.Count; i++)
        {
            var slice = multiPage.Slices[i];
            if (slice.State == WorkshopCreatorSliceState.RateLimited)
            {
                anyRateLimited = true;
                if (!_rateLimitReadyByAuthor.ContainsKey(slice.AuthorId))
                {
                    int waitSec = Math.Max(1, (int)Math.Ceiling((slice.RetryAfter ?? TimeSpan.FromSeconds(30)).TotalSeconds));
                    _rateLimitReadyByAuthor[slice.AuthorId] = DateTimeOffset.UtcNow.AddSeconds(waitSec);
                }
            }
            else
            {
                _rateLimitReadyByAuthor.Remove(slice.AuthorId);
            }
            var localFiltered = FilterSliceItemsLocally(slice.Items);
            models.Add(new CreatorShelfViewModel
            {
                Slice = slice,
                FilteredItems = localFiltered,
                HueIndex = GetCreatorHueIndex(slice.AuthorId),
                ActiveKeyword = kw,
                IsExpanded = _expandedShelfAuthorId == slice.AuthorId,
                Columns = cols
            });
        }

        _creatorShelves.ReplaceAll(models);
        CreatorShelvesScroll.Visibility = Visibility.Visible;
        EmptyStatePanel.Visibility = Visibility.Collapsed;

        if (anyRateLimited) StartShelfRateLimitTimer();
        else StopShelfRateLimitTimer();
    }

    private void RefreshCreatorShelvesAfterLocalFilter()
    {
        if (_lastMultiCreatorPage is null || _creatorViewMode != WorkshopCreatorViewMode.Folders) return;
        RenderCreatorShelves(_lastMultiCreatorPage);
    }

    private List<WorkshopBrowseItem> FilterSliceItemsLocally(IReadOnlyList<WorkshopBrowseItem> sliceItems) =>
        WorkshopBrowseSessionHelper.FilterVisibleItems(
            sliceItems,
            _ratingFilter,
            _hideLocallyInstalled,
            _options.IsLocallyInstalled,
            BuildFileSizeFilter());

    private CreatorShelfHolder CreateCreatorShelfElement()
    {
        // 40x40 radius 8 2x2 mosaic seal (from already-decoded thumbnails only; 0 decode / 0 request)
        var mosaicImages = new Image[4];
        var mosaicGrid = new Grid { ColumnSpacing = 1, RowSpacing = 1 };
        mosaicGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        mosaicGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        mosaicGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        mosaicGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        for (int idx = 0; idx < 4; idx++)
        {
            var img = new Image { Stretch = Stretch.UniformToFill };
            Grid.SetRow(img, idx / 2);
            Grid.SetColumn(img, idx % 2);
            mosaicGrid.Children.Add(img);
            mosaicImages[idx] = img;
        }

        var sealMonogram = new TextBlock
        {
            FontSize = 15,
            FontWeight = FontWeights.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };

        var sealBorder = new Border
        {
            Width = 40,
            Height = 40,
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            BorderBrush = _borderHairlineBrush,
            VerticalAlignment = VerticalAlignment.Center,
            Child = new Grid { Children = { sealMonogram, mosaicGrid } }
        };

        var nameText = new TextBlock
        {
            FontSize = 15,
            LineHeight = 21,
            FontWeight = FontWeights.SemiBold,
            CharacterSpacing = -10,
            IsTextSelectionEnabled = true,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Foreground = _textPrimaryBrush,
            VerticalAlignment = VerticalAlignment.Center
        };
        AutomationProperties.SetHeadingLevel(nameText, AutomationHeadingLevel.Level2);

        var hueDot = new Ellipse
        {
            Width = 8,
            Height = 8,
            VerticalAlignment = VerticalAlignment.Center
        };

        var metaText = new TextBlock
        {
            FontSize = 12,
            LineHeight = 18,
            Foreground = _textSecondaryBrush,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        };
        Typography.SetNumeralAlignment(metaText, FontNumeralAlignment.Tabular);

        var titleLine = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { nameText, hueDot, metaText }
        };

        var expandLabel = new TextBlock { FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
        var expandIcon = new FontIcon { Glyph = "\uE70D", FontSize = 10, VerticalAlignment = VerticalAlignment.Center };
        var expandBtn = new Button
        {
            Style = (Style)Root.Resources["WsGhostButtonStyle"],
            Height = 32,
            CornerRadius = new CornerRadius(6),
            Foreground = _textPrimaryBrush,
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 5,
                Children = { expandLabel, expandIcon }
            }
        };

        var openAuthorBtn = new Button
        {
            Style = (Style)Root.Resources["WsGhostButtonStyle"],
            Height = 32,
            CornerRadius = new CornerRadius(6),
            Foreground = _textPrimaryBrush,
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 5,
                Children =
                {
                    new TextBlock { Text = UiText.Get("进入作者页"), FontSize = 12, VerticalAlignment = VerticalAlignment.Center },
                    new FontIcon { Glyph = "\uE76C", FontSize = 10, VerticalAlignment = VerticalAlignment.Center }
                }
            }
        };
        NameAction(openAuthorBtn, UiText.Get("进入作者页"));

        var headerGrid = new Grid { Height = 44, ColumnSpacing = 10 };
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        headerGrid.Children.Add(sealBorder);
        Grid.SetColumn(titleLine, 1);
        headerGrid.Children.Add(titleLine);
        Grid.SetColumn(expandBtn, 2);
        headerGrid.Children.Add(expandBtn);
        Grid.SetColumn(openAuthorBtn, 3);
        headerGrid.Children.Add(openAuthorBtn);

        var gridLayout = new FixedSquareGridLayout();
        gridLayout.SetGeometry(_cardsLayout.Columns, _cardsLayout.ItemWidth, _cardsLayout.ItemHeight, _cardsLayout.Gap);
        var cardFactory = new BrowserCardFactory(this, poolCap: 8);
        var items = new ResettableObservableCollection<WorkshopBrowseItem>();

        var innerRepeater = new ItemsRepeater
        {
            Layout = gridLayout,
            ItemTemplate = cardFactory,
            ItemsSource = items,
            VerticalCacheLength = 0.5
        };

        var stateText = new TextBlock
        {
            FontSize = 13,
            LineHeight = 20,
            Foreground = _textSecondaryBrush,
            VerticalAlignment = VerticalAlignment.Center
        };
        var stateActionBtn = new Button
        {
            Height = 32,
            Padding = new Thickness(12, 0, 12, 0),
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            FontSize = 12,
            Background = _cardBrush,
            BorderBrush = _borderHairlineBrush,
            Foreground = _textPrimaryBrush
        };
        var statePanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 10,
            Margin = new Thickness(50, 4, 0, 4),
            Visibility = Visibility.Collapsed,
            Children = { stateText, stateActionBtn }
        };

        var root = new StackPanel { Spacing = 8 };
        root.Children.Add(headerGrid);
        root.Children.Add(innerRepeater);
        root.Children.Add(statePanel);

        var holder = new CreatorShelfHolder
        {
            Root = root,
            SealBorder = sealBorder,
            MosaicGrid = mosaicGrid,
            MosaicImages = mosaicImages,
            SealMonogram = sealMonogram,
            NameText = nameText,
            HueDot = hueDot,
            MetaText = metaText,
            ExpandButton = expandBtn,
            ExpandLabel = expandLabel,
            ExpandIcon = expandIcon,
            OpenAuthorButton = openAuthorBtn,
            CardsRepeater = innerRepeater,
            GridLayout = gridLayout,
            CardFactory = cardFactory,
            Items = items,
            StatePanel = statePanel,
            StateText = stateText,
            StateActionButton = stateActionBtn
        };
        root.Tag = holder;

        expandBtn.Click += (_, _) =>
        {
            if (holder.BoundModel is not { } vm) return;
            UiSoundService.Shared.Play(UiSoundCue.Tap);
            // Accordion: only one shelf expanded at a time (§3.6 D).
            _expandedShelfAuthorId = _expandedShelfAuthorId == vm.Slice.AuthorId ? 0 : vm.Slice.AuthorId;
            if (_lastMultiCreatorPage is not null)
                RenderCreatorShelves(_lastMultiCreatorPage);
        };

        openAuthorBtn.Click += (_, _) =>
        {
            if (holder.BoundModel is not { } vm) return;
            UiSoundService.Shared.Play(UiSoundCue.Tap);
            // Drill into single-author AuthorPublished view keeping keyword and filters (§3.6 D).
            OpenAuthorView(vm.Slice.AuthorId, vm.Slice.Name);
        };

        stateActionBtn.Click += (_, _) => OnShelfStateActionClick(holder);

        return holder;
    }

    private void BindCreatorShelf(CreatorShelfHolder holder, CreatorShelfViewModel vm)
    {
        holder.BoundModel = vm;
        var slice = vm.Slice;
        string name = !string.IsNullOrWhiteSpace(slice.Name)
            ? slice.Name!
            : slice.AuthorId.ToString(CultureInfo.InvariantCulture);

        holder.NameText.Text = name;
        holder.HueDot.Fill = _creatorHueBrushes[vm.HueIndex];
        holder.SealBorder.Background = _creatorHueTintBrushes[vm.HueIndex];
        holder.SealMonogram.Foreground = _creatorHueBrushes[vm.HueIndex];
        holder.SealMonogram.Text = GetMonogram(name);

        // 2x2 mosaic from already-decoded static thumbnails (0 new requests / 0 decodes).
        int mosaicCount = 0;
        for (int i = 0; i < vm.FilteredItems.Count && mosaicCount < 4; i++)
        {
            if (TryGetStaticCardThumbnail(vm.FilteredItems[i].Id) is { } thumb)
                holder.MosaicImages[mosaicCount++].Source = thumb;
        }
        for (int k = mosaicCount; k < 4; k++)
            holder.MosaicImages[k].Source = null;
        holder.MosaicGrid.Visibility = mosaicCount > 0 ? Visibility.Visible : Visibility.Collapsed;
        holder.SealMonogram.Visibility = mosaicCount > 0 ? Visibility.Collapsed : Visibility.Visible;

        holder.GridLayout.SetGeometry(_cardsLayout.Columns, _cardsLayout.ItemWidth, _cardsLayout.ItemHeight, _cardsLayout.Gap);

        int totalFiltered = vm.FilteredItems.Count;
        bool hasItems = totalFiltered > 0;
        bool canExpand = totalFiltered > vm.Columns;

        holder.ExpandButton.Visibility = canExpand ? Visibility.Visible : Visibility.Collapsed;
        holder.ExpandLabel.Text = vm.IsExpanded ? UiText.Get("收起") : UiText.Get("展开");
        holder.ExpandIcon.Glyph = vm.IsExpanded ? "\uE70E" : "\uE70D";
        NameAction(holder.ExpandButton, holder.ExpandLabel.Text);

        holder.OpenAuthorButton.Visibility = slice.State == WorkshopCreatorSliceState.PrivateProfile
            ? Visibility.Collapsed
            : Visibility.Visible;

        if (slice.State == WorkshopCreatorSliceState.PrivateProfile)
        {
            holder.MetaText.Text = UiText.Get("资料私密");
            holder.CardsRepeater.Visibility = Visibility.Collapsed;
            holder.Items.ReplaceAll([]);
            holder.StatePanel.Visibility = Visibility.Visible;
            holder.StateText.Text = UiText.Get("资料私密或没有公开的 WE 作品");
            holder.StateActionButton.Content = UiText.Get("在浏览器打开主页");
            holder.StateActionButton.IsEnabled = true;
            holder.StateActionButton.Visibility = Visibility.Visible;
            holder.RateLimitReadyUtc = null;
        }
        else if (slice.State == WorkshopCreatorSliceState.RateLimited && !hasItems)
        {
            if (!_rateLimitReadyByAuthor.TryGetValue(slice.AuthorId, out var readyUtc))
            {
                int waitSecInit = Math.Max(1, (int)Math.Ceiling((slice.RetryAfter ?? TimeSpan.FromSeconds(30)).TotalSeconds));
                readyUtc = DateTimeOffset.UtcNow.AddSeconds(waitSecInit);
                _rateLimitReadyByAuthor[slice.AuthorId] = readyUtc;
            }
            int remainingSec = (int)Math.Ceiling((readyUtc - DateTimeOffset.UtcNow).TotalSeconds);
            holder.CardsRepeater.Visibility = Visibility.Collapsed;
            holder.Items.ReplaceAll([]);
            holder.StatePanel.Visibility = Visibility.Visible;
            holder.StateActionButton.Content = UiText.Get("重试");
            holder.StateActionButton.Visibility = Visibility.Visible;
            if (remainingSec > 0)
            {
                holder.RateLimitReadyUtc = readyUtc;
                holder.MetaText.Text = UiText.Format($"限流中 · {remainingSec} 秒后可重试");
                holder.StateText.Text = holder.MetaText.Text;
                holder.StateActionButton.IsEnabled = false;
            }
            else
            {
                holder.RateLimitReadyUtc = null;
                holder.MetaText.Text = UiText.Get("重试");
                holder.StateText.Text = UiText.Get("重试");
                holder.StateActionButton.IsEnabled = true;
            }
        }
        else if (slice.State == WorkshopCreatorSliceState.Failed && !hasItems)
        {
            string code = slice.Diagnostic?.CodeChipText ?? WorkshopErrorCodes.WorkshopUnknown;
            holder.MetaText.Text = code;
            holder.CardsRepeater.Visibility = Visibility.Collapsed;
            holder.Items.ReplaceAll([]);
            holder.StatePanel.Visibility = Visibility.Visible;
            holder.StateText.Text = slice.Diagnostic?.Message ?? UiText.Get("加载失败");
            holder.StateActionButton.Content = UiText.Get("重试");
            holder.StateActionButton.IsEnabled = true;
            holder.StateActionButton.Visibility = Visibility.Visible;
            holder.RateLimitReadyUtc = null;
        }
        else if (!hasItems)
        {
            holder.MetaText.Text = UiText.Format($"{slice.AuthorTotal} 件 · 本页匹配 {0}");
            holder.CardsRepeater.Visibility = Visibility.Collapsed;
            holder.Items.ReplaceAll([]);
            holder.StatePanel.Visibility = Visibility.Visible;
            holder.StateText.Text = vm.ActiveKeyword.Length > 0
                ? UiText.Format($"没有匹配「{vm.ActiveKeyword}」的作品")
                : UiText.Get("未找到符合条件的壁纸");
            holder.StateActionButton.Content = UiText.Get("只看该作者全部作品");
            holder.StateActionButton.IsEnabled = true;
            holder.StateActionButton.Visibility = Visibility.Visible;
            holder.RateLimitReadyUtc = null;
        }
        else
        {
            holder.MetaText.Text = UiText.Format($"{slice.AuthorTotal} 件 · 本页匹配 {totalFiltered}");
            holder.StatePanel.Visibility = Visibility.Collapsed;
            holder.CardsRepeater.Visibility = Visibility.Visible;
            holder.RateLimitReadyUtc = null;
            int takeCount = vm.IsExpanded ? Math.Min(totalFiltered, 30) : Math.Min(totalFiltered, vm.Columns);
            var sliceToShow = new WorkshopBrowseItem[takeCount];
            for (int i = 0; i < takeCount; i++) sliceToShow[i] = vm.FilteredItems[i];
            holder.Items.ReplaceAll(sliceToShow);
        }
    }

    private void OnShelfStateActionClick(CreatorShelfHolder holder)
    {
        if (holder.BoundModel is not { } vm) return;
        var slice = vm.Slice;
        if (slice.State == WorkshopCreatorSliceState.PrivateProfile)
        {
            string url = $"https://steamcommunity.com/profiles/{slice.AuthorId}/myworkshopfiles/?appid=431960";
            ShellOpenHelper.TryOpenUrl(url, out _);
        }
        else if (slice.State is WorkshopCreatorSliceState.RateLimited or WorkshopCreatorSliceState.Failed)
        {
            // Invalidate ONLY the failed/rate-limited author so healthy cached authors are served at 0 cost.
            _rateLimitReadyByAuthor.Remove(slice.AuthorId);
            _multiCreatorCoordinator?.InvalidateAuthor(slice.AuthorId);
            _ = ExecuteBrowseAsync(BuildCurrentQuery(page: 1), pushHistory: false);
        }
        else
        {
            _suppressUiEvents = true;
            try { SearchInput.Text = ""; }
            finally { _suppressUiEvents = false; }
            OnSearchTextChangedForAliases("", resetMultiAlias: true);
            OpenAuthorView(slice.AuthorId, slice.Name);
        }
    }

    private void StartShelfRateLimitTimer()
    {
        if (_shelfRateLimitTimer is null)
        {
            _shelfRateLimitTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _shelfRateLimitTimer.Tick += OnShelfRateLimitTick;
        }
        if (!_shelfRateLimitTimer.IsEnabled)
            _shelfRateLimitTimer.Start();
    }

    private void StopShelfRateLimitTimer()
    {
        if (_shelfRateLimitTimer is null) return;
        _shelfRateLimitTimer.Stop();
    }

    private void OnShelfRateLimitTick(object? sender, object e)
    {
        if (IsClosingOrHidden) { StopShelfRateLimitTimer(); return; }
        bool anyWaiting = false;
        var now = DateTimeOffset.UtcNow;
        foreach (var holder in _realizedShelves)
        {
            if (holder.RateLimitReadyUtc is not { } ready) continue;
            int rem = (int)Math.Ceiling((ready - now).TotalSeconds);
            if (rem <= 0)
            {
                holder.RateLimitReadyUtc = null;
                holder.StateActionButton.IsEnabled = true;
                holder.MetaText.Text = UiText.Get("重试");
                holder.StateText.Text = UiText.Get("重试");
            }
            else
            {
                anyWaiting = true;
                string txt = UiText.Format($"限流中 · {rem} 秒后可重试");
                holder.MetaText.Text = txt;
                holder.StateText.Text = txt;
            }
        }
        if (!anyWaiting) StopShelfRateLimitTimer();
    }

    private void DetachCreatorShelf(CreatorShelfHolder holder)
    {
        holder.BoundModel = null;
        holder.RateLimitReadyUtc = null;
        holder.Items.ReplaceAll([]);
        holder.CardFactory.ClearPooledCoverSources();
        for (int i = 0; i < holder.MosaicImages.Length; i++)
            holder.MosaicImages[i].Source = null;
    }

    private void ClearCreatorShelvesForHide()
    {
        StopShelfRateLimitTimer();
        if (_shelfRateLimitTimer is not null)
        {
            _shelfRateLimitTimer.Tick -= OnShelfRateLimitTick;
            _shelfRateLimitTimer = null;
        }
        _rateLimitReadyByAuthor.Clear();
        // Detach repeater ItemsSource and clear observable collection BEFORE clearing pool
        // so recycled shelves aren't pushed back into the pool and retained while hidden.
        _creatorShelves.ReplaceAll([]);
        CreatorShelvesRepeater.ItemsSource = null;
        foreach (var holder in _realizedShelves)
            DetachCreatorShelf(holder);
        _realizedShelves.Clear();
        _creatorShelfFactory?.Clear();
        CreatorShelvesScroll.Visibility = Visibility.Collapsed;
    }
}
