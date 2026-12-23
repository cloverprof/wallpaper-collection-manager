using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using WallArchivist.Classification;
using WallArchivist.Services;
using Windows.Storage.Streams;
using Windows.System;

namespace WallArchivist.Views;

public sealed partial class WorkshopBrowserWindow
{
    private static WorkshopPreviewPlaybackMode ToPlaybackMode(WorkshopPreviewMotionMode mode) => mode switch
    {
        WorkshopPreviewMotionMode.All => WorkshopPreviewPlaybackMode.All,
        WorkshopPreviewMotionMode.Off => WorkshopPreviewPlaybackMode.Off,
        _ => WorkshopPreviewPlaybackMode.HoverOnly
    };

    private sealed class BoundedPreviewEntry : IDisposable
    {
        public required BitmapImage Bitmap { get; init; }
        public required bool IsAnimatedGif { get; init; }
        public required long AccountedBytes { get; init; }
        private int _disposed;
        public InMemoryRandomAccessStream? BackingStream { get; private set; }
        public bool IsDisposed => Volatile.Read(ref _disposed) != 0 || (IsAnimatedGif && BackingStream is null);

        public BoundedPreviewEntry(InMemoryRandomAccessStream? stream) => BackingStream = stream;

        public void SetPlaying(bool play)
        {
            if (!IsAnimatedGif) return;
            try
            {
                Bitmap.AutoPlay = play;
                if (play) Bitmap.Play();
                else Bitmap.Stop();
            }
            catch (Exception ex) when (ex is COMException or InvalidOperationException or ObjectDisposedException) { }
        }

        public void StopAndDispose()
        {
            SetPlaying(false);
            Dispose();
        }

        public void Dispose()
        {
            Interlocked.Exchange(ref _disposed, 1);
            var stream = BackingStream;
            BackingStream = null;
            if (stream is null) return;
            try { stream.Dispose(); }
            catch (ObjectDisposedException) { }
        }
    }

    private sealed class CardHolder
    {
        public required Border Root { get; init; }
        public required Image Cover { get; init; }
        public required FontIcon CoverFallbackIcon { get; init; }
        public required Border PrivacyScrim { get; init; }
        public required Border StatusBadge { get; init; }
        public required TextBlock StatusText { get; init; }
        public required Border RatingBadge { get; init; }
        public required TextBlock RatingText { get; init; }
        public required Border SelectPlate { get; init; }
        public bool Hovered { get; set; }
        public required CheckBox SelectBox { get; init; }
        public required TextBlock TitleText { get; init; }
        public required TextBlock MetaText { get; init; }
        public required TextBlock AuthorText { get; init; }
        public required TextBlock StatsText { get; init; }
        public WorkshopBrowseItem? BoundItem { get; set; }
        public BoundedPreviewEntry? BoundPreview { get; set; }
        public ulong PinnedGifId { get; set; }
        public CancellationTokenSource? LoadCts { get; set; }
        public CancellationTokenSource? AuthorCts { get; set; }
        public DispatcherTimer? HoverGifTimer { get; set; }
        public int BindGeneration { get; set; }

        public void CancelPreviewLoad()
        {
            HoverGifTimer?.Stop();
            if (LoadCts is not null)
            {
                try { LoadCts.Cancel(); } catch (ObjectDisposedException) { }
                LoadCts.Dispose();
                LoadCts = null;
            }
        }

        public void CancelLoads()
        {
            BindGeneration++;
            CancelPreviewLoad();
            if (AuthorCts is not null)
            {
                try { AuthorCts.Cancel(); } catch (ObjectDisposedException) { }
                AuthorCts.Dispose();
                AuthorCts = null;
            }
        }
    }

    private sealed class BrowserCardFactory : IElementFactory
    {
        private readonly WorkshopBrowserWindow _owner;
        private readonly Stack<UIElement> _pool = new();

        public BrowserCardFactory(WorkshopBrowserWindow owner) => _owner = owner;

        public UIElement GetElement(ElementFactoryGetArgs args)
        {
            Border card = _pool.Count > 0 ? (Border)_pool.Pop() : _owner.CreateCardElement();
            if (card.Tag is CardHolder holder && args.Data is WorkshopBrowseItem item)
            {
                _owner._realizedCards.Add(holder);
                _owner.BindCard(holder, item);
            }
            return card;
        }

        public void RecycleElement(ElementFactoryRecycleArgs args)
        {
            if (args.Element is not Border card || card.Tag is not CardHolder holder) return;
            _owner.DetachCardHolder(holder);
            _owner._realizedCards.Remove(holder);
            if (!_owner._isClosed && _pool.Count < 24)
                _pool.Push(card);
        }

        public void Clear() => _pool.Clear();
    }

    private readonly HashSet<CardHolder> _realizedCards = [];
    private readonly Dictionary<ulong, int> _pinnedGifCounts = new();
    private int _inFlightGifDecodes;
    private int _coverPageEpoch;
    private int _coverAttemptedCount;
    private int _coverSucceededCount;
    private int _coverFailedCount;
    private int _cdnBannerDismissedForEpoch = -1;
    private WorkshopPreviewStreamDownloader? _previewDownloader;
    private WorkshopPreviewCache<BoundedPreviewEntry>? _previewCache;
    private BrowserCardFactory? _cardFactory;

    private void InitializePreviewPipeline()
    {
        var limits = new WorkshopPreviewCacheLimits();
        _previewDownloader = new WorkshopPreviewStreamDownloader(limits);
        _previewCache = new WorkshopPreviewCache<BoundedPreviewEntry>(
            limits,
            disposeResource: DisposePreviewEntryOnUiThread,
            stopGifCallback: StopPreviewEntryOnUiThread);
        _previewCache.SetPlaybackMode(ToPlaybackMode(_motionMode));
        if (_options.IsLowMemoryMode?.Invoke() == true)
            _previewCache.SetLowMemory(true);
    }

    private void StopPreviewEntryOnUiThread(ulong id, BoundedPreviewEntry entry)
    {
        if (DispatcherQueue.HasThreadAccess)
            entry.SetPlaying(false);
        else
            DispatcherQueue.TryEnqueue(() => entry.SetPlaying(false));
    }

    private void DisposePreviewEntryOnUiThread(BoundedPreviewEntry entry)
    {
        if (DispatcherQueue.HasThreadAccess)
        {
            DetachAndDisposeEntryOnUiThread(entry);
            return;
        }
        if (!DispatcherQueue.TryEnqueue(() => DetachAndDisposeEntryOnUiThread(entry)))
            entry.StopAndDispose();
    }

    private void DetachAndDisposeEntryOnUiThread(BoundedPreviewEntry entry)
    {
        foreach (var holder in _realizedCards)
        {
            if (ReferenceEquals(holder.BoundPreview, entry) || ReferenceEquals(holder.Cover.Source, entry.Bitmap))
            {
                holder.HoverGifTimer?.Stop();
                if (holder.PinnedGifId != 0)
                {
                    UnpinGif(holder.PinnedGifId);
                    holder.PinnedGifId = 0;
                }
                holder.BoundPreview = null;
                try { holder.Cover.Source = null; } catch (Exception ex) when (ex is COMException or InvalidOperationException) { }
            }
        }
        if (_detailHeroImage is not null && ReferenceEquals(_detailHeroImage.Source, entry.Bitmap))
        {
            try { _detailHeroImage.Source = null; } catch (Exception ex) when (ex is COMException or InvalidOperationException) { }
            _detailHeroItemId = 0;
        }
        entry.StopAndDispose();
    }

    private void InitializeCardsRepeater()
    {
        _cardFactory = new BrowserCardFactory(this);
        CardsRepeater.ItemTemplate = _cardFactory;
        CardsRepeater.ItemsSource = _visibleItems;
    }

    private Border CreateCardElement()
    {
        var cover = new Image { Stretch = Stretch.UniformToFill };
        var coverFallbackIcon = new FontIcon
        {
            Glyph = "\uEB9F",
            FontSize = 24,
            Opacity = 0.42,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = _textSecondaryBrush,
            Visibility = Visibility.Collapsed
        };
        var privacyScrim = CreatePrivacyFrost();
        var statusText = new TextBlock { FontSize = 11, FontWeight = FontWeights.SemiBold };
        var statusBadge = new Border
        {
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(6, 2, 6, 2),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(6, 0, 0, 6),
            Background = _captionPlate,
            Visibility = Visibility.Collapsed,
            Child = statusText
        };

        var ratingText = new TextBlock { FontSize = 10, FontWeight = FontWeights.SemiBold };
        var ratingBadge = new Border
        {
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(5, 1, 5, 1),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 6, 6, 0),
            Background = _captionPlate,
            Visibility = Visibility.Collapsed,
            Child = ratingText
        };

        var selectBox = new CheckBox
        {
            MinWidth = 0,
            MinHeight = 0, Width = 20, Height = 20, Padding = new Thickness(0),
            HorizontalContentAlignment = HorizontalAlignment.Center
        };
        var selectPlate = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(6),
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(2),
            Opacity = 0,
            Child = selectBox
        };

        // True 1:1 square cover surface (matches 99.4% of Wallpaper Engine Workshop covers with zero cropping)
        var mediaFrame = new Border
        {
            CornerRadius = new CornerRadius(9, 9, 0, 0),
            Background = _coverFallbackBrush,
            Child = new Grid
            {
                Children = { coverFallbackIcon, cover, privacyScrim, statusBadge, ratingBadge, selectPlate }
            }
        };

        var titleText = new TextBlock
        {
            FontSize = 12.5,
            LineHeight = 16,
            FontWeight = FontWeights.SemiBold,
            MaxLines = 2,
            TextWrapping = TextWrapping.Wrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Foreground = _textPrimaryBrush
        };
        var authorText = new TextBlock
        {
            FontSize = 11,
            MaxLines = 1,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Foreground = _textSecondaryBrush
        };
        var metaText = new TextBlock
        {
            FontSize = 11,
            MaxLines = 1,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Foreground = _textSecondaryBrush,
            HorizontalAlignment = HorizontalAlignment.Right
        };
        var statsText = new TextBlock { Visibility = Visibility.Collapsed };

        var infoBottom = new Grid { ColumnSpacing = 6, VerticalAlignment = VerticalAlignment.Bottom };
        infoBottom.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        infoBottom.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        infoBottom.Children.Add(authorText);
        Grid.SetColumn(metaText, 1);
        infoBottom.Children.Add(metaText);

        var infoGrid = new Grid();
        infoGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        infoGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        infoGrid.Children.Add(titleText);
        Grid.SetRow(infoBottom, 1);
        infoGrid.Children.Add(infoBottom);

        var infoArea = new Border
        {
            Background = _specStripBrush,
            CornerRadius = new CornerRadius(0, 0, 9, 9),
            Height = CardCaptionHeight,
            Padding = new Thickness(8, 5, 8, 6),
            Child = infoGrid
        };

        var rootLayout = new Grid();
        rootLayout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        rootLayout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        rootLayout.Children.Add(mediaFrame);
        Grid.SetRow(infoArea, 1);
        rootLayout.Children.Add(infoArea);

        var cardBorder = new Border
        {
            CornerRadius = new CornerRadius(10),
            BorderThickness = new Thickness(1),
            BorderBrush = _borderHairlineBrush,
            Background = _cardBrush,
            Child = rootLayout
        };

        var holder = new CardHolder
        {
            Root = cardBorder,
            Cover = cover,
            CoverFallbackIcon = coverFallbackIcon,
            PrivacyScrim = privacyScrim,
            StatusBadge = statusBadge,
            StatusText = statusText,
            RatingBadge = ratingBadge,
            RatingText = ratingText,
            SelectBox = selectBox,
            SelectPlate = selectPlate,
            TitleText = titleText,
            MetaText = metaText,
            AuthorText = authorText,
            StatsText = statsText
        };
        cardBorder.Tag = holder;
        cardBorder.Loaded += (_, _) =>
        {
            if (_isClosed || holder.BoundItem is not { } item) return;
            ApplyCardStateVisuals(holder, item);
            StartCardPreview(holder, item);
            StartAuthorResolve(holder, item, holder.BindGeneration);
        };

        selectBox.Checked += (_, _) => OnCardSelectionChanged(holder, true);
        selectBox.Unchecked += (_, _) => OnCardSelectionChanged(holder, false);

        cardBorder.PointerEntered += (_, _) =>
        {
            if (_isClosed || !cardBorder.IsLoaded) return;
            SetCardHover(holder, true);
            if (_motionMode == WorkshopPreviewMotionMode.HoverOnly && holder.BoundItem is not null)
                StartHoverGifTimer(holder);
        };
        cardBorder.PointerExited += (_, _) =>
        {
            if (_isClosed || !cardBorder.IsLoaded) return;
            SetCardHover(holder, false);
            holder.HoverGifTimer?.Stop();
            if (_motionMode == WorkshopPreviewMotionMode.HoverOnly)
                holder.BoundPreview?.SetPlaying(false);
        };
        cardBorder.Tapped += (_, args) =>
        {
            if (_isClosed || !cardBorder.IsLoaded) return;
            if (args.OriginalSource is CheckBox || IsDescendantOfCheckBox(args.OriginalSource as DependencyObject))
                return;
            if (holder.BoundItem is { } item && _ratingFilter.Allows(item.Item.Rating))
            {
                UiSoundService.Shared.Play(UiSoundCue.Tap);
                _ = OpenDetailAsync(item);
            }
        };

        return cardBorder;
    }

    private static bool IsDescendantOfCheckBox(DependencyObject? node)
    {
        while (node is not null)
        {
            if (node is CheckBox) return true;
            node = VisualTreeHelper.GetParent(node);
        }
        return false;
    }

    private void BindCard(CardHolder holder, WorkshopBrowseItem browseItem)
    {
        DetachCardHolder(holder);
        holder.BoundItem = browseItem;

        var item = browseItem.Item;
        holder.TitleText.Text = string.IsNullOrWhiteSpace(item.Title) ? $"#{item.Id}" : item.Title;

        string? author = FriendlyAuthor(browseItem);
        holder.AuthorText.Text = author ?? (browseItem.OwnerSteamId == 0 ? UiText.Get("未知作者") : "");
        AutomationProperties.SetName(holder.SelectBox, UiText.Format($"选择 {holder.TitleText.Text}"));
        string tip = item.ApprovalPercent > 0 ? $"{holder.TitleText.Text} · {item.ApprovalPercent}%" : holder.TitleText.Text;
        ToolTipService.SetToolTip(holder.TitleText, tip);

        var metaParts = new List<string>(2);
        string typeText = LocalizedTypeName(item.WallpaperType);
        if (typeText.Length > 0) metaParts.Add(typeText);
        if (item.FileSizeBytes > 0) metaParts.Add(WallpaperDiskSize.FormatCompact(item.FileSizeBytes));
        holder.MetaText.Text = string.Join(" · ", metaParts);
        holder.StatsText.Text = "";

        ApplyCardStateVisuals(holder, browseItem);

        if (holder.Root.IsLoaded)
        {
            StartCardPreview(holder, browseItem);
            if (author is null) StartAuthorResolve(holder, browseItem, holder.BindGeneration);
        }
    }

    private void StartCardPreview(CardHolder holder, WorkshopBrowseItem browseItem)
    {
        if (_isClosed || !holder.Root.IsLoaded || !CanPreview(browseItem.Item.Rating)
            || holder.LoadCts is not null || holder.BoundPreview is not null) return;
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_windowCts.Token);
        holder.LoadCts = cts;
        int gen = holder.BindGeneration;
        _ = LoadCardPreviewAsync(holder, browseItem, gen, cts.Token);
    }

    private void ApplyCardStateVisuals(CardHolder holder, WorkshopBrowseItem browseItem)
    {
        var item = browseItem.Item;
        bool installed = _options.IsLocallyInstalled?.Invoke(item.Id) == true || item.IsInstalledOnSteam;
        bool downloading = IsItemDownloading(item.Id, out double pct);
        bool queued = IsItemQueuedOrSubscribed(item.Id) || item.IsSubscribedOnSteam;

        if (installed)
        {
            holder.StatusText.Text = UiText.Get("已入库");
            holder.StatusText.Foreground = _safeGreenBrush;
            holder.StatusBadge.Visibility = Visibility.Visible;
        }
        else if (downloading)
        {
            int pctInt = (int)Math.Clamp(Math.Round(pct), 0, 100);
            holder.StatusText.Text = pctInt > 0 ? UiText.Format($"下载中 {pctInt}%") : UiText.Get("正在下载");
            holder.StatusText.Foreground = _accentBrush;
            holder.StatusBadge.Visibility = Visibility.Visible;
        }
        else if (browseItem.IsCollection)
        {
            holder.StatusText.Text = browseItem.NumChildren is { } nc
                ? UiText.Format($"合集 · {nc}")
                : UiText.Get("合集");
            holder.StatusText.Foreground = _textPrimaryBrush;
            holder.StatusBadge.Visibility = Visibility.Visible;
        }
        else if (queued)
        {
            holder.StatusText.Text = UiText.Get("队列 / 已订阅");
            holder.StatusText.Foreground = _textPrimaryBrush;
            holder.StatusBadge.Visibility = Visibility.Visible;
        }
        else
        {
            holder.StatusBadge.Visibility = Visibility.Collapsed;
        }

        // Hide ubiquitous G badge; display non-G ratings neutrally without alarm colors.
        if (item.Rating == WallpaperContentRating.Everyone)
        {
            holder.RatingBadge.Visibility = Visibility.Collapsed;
        }
        else
        {
            holder.RatingText.Text = RatingLabel(item.Rating);
            holder.RatingText.Foreground = _textSecondaryBrush;
            holder.RatingBadge.Visibility = Visibility.Visible;
        }

        PaintCard(holder);
        holder.PrivacyScrim.Visibility = !CanPreview(item.Rating)
            ? Visibility.Visible
            : Visibility.Collapsed;

        _suppressUiEvents = true;
        try
        {
            holder.SelectBox.IsChecked = _selectedIds.Contains(item.Id);
            holder.SelectBox.IsEnabled = !installed && !queued;
            holder.SelectPlate.Visibility = holder.SelectBox.IsEnabled ? Visibility.Visible : Visibility.Collapsed;
        }
        finally
        {
            _suppressUiEvents = false;
        }
    }

    private void OnCardSelectionChanged(CardHolder holder, bool isChecked)
    {
        if (_isClosed || !holder.Root.IsLoaded || _suppressUiEvents || holder.BoundItem is null) return;
        int prevCount = _selectedIds.Count;
        ulong id = holder.BoundItem.Id;
        if (isChecked) _selectedIds.Add(id);
        else _selectedIds.Remove(id);
        if ((prevCount == 0) != (_selectedIds.Count == 0))
        {
            foreach (var h in _realizedCards)
                if (!_isClosed && h.Root.IsLoaded) PaintCard(h);
        }
        else
        {
            PaintCard(holder);
        }
        UpdateSelectionSummary();
    }

    private void StartHoverGifTimer(CardHolder holder)
    {
        if (holder.HoverGifTimer is null)
        {
            holder.HoverGifTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
            holder.HoverGifTimer.Tick += (_, _) =>
            {
                holder.HoverGifTimer.Stop();
                if (!_isClosed && holder.Root.IsLoaded && holder.Hovered && _motionMode == WorkshopPreviewMotionMode.HoverOnly)
                    holder.BoundPreview?.SetPlaying(true);
            };
        }
        holder.HoverGifTimer.Stop();
        holder.HoverGifTimer.Start();
    }

    private void DetachCardHolder(CardHolder holder)
    {
        ResetCardHover(holder);
        holder.CancelLoads();
        if (holder.PinnedGifId != 0)
        {
            UnpinGif(holder.PinnedGifId);
            holder.PinnedGifId = 0;
        }
        holder.BoundPreview = null;
        holder.BoundItem = null;
        holder.CoverFallbackIcon.Visibility = Visibility.Collapsed;
        try { holder.Cover.Source = null; } catch (Exception ex) when (ex is COMException or InvalidOperationException) { }
    }

    private void PinGif(ulong id)
    {
        _pinnedGifCounts.TryGetValue(id, out int count);
        _pinnedGifCounts[id] = count + 1;
        if (count == 0) _previewCache?.SetPinned(id, true);
    }

    private void UnpinGif(ulong id)
    {
        if (!_pinnedGifCounts.TryGetValue(id, out int count)) return;
        if (count <= 1)
        {
            _pinnedGifCounts.Remove(id);
            _previewCache?.SetPinned(id, false);
        }
        else
        {
            _pinnedGifCounts[id] = count - 1;
        }
    }

    private void ApplyMotionModeToRealizedCards()
    {
        var playbackMode = ToPlaybackMode(_motionMode);
        if (playbackMode == WorkshopPreviewPlaybackMode.Off)
        {
            // Cancel in-flight card loads and detach live Image.Source BEFORE cache evicts/disposes GIF backing streams (prevents 0xc000027b).
            foreach (var holder in _realizedCards)
            {
                if (holder.BoundPreview is { IsAnimatedGif: true })
                {
                    holder.CancelPreviewLoad();
                    if (holder.PinnedGifId != 0) { UnpinGif(holder.PinnedGifId); holder.PinnedGifId = 0; }
                    try { holder.Cover.Source = null; } catch (Exception ex) when (ex is COMException or InvalidOperationException) { }
                    holder.BoundPreview.SetPlaying(false);
                    holder.BoundPreview = null;
                }
                else if (holder.BoundPreview is null && holder.LoadCts is not null)
                {
                    holder.CancelPreviewLoad();
                }
            }
            _previewCache?.SetPlaybackMode(WorkshopPreviewPlaybackMode.Off);
            return;
        }

        _previewCache?.SetPlaybackMode(playbackMode);
        bool playAll = playbackMode == WorkshopPreviewPlaybackMode.All;
        foreach (var holder in _realizedCards)
            if (holder.Root.IsLoaded && !_isClosed) holder.BoundPreview?.SetPlaying(playAll);
    }

    private void StopAllHoverGifs()
    {
        foreach (var holder in _realizedCards)
        {
            holder.HoverGifTimer?.Stop();
            holder.BoundPreview?.SetPlaying(false);
        }
    }

    private void ResetCoverFailureTracking()
    {
        _coverPageEpoch++;
        _coverAttemptedCount = 0;
        _coverSucceededCount = 0;
        _coverFailedCount = 0;
        HideDiagnosticBanner(WorkshopErrorCodes.CdnUnavailable);
    }

    private void RecordCoverOutcome(int epoch, bool succeeded)
    {
        if (_isClosed || epoch != _coverPageEpoch) return;
        _coverAttemptedCount++;
        if (succeeded)
        {
            _coverSucceededCount++;
            return;
        }
        _coverFailedCount++;
        if (_cdnBannerDismissedForEpoch == epoch) return;

        bool massFailure = (_coverAttemptedCount >= 4 && _coverFailedCount * 10 >= _coverAttemptedCount * 6)
            || (_coverSucceededCount == 0 && _coverFailedCount >= 3);
        if (massFailure)
        {
            var diag = WorkshopDiagnostics.CdnUnavailable(_coverFailedCount, _coverAttemptedCount);
            ShowDiagnosticBanner(diag, UiText.Get("重试"), RetryCurrentCovers);
        }
    }

    private void RetryCurrentCovers()
    {
        if (_isClosed) return;
        ResetCoverFailureTracking();
        foreach (var holder in _realizedCards)
        {
            if (!holder.Root.IsLoaded || holder.BoundItem is not { } item || holder.BoundPreview is not null)
                continue;
            holder.CancelLoads();
            holder.CoverFallbackIcon.Visibility = Visibility.Collapsed;
            StartCardPreview(holder, item);
        }
    }

    private async Task LoadCardPreviewAsync(CardHolder holder, WorkshopBrowseItem browseItem, int gen, CancellationToken ct)
    {
        if (_isClosed || ct.IsCancellationRequested || _previewCache is null || _previewDownloader is null) return;
        ulong id = browseItem.Id;
        int pageEpoch = _coverPageEpoch;
        bool hasPreviewUrl = !string.IsNullOrWhiteSpace(browseItem.Item.PreviewUrl);

        var entry = await _previewCache.GetOrLoadAsync(
            id,
            token => FetchAndDecodeCardPreviewAsync(browseItem.Item, token),
            ct);

        if (_isClosed || ct.IsCancellationRequested || holder.BindGeneration != gen)
            return;
        if (!holder.Root.IsLoaded || !CanPreview(browseItem.Item.Rating))
        {
            holder.CancelLoads();
            return;
        }
        if (entry is null)
        {
            if (hasPreviewUrl)
            {
                holder.CoverFallbackIcon.Visibility = Visibility.Visible;
                RecordCoverOutcome(pageEpoch, succeeded: false);
            }
            return;
        }
        if (!WorkshopPreviewCachePolicy.CanBindPreview(entry.IsDisposed, entry.IsAnimatedGif, ToPlaybackMode(_motionMode)))
        {
            holder.CancelPreviewLoad();
            return;
        }

        holder.CoverFallbackIcon.Visibility = Visibility.Collapsed;
        RecordCoverOutcome(pageEpoch, succeeded: true);
        holder.BoundPreview = entry;
        if (entry.IsAnimatedGif)
        {
            holder.PinnedGifId = id;
            PinGif(id);
            entry.SetPlaying(_motionMode == WorkshopPreviewMotionMode.All);
        }
        holder.Cover.Source = entry.Bitmap;
    }

    private async Task<WorkshopPreviewLoadResult<BoundedPreviewEntry>?> FetchAndDecodeCardPreviewAsync(
        WorkshopRemoteItem item,
        CancellationToken ct)
    {
        if (_isClosed || ct.IsCancellationRequested || _previewDownloader is null) return null;
        var dl = await _previewDownloader.DownloadCardPreviewAsync(item.PreviewUrl, ct).ConfigureAwait(false);
        if (dl.RejectedOversize)
            _previewCache?.RecordOversizeRejection();
        if (dl.Bytes is null || dl.Bytes.Length == 0 || _isClosed || ct.IsCancellationRequested)
            return null;

        bool lowMem = _options.IsLowMemoryMode?.Invoke() == true;
        int decodeHeight = lowMem ? WorkshopPreviewCacheLimits.DefaultLowMemoryDecodeHeight : 320;

        var tcs = new TaskCompletionSource<WorkshopPreviewLoadResult<BoundedPreviewEntry>?>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var ctRegistration = ct.CanBeCanceled
            ? ct.Register(static state => ((TaskCompletionSource<WorkshopPreviewLoadResult<BoundedPreviewEntry>?>)state!).TrySetResult(null), tcs)
            : default;
        bool enqueued = DispatcherQueue.TryEnqueue(async () =>
        {
            if (_isClosed || ct.IsCancellationRequested || !CanPreview(item.Rating))
            {
                tcs.TrySetResult(null);
                return;
            }
            // Cap animated decodes strictly below MaxActiveGifStreams so a 25th visible GIF degrades to static
            // instead of forcing WorkshopPreviewCachePolicy.FindOldest into pinnedFallback eviction.
            bool allowGifStream = dl.IsGif
                && !lowMem
                && _motionMode != WorkshopPreviewMotionMode.Off
                && (_pinnedGifCounts.Count + _inFlightGifDecodes) < WorkshopPreviewCacheLimits.DefaultMaxActiveGifStreams;
            if (allowGifStream) _inFlightGifDecodes++;
            InMemoryRandomAccessStream? retainedStream = null;
            try
            {
                var bmp = new BitmapImage
                {
                    DecodePixelHeight = decodeHeight,
                    DecodePixelType = DecodePixelType.Physical,
                    AutoPlay = allowGifStream && _motionMode == WorkshopPreviewMotionMode.All
                };

                if (allowGifStream)
                {
                    retainedStream = new InMemoryRandomAccessStream();
                    await retainedStream.WriteAsync(dl.Bytes.AsBuffer());
                    await retainedStream.FlushAsync();
                    retainedStream.Seek(0);
                    await bmp.SetSourceAsync(retainedStream);
                }
                else
                {
                    using var ms = new MemoryStream(dl.Bytes, writable: false);
                    using var ras = ms.AsRandomAccessStream();
                    await bmp.SetSourceAsync(ras);
                }

                if (_isClosed || ct.IsCancellationRequested || !CanPreview(item.Rating))
                {
                    retainedStream?.Dispose();
                    tcs.TrySetResult(null);
                    return;
                }

                long accounted = dl.Bytes.Length + (decodeHeight * decodeHeight * 4L);
                var entry = new BoundedPreviewEntry(retainedStream)
                {
                    Bitmap = bmp,
                    IsAnimatedGif = allowGifStream,
                    AccountedBytes = accounted
                };
                retainedStream = null;
                if (!tcs.TrySetResult(new WorkshopPreviewLoadResult<BoundedPreviewEntry>(entry, accounted, allowGifStream)))
                    entry.StopAndDispose();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                retainedStream?.Dispose();
                System.Diagnostics.Debug.WriteLine($"WorkshopBrowser preview decode skipped ({item.Id}): {ex.GetType().Name}");
                tcs.TrySetResult(null);
            }
            finally
            {
                if (allowGifStream) _inFlightGifDecodes = Math.Max(0, _inFlightGifDecodes - 1);
            }
        });
        if (!enqueued) return null;
        return await tcs.Task.ConfigureAwait(false);
    }

    private void RebuildVisibleItems()
    {
        var sizeFilter = BuildFileSizeFilter();
        var filtered = new List<WorkshopBrowseItem>(_rawPageItems.Count);
        foreach (var browseItem in _rawPageItems)
        {
            if (!_ratingFilter.Allows(browseItem.Item.Rating)) continue;
            if (_hideLocallyInstalled && (_options.IsLocallyInstalled?.Invoke(browseItem.Id) == true || browseItem.Item.IsInstalledOnSteam))
                continue;
            if (sizeFilter is { IsRestricted: true } && browseItem.Item.FileSizeBytes > 0 && !sizeFilter.Matches(browseItem.Item.FileSizeBytes))
                continue;
            filtered.Add(browseItem);
        }

        _visibleItems.Clear();
        foreach (var item in filtered)
            _visibleItems.Add(item);

        if (_visibleItems.Count == 0)
        {
            ClearErrorEmptyState();
            ShowEmptyState(
                UiText.Get("未找到符合条件的壁纸"),
                UiText.Get("可尝试放宽左侧筛选、切换排序，或检查年龄分级过滤。"),
                showBrowserFallback: false);
        }
        else
        {
            ClearErrorEmptyState();
            EmptyStatePanel.Visibility = Visibility.Collapsed;
            CardsScrollViewer.Visibility = Visibility.Visible;
        }

        if (_currentPageData is not null)
            UpdateStatusAndPagination(_currentPageData);
        UpdateSelectionSummary();
    }

    private void UpdateStatusAndPagination(WorkshopBrowsePage page)
    {
        bool isFallback = page.BackendSource == WorkshopSearchBackend.NativeSteamUgc
            || (page.DowngradeReasons & WorkshopDowngradeReason.HttpCircuitFallbackToNative) != 0;
        BackendBadgeBorder.Visibility = isFallback ? Visibility.Visible : Visibility.Collapsed;
        if (isFallback) BackendBadgeText.Text = UiText.Get("已回退本地接口");

        string backendLabel = page.BackendSource switch
        {
            WorkshopSearchBackend.HttpSsr => UiText.Get("Web SSR"),
            WorkshopSearchBackend.HttpDetailsApi => UiText.Get("详情 API"),
            WorkshopSearchBackend.NativeSteamUgc => UiText.Get("Steam 本地"),
            WorkshopSearchBackend.UserWebApi => UiText.Get("个人 API Key"),
            WorkshopSearchBackend.SessionCache => UiText.Get("会话缓存"),
            _ => UiText.Get("工坊接口")
        };

        RenderContextHeader(page);
        int visible = _visibleItems.Count;
        int rawCount = _rawPageItems.Count;
        uint totalMatching = page.TotalMatching;
        bool hasLocalFilter = visible != rawCount || page.IsClientFiltered || (_minSizeBytes is > 0) || (_maxSizeBytes is > 0);
        ResultSummaryText.Text = hasLocalFilter
            ? UiText.Format($"显示 {visible} / 本页 {rawCount} · 共 {totalMatching:N0}")
            : UiText.Format($"共 {totalMatching:N0} 项");
        uint effectiveSize = page.EffectivePageSize;
        string pageSizeLabel = UiText.Format($"{effectiveSize} 条/页");
        ToolTipService.SetToolTip(ResultSummaryText, $"{backendLabel} · {pageSizeLabel}");

        if (page.DowngradeReasons != WorkshopDowngradeReason.None || !string.IsNullOrWhiteSpace(page.DowngradeNotice))
        {
            DowngradeNoticeBadge.Visibility = Visibility.Visible;
            DowngradeNoticeText.Text = UiText.Get("已降级");
            ToolTipService.SetToolTip(DowngradeNoticeBadge, FormatDowngradeNotice(page.DowngradeReasons));
        }
        else
        {
            DowngradeNoticeBadge.Visibility = Visibility.Collapsed;
        }

        uint totalPages = page.TotalPages;
        PrevPageButton.IsEnabled = page.HasPreviousPage;
        NextPageButton.IsEnabled = page.HasNextPage;
        PageJumpInput.Text = page.Page.ToString(CultureInfo.InvariantCulture);
        PageTotalText.Text = totalPages > 0 ? $"/ {totalPages:N0}" : "/ —";
        ToolTipService.SetToolTip(PageTotalText, pageSizeLabel);
    }

    private void RefreshRealizedCardStates()
    {
        foreach (var holder in _realizedCards)
        {
            if (!_isClosed && holder.Root.IsLoaded && holder.BoundItem is { } bi)
                ApplyCardStateVisuals(holder, bi);
        }
    }

    private void PrevPageButton_Click(object sender, RoutedEventArgs e) => GoToRelativePage(-1);
    private void NextPageButton_Click(object sender, RoutedEventArgs e) => GoToRelativePage(1);

    private void GoToRelativePage(int delta)
    {
        if (_currentPageData is null || _isSearching) return;
        if (delta < 0 && !_currentPageData.HasPreviousPage) return;
        if (delta > 0 && !_currentPageData.HasNextPage) return;
        uint target = delta < 0 ? Math.Max(1u, _currentPageData.Page - 1u) : _currentPageData.Page + 1u;
        _ = ExecuteBrowseAsync(BuildCurrentQuery(target), pushHistory: false);
    }

    private void PageJumpInput_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter || _currentPageData is null) return;
        e.Handled = true;
        if (uint.TryParse(PageJumpInput.Text?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out uint target))
        {
            uint maxPage = Math.Max(1u, _currentPageData.TotalPages);
            target = Math.Clamp(target, 1u, Math.Min(maxPage, WorkshopPagination.MaxPageNumber));
            _ = ExecuteBrowseAsync(BuildCurrentQuery(target), pushHistory: false);
        }
        else
        {
            PageJumpInput.Text = _currentPageData.Page.ToString(CultureInfo.InvariantCulture);
        }
    }

    private static string FormatDowngradeNotice(WorkshopDowngradeReason reasons)
    {
        if (reasons == WorkshopDowngradeReason.None)
            return UiText.Get("部分筛选条件已切换为本地过滤或降级接口。");

        var parts = new List<string>(4);
        if ((reasons & WorkshopDowngradeReason.HttpCircuitFallbackToNative) != 0)
            parts.Add(UiText.Get("Web SSR 受限，已回退到 Steam 本地接口。"));
        if ((reasons & WorkshopDowngradeReason.DateRangeUnsupported) != 0
            || (reasons & WorkshopDowngradeReason.ClientSideDateFilter) != 0)
            parts.Add(UiText.Get("日期范围已切换为本地过滤。"));
        if ((reasons & WorkshopDowngradeReason.ClientSideFileSizeFilter) != 0)
            parts.Add(UiText.Get("文件大小仅在当前页本地过滤。"));
        if ((reasons & WorkshopDowngradeReason.MostFavoritedUnavailable) != 0)
            parts.Add(UiText.Get("当前后端不支持按最多收藏排序，已自动切换相近排序。"));
        if ((reasons & WorkshopDowngradeReason.TagGroupsOrUnsupported) != 0)
            parts.Add(UiText.Get("部分多选标签条件已切换为本地过滤。"));
        if ((reasons & WorkshopDowngradeReason.AuthorModeUnsupported) != 0)
            parts.Add(UiText.Get("当前 Steam 接口不支持作者作品查询。"));
        return parts.Count > 0
            ? string.Join(" ", parts)
            : UiText.Get("部分筛选条件已切换为本地过滤或降级接口。");
    }

    private void DetachPreviewElements(IReadOnlyCollection<ulong> ids)
    {
        if (ids.Count == 0) return;
        var idSet = ids as IReadOnlySet<ulong> ?? ids.ToHashSet();
        foreach (var holder in _realizedCards)
        {
            if (holder.BoundItem is { } bi && idSet.Contains(bi.Id))
            {
                holder.CancelLoads();
                if (holder.PinnedGifId != 0) { UnpinGif(holder.PinnedGifId); holder.PinnedGifId = 0; }
                holder.BoundPreview = null;
                try { holder.Cover.Source = null; } catch (Exception ex) when (ex is COMException or InvalidOperationException) { }
            }
        }
    }

    private void PurgePreviewEntries(IEnumerable<ulong> ids) =>
        _previewCache?.RemoveItems(ids);

    private void DisposeCardsAndPreviewCache()
    {
        foreach (var holder in _realizedCards.ToArray())
            DetachCardHolder(holder);
        _realizedCards.Clear();
        _pinnedGifCounts.Clear();
        _visibleItems.Clear();
        CardsRepeater.ItemsSource = null;
        // Never set CardsRepeater.ItemTemplate = null (WinUI 3 throws ArgumentException("ItemTemplate")).
        _cardFactory?.Clear();

        _previewCache?.Dispose();
        _previewCache = null;
        _previewDownloader?.Dispose();
        _previewDownloader = null;
    }

    private static string LocalizedTypeName(string? type)
    {
        if (string.IsNullOrWhiteSpace(type)) return "";
        return WorkshopFacetCatalog.GetDisplayName(type, !UiText.IsEnglish);
    }
}
