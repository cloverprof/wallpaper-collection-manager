using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI;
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
using Windows.UI;

namespace WallArchivist.Views;

public sealed partial class WorkshopBrowserWindow
{
    private const long MaxStaticPreviewBytes = 2L * 1024 * 1024;
    private const long MaxGifPreviewBytes = 4L * 1024 * 1024;
    private const long MaxPreviewCacheTotalBytes = 48L * 1024 * 1024;
    private const int MaxStaticPreviewEntries = 96;
    private const int MaxActiveGifStreams = 24;

    private static readonly HttpClient CardPreviewProxyClient = CreateCardPreviewHttpClient(useProxy: true);
    private static readonly HttpClient CardPreviewDirectClient = CreateCardPreviewHttpClient(useProxy: false);

    private sealed class BoundedPreviewEntry : IDisposable
    {
        public required BitmapImage Bitmap { get; init; }
        public required bool IsAnimatedGif { get; init; }
        public required long AccountedBytes { get; init; }
        public InMemoryRandomAccessStream? BackingStream { get; private set; }
        public long LastAccessTick { get; set; }

        public BoundedPreviewEntry(InMemoryRandomAccessStream? stream) => BackingStream = stream;

        public void StopAndDispose()
        {
            if (IsAnimatedGif)
            {
                try
                {
                    Bitmap.AutoPlay = false;
                    Bitmap.Stop();
                }
                catch (Exception ex) when (ex is COMException or InvalidOperationException or ObjectDisposedException) { }
            }
            Dispose();
        }

        public void Dispose()
        {
            if (BackingStream is null) return;
            try { BackingStream.Dispose(); }
            catch (ObjectDisposedException) { }
            BackingStream = null;
        }
    }

    private sealed class CardHolder
    {
        public required Border Root { get; init; }
        public required Image Cover { get; init; }
        public required Border PrivacyScrim { get; init; }
        public required Border StatusBadge { get; init; }
        public required TextBlock StatusText { get; init; }
        public required Border RatingBadge { get; init; }
        public required TextBlock RatingText { get; init; }
        public required CheckBox SelectBox { get; init; }
        public required TextBlock TitleText { get; init; }
        public required TextBlock MetaText { get; init; }
        public required TextBlock AuthorText { get; init; }
        public required TextBlock StatsText { get; init; }
        public WorkshopBrowseItem? BoundItem { get; set; }
        public CancellationTokenSource? LoadCts { get; set; }
        public DispatcherTimer? HoverGifTimer { get; set; }
        public int BindGeneration { get; set; }

        public void CancelLoads()
        {
            BindGeneration++;
            HoverGifTimer?.Stop();
            if (LoadCts is not null)
            {
                try { LoadCts.Cancel(); } catch (ObjectDisposedException) { }
                LoadCts.Dispose();
                LoadCts = null;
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
            Border card;
            if (_pool.Count > 0)
            {
                card = (Border)_pool.Pop();
            }
            else
            {
                card = _owner.CreateCardElement();
            }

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
            holder.CancelLoads();
            holder.BoundItem = null;
            try { holder.Cover.Source = null; } catch (Exception ex) when (ex is COMException or InvalidOperationException) { }
            _owner._realizedCards.Remove(holder);
            if (!_owner._isClosed && _pool.Count < 24)
                _pool.Push(card);
        }

        public void Clear() => _pool.Clear();
    }

    private readonly HashSet<CardHolder> _realizedCards = [];
    private readonly Dictionary<ulong, BoundedPreviewEntry> _previewEntries = new();
    private readonly Dictionary<ulong, Task<BoundedPreviewEntry?>> _inflightCardLoads = new();
    private readonly SemaphoreSlim _cardPreviewGate = new(6);
    private long _totalPreviewBytes;
    private int _activeGifCount;
    private bool _previewGateDisposed;
    private BrowserCardFactory? _cardFactory;

    private void InitializeCardsRepeater()
    {
        _cardFactory = new BrowserCardFactory(this);
        CardsRepeater.ItemTemplate = _cardFactory;
        CardsRepeater.ItemsSource = _visibleItems;
    }

    private Border CreateCardElement()
    {
        var cover = new Image { Stretch = Stretch.UniformToFill };
        var privacyIcon = new FontIcon
        {
            Glyph = "\uE72E",
            FontSize = 18,
            Foreground = _textPrimaryBrush,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        var privacyScrim = new Border
        {
            Background = _coverFallbackBrush,
            Visibility = Visibility.Collapsed,
            Child = new StackPanel
            {
                Spacing = 4,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Children =
                {
                    privacyIcon,
                    new TextBlock
                    {
                        Text = UiText.Get("未知分级遮罩"),
                        FontSize = 11,
                        Foreground = _textPrimaryBrush,
                        HorizontalAlignment = HorizontalAlignment.Center
                    }
                }
            }
        };

        var bottomScrim = new Border
        {
            Height = 36,
            VerticalAlignment = VerticalAlignment.Bottom,
            Background = new LinearGradientBrush
            {
                StartPoint = new Windows.Foundation.Point(0, 0),
                EndPoint = new Windows.Foundation.Point(0, 1),
                GradientStops =
                {
                    new GradientStop { Offset = 0, Color = Colors.Transparent },
                    new GradientStop { Offset = 1, Color = Color.FromArgb(140, 0, 0, 0) }
                }
            }
        };

        var statusText = new TextBlock { FontSize = 10.5, FontWeight = FontWeights.SemiBold, Foreground = new SolidColorBrush(Colors.White) };
        var statusBadge = new Border
        {
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(6, 2, 6, 2),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(7, 0, 0, 7),
            Background = _badgeOverlayBrush,
            Visibility = Visibility.Collapsed,
            Child = statusText
        };

        var ratingText = new TextBlock { FontSize = 10.5, FontWeight = FontWeights.SemiBold };
        var ratingBadge = new Border
        {
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(5, 1, 5, 1),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 7, 7, 0),
            Background = _badgeOverlayBrush,
            Child = ratingText
        };

        var selectBox = new CheckBox
        {
            MinWidth = 0,
            Margin = new Thickness(6, 4, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top
        };

        // True 16:9 edge-to-edge media surface with rounded top corners
        var mediaFrame = new Border
        {
            CornerRadius = new CornerRadius(8, 8, 0, 0),
            Background = _coverFallbackBrush,
            Child = new Grid
            {
                Children = { cover, bottomScrim, privacyScrim, statusBadge, ratingBadge, selectBox }
            }
        };

        var titleText = new TextBlock
        {
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold,
            MaxLines = 1,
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
            Foreground = _textSecondaryBrush
        };
        var statsText = new TextBlock
        {
            FontSize = 11,
            MaxLines = 1,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Foreground = _textSecondaryBrush,
            HorizontalAlignment = HorizontalAlignment.Right
        };

        var infoBottom = new Grid { ColumnSpacing = 6 };
        infoBottom.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        infoBottom.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        infoBottom.Children.Add(metaText);
        Grid.SetColumn(statsText, 1);
        infoBottom.Children.Add(statsText);

        var infoArea = new Border
        {
            Background = _specStripBrush,
            CornerRadius = new CornerRadius(0, 0, 8, 8),
            Padding = new Thickness(9, 7, 9, 8),
            Child = new StackPanel
            {
                Spacing = 2,
                Children = { titleText, authorText, infoBottom }
            }
        };

        var rootLayout = new Grid();
        rootLayout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        rootLayout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        rootLayout.Children.Add(mediaFrame);
        Grid.SetRow(infoArea, 1);
        rootLayout.Children.Add(infoArea);

        var cardBorder = new Border
        {
            CornerRadius = new CornerRadius(9),
            BorderThickness = new Thickness(1),
            BorderBrush = _borderHairlineBrush,
            Background = _cardBrush,
            Child = rootLayout
        };

        var holder = new CardHolder
        {
            Root = cardBorder,
            Cover = cover,
            PrivacyScrim = privacyScrim,
            StatusBadge = statusBadge,
            StatusText = statusText,
            RatingBadge = ratingBadge,
            RatingText = ratingText,
            SelectBox = selectBox,
            TitleText = titleText,
            MetaText = metaText,
            AuthorText = authorText,
            StatsText = statsText
        };
        cardBorder.Tag = holder;

        selectBox.Checked += (_, _) => OnCardSelectionChanged(holder, true);
        selectBox.Unchecked += (_, _) => OnCardSelectionChanged(holder, false);

        cardBorder.PointerEntered += (_, _) =>
        {
            if (_isClosed) return;
            cardBorder.Background = _cardHoverBrush;
            if (_motionMode == WorkshopPreviewMotionMode.HoverOnly && holder.BoundItem is not null)
                StartHoverGifTimer(holder);
        };
        cardBorder.PointerExited += (_, _) =>
        {
            if (_isClosed) return;
            cardBorder.Background = _cardBrush;
            holder.HoverGifTimer?.Stop();
            if (_motionMode == WorkshopPreviewMotionMode.HoverOnly && holder.BoundItem is { } bi)
                SetCardGifPlaying(bi.Id, false);
        };
        cardBorder.Tapped += (_, args) =>
        {
            if (args.OriginalSource is CheckBox || IsDescendantOfCheckBox(args.OriginalSource as DependencyObject))
                return;
            if (holder.BoundItem is { } item)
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
        holder.CancelLoads();
        holder.BoundItem = browseItem;
        holder.Cover.Source = null;

        var item = browseItem.Item;
        holder.TitleText.Text = string.IsNullOrWhiteSpace(item.Title) ? $"#{item.Id}" : item.Title;

        // Prioritize SSR-returned CreatorName before falling back to local author cache
        string? author = !string.IsNullOrWhiteSpace(browseItem.CreatorName)
            ? browseItem.CreatorName
            : (item.OwnerSteamId != 0 ? _options.GetCachedAuthorName?.Invoke(item.OwnerSteamId) : null);
        holder.AuthorText.Text = !string.IsNullOrWhiteSpace(author)
            ? author
            : (item.OwnerSteamId != 0 ? item.OwnerSteamId.ToString(CultureInfo.InvariantCulture) : UiText.Get("未知作者"));

        var metaParts = new List<string>(3);
        string typeText = LocalizedTypeName(item.WallpaperType);
        if (typeText.Length > 0) metaParts.Add(typeText);
        if (!string.IsNullOrWhiteSpace(item.Resolution)) metaParts.Add(item.Resolution);
        if (item.FileSizeBytes > 0) metaParts.Add(WallpaperDiskSize.FormatCompact(item.FileSizeBytes));
        holder.MetaText.Text = string.Join(" · ", metaParts);

        holder.StatsText.Text = item.ApprovalPercent > 0 ? $"{item.ApprovalPercent}%" : "";

        ApplyCardStateVisuals(holder, browseItem);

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
            holder.StatusBadge.Background = _safeGreenBgBrush;
            holder.StatusText.Foreground = _safeGreenBrush;
            holder.StatusBadge.Visibility = Visibility.Visible;
        }
        else if (downloading)
        {
            int pctInt = (int)Math.Clamp(Math.Round(pct), 0, 100);
            holder.StatusText.Text = pctInt > 0 ? UiText.Format($"下载中 {pctInt}%") : UiText.Get("正在下载");
            holder.StatusBadge.Background = _infoBlueBgBrush;
            holder.StatusText.Foreground = _infoBlueBrush;
            holder.StatusBadge.Visibility = Visibility.Visible;
        }
        else if (browseItem.IsCollection)
        {
            holder.StatusText.Text = browseItem.NumChildren is { } nc
                ? UiText.Format($"合集 · {nc}")
                : UiText.Get("合集");
            holder.StatusBadge.Background = _warnAmberBgBrush;
            holder.StatusText.Foreground = _warnAmberBrush;
            holder.StatusBadge.Visibility = Visibility.Visible;
        }
        else if (queued)
        {
            holder.StatusText.Text = UiText.Get("队列 / 已订阅");
            holder.StatusBadge.Background = _infoBlueBgBrush;
            holder.StatusText.Foreground = _infoBlueBrush;
            holder.StatusBadge.Visibility = Visibility.Visible;
        }
        else
        {
            holder.StatusBadge.Visibility = Visibility.Collapsed;
        }

        switch (item.Rating)
        {
            case WallpaperContentRating.Everyone:
                holder.RatingText.Text = "G";
                holder.RatingText.Foreground = _safeGreenBrush;
                holder.RatingBadge.Background = _safeGreenBgBrush;
                break;
            case WallpaperContentRating.Questionable:
                holder.RatingText.Text = "PG-13";
                holder.RatingText.Foreground = _warnAmberBrush;
                holder.RatingBadge.Background = _warnAmberBgBrush;
                break;
            case WallpaperContentRating.Mature:
                holder.RatingText.Text = "R-18";
                holder.RatingText.Foreground = _dangerRedBrush;
                holder.RatingBadge.Background = _dangerRedBgBrush;
                break;
            default:
                holder.RatingText.Text = UiText.Get("未知");
                holder.RatingText.Foreground = _textSecondaryBrush;
                holder.RatingBadge.Background = _badgeOverlayBrush;
                break;
        }

        holder.PrivacyScrim.Visibility = _privacyBlurUnknown && item.Rating == WallpaperContentRating.Unknown
            ? Visibility.Visible
            : Visibility.Collapsed;

        _suppressUiEvents = true;
        try
        {
            holder.SelectBox.IsChecked = _selectedIds.Contains(item.Id);
            holder.SelectBox.IsEnabled = !installed && !queued;
        }
        finally
        {
            _suppressUiEvents = false;
        }
    }

    private void OnCardSelectionChanged(CardHolder holder, bool isChecked)
    {
        if (_suppressUiEvents || holder.BoundItem is null) return;
        ulong id = holder.BoundItem.Id;
        if (isChecked) _selectedIds.Add(id);
        else _selectedIds.Remove(id);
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
                if (!_isClosed && _motionMode == WorkshopPreviewMotionMode.HoverOnly && holder.BoundItem is { } bi)
                    SetCardGifPlaying(bi.Id, true);
            };
        }
        holder.HoverGifTimer.Stop();
        holder.HoverGifTimer.Start();
    }

    private void SetCardGifPlaying(ulong id, bool play)
    {
        if (!_previewEntries.TryGetValue(id, out var entry) || !entry.IsAnimatedGif) return;
        try
        {
            entry.Bitmap.AutoPlay = play;
            if (play) entry.Bitmap.Play();
            else entry.Bitmap.Stop();
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or ObjectDisposedException) { }
    }

    private void ApplyMotionModeToRealizedCards()
    {
        bool playAll = _motionMode == WorkshopPreviewMotionMode.All;
        foreach (var (id, entry) in _previewEntries)
        {
            if (!entry.IsAnimatedGif) continue;
            try
            {
                entry.Bitmap.AutoPlay = playAll;
                if (playAll) entry.Bitmap.Play();
                else entry.Bitmap.Stop();
            }
            catch (Exception ex) when (ex is COMException or InvalidOperationException or ObjectDisposedException) { }
        }
    }

    private void StopAllHoverGifs()
    {
        foreach (var holder in _realizedCards)
            holder.HoverGifTimer?.Stop();
        foreach (var entry in _previewEntries.Values)
        {
            if (!entry.IsAnimatedGif) continue;
            try
            {
                entry.Bitmap.AutoPlay = false;
                entry.Bitmap.Stop();
            }
            catch (Exception ex) when (ex is COMException or InvalidOperationException or ObjectDisposedException) { }
        }
    }

    private async Task LoadCardPreviewAsync(CardHolder holder, WorkshopBrowseItem browseItem, int gen, CancellationToken ct)
    {
        if (_isClosed || ct.IsCancellationRequested) return;
        ulong id = browseItem.Id;
        if (_previewEntries.TryGetValue(id, out var cached))
        {
            cached.LastAccessTick = Environment.TickCount64;
            if (!_isClosed && !ct.IsCancellationRequested && holder.BindGeneration == gen)
                holder.Cover.Source = cached.Bitmap;
            return;
        }

        if (!_inflightCardLoads.TryGetValue(id, out var task))
        {
            task = FetchAndDecodeCardPreviewAsync(browseItem.Item, _windowCts.Token);
            _inflightCardLoads[id] = task;
        }

        BoundedPreviewEntry? entry;
        try
        {
            entry = await task.WaitAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested || _isClosed)
        {
            return;
        }
        finally
        {
            if (task.IsCompleted && _inflightCardLoads.TryGetValue(id, out var current) && ReferenceEquals(current, task))
                _inflightCardLoads.Remove(id);
        }

        if (entry is null || _isClosed || ct.IsCancellationRequested || holder.BindGeneration != gen)
            return;
        holder.Cover.Source = entry.Bitmap;
    }

    private async Task<BoundedPreviewEntry?> FetchAndDecodeCardPreviewAsync(WorkshopRemoteItem item, CancellationToken ct)
    {
        if (_isClosed || _previewGateDisposed || ct.IsCancellationRequested) return null;
        string url = WorkshopSubscriptions.BuildCardPreviewUrl(item.PreviewUrl, maxDimension: 512);
        if (string.IsNullOrEmpty(url)) return null;

        bool acquired = false;
        byte[]? data;
        try
        {
            await _cardPreviewGate.WaitAsync(ct);
            acquired = true;
            if (_isClosed || ct.IsCancellationRequested) return null;
            data = await DownloadBoundedPreviewBytesAsync(url, ct);
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
        {
            return null;
        }
        finally
        {
            if (acquired)
            {
                try { _cardPreviewGate.Release(); } catch (ObjectDisposedException) { }
            }
        }

        if (data is null || data.Length == 0 || _isClosed || ct.IsCancellationRequested)
            return null;

        bool isGif = IsGifHeader(data);
        bool lowMem = _options.IsLowMemoryMode?.Invoke() == true;
        int decodeHeight = lowMem ? 160 : 288;
        bool allowGifStream = isGif && !lowMem && _motionMode != WorkshopPreviewMotionMode.Off;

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
                // Keep GIF stream alive for the bitmap's lifetime to avoid WinUI 0xc000027b crashes.
                retainedStream = new InMemoryRandomAccessStream();
                await retainedStream.WriteAsync(data.AsBuffer());
                await retainedStream.FlushAsync();
                retainedStream.Seek(0);
                await bmp.SetSourceAsync(retainedStream);
            }
            else
            {
                using var ms = new MemoryStream(data, writable: false);
                using var ras = ms.AsRandomAccessStream();
                await bmp.SetSourceAsync(ras);
            }

            if (_isClosed || ct.IsCancellationRequested || !_ratingFilter.Allows(item.Rating))
            {
                retainedStream?.Dispose();
                return null;
            }

            if (_previewEntries.TryGetValue(item.Id, out var existing))
            {
                retainedStream?.Dispose();
                return existing;
            }

            long accounted = data.Length + (decodeHeight * decodeHeight * 4L);
            EvictPreviewCacheIfNeeded(accounted, allowGifStream);

            var entry = new BoundedPreviewEntry(retainedStream)
            {
                Bitmap = bmp,
                IsAnimatedGif = allowGifStream,
                AccountedBytes = accounted,
                LastAccessTick = Environment.TickCount64
            };
            retainedStream = null;

            _previewEntries[item.Id] = entry;
            _totalPreviewBytes += accounted;
            if (allowGifStream) _activeGifCount++;
            if (accounted > 0) GC.AddMemoryPressure(accounted);
            return entry;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            retainedStream?.Dispose();
            System.Diagnostics.Debug.WriteLine($"WorkshopBrowser preview decode skipped ({item.Id}): {ex.GetType().Name}");
            return null;
        }
    }

    private void EvictPreviewCacheIfNeeded(long incomingBytes, bool incomingIsGif)
    {
        bool lowMem = _options.IsLowMemoryMode?.Invoke() == true;
        long maxBytes = lowMem ? MaxPreviewCacheTotalBytes / 2 : MaxPreviewCacheTotalBytes;
        int maxEntries = lowMem ? MaxStaticPreviewEntries / 2 : MaxStaticPreviewEntries;
        int maxGifs = lowMem ? 0 : MaxActiveGifStreams;

        while (_previewEntries.Count > 0 &&
               (_totalPreviewBytes + incomingBytes > maxBytes
                || _previewEntries.Count >= maxEntries
                || (incomingIsGif && _activeGifCount >= maxGifs)))
        {
            ulong victimId = 0;
            long oldest = long.MaxValue;
            foreach (var (id, entry) in _previewEntries)
            {
                if (incomingIsGif && _activeGifCount >= maxGifs && !entry.IsAnimatedGif)
                    continue;
                if (entry.IsAnimatedGif && IsGifCurrentlyBoundToRealizedCard(id, entry.Bitmap))
                    continue;
                if (entry.LastAccessTick < oldest)
                {
                    oldest = entry.LastAccessTick;
                    victimId = id;
                }
            }
            if (victimId == 0) break;
            if (!_previewEntries.Remove(victimId, out var victim)) break;
            _totalPreviewBytes = Math.Max(0, _totalPreviewBytes - victim.AccountedBytes);
            if (victim.IsAnimatedGif) _activeGifCount = Math.Max(0, _activeGifCount - 1);
            if (victim.AccountedBytes > 0) GC.RemoveMemoryPressure(victim.AccountedBytes);
            victim.StopAndDispose();
        }
    }

    private bool IsGifCurrentlyBoundToRealizedCard(ulong id, BitmapImage bitmap)
    {
        foreach (var holder in _realizedCards)
        {
            if (holder.BoundItem?.Id == id && ReferenceEquals(holder.Cover.Source, bitmap))
                return true;
        }
        return false;
    }

    private static async Task<byte[]?> DownloadBoundedPreviewBytesAsync(string url, CancellationToken ct)
    {
        var (retry, data) = await TryReadBoundedAsync(CardPreviewProxyClient, url, ct).ConfigureAwait(false);
        if (data is not null || !retry) return data;
        return (await TryReadBoundedAsync(CardPreviewDirectClient, url, ct).ConfigureAwait(false)).Data;
    }

    private static async Task<(bool RetryFallback, byte[]? Data)> TryReadBoundedAsync(HttpClient client, string url, CancellationToken ct)
    {
        try
        {
            using var resp = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                int code = (int)resp.StatusCode;
                bool retry = code >= 500;
                return (retry, null);
            }

            long? contentLen = resp.Content.Headers.ContentLength;
            if (contentLen is > MaxGifPreviewBytes) return (false, null);

            await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var ms = new MemoryStream(contentLen is > 0 ? (int)Math.Min(contentLen.Value, MaxGifPreviewBytes) : 32768);
            byte[] buf = new byte[16384];
            bool checkedHeader = false;
            long limit = MaxGifPreviewBytes;

            while (true)
            {
                int read = await stream.ReadAsync(buf, ct).ConfigureAwait(false);
                if (read == 0) break;
                if (!checkedHeader && ms.Length + read >= 6)
                {
                    ms.Write(buf, 0, read);
                    byte[] peek = ms.GetBuffer();
                    bool isGif = peek[0] == (byte)'G' && peek[1] == (byte)'I' && peek[2] == (byte)'F'
                        && peek[3] == (byte)'8' && (peek[4] == (byte)'7' || peek[4] == (byte)'9') && peek[5] == (byte)'a';
                    limit = isGif ? MaxGifPreviewBytes : MaxStaticPreviewBytes;
                    checkedHeader = true;
                    if (ms.Length > limit) return (false, null);
                    continue;
                }
                if (ms.Length + read > limit) return (false, null);
                ms.Write(buf, 0, read);
            }
            return (false, ms.ToArray());
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            return (true, null);
        }
    }

    private static HttpClient CreateCardPreviewHttpClient(bool useProxy) => new(new HttpClientHandler
    {
        UseCookies = false,
        UseProxy = useProxy,
        Proxy = useProxy ? HttpClient.DefaultProxy : null,
        AutomaticDecompression = DecompressionMethods.All
    }) { Timeout = TimeSpan.FromSeconds(8) };

    private static bool IsGifHeader(byte[] data) =>
        data.Length >= 6 && data[0] == (byte)'G' && data[1] == (byte)'I' && data[2] == (byte)'F'
        && data[3] == (byte)'8' && (data[4] == (byte)'7' || data[4] == (byte)'9') && data[5] == (byte)'a';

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

        if (_visibleItems.Count == 0 && !_isSearching)
        {
            ShowEmptyState(
                UiText.Get("未找到符合条件的壁纸"),
                UiText.Get("可尝试放宽左侧筛选、切换排序，或检查年龄分级过滤。"),
                showBrowserFallback: false);
        }
        else
        {
            EmptyStatePanel.Visibility = Visibility.Collapsed;
            CardsScrollViewer.Visibility = Visibility.Visible;
        }

        if (_currentPageData is not null)
            UpdateStatusAndPagination(_currentPageData);
        UpdateSelectionSummary();
    }

    private void UpdateStatusAndPagination(WorkshopBrowsePage page)
    {
        BackendBadgeText.Text = page.BackendSource switch
        {
            WorkshopSearchBackend.HttpSsr => UiText.Get("Web SSR"),
            WorkshopSearchBackend.HttpDetailsApi => UiText.Get("详情 API"),
            WorkshopSearchBackend.NativeSteamUgc => UiText.Get("Steam 本地"),
            WorkshopSearchBackend.UserWebApi => UiText.Get("个人 API Key"),
            WorkshopSearchBackend.SessionCache => UiText.Get("会话缓存"),
            _ => UiText.Get("工坊接口")
        };

        int visible = _visibleItems.Count;
        int rawCount = _rawPageItems.Count;
        uint totalMatching = page.TotalMatching;
        bool hasLocalFilter = visible != rawCount || page.IsClientFiltered || (_minSizeBytes is > 0) || (_maxSizeBytes is > 0);
        ResultSummaryText.Text = hasLocalFilter
            ? UiText.Format($"显示 {visible} / 本页 {rawCount} · 共 {totalMatching:N0}")
            : UiText.Format($"共 {totalMatching:N0} 项");

        if (!string.IsNullOrWhiteSpace(page.DowngradeNotice))
        {
            DowngradeNoticeBadge.Visibility = Visibility.Visible;
            DowngradeNoticeText.Text = UiText.Get("已降级");
            ToolTipService.SetToolTip(DowngradeNoticeBadge, page.DowngradeNotice);
        }
        else
        {
            DowngradeNoticeBadge.Visibility = Visibility.Collapsed;
        }

        uint effectiveSize = page.EffectivePageSize;
        uint totalPages = page.TotalPages;
        PrevPageButton.IsEnabled = page.HasPreviousPage;
        NextPageButton.IsEnabled = page.HasNextPage;
        PageJumpInput.Text = page.Page.ToString(CultureInfo.InvariantCulture);
        PageTotalText.Text = totalPages > 0
            ? UiText.Format($"/ {totalPages:N0} 页")
            : UiText.Get("/ — 页");
        PageSizeText.Text = UiText.Format($"{effectiveSize} 条/页");
    }

    private void RefreshRealizedCardStates()
    {
        foreach (var holder in _realizedCards)
        {
            if (holder.BoundItem is { } bi)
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

    private void DetachAndPurgePreviewEntries(IReadOnlyCollection<ulong> ids)
    {
        if (ids.Count == 0) return;
        var idSet = ids as IReadOnlySet<ulong> ?? ids.ToHashSet();
        foreach (var holder in _realizedCards)
        {
            if (holder.BoundItem is { } bi && idSet.Contains(bi.Id))
            {
                holder.CancelLoads();
                try { holder.Cover.Source = null; } catch (Exception ex) when (ex is COMException or InvalidOperationException) { }
            }
        }
    }

    private void PurgePreviewEntries(IEnumerable<ulong> ids)
    {
        foreach (ulong id in ids)
        {
            _inflightCardLoads.Remove(id);
            if (!_previewEntries.Remove(id, out var entry)) continue;
            _totalPreviewBytes = Math.Max(0, _totalPreviewBytes - entry.AccountedBytes);
            if (entry.IsAnimatedGif) _activeGifCount = Math.Max(0, _activeGifCount - 1);
            if (entry.AccountedBytes > 0) GC.RemoveMemoryPressure(entry.AccountedBytes);
            entry.StopAndDispose();
        }
    }

    private void DisposeCardsAndPreviewCache()
    {
        foreach (var holder in _realizedCards.ToArray())
        {
            holder.CancelLoads();
            holder.BoundItem = null;
            try { holder.Cover.Source = null; } catch (Exception ex) when (ex is COMException or InvalidOperationException) { }
        }
        _realizedCards.Clear();
        _visibleItems.Clear();
        CardsRepeater.ItemsSource = null;
        // Never set CardsRepeater.ItemTemplate = null (WinUI 3 throws ArgumentException("ItemTemplate")).
        _cardFactory?.Clear();

        _inflightCardLoads.Clear();
        foreach (var entry in _previewEntries.Values)
            entry.StopAndDispose();
        _previewEntries.Clear();
        if (_totalPreviewBytes > 0)
        {
            GC.RemoveMemoryPressure(_totalPreviewBytes);
            _totalPreviewBytes = 0;
        }
        _activeGifCount = 0;

        if (!_previewGateDisposed)
        {
            _previewGateDisposed = true;
            try { _cardPreviewGate.Dispose(); } catch (ObjectDisposedException) { }
        }
    }

    private static string LocalizedTypeName(string? type) => (type ?? "").Trim().ToLowerInvariant() switch
    {
        "scene" => UiText.Get("场景"),
        "video" => UiText.Get("视频"),
        "web" => UiText.Get("网页"),
        "application" => UiText.Get("应用程序"),
        "preset" => UiText.Get("预设"),
        _ => ""
    };
}
