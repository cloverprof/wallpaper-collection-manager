using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using WallArchivist.Services;

namespace WallArchivist.Views;

public sealed partial class BilibiliHarvestWindow
{
    /// <summary>
    /// Decoupled image slot: cancel, unbind, skeleton, and error states are strictly separate.
    /// Normal loading NEVER displays text placeholders ("暂无封面" is completely eliminated).
    /// </summary>
    private sealed class ImageSlot
    {
        public required Image Image { get; init; }
        public required Border Frame { get; init; }
        public required Border Skeleton { get; init; }
        public Button? ErrorOverlay { get; set; }
        public bool ShowErrorOverlay { get; init; } = true;
        public RoutedEventHandler? RetryHandler { get; set; }
        private CancellationTokenSource? _cts;
        public CancellationTokenSource? Cts
        {
            get => Volatile.Read(ref _cts);
            set => Volatile.Write(ref _cts, value);
        }
        public int Generation { get; set; }
        public string? BoundLogicalKey { get; set; }
        public string? BoundCacheKey { get; set; }

        public void CancelPending()
        {
            var cts = Interlocked.Exchange(ref _cts, null);
            if (cts is null) return;
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
            try { cts.Dispose(); } catch (ObjectDisposedException) { }
        }

        public void DetachRetryHandler()
        {
            if (ErrorOverlay is not null && RetryHandler is not null)
            {
                ErrorOverlay.Click -= RetryHandler;
                RetryHandler = null;
            }
        }

        public void ClearAll()
        {
            Generation++;
            BoundLogicalKey = null;
            BoundCacheKey = null;
            CancelPending();
            try { Image.Source = null; } catch (Exception) { }
            Skeleton.Visibility = Visibility.Visible;
            if (ErrorOverlay is not null)
            {
                DetachRetryHandler();
                ErrorOverlay.Visibility = Visibility.Collapsed;
            }
        }
    }

    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _prefetchTimer;
    private readonly List<Action> _deferredDecodes = [];

    private ImageSlot CreateImageSlot(double cornerRadius = 8, bool showErrorOverlay = true)
    {
        var skeleton = new Border
        {
            Background = _skeletonBrush,
            CornerRadius = new CornerRadius(cornerRadius),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch
        };
        var img = new Image
        {
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        Button? errorBtn = showErrorOverlay
            ? new Button
            {
                Visibility = Visibility.Collapsed,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Padding = new Thickness(10, 4, 10, 4),
                CornerRadius = new CornerRadius(6),
                FontSize = 11.5,
                Background = _panelBrush,
                Foreground = _textSecondaryBrush,
                BorderThickness = new Thickness(1),
                BorderBrush = _borderHairlineBrush,
                Content = UiText.Get("图片加载失败") + " · " + UiText.Get("重试")
            }
            : null;

        var inner = new Grid();
        inner.Children.Add(skeleton);
        inner.Children.Add(img);
        if (errorBtn is not null)
            inner.Children.Add(errorBtn);

        var frame = new Border
        {
            CornerRadius = new CornerRadius(cornerRadius),
            Background = _transparentBrush,
            Child = inner
        };
        return new ImageSlot
        {
            Image = img,
            Frame = frame,
            Skeleton = skeleton,
            ErrorOverlay = errorBtn,
            ShowErrorOverlay = showErrorOverlay
        };
    }

    private void DisposeImageTimers()
    {
        if (_prefetchTimer is not null)
        {
            _prefetchTimer.Stop();
            _prefetchTimer = null;
        }
        _deferredDecodes.Clear();
    }

    private void BindImageSlot(
        ImageSlot slot,
        bool isBiliCover,
        string identity,
        ulong updatedUnix,
        string? url,
        byte[]? cachedBytes,
        DecodeTarget target,
        ulong? cacheWorkshopId = null,
        CancellationToken externalCt = default,
        bool cacheOnly = false)
    {
        string logicalKey = BuildLogicalImageKey(isBiliCover, identity, updatedUnix);
        string cacheKey = BuildDecodedCacheKey(logicalKey, target);

        // 1. Identical key already bound & displaying (or actively loading) -> leave untouched!
        if (slot.BoundCacheKey == cacheKey && (slot.Image.Source is not null || slot.Cts is not null))
            return;

        // Retry button re-triggers binding cleanly only on confirmed failure without capturing cachedBytes.
        if (slot.ShowErrorOverlay && slot.ErrorOverlay is not null)
        {
            slot.ErrorOverlay.Visibility = Visibility.Collapsed;
            slot.DetachRetryHandler();
            RoutedEventHandler handler = (_, _) =>
            {
                slot.BoundCacheKey = null;
                byte[]? retryBytes = LookupCachedSlotBytes(isBiliCover, url, target, cacheWorkshopId);
                BindImageSlot(slot, isBiliCover, identity, updatedUnix, url, retryBytes, target, cacheWorkshopId, externalCt, cacheOnly: false);
            };
            slot.RetryHandler = handler;
            slot.ErrorOverlay.Click += handler;
        }
        else if (slot.ErrorOverlay is not null)
        {
            slot.DetachRetryHandler();
            slot.ErrorOverlay.Visibility = Visibility.Collapsed;
        }

        // 2. Exact decoded cache hit -> commit synchronously on UI thread (ZERO skeleton flash!).
        if (_decodedCache.TryGetExact(cacheKey, out var exactBmp) && exactBmp is not null)
        {
            slot.CancelPending();
            slot.Generation++;
            slot.BoundLogicalKey = logicalKey;
            slot.BoundCacheKey = cacheKey;
            slot.Image.Stretch = Stretch.Uniform;
            slot.Image.Source = exactBmp;
            slot.Skeleton.Visibility = Visibility.Collapsed;
            slot.DetachRetryHandler();
            return;
        }

        // 3. Same logical artwork upgrading resolution -> keep current lower-res image visible until HD commits.
        bool isSameArtworkUpgrade = slot.BoundLogicalKey == logicalKey && slot.Image.Source is not null;
        if (!isSameArtworkUpgrade)
        {
            // Check if a lower-res copy of the exact same artwork is already decoded in LRU.
            if (_decodedCache.TryGetAnyForLogical(logicalKey, out var fallbackBmp, out int _) && fallbackBmp is not null)
            {
                slot.Image.Stretch = Stretch.Uniform;
                slot.Image.Source = fallbackBmp;
                slot.Skeleton.Visibility = Visibility.Collapsed;
            }
            else
            {
                // Different work without any decoded cache: clear previous artwork so wrong cover never flashes under new title.
                slot.Image.Source = null;
                slot.Skeleton.Visibility = Visibility.Visible;
            }
        }

        slot.CancelPending();
        int gen = ++slot.Generation;
        slot.BoundLogicalKey = logicalKey;
        slot.BoundCacheKey = cacheKey;

        if (cacheOnly && cachedBytes is not { Length: > 0 })
            return;

        var cts = externalCt.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(_windowCts.Token, externalCt)
            : CancellationTokenSource.CreateLinkedTokenSource(_windowCts.Token);
        slot.Cts = cts;

        _ = LoadSlotAsync(slot, gen, logicalKey, cacheKey, isBiliCover, url, cachedBytes, target, cacheWorkshopId, cts, cacheOnly);
    }

    private async Task LoadSlotAsync(
        ImageSlot slot,
        int expectedGen,
        string logicalKey,
        string cacheKey,
        bool isBiliCover,
        string? url,
        byte[]? cachedBytes,
        DecodeTarget target,
        ulong? cacheWorkshopId,
        CancellationTokenSource localCts,
        bool cacheOnly)
    {
        var ct = localCts.Token;
        bool Current() => !_isClosed && !ct.IsCancellationRequested
            && slot.Generation == expectedGen
            && slot.BoundCacheKey == cacheKey;

        try
        {
            byte[]? bytes = cachedBytes is { Length: > 0 } ? cachedBytes : null;
            bool needHigherAsset = target.UsesFullResolutionAsset
                || (isBiliCover && target.UsesHdBiliAsset
                    && !(_coordinator.TryGetDisplayCoverBytes(url, target.PixelWidth, out var disp)
                         && disp is { Length: > 0 } && ReferenceEquals(disp, bytes)));

            if (bytes is not null)
            {
                var decoded = await DecodeSingleFlightAsync(cacheKey, bytes, target, ct);
                if (decoded is { } px && Current())
                {
                    var bmp = CreateBitmapOnUiThread(cacheKey, logicalKey, px.Pixels, px.Width, px.Height);
                    slot.Image.Stretch = Stretch.Uniform;
                    slot.Image.Source = bmp;
                    slot.Skeleton.Visibility = Visibility.Collapsed;
                    slot.DetachRetryHandler();
                    if (slot.ErrorOverlay is not null) slot.ErrorOverlay.Visibility = Visibility.Collapsed;
                }
                if (!needHigherAsset || cacheOnly)
                    return;
            }

            if (!Current() || cacheOnly) return;
            if (string.IsNullOrWhiteSpace(url))
            {
                if (bytes is null && Current() && slot.Image.Source is null)
                {
                    slot.Skeleton.Visibility = Visibility.Visible;
                    if (slot.ShowErrorOverlay && slot.ErrorOverlay is not null) slot.ErrorOverlay.Visibility = Visibility.Visible;
                }
                return;
            }

            bool acquiredDownload = false;
            try
            {
                await _downloadGate.WaitAsync(ct);
                acquiredDownload = true;
                if (!Current()) return;
                byte[]? fetched = isBiliCover
                    ? (target.UsesFullResolutionAsset
                        ? await _apiClient.DownloadCoverBytesAsync(url, ct, compact: false)
                        : await _apiClient.DownloadCoverBytesAsync(url, ct, target.PixelWidth, target.PixelHeight))
                    : await _options.DownloadPreviewBytesAsync(url, ct);

                if (fetched is not { Length: > 0 })
                {
                    if (Current() && slot.Image.Source is null && slot.ShowErrorOverlay && slot.ErrorOverlay is not null)
                        slot.ErrorOverlay.Visibility = Visibility.Visible;
                    return;
                }

                if (!target.UsesFullResolutionAsset)
                {
                    if (isBiliCover) _coordinator.CacheDisplayCoverBytes(url, target.PixelWidth, fetched);
                    else if (cacheWorkshopId is { } wsId and > 0)
                    {
                        if (target.PixelWidth >= 512) _coordinator.CacheCardPreview(wsId, fetched);
                        else _coordinator.CachePreviewBytes(wsId, fetched);
                    }
                }

                if (!Current()) return;
                var decoded = await DecodeSingleFlightAsync(cacheKey, fetched, target, ct);
                if (decoded is { } px && Current())
                {
                    var bmp = CreateBitmapOnUiThread(cacheKey, logicalKey, px.Pixels, px.Width, px.Height);
                    slot.Image.Stretch = Stretch.Uniform;
                    slot.Image.Source = bmp;
                    slot.Skeleton.Visibility = Visibility.Collapsed;
                    slot.DetachRetryHandler();
                    if (slot.ErrorOverlay is not null) slot.ErrorOverlay.Visibility = Visibility.Collapsed;
                }
            }
            catch (ObjectDisposedException) when (Volatile.Read(ref _imagePipelineDisposed) != 0 || _isClosed) { }
            finally
            {
                if (acquiredDownload)
                {
                    try { _downloadGate.Release(); } catch (ObjectDisposedException) { }
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested || _isClosed) { }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (Current() && slot.Image.Source is null && slot.ShowErrorOverlay && slot.ErrorOverlay is not null)
                slot.ErrorOverlay.Visibility = Visibility.Visible;
            System.Diagnostics.Debug.WriteLine($"V3 image slot skipped: {ex.GetType().Name}");
        }
        finally
        {
            if (ReferenceEquals(slot.Cts, localCts))
            {
                slot.Cts = null;
                try { localCts.Dispose(); } catch (ObjectDisposedException) { }
            }
        }
    }

    private byte[]? LookupCachedSlotBytes(bool isBiliCover, string? url, DecodeTarget target, ulong? cacheWorkshopId)
    {
        if (isBiliCover)
            return _coordinator.TryGetDisplayCoverBytes(url, target.PixelWidth, out var b) ? b : null;
        if (cacheWorkshopId is { } id and > 0)
        {
            if (_coordinator.TryGetCardPreview(id, out var cardBytes) && cardBytes is { Length: > 0 })
                return cardBytes;
            if (_coordinator.TryGetCachedPreviewBytes(id, out var cached) && cached is { Length: > 0 })
                return cached;
        }
        return null;
    }

    private void ScheduleAdjacentPrefetch(int selectedIndex)
    {
        if (_lowMemoryImageMode || _isClosed || _activeTab == BilibiliTabKey.History)
            return;
        if (_prefetchTimer is null)
        {
            _prefetchTimer = DispatcherQueue.CreateTimer();
            _prefetchTimer.IsRepeating = false;
            _prefetchTimer.Interval = TimeSpan.FromMilliseconds(80);
            _prefetchTimer.Tick += (_, _) => RunAdjacentPrefetch();
        }
        _prefetchTimer.Stop();
        _prefetchTimer.Start();
    }

    private void RunAdjacentPrefetch()
    {
        if (_lowMemoryImageMode || _isClosed || _activeTab == BilibiliTabKey.History || _currentBucketItems.Length == 0)
            return;
        int cur = _selectedWheelIndex;
        int[] neighbors = [cur - 1, cur + 1];
        double scale = Root.XamlRoot?.RasterizationScale ?? 1.0;
        var biliTarget = BilibiliComparisonLayout.ResolveBiliListDecodeTarget(200, scale);
        var thumbTarget = new DecodeTarget(240, 135, PreviewPurpose.BiliList);
        foreach (int idx in neighbors)
        {
            if (idx < 0 || idx >= _currentBucketItems.Length) continue;
            var item = _currentBucketItems[idx];
            if (_coordinator.TryGetDisplayCoverBytes(item.Video.CoverUrl, biliTarget.PixelWidth, out var biliBytes)
                && biliBytes is { Length: > 0 })
            {
                _ = WarmDecodedCacheAsync(true, item.Video.CoverUrl, 0, biliBytes, thumbTarget);
            }
        }
    }

    private async Task WarmDecodedCacheAsync(bool isBili, string identity, ulong updatedUnix, byte[] bytes, DecodeTarget target)
    {
        string logicalKey = BuildLogicalImageKey(isBili, identity, updatedUnix);
        string cacheKey = BuildDecodedCacheKey(logicalKey, target);
        if (_decodedCache.TryGetExact(cacheKey, out _)) return;
        try
        {
            var decoded = await DecodeSingleFlightAsync(cacheKey, bytes, target, _windowCts.Token);
            if (!_isClosed && decoded is { } px)
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (_isClosed) return;
                    if (!_decodedCache.TryGetExact(cacheKey, out _))
                        _ = CreateBitmapOnUiThread(cacheKey, logicalKey, px.Pixels, px.Width, px.Height);
                });
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is not OutOfMemoryException) { }
    }
}
