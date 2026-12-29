using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using WallArchivist.Services;

namespace WallArchivist.Views;

public sealed partial class BilibiliHarvestWindow
{
    /// <summary>
    /// Decoupled image slot with strict state tracking, non-bubbling retry overlay,
    /// source-quality tier protection (prevents 320x180 scan bytes polluting 1280px Inspector cache),
    /// and live cross-view AssetReady sync.
    /// </summary>
    private sealed class ImageSlot
    {
        public required Image Image { get; init; }
        public required Border Frame { get; init; }
        public required Border Skeleton { get; init; }
        public Stretch PreferredStretch { get; set; } = Stretch.UniformToFill;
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
        public int DisplayedQualityTier { get; set; } = -1;
        public int SourcePixelWidth { get; set; }
        public int SourcePixelHeight { get; set; }
        public bool IsLoading { get; set; }
        public bool IsFailed { get; set; }
        public Action? RetryAction { get; set; }
        public Action<ImageAssetReadyEvent>? UpgradeAction { get; set; }
        public Action<ImageSlot>? StateChanged { get; set; }

        public void CancelPending()
        {
            var cts = Interlocked.Exchange(ref _cts, null);
            if (cts is null) return;
            // Cancel only; LoadSlotAsync's finally always disposes its own localCts so rapid scroll never races disposal.
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
        }

        public void DetachRetryHandler()
        {
            if (ErrorOverlay is not null && RetryHandler is not null)
            {
                ErrorOverlay.Click -= RetryHandler;
                RetryHandler = null;
            }
            RetryAction = null;
        }

        public void ClearAll()
        {
            Generation++;
            BoundLogicalKey = null;
            BoundCacheKey = null;
            DisplayedQualityTier = -1;
            SourcePixelWidth = 0;
            SourcePixelHeight = 0;
            IsLoading = false;
            IsFailed = false;
            UpgradeAction = null;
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
    private readonly HashSet<ImageSlot> _trackedImageSlots = [];

    private ImageSlot CreateImageSlot(
        double cornerRadius = 8,
        bool showErrorOverlay = true,
        Stretch preferredStretch = Stretch.UniformToFill)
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
            Stretch = preferredStretch,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch
        };
        Button? errorBtn = showErrorOverlay
            ? new Button
            {
                Visibility = Visibility.Collapsed,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Padding = new Thickness(10, 4, 10, 4),
                CornerRadius = new CornerRadius(6),
                FontSize = 12,
                Background = _panelBrush,
                Foreground = _textSecondaryBrush,
                BorderThickness = new Thickness(1),
                BorderBrush = _borderHairlineBrush,
                Tag = "ImageSlotRetryButton",
                Content = UiText.Get("图片加载失败") + " · " + UiText.Get("重试")
            }
            : null;

        if (errorBtn is not null)
        {
            // Strictly intercept Tapped and PointerPressed so clicking Retry NEVER bubbles up to open Inspector!
            errorBtn.Tapped += (_, e) => e.Handled = true;
            errorBtn.PointerPressed += (_, e) => e.Handled = true;
        }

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
        var slot = new ImageSlot
        {
            Image = img,
            Frame = frame,
            Skeleton = skeleton,
            PreferredStretch = preferredStretch,
            ErrorOverlay = errorBtn,
            ShowErrorOverlay = showErrorOverlay
        };
        _trackedImageSlots.Add(slot);
        return slot;
    }

    private void ReleaseImageSlot(ImageSlot slot)
    {
        slot.StateChanged = null;
        slot.ClearAll();
        _trackedImageSlots.Remove(slot);
    }

    private static bool IsEventFromRetryButton(object? originalSource)
    {
        DependencyObject? cur = originalSource as DependencyObject;
        while (cur is not null)
        {
            if (cur is Button b && b.Tag is string tag && tag == "ImageSlotRetryButton")
                return true;
            cur = VisualTreeHelper.GetParent(cur);
        }
        return false;
    }

    private void StopImageTimersForHide()
    {
        _prefetchTimer?.Stop();
    }

    private void DisposeImageTimers()
    {
        if (_prefetchTimer is not null)
        {
            _prefetchTimer.Stop();
            _prefetchTimer.Tick -= OnPrefetchTimerTick;
            _prefetchTimer = null;
        }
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
        bool cacheOnly = false,
        ImageFetchPriority? priorityOverride = null,
        string? originalFallbackUrl = null,
        bool forceNetworkRefresh = false,
        int? cachedBytesQualityTier = null)
    {
        string logicalKey = BuildLogicalImageKey(isBiliCover, identity, updatedUnix);
        int targetTier = ResolveTargetQualityTier(target);
        string cacheKey = BuildDecodedCacheKey(logicalKey, target, targetTier);
        var priority = priorityOverride ?? InferSlotPriority(isBiliCover, target);

        // 1. Identical key already bound & displaying (or actively loading) -> leave untouched!
        if (!forceNetworkRefresh
            && slot.BoundCacheKey == cacheKey
            && !slot.IsFailed
            && (slot.Image.Source is not null || slot.Cts is not null))
        {
            return;
        }

        slot.IsFailed = false;
        Action retryFn = () =>
        {
            slot.BoundCacheKey = null;
            slot.IsFailed = false;
            // NEVER capture stale externalCt on manual retry: bind cleanly to active window/inspector lifetime.
            var freshCt = ReferenceEquals(slot, _inspSrcSlot) || ReferenceEquals(slot, _inspRefSlot) || ReferenceEquals(slot, _inspCurSlot)
                ? (_inspectorCts?.Token ?? _windowCts.Token)
                : CancellationToken.None;
            BindImageSlot(
                slot, isBiliCover, identity, updatedUnix, url,
                cachedBytes: null, target, cacheWorkshopId,
                externalCt: freshCt, cacheOnly: false,
                priorityOverride: target.UsesFullResolutionAsset ? ImageFetchPriority.P0 : ImageFetchPriority.P1,
                originalFallbackUrl: originalFallbackUrl,
                forceNetworkRefresh: true);
        };
        slot.RetryAction = retryFn;

        if (slot.ShowErrorOverlay && slot.ErrorOverlay is not null)
        {
            slot.ErrorOverlay.Visibility = Visibility.Collapsed;
            slot.DetachRetryHandler();
            RoutedEventHandler handler = (_, _) => retryFn();
            slot.RetryHandler = handler;
            slot.RetryAction = retryFn;
            slot.ErrorOverlay.Click += handler;
        }
        else if (slot.ErrorOverlay is not null)
        {
            slot.DetachRetryHandler();
            slot.RetryAction = retryFn;
            slot.ErrorOverlay.Visibility = Visibility.Collapsed;
        }

        // Subscribe slot to live cross-view AssetReady upgrades (e.g. Inspector finishes -> outer failed card updates immediately!).
        slot.UpgradeAction = evt =>
        {
            if (_isClosed || slot.BoundLogicalKey != logicalKey) return;
            if (!slot.IsFailed && slot.Image.Source is not null && slot.DisplayedQualityTier >= evt.QualityTier)
                return;
            // Rebind using the freshly verified bytes without closing Inspector!
            slot.IsFailed = false;
            slot.BoundCacheKey = null;
            var freshCt = ReferenceEquals(slot, _inspSrcSlot) || ReferenceEquals(slot, _inspRefSlot) || ReferenceEquals(slot, _inspCurSlot)
                ? (_inspectorCts?.Token ?? _windowCts.Token)
                : CancellationToken.None;
            BindImageSlot(
                slot, isBiliCover, identity, updatedUnix, url,
                cachedBytes: evt.VerifiedBytes, target, cacheWorkshopId,
                externalCt: freshCt, cacheOnly: evt.QualityTier >= targetTier,
                priorityOverride: priority,
                originalFallbackUrl: originalFallbackUrl,
                forceNetworkRefresh: false,
                cachedBytesQualityTier: evt.QualityTier);
        };

        // 2. Exact decoded cache hit at target quality tier -> commit synchronously (ZERO skeleton flash!).
        if (!forceNetworkRefresh && _decodedCache.TryGetExact(cacheKey, out var exactBmp, out int exactSrcW, out int exactSrcH) && exactBmp is not null)
        {
            slot.CancelPending();
            slot.Generation++;
            slot.BoundLogicalKey = logicalKey;
            slot.BoundCacheKey = cacheKey;
            slot.DisplayedQualityTier = targetTier;
            slot.SourcePixelWidth = exactSrcW;
            slot.SourcePixelHeight = exactSrcH;
            slot.IsLoading = false;
            slot.IsFailed = false;
            slot.Image.Stretch = slot.PreferredStretch;
            slot.Image.Source = exactBmp;
            slot.Skeleton.Visibility = Visibility.Collapsed;
            if (slot.ErrorOverlay is not null) slot.ErrorOverlay.Visibility = Visibility.Collapsed;
            slot.StateChanged?.Invoke(slot);
            UpdateFailedImageRetryButton();
            NotifyWorkspaceSlotCommitted(slot);
            return;
        }

        // 3. Same logical artwork upgrading resolution -> keep current lower-res preview visible until HD commits!
        bool isSameArtworkUpgrade = slot.BoundLogicalKey == logicalKey && slot.Image.Source is not null;
        if (!isSameArtworkUpgrade)
        {
            if (_decodedCache.TryGetAnyForLogical(logicalKey, out var fallbackBmp, out int _, out int fbW, out int fbH) && fallbackBmp is not null)
            {
                slot.Image.Stretch = slot.PreferredStretch;
                slot.Image.Source = fallbackBmp;
                slot.SourcePixelWidth = fbW;
                slot.SourcePixelHeight = fbH;
                slot.Skeleton.Visibility = Visibility.Collapsed;
            }
            else
            {
                slot.Image.Source = null;
                slot.DisplayedQualityTier = -1;
                slot.SourcePixelWidth = 0;
                slot.SourcePixelHeight = 0;
                slot.Skeleton.Visibility = Visibility.Visible;
            }
        }

        slot.CancelPending();
        int gen = ++slot.Generation;
        slot.BoundLogicalKey = logicalKey;
        slot.BoundCacheKey = cacheKey;

        if (cacheOnly && cachedBytes is not { Length: > 0 })
        {
            slot.IsLoading = false;
            slot.StateChanged?.Invoke(slot);
            return;
        }

        slot.IsLoading = true;
        slot.StateChanged?.Invoke(slot);

        var cts = externalCt.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(_windowCts.Token, externalCt)
            : CancellationTokenSource.CreateLinkedTokenSource(_windowCts.Token);
        slot.Cts = cts;

        _ = LoadSlotAsync(
            slot, gen, logicalKey, cacheKey, targetTier, isBiliCover, identity, updatedUnix,
            url, originalFallbackUrl, cachedBytes, target, cacheWorkshopId, priority, cts, cacheOnly, forceNetworkRefresh, cachedBytesQualityTier);
    }

    private async Task LoadSlotAsync(
        ImageSlot slot,
        int expectedGen,
        string logicalKey,
        string cacheKey,
        int targetTier,
        bool isBiliCover,
        string identity,
        ulong updatedUnix,
        string? url,
        string? originalFallbackUrl,
        byte[]? cachedBytes,
        DecodeTarget target,
        ulong? cacheWorkshopId,
        ImageFetchPriority priority,
        CancellationTokenSource localCts,
        bool cacheOnly,
        bool forceNetworkRefresh,
        int? cachedBytesQualityTier)
    {
        var ct = localCts.Token;
        bool Current() => !_isClosed && !_isHidden && !ct.IsCancellationRequested
            && slot.Generation == expectedGen
            && slot.BoundCacheKey == cacheKey;

        try
        {
            // Step A: Resolve exact-tier bytes vs temporary low-res preview bytes (anti-pollution!).
            byte[]? exactBytes = null;
            byte[]? tempPreviewBytes = null;

            if (!forceNetworkRefresh)
            {
                if (cachedBytes is { Length: > 0 } && BilibiliImagePipeline.IsValidImageHeader(cachedBytes))
                {
                    bool isExactMatch = isBiliCover
                        && _coordinator.TryGetExactDisplayCoverBytes(url, target.UsesFullResolutionAsset ? 4096 : target.PixelWidth, out var exactBili)
                        && ReferenceEquals(exactBili, cachedBytes);
                    bool isFullResMatch = isBiliCover
                        && _coordinator.TryGetExactDisplayCoverBytes(url, 4096, out var fullResBili)
                        && ReferenceEquals(fullResBili, cachedBytes);
                    if (BilibiliImagePipeline.IsCachedBytesSufficientForTier(
                        isBiliCover, cachedBytesQualityTier, isExactMatch, isFullResMatch, targetTier))
                    {
                        exactBytes = cachedBytes;
                    }
                    else
                    {
                        tempPreviewBytes = cachedBytes;
                    }
                }

                // Check exact-tier Steam disk LRU cache before hitting network!
                if (!isBiliCover && exactBytes is null && !target.UsesFullResolutionAsset
                    && cacheWorkshopId is { } diskWsId and > 0
                    && _steamDiskCache is { } diskCache)
                {
                    int diskTier = target.PixelWidth <= 256 ? 256 : 512;
                    if (diskCache.TryGet(diskWsId, updatedUnix, diskTier, out var diskBytes) && diskBytes is { Length: > 0 })
                        exactBytes = diskBytes;
                }

                // For Bili HD/Inspector, if no exact HD bytes cached yet, grab low-res scan bytes ONLY as temporary preview!
                if (isBiliCover && exactBytes is null && tempPreviewBytes is null
                    && _coordinator.TryGetPreviewFallbackCoverBytes(url, out var previewFallback))
                {
                    tempPreviewBytes = previewFallback;
                }
            }

            // Step B: If we have a low-res preview, display it under its OWN low-res cache key (NEVER polluting targetTier cacheKey!).
            if (exactBytes is null && tempPreviewBytes is { Length: > 0 } && slot.Image.Source is null)
            {
                string previewCacheKey = BuildDecodedCacheKey(logicalKey, target, sourceQualityTier: 0);
                using var previewDecoded = await DecodeSingleFlightAsync(previewCacheKey, tempPreviewBytes, target, ct);
                if (previewDecoded is { } ppx && Current() && slot.DisplayedQualityTier < 0)
                {
                    var previewBmp = CreateBitmapOnUiThread(previewCacheKey, logicalKey, ppx.Bitmap, ppx.Width, ppx.Height, ppx.SourceWidth, ppx.SourceHeight);
                    slot.Image.Stretch = slot.PreferredStretch;
                    slot.Image.Source = previewBmp;
                    slot.DisplayedQualityTier = 0;
                    slot.SourcePixelWidth = ppx.SourceWidth;
                    slot.SourcePixelHeight = ppx.SourceHeight;
                    slot.Skeleton.Visibility = Visibility.Collapsed;
                    if (slot.ErrorOverlay is not null) slot.ErrorOverlay.Visibility = Visibility.Collapsed;
                    slot.StateChanged?.Invoke(slot);
                }
            }

            // Step C: If we already have exact-tier bytes in memory/disk cache, decode and commit!
            if (exactBytes is { Length: > 0 })
            {
                using var decoded = await DecodeSingleFlightAsync(cacheKey, exactBytes, target, ct);
                if (decoded is { } px && Current())
                {
                    if (!isBiliCover && cacheWorkshopId is { } cachedWsId and > 0
                        && exactBytes.Length <= WorkshopThumbnailDiskCache.MaxEntryBytes
                        && !_coordinator.TryGetCachedPreviewBytes(cachedWsId, out _))
                    {
                        if (target.PixelWidth >= 512 || target.UsesFullResolutionAsset)
                            _coordinator.CacheCardPreview(cachedWsId, exactBytes);
                        else
                            _coordinator.CachePreviewBytes(cachedWsId, exactBytes);
                    }
                    var bmp = CreateBitmapOnUiThread(cacheKey, logicalKey, px.Bitmap, px.Width, px.Height, px.SourceWidth, px.SourceHeight);
                    CommitSlotBitmap(slot, bmp, targetTier, px.SourceWidth, px.SourceHeight);
                    return;
                }
                // Cached bytes failed decode -> treat as corrupt, invalidate disk cache and re-fetch from network!
                if (!isBiliCover && cacheWorkshopId is { } corruptId and > 0)
                    _steamDiskCache?.Invalidate(corruptId, updatedUnix, target.PixelWidth <= 256 ? 256 : 512);
            }

            if (!Current() || cacheOnly)
            {
                if (Current()) { slot.IsLoading = false; slot.StateChanged?.Invoke(slot); }
                return;
            }

            if (string.IsNullOrWhiteSpace(url))
            {
                if (Current()) MarkSlotFailed(slot);
                return;
            }

            // Step D: Fetch over dual-channel priority pipeline (network slot released immediately after HTTP body read!).
            var profile = target.UsesFullResolutionAsset
                ? ImageRequestProfile.InspectorFull
                : (target.PixelWidth <= 256 ? ImageRequestProfile.Thumbnail : ImageRequestProfile.Card);

            byte[]? fetched;
            if (isBiliCover)
            {
                string biliFlightKey = $"bili:{targetTier}:{BilibiliApiClient.StripStandardBiliCdnSuffix(BilibiliApiClient.NormalizeHttpsImageUrl(url))}";
                fetched = await BilibiliImagePipeline.Shared.FetchBiliCoverAsync(
                    biliFlightKey,
                    priority,
                    token => target.UsesFullResolutionAsset
                        ? _apiClient.DownloadCoverBytesAsync(url, token, compact: false)
                        : _apiClient.DownloadCoverBytesAsync(url, token, target.PixelWidth, target.PixelHeight),
                    ct,
                    bypassInFlight: forceNetworkRefresh);
            }
            else
            {
                string fallback = !string.IsNullOrWhiteSpace(originalFallbackUrl)
                    ? originalFallbackUrl
                    : WorkshopSubscriptions.StripResizeQueryParams(url);
                fetched = await BilibiliImagePipeline.Shared.FetchSteamPreviewAsync(
                    primaryUrl: url,
                    originalPreviewUrl: fallback,
                    priority: priority,
                    profile: profile,
                    ct: ct,
                    bypassInFlight: forceNetworkRefresh);
            }

            if (!Current()) return;

            if (fetched is not { Length: > 0 })
            {
                MarkSlotFailed(slot);
                return;
            }

            // Step E: Decode & verify BEFORE caching (corrupt images or HTML error pages NEVER enter memory or disk cache!).
            DecodedFrameLease? decodedFresh = await DecodeSingleFlightAsync(cacheKey, fetched, target, ct);
            try
            {
                if (decodedFresh is null && !isBiliCover)
                {
                    // Resized Steam asset decoded corrupt -> fall back to original PreviewUrl once!
                    string fallback = !string.IsNullOrWhiteSpace(originalFallbackUrl)
                        ? originalFallbackUrl
                        : WorkshopSubscriptions.StripResizeQueryParams(url);
                    if (!string.IsNullOrWhiteSpace(fallback) && !string.Equals(fallback, url, StringComparison.OrdinalIgnoreCase))
                    {
                        byte[]? origBytes = await BilibiliImagePipeline.Shared.FetchSteamPreviewAsync(
                            primaryUrl: fallback,
                            originalPreviewUrl: null,
                            priority: priority,
                            profile: profile,
                            ct: ct,
                            bypassInFlight: true);
                        if (origBytes is { Length: > 0 } && Current())
                        {
                            decodedFresh = await DecodeSingleFlightAsync(cacheKey, origBytes, target, ct);
                            if (decodedFresh is not null)
                                fetched = origBytes;
                        }
                    }
                }

                if (!Current()) return;

                if (decodedFresh is not { } validPx)
                {
                    MarkSlotFailed(slot);
                    return;
                }

                // Step F: Decode succeeded! Now persist verified bytes to memory + Steam disk LRU cache.
                if (isBiliCover)
                {
                    if (target.UsesFullResolutionAsset)
                        _coordinator.CacheFullResBiliCoverBytes(url, fetched);
                    else
                        _coordinator.CacheDisplayCoverBytes(url, target.PixelWidth, fetched);
                }
                else if (cacheWorkshopId is { } wsId and > 0)
                {
                    if (fetched.Length <= WorkshopThumbnailDiskCache.MaxEntryBytes)
                    {
                        if (target.PixelWidth >= 512 || target.UsesFullResolutionAsset)
                            _coordinator.CacheCardPreview(wsId, fetched);
                        else
                            _coordinator.CachePreviewBytes(wsId, fetched);

                        if (!target.UsesFullResolutionAsset)
                            _steamDiskCache?.TryPut(wsId, updatedUnix, target.PixelWidth <= 256 ? 256 : 512, fetched);
                    }
                }

                var finalBmp = CreateBitmapOnUiThread(cacheKey, logicalKey, validPx.Bitmap, validPx.Width, validPx.Height, validPx.SourceWidth, validPx.SourceHeight);
                CommitSlotBitmap(slot, finalBmp, targetTier, validPx.SourceWidth, validPx.SourceHeight);

                // Step G: Broadcast cross-view AssetReady so any failed/lower-res outer card or drawer updates immediately!
                BilibiliImagePipeline.Shared.PublishAssetReady(new ImageAssetReadyEvent(
                    IsBiliCover: isBiliCover,
                    AssetIdentity: logicalKey,
                    UpdatedUnix: updatedUnix,
                    QualityTier: targetTier,
                    VerifiedBytes: fetched,
                    PixelWidth: validPx.SourceWidth,
                    PixelHeight: validPx.SourceHeight));
            }
            finally
            {
                decodedFresh?.Dispose();
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested || _isClosed) { }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (Current())
                MarkSlotFailed(slot);
            System.Diagnostics.Debug.WriteLine($"V3 image slot skipped: {ex.GetType().Name}");
        }
        finally
        {
            if (ReferenceEquals(slot.Cts, localCts))
                slot.Cts = null;
            try { localCts.Dispose(); } catch (ObjectDisposedException) { }
        }
    }

    private void CommitSlotBitmap(
        ImageSlot slot,
        Microsoft.UI.Xaml.Media.Imaging.WriteableBitmap bmp,
        int qualityTier,
        int sourceWidth,
        int sourceHeight)
    {
        // Never downgrade a higher-quality image with a late lower-quality frame.
        if (slot.Image.Source is not null && slot.DisplayedQualityTier > qualityTier)
            return;
        slot.Image.Stretch = slot.PreferredStretch;
        slot.Image.Source = bmp;
        slot.DisplayedQualityTier = qualityTier;
        slot.SourcePixelWidth = sourceWidth;
        slot.SourcePixelHeight = sourceHeight;
        slot.IsLoading = false;
        slot.IsFailed = false;
        slot.Skeleton.Visibility = Visibility.Collapsed;
        if (slot.ErrorOverlay is not null) slot.ErrorOverlay.Visibility = Visibility.Collapsed;
        slot.StateChanged?.Invoke(slot);
        UpdateFailedImageRetryButton();
        NotifyWorkspaceSlotCommitted(slot);
    }

    private void NotifyWorkspaceSlotCommitted(ImageSlot slot)
    {
        if (_isClosed || _isHidden || _suppressAutoScoreSchedule || CurrentItem is not { } cur)
            return;
        if (!BilibiliHarvestCoordinator.HasUncomparedNonDirectCandidate(cur))
            return;
        if (ReferenceEquals(slot, _wsSourceCover))
        {
            ScheduleLoadedCoverAutoScore(cur);
            return;
        }
        for (int i = 0; i < _activeCards.Count; i++)
        {
            if (ReferenceEquals(_activeCards[i].Cover, slot))
            {
                ScheduleLoadedCoverAutoScore(cur);
                return;
            }
        }
    }

    private void MarkSlotFailed(ImageSlot slot)
    {
        slot.IsLoading = false;
        slot.IsFailed = true;
        if (slot.Image.Source is null)
            slot.Skeleton.Visibility = Visibility.Visible;
        if (slot.ShowErrorOverlay && slot.ErrorOverlay is not null)
            slot.ErrorOverlay.Visibility = Visibility.Visible;
        slot.StateChanged?.Invoke(slot);
        UpdateFailedImageRetryButton();
    }

    private readonly KeyedLatestBatchQueue<string, ImageAssetReadyEvent> _pendingAssetReady = new(StringComparer.Ordinal);
    private readonly List<ImageAssetReadyEvent> _drainedAssetReady = [];
    private readonly List<ImageSlot> _trackedSlotsScratch = [];

    private void OnImageAssetReady(ImageAssetReadyEvent evt)
    {
        if (_isClosed || _isHidden || Volatile.Read(ref _imagePipelineDisposed) != 0) return;
        if (!_pendingAssetReady.Enqueue(
            evt.AssetIdentity,
            evt,
            static (existing, incoming) => incoming.QualityTier >= existing.QualityTier))
        {
            return;
        }
        try
        {
            if (!DispatcherQueue.TryEnqueue(DrainPendingAssetReadyOnUiThread))
                _pendingAssetReady.MarkScheduleFailed();
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException or ObjectDisposedException)
        {
            _pendingAssetReady.MarkScheduleFailed();
        }
    }

    private void DrainPendingAssetReadyOnUiThread()
    {
        if (_pendingAssetReady.DrainInto(_drainedAssetReady) == 0)
            return;
        if (_isClosed || _isHidden)
        {
            _drainedAssetReady.Clear();
            return;
        }

        ImageAssetReadyEvent? single = _drainedAssetReady.Count == 1 ? _drainedAssetReady[0] : null;
        Dictionary<string, ImageAssetReadyEvent>? lookup = null;
        if (single is null)
        {
            lookup = new Dictionary<string, ImageAssetReadyEvent>(_drainedAssetReady.Count, StringComparer.Ordinal);
            for (int i = 0; i < _drainedAssetReady.Count; i++)
                lookup[_drainedAssetReady[i].AssetIdentity] = _drainedAssetReady[i];
        }
        _drainedAssetReady.Clear();

        if (_trackedImageSlots.Count > 0)
        {
            _trackedSlotsScratch.Clear();
            foreach (var tracked in _trackedImageSlots)
                _trackedSlotsScratch.Add(tracked);
            try
            {
                for (int i = 0; i < _trackedSlotsScratch.Count; i++)
                {
                    var slot = _trackedSlotsScratch[i];
                    if (slot.BoundLogicalKey is not { Length: > 0 } key) continue;
                    ImageAssetReadyEvent? evt = single is not null
                        ? (string.Equals(key, single.AssetIdentity, StringComparison.Ordinal) ? single : null)
                        : (lookup!.TryGetValue(key, out var found) ? found : null);
                    if (evt is not null && (slot.IsFailed || slot.Image.Source is null || slot.DisplayedQualityTier < evt.QualityTier))
                        slot.UpgradeAction?.Invoke(evt);
                }
            }
            finally
            {
                _trackedSlotsScratch.Clear();
            }
        }
        UpdateFailedImageRetryButton();
    }

    private int CountFailedSlotsOnPage()
    {
        int failed = 0;
        if (_wsSourceCover is { IsFailed: true }) failed++;
        foreach (var card in _activeCards)
            if (card.Cover.IsFailed) failed++;
        foreach (var compSlot in _activeCompilationSlots)
            if (compSlot.IsFailed) failed++;
        foreach (var wheel in _wheelSlots)
            if (wheel is not null && wheel.Cover.IsFailed) failed++;
        foreach (var drawer in _drawerThumbs)
            if (drawer.IsFailed) failed++;
        if (_isInspectorOpen)
        {
            if (_inspSrcSlot is { IsFailed: true }) failed++;
            if (_inspRefSlot is { IsFailed: true }) failed++;
            if (_inspCurSlot is { IsFailed: true }) failed++;
        }
        return failed;
    }

    private void RetryAllFailedImagesOnPage()
    {
        if (_isClosed) return;
        UiSoundService.Shared.Play(UiSoundCue.Tap);
        var toRetry = new List<ImageSlot>();
        if (_wsSourceCover is { IsFailed: true }) toRetry.Add(_wsSourceCover);
        foreach (var card in _activeCards)
            if (card.Cover.IsFailed) toRetry.Add(card.Cover);
        foreach (var compSlot in _activeCompilationSlots)
            if (compSlot.IsFailed) toRetry.Add(compSlot);
        foreach (var wheel in _wheelSlots)
            if (wheel is not null && wheel.Cover.IsFailed) toRetry.Add(wheel.Cover);
        foreach (var drawer in _drawerThumbs)
            if (drawer.IsFailed) toRetry.Add(drawer);
        if (_isInspectorOpen)
        {
            if (_inspSrcSlot is { IsFailed: true }) toRetry.Add(_inspSrcSlot);
            if (_inspRefSlot is { IsFailed: true }) toRetry.Add(_inspRefSlot);
            if (_inspCurSlot is { IsFailed: true }) toRetry.Add(_inspCurSlot);
        }

        foreach (var slot in toRetry)
            slot.RetryAction?.Invoke();
        UpdateFailedImageRetryButton();
    }

    private void UpdateFailedImageRetryButton()
    {
        if (_tbRetryFailedBtn is null || _isClosed) return;
        int failed = CountFailedSlotsOnPage();
        _tbRetryFailedBtn.Visibility = failed > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (failed > 0)
            _tbRetryFailedBtn.Content = UiText.Format($"重试失败图片 ({failed})");
    }

    private static ImageFetchPriority InferSlotPriority(bool isBiliCover, DecodeTarget target)
    {
        if (target.UsesFullResolutionAsset) return ImageFetchPriority.P0;
        if (isBiliCover && target.PixelWidth >= 640) return ImageFetchPriority.P0;
        return ImageFetchPriority.P1;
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
            _prefetchTimer.Tick += OnPrefetchTimerTick;
        }
        _prefetchTimer.Stop();
        _prefetchTimer.Start();
    }

    private void OnPrefetchTimerTick(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args) =>
        RunAdjacentPrefetch();

    private void RunAdjacentPrefetch()
    {
        if (_lowMemoryImageMode || _isClosed || _isHidden || _activeTab == BilibiliTabKey.History || _currentBucketItems.Length == 0)
            return;
        int cur = _selectedWheelIndex;
        int[] neighbors = [cur - 1, cur + 1];
        var thumbTarget = new DecodeTarget(240, 135, PreviewPurpose.BiliList);
        foreach (int idx in neighbors)
        {
            if (idx < 0 || idx >= _currentBucketItems.Length) continue;
            var item = _currentBucketItems[idx];
            if (_coordinator.TryGetPreviewFallbackCoverBytes(item.Video.CoverUrl, out var biliBytes)
                && biliBytes is { Length: > 0 })
            {
                _ = WarmDecodedCacheAsync(true, item.Video.CoverUrl, 0, biliBytes, thumbTarget);
            }
        }
    }

    private async Task WarmDecodedCacheAsync(bool isBili, string identity, ulong updatedUnix, byte[] bytes, DecodeTarget target)
    {
        if (_isClosed || _isHidden) return;
        string logicalKey = BuildLogicalImageKey(isBili, identity, updatedUnix);
        string cacheKey = BuildDecodedCacheKey(logicalKey, target, sourceQualityTier: 0);
        if (_decodedCache.TryGetExact(cacheKey, out _)) return;
        try
        {
            var decoded = await DecodeSingleFlightAsync(cacheKey, bytes, target, _windowCts.Token);
            if (decoded is not { } px) return;
            if (_isClosed || _isHidden)
            {
                px.Dispose();
                return;
            }
            bool enqueued = false;
            try
            {
                enqueued = DispatcherQueue.TryEnqueue(() =>
                {
                    try
                    {
                        if (_isClosed || _isHidden) return;
                        if (!_decodedCache.TryGetExact(cacheKey, out _))
                            _ = CreateBitmapOnUiThread(cacheKey, logicalKey, px.Bitmap, px.Width, px.Height, px.SourceWidth, px.SourceHeight);
                    }
                    finally
                    {
                        px.Dispose();
                    }
                });
            }
            catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException or ObjectDisposedException)
            {
                enqueued = false;
            }
            if (!enqueued)
                px.Dispose();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is not OutOfMemoryException) { }
    }
}
