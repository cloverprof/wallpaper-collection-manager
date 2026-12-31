using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media.Imaging;
using WallArchivist.Services;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace WallArchivist.Views;

public sealed partial class WorkshopBrowserWindow
{
    private enum CoverLoadState
    {
        Idle,
        Loading,
        Loaded,
        Failed,
        NoPreview
    }

    private sealed class PendingStaticSurfaceBind(
        WorkshopRemoteItem item,
        SoftwareBitmap softBmp,
        bool isGif,
        long accountedBytes,
        int hideEpoch,
        CancellationToken ct,
        TaskCompletionSource<WorkshopPreviewLoadResult<BoundedPreviewEntry>?> tcs)
    {
        public WorkshopRemoteItem Item { get; } = item;
        public SoftwareBitmap SoftBmp { get; } = softBmp;
        public bool IsGif { get; } = isGif;
        public long AccountedBytes { get; } = accountedBytes;
        public int HideEpoch { get; } = hideEpoch;
        public CancellationToken Ct { get; } = ct;
        public TaskCompletionSource<WorkshopPreviewLoadResult<BoundedPreviewEntry>?> Tcs { get; } = tcs;

        public void CancelAndDisposeBitmap()
        {
            try { SoftBmp.Dispose(); } catch (Exception ex) when (IsRoClosedOrWindowDestroyed(ex)) { }
            Tcs.TrySetResult(null);
        }
    }

    private const int MaxStaticSurfaceBindsPerUiTurn = 4;

    private readonly Dictionary<ulong, int> _pinnedPreviewCounts = new();
    private readonly SemaphoreSlim _coverDecodeGate = new(4);
    private readonly BoundedWorkCoalescer<BoundedPreviewEntry> _pendingStopEntries = new();
    private readonly BoundedWorkCoalescer<BoundedPreviewEntry> _pendingDisposeEntries = new();
    private readonly BoundedWorkCoalescer<PendingStaticSurfaceBind> _pendingSurfaceBinds = new();
    private readonly List<BoundedPreviewEntry> _evictionDrainScratch = [];
    private readonly List<PendingStaticSurfaceBind> _surfaceBindBatchScratch = [];
    private WorkshopThumbnailDiskCache? _diskCache;
    private int _inFlightGifDecodes;
    private int _coverPageEpoch;
    private int _coverAttemptedCount;
    private int _coverSucceededCount;
    private int _coverFailedCount;
    private int _cdnBannerDismissedForEpoch = -1;
    private WorkshopPreviewStreamDownloader? _previewDownloader;
    private WorkshopPreviewCache<BoundedPreviewEntry>? _previewCache;

    private void InitializePreviewPipeline()
    {
        bool lowMem = _options.IsLowMemoryMode?.Invoke() == true;
        var limits = new WorkshopPreviewCacheLimits();
        _previewDownloader = new WorkshopPreviewStreamDownloader(limits);
        _diskCache = new WorkshopThumbnailDiskCache(lowMem);
        _previewCache = new WorkshopPreviewCache<BoundedPreviewEntry>(
            limits,
            disposeResource: DisposePreviewEntryOnUiThread,
            stopGifCallback: StopPreviewEntryOnUiThread);
        _previewCache.SetPlaybackMode(ToPlaybackMode(_motionMode));
        if (lowMem)
            _previewCache.SetLowMemory(true);
    }

    private void StopPreviewEntryOnUiThread(ulong id, BoundedPreviewEntry entry)
    {
        if (_isClosed) return;
        try
        {
            if (DispatcherQueue.HasThreadAccess)
            {
                entry.SetPlaying(false);
                return;
            }
            if (_pendingStopEntries.Enqueue(entry) && !DispatcherQueue.TryEnqueue(FlushPendingStopEntriesOnUiThread))
                _pendingStopEntries.MarkScheduleFailed();
        }
        catch (Exception ex) when (IsRoClosedOrWindowDestroyed(ex))
        {
            _pendingStopEntries.MarkScheduleFailed();
        }
    }

    private void FlushPendingStopEntriesOnUiThread()
    {
        int count = _pendingStopEntries.DrainAll(_evictionDrainScratch);
        if (count == 0) return;
        try
        {
            if (_isClosed) return;
            for (int i = 0; i < count; i++)
                _evictionDrainScratch[i].SetPlaying(false);
        }
        finally
        {
            _evictionDrainScratch.Clear();
        }
    }

    private void DisposePreviewEntryOnUiThread(BoundedPreviewEntry entry)
    {
        try
        {
            if (DispatcherQueue.HasThreadAccess)
            {
                DetachAndDisposeEntryOnUiThread(entry);
                return;
            }
            if (_isClosed)
            {
                entry.StopAndDispose();
                return;
            }
            if (_pendingDisposeEntries.Enqueue(entry) && !DispatcherQueue.TryEnqueue(FlushPendingDisposeEntriesOnUiThread))
            {
                _pendingDisposeEntries.MarkScheduleFailed();
                DrainPendingDisposesFallback();
            }
        }
        catch (Exception ex) when (IsRoClosedOrWindowDestroyed(ex))
        {
            _pendingDisposeEntries.MarkScheduleFailed();
            DrainPendingDisposesFallback();
            entry.StopAndDispose();
        }
    }

    private void DrainPendingDisposesFallback()
    {
        var fallback = new List<BoundedPreviewEntry>();
        _pendingDisposeEntries.DrainAll(fallback);
        for (int i = 0; i < fallback.Count; i++)
            fallback[i].StopAndDispose();
    }

    private void FlushPendingDisposeEntriesOnUiThread()
    {
        int count = _pendingDisposeEntries.DrainAll(_evictionDrainScratch);
        if (count == 0) return;
        if (count == 1)
        {
            var single = _evictionDrainScratch[0];
            _evictionDrainScratch.Clear();
            if (_isClosed) single.StopAndDispose();
            else DetachAndDisposeEntryOnUiThread(single);
            return;
        }

        var batch = _evictionDrainScratch.ToArray();
        _evictionDrainScratch.Clear();
        if (_isClosed)
        {
            for (int i = 0; i < batch.Length; i++)
                batch[i].StopAndDispose();
            return;
        }

        // Batch-detach multiple evicted entries in a single pass over realized cards & queue rows.
        var entrySet = new HashSet<BoundedPreviewEntry>(batch, ReferenceEqualityComparer.Instance);
        var sourceSet = new HashSet<object>(ReferenceEqualityComparer.Instance);
        for (int i = 0; i < batch.Length; i++)
        {
            if (batch[i].Source is { } src)
                sourceSet.Add(src);
        }

        foreach (var holder in _realizedCards)
        {
            try
            {
                if ((holder.BoundPreview is { } bp && entrySet.Contains(bp))
                    || (holder.Cover.Source is { } cs && sourceSet.Contains(cs)))
                {
                    holder.CancelAndDisposeHoverGif(restoreStaticCover: false);
                    holder.DetachBoundGifFailedHandler();
                    if (holder.PinnedPreviewId != 0)
                    {
                        UnpinPreview(holder.PinnedPreviewId);
                        holder.PinnedPreviewId = 0;
                    }
                    holder.BoundPreview = null;
                    holder.Cover.Source = null;
                    if (!_isHidden && holder.Root.IsLoaded && holder.BoundItem is { } item && CanPreview(item.Item.Rating))
                    {
                        SetCardCoverState(holder, string.IsNullOrWhiteSpace(item.Item.PreviewUrl)
                            ? CoverLoadState.NoPreview
                            : CoverLoadState.Failed);
                    }
                }
            }
            catch (Exception ex) when (IsRoClosedOrWindowDestroyed(ex)) { }
        }
        if (_detailHeroImage is { Source: { } heroSrc } && sourceSet.Contains(heroSrc))
        {
            try
            {
                _detailHeroImage.Source = null;
                _detailHeroItemId = 0;
                UnpinDetailHeroCard();
            }
            catch (Exception ex) when (IsRoClosedOrWindowDestroyed(ex)) { }
        }
        foreach (var q in _queueEntries)
        {
            if (q.StaticThumbnail is { } qSrc && sourceSet.Contains(qSrc))
                q.StaticThumbnail = null;
        }
        foreach (var row in _queueRows)
        {
            try
            {
                if (row.ThumbImage.Source is { } rSrc && sourceSet.Contains(rSrc))
                {
                    row.ThumbImage.Source = null;
                    row.ThumbFallback.Visibility = Visibility.Visible;
                }
            }
            catch (Exception ex) when (IsRoClosedOrWindowDestroyed(ex)) { }
        }

        for (int i = 0; i < batch.Length; i++)
        {
            batch[i].MarkDisposed();
            batch[i].SetPlaying(false);
        }

        if (!_isClosed)
        {
            try
            {
                if (DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
                {
                    for (int i = 0; i < batch.Length; i++)
                        batch[i].StopAndDispose();
                }))
                {
                    return;
                }
            }
            catch (Exception ex) when (IsRoClosedOrWindowDestroyed(ex)) { }
        }
        for (int i = 0; i < batch.Length; i++)
            batch[i].StopAndDispose();
    }

    private void DetachAndDisposeEntryOnUiThread(BoundedPreviewEntry entry)
    {
        if (!_isClosed)
        {
            foreach (var holder in _realizedCards)
            {
                try
                {
                    if (ReferenceEquals(holder.BoundPreview, entry) || ReferenceEquals(holder.Cover.Source, entry.Source))
                    {
                        holder.CancelAndDisposeHoverGif(restoreStaticCover: false);
                        holder.DetachBoundGifFailedHandler();
                        if (holder.PinnedPreviewId != 0)
                        {
                            UnpinPreview(holder.PinnedPreviewId);
                            holder.PinnedPreviewId = 0;
                        }
                        holder.BoundPreview = null;
                        holder.Cover.Source = null;
                        if (!_isHidden && holder.Root.IsLoaded && holder.BoundItem is { } item && CanPreview(item.Item.Rating))
                        {
                            SetCardCoverState(holder, string.IsNullOrWhiteSpace(item.Item.PreviewUrl)
                                ? CoverLoadState.NoPreview
                                : CoverLoadState.Failed);
                        }
                    }
                }
                catch (Exception ex) when (IsRoClosedOrWindowDestroyed(ex)) { }
            }
            if (_detailHeroImage is not null)
            {
                try
                {
                    if (ReferenceEquals(_detailHeroImage.Source, entry.Source))
                    {
                        _detailHeroImage.Source = null;
                        _detailHeroItemId = 0;
                        UnpinDetailHeroCard();
                    }
                }
                catch (Exception ex) when (IsRoClosedOrWindowDestroyed(ex)) { }
            }
            foreach (var q in _queueEntries)
            {
                if (ReferenceEquals(q.StaticThumbnail, entry.Source))
                    q.StaticThumbnail = null;
            }
            foreach (var row in _queueRows)
            {
                try
                {
                    if (ReferenceEquals(row.ThumbImage.Source, entry.Source))
                    {
                        row.ThumbImage.Source = null;
                        row.ThumbFallback.Visibility = Visibility.Visible;
                    }
                }
                catch (Exception ex) when (IsRoClosedOrWindowDestroyed(ex)) { }
            }
        }

        // Mark disposed synchronously BEFORE deferring IClosable.Dispose() so in-flight LoadCardPreviewAsync
        // continuations immediately observe entry.IsDisposed == true and never re-bind a dying entry,
        // while WinUI's current composition/hide/recycle frame never touches a closed WinRT object
        // (eliminates 0x80000013 RO_E_CLOSED -> 0xC000027B stowed exception on WM_CLOSE / HideForReuse).
        entry.MarkDisposed();
        entry.SetPlaying(false);
        if (!_isClosed)
        {
            try
            {
                if (DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => entry.StopAndDispose()))
                    return;
            }
            catch (Exception ex) when (IsRoClosedOrWindowDestroyed(ex)) { }
        }
        entry.StopAndDispose();
    }

    private void PinPreview(ulong id)
    {
        if (id == 0) return;
        _pinnedPreviewCounts.TryGetValue(id, out int count);
        _pinnedPreviewCounts[id] = count + 1;
        if (count == 0) _previewCache?.SetPinned(id, true);
    }

    private void UnpinPreview(ulong id)
    {
        if (id == 0 || !_pinnedPreviewCounts.TryGetValue(id, out int count)) return;
        if (count <= 1)
        {
            _pinnedPreviewCounts.Remove(id);
            _previewCache?.SetPinned(id, false);
        }
        else
        {
            _pinnedPreviewCounts[id] = count - 1;
        }
    }

    private static void SetCardCoverState(CardHolder holder, CoverLoadState state)
    {
        holder.CoverLoadingPlate.Visibility = state == CoverLoadState.Loading ? Visibility.Visible : Visibility.Collapsed;
        holder.CoverRetryOverlay.Visibility = state == CoverLoadState.Failed ? Visibility.Visible : Visibility.Collapsed;
        holder.CoverFallbackIcon.Visibility = state == CoverLoadState.NoPreview ? Visibility.Visible : Visibility.Collapsed;
    }

    private void StartCardPreview(CardHolder holder, WorkshopBrowseItem browseItem)
    {
        if (_isClosed || _isHidden || !holder.Root.IsLoaded || !CanPreview(browseItem.Item.Rating)
            || holder.LoadCts is not null || holder.BoundPreview is not null)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(browseItem.Item.PreviewUrl))
        {
            SetCardCoverState(holder, CoverLoadState.NoPreview);
            return;
        }

        SetCardCoverState(holder, CoverLoadState.Loading);
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_windowCts.Token);
        holder.LoadCts = cts;
        int gen = holder.BindGeneration;
        _ = LoadCardPreviewAsync(holder, browseItem, gen, cts);
    }

    private void RetrySingleCardCover(CardHolder holder)
    {
        if (_isClosed || _isHidden || !holder.Root.IsLoaded || holder.BoundItem is not { } item)
            return;
        UiSoundService.Shared.Play(UiSoundCue.Tap);
        holder.CancelPreviewLoad();
        if (holder.PinnedPreviewId != 0)
        {
            UnpinPreview(holder.PinnedPreviewId);
            holder.PinnedPreviewId = 0;
        }
        holder.BoundPreview = null;
        try { holder.Cover.Source = null; } catch (Exception ex) when (ex is COMException or InvalidOperationException) { }
        PurgePreviewEntries([item.Id]);
        _diskCache?.Invalidate(item.Id, item.Item.UpdatedUnix, WorkshopPreviewCacheLimits.DefaultCardPreviewDimension);
        StartCardPreview(holder, item);
    }

    private void StartHoverGifTimer(CardHolder holder)
    {
        if (holder.HoverGifTimer is null)
        {
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
            EventHandler<object> handler = (_, _) =>
            {
                timer.Stop();
                if (_isClosed || _isHidden || !holder.Root.IsLoaded || !holder.Hovered || _motionMode != WorkshopPreviewMotionMode.HoverOnly)
                    return;
                if (holder.BoundPreview is { IsAnimatedGif: true })
                {
                    holder.BoundPreview.SetPlaying(true);
                }
                else if (holder.BoundPreview is { SourceIsGif: true, IsAnimatedGif: false }
                    && holder.BoundItem is { } item
                    && holder.HoverGifPreview is null)
                {
                    _ = LoadHoverGifOnDemandAsync(holder, item, holder.BindGeneration);
                }
            };
            timer.Tick += handler;
            holder.HoverGifTimer = timer;
            holder.HoverGifTickHandler = handler;
        }
        holder.HoverGifTimer.Stop();
        holder.HoverGifTimer.Start();
    }

    private async Task LoadHoverGifOnDemandAsync(CardHolder holder, WorkshopBrowseItem browseItem, int gen)
    {
        if (_isClosed || _isHidden || _previewDownloader is null || _options.IsLowMemoryMode?.Invoke() == true)
            return;
        if (!CanPreview(browseItem.Item.Rating) || !holder.Hovered || holder.BindGeneration != gen)
            return;

        holder.CancelAndDisposeHoverGif(restoreStaticCover: false);
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_windowCts.Token);
        holder.HoverGifCts = cts;
        var ct = cts.Token;
        int hideEpoch = Volatile.Read(ref _hideEpoch);
        bool dispatchedToUi = false;

        try
        {
            byte[]? gifBytes = null;
            if (_diskCache is not null
                && _diskCache.TryGet(browseItem.Id, browseItem.Item.UpdatedUnix, WorkshopPreviewCacheLimits.DefaultCardPreviewDimension, out byte[]? cached)
                && cached is { Length: > 0 }
                && WorkshopPreviewFormatHelper.IsGifBytes(cached))
            {
                gifBytes = cached;
            }
            else
            {
                var dl = await _previewDownloader.DownloadCardPreviewAsync(browseItem.Item.PreviewUrl, ct).ConfigureAwait(false);
                if (dl.Bytes is { Length: > 0 } && dl.IsGif)
                    gifBytes = dl.Bytes;
            }

            if (gifBytes is null || gifBytes.Length == 0
                || _isClosed || _isHidden || Volatile.Read(ref _hideEpoch) != hideEpoch || ct.IsCancellationRequested)
            {
                return;
            }

            dispatchedToUi = DispatcherQueue.TryEnqueue(async () =>
            {
                try
                {
                    if (_isClosed || _isHidden || Volatile.Read(ref _hideEpoch) != hideEpoch
                        || ct.IsCancellationRequested || !holder.Hovered || !holder.Root.IsLoaded
                        || holder.BindGeneration != gen || _motionMode != WorkshopPreviewMotionMode.HoverOnly
                        || !CanPreview(browseItem.Item.Rating) || !ReferenceEquals(holder.HoverGifCts, cts))
                    {
                        return;
                    }

                    InMemoryRandomAccessStream? stream = null;
                    try
                    {
                        var bmp = new BitmapImage
                        {
                            DecodePixelHeight = 320,
                            DecodePixelType = DecodePixelType.Physical,
                            AutoPlay = true
                        };
                        stream = new InMemoryRandomAccessStream();
                        await stream.WriteAsync(gifBytes.AsBuffer());
                        if (_isClosed || _isHidden || Volatile.Read(ref _hideEpoch) != hideEpoch || ct.IsCancellationRequested || !holder.Hovered || holder.BindGeneration != gen || !ReferenceEquals(holder.HoverGifCts, cts))
                        {
                            stream.Dispose();
                            return;
                        }
                        await stream.FlushAsync();
                        stream.Seek(0);
                        await bmp.SetSourceAsync(stream);
                        if (_isClosed || _isHidden || Volatile.Read(ref _hideEpoch) != hideEpoch || ct.IsCancellationRequested || !holder.Hovered || holder.BindGeneration != gen || !ReferenceEquals(holder.HoverGifCts, cts))
                        {
                            stream.Dispose();
                            return;
                        }

                        var entry = new BoundedPreviewEntry(stream)
                        {
                            Source = bmp,
                            AnimatedBitmap = bmp,
                            IsAnimatedGif = true,
                            SourceIsGif = true,
                            AccountedBytes = gifBytes.Length
                        };
                        stream = null;

                        ExceptionRoutedEventHandler? onFailed = null;
                        onFailed = (_, _) =>
                        {
                            if (onFailed is not null)
                            {
                                try { bmp.ImageFailed -= onFailed; } catch (Exception ex) when (ex is COMException or InvalidOperationException or ObjectDisposedException) { }
                            }
                            if (!_isClosed && ReferenceEquals(holder.HoverGifPreview, entry))
                                holder.CancelAndDisposeHoverGif(restoreStaticCover: true);
                        };
                        bmp.ImageFailed += onFailed;

                        holder.HoverGifPreview = entry;
                        holder.HoverGifFailedHandler = onFailed;
                        holder.Cover.Source = bmp;
                        entry.SetPlaying(true);
                    }
                    catch (Exception ex) when (ex is not OutOfMemoryException)
                    {
                        stream?.Dispose();
                        System.Diagnostics.Debug.WriteLine($"WorkshopBrowser hover GIF skipped ({browseItem.Id}): {ex.GetType().Name}");
                    }
                }
                finally
                {
                    if (ReferenceEquals(holder.HoverGifCts, cts))
                    {
                        holder.HoverGifCts = null;
                        try { cts.Dispose(); } catch (ObjectDisposedException) { }
                    }
                }
            });
        }
        catch (OperationCanceledException) { }
        finally
        {
            if (!dispatchedToUi)
            {
                try
                {
                    bool cleanupQueued = DispatcherQueue.TryEnqueue(() =>
                    {
                        if (ReferenceEquals(holder.HoverGifCts, cts))
                        {
                            holder.HoverGifCts = null;
                            try { cts.Dispose(); } catch (ObjectDisposedException) { }
                        }
                    });
                    if (!cleanupQueued)
                    {
                        try { cts.Dispose(); } catch (ObjectDisposedException) { }
                    }
                }
                catch (Exception ex) when (IsRoClosedOrWindowDestroyed(ex))
                {
                    try { cts.Dispose(); } catch (ObjectDisposedException) { }
                }
            }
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
                    if (holder.PinnedPreviewId != 0) { UnpinPreview(holder.PinnedPreviewId); holder.PinnedPreviewId = 0; }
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
            foreach (var holder in _realizedCards)
            {
                if (!_isClosed && holder.Root.IsLoaded && holder.BoundPreview is null && holder.BoundItem is { } item)
                    StartCardPreview(holder, item);
            }
            return;
        }

        _previewCache?.SetPlaybackMode(playbackMode);
        bool playAll = playbackMode == WorkshopPreviewPlaybackMode.All;
        foreach (var holder in _realizedCards)
        {
            if (!holder.Root.IsLoaded || _isClosed) continue;
            if (playAll && holder.BoundPreview is { SourceIsGif: true, IsAnimatedGif: false } && holder.BoundItem is { } gifItem)
            {
                holder.CancelPreviewLoad();
                if (holder.PinnedPreviewId != 0) { UnpinPreview(holder.PinnedPreviewId); holder.PinnedPreviewId = 0; }
                try { holder.Cover.Source = null; } catch (Exception ex) when (ex is COMException or InvalidOperationException) { }
                holder.BoundPreview = null;
                PurgePreviewEntries([gifItem.Id]);
                StartCardPreview(holder, gifItem);
            }
            else
            {
                holder.BoundPreview?.SetPlaying(playAll);
            }
        }
    }

    private void StopAllHoverGifs()
    {
        foreach (var holder in _realizedCards)
        {
            holder.CancelAndDisposeHoverGif(restoreStaticCover: !_isHidden && !_isClosed);
            holder.BoundPreview?.SetPlaying(false);
        }
        if (_isHidden || _isClosed)
        {
            if (_pendingSurfaceBinds.DrainAll(_surfaceBindBatchScratch) > 0)
            {
                for (int i = 0; i < _surfaceBindBatchScratch.Count; i++)
                    _surfaceBindBatchScratch[i].CancelAndDisposeBitmap();
                _surfaceBindBatchScratch.Clear();
            }
            if (_isClosed)
                DrainPendingDisposesFallback();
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
            SetCardCoverState(holder, CoverLoadState.Idle);
            StartCardPreview(holder, item);
        }
    }

    private async Task LoadCardPreviewAsync(CardHolder holder, WorkshopBrowseItem browseItem, int gen, CancellationTokenSource loadCts)
    {
        var ct = loadCts.Token;
        int hideEpoch = Volatile.Read(ref _hideEpoch);
        try
        {
            if (_isClosed || _isHidden || ct.IsCancellationRequested || _previewCache is null || _previewDownloader is null)
                return;

            ulong id = browseItem.Id;
            int pageEpoch = _coverPageEpoch;
            bool hasPreviewUrl = !string.IsNullOrWhiteSpace(browseItem.Item.PreviewUrl);

            var entry = await _previewCache.GetOrLoadAsync(
                id,
                token => FetchAndDecodeCardPreviewAsync(browseItem.Item, token),
                ct);

            if (_isClosed || _isHidden || Volatile.Read(ref _hideEpoch) != hideEpoch
                || ct.IsCancellationRequested || holder.BindGeneration != gen)
            {
                return;
            }
            if (!holder.Root.IsLoaded || !CanPreview(browseItem.Item.Rating))
            {
                holder.CancelLoads();
                return;
            }
            if (entry is null)
            {
                SetCardCoverState(holder, hasPreviewUrl ? CoverLoadState.Failed : CoverLoadState.NoPreview);
                if (hasPreviewUrl)
                    RecordCoverOutcome(pageEpoch, succeeded: false);
                return;
            }
            if (!WorkshopPreviewCachePolicy.CanBindPreview(entry.IsDisposed, entry.IsAnimatedGif, ToPlaybackMode(_motionMode)))
            {
                holder.CancelPreviewLoad();
                SetCardCoverState(holder, hasPreviewUrl ? CoverLoadState.Failed : CoverLoadState.NoPreview);
                return;
            }

            SetCardCoverState(holder, CoverLoadState.Loaded);
            RecordCoverOutcome(pageEpoch, succeeded: true);
            holder.BoundPreview = entry;

            // Pin ALL realized visible cards (both static and animated) so LRU eviction never blanks Row 1.
            if (holder.PinnedPreviewId != id)
            {
                if (holder.PinnedPreviewId != 0)
                    UnpinPreview(holder.PinnedPreviewId);
                holder.PinnedPreviewId = id;
                PinPreview(id);
            }

            holder.DetachBoundGifFailedHandler();
            if (entry.IsAnimatedGif && entry.AnimatedBitmap is { } animatedBmp)
            {
                ExceptionRoutedEventHandler? onGifFailed = null;
                onGifFailed = (_, _) =>
                {
                    holder.DetachBoundGifFailedHandler();
                    if (!_isClosed && !_isHidden && ReferenceEquals(holder.BoundPreview, entry) && holder.BindGeneration == gen)
                    {
                        if (holder.PinnedPreviewId != 0)
                        {
                            UnpinPreview(holder.PinnedPreviewId);
                            holder.PinnedPreviewId = 0;
                        }
                        holder.BoundPreview = null;
                        try { holder.Cover.Source = null; } catch (Exception ex) when (ex is COMException or InvalidOperationException) { }
                        SetCardCoverState(holder, CoverLoadState.Failed);
                    }
                };
                animatedBmp.ImageFailed += onGifFailed;
                holder.BoundGifFailedTarget = animatedBmp;
                holder.BoundGifFailedHandler = onGifFailed;
                entry.SetPlaying(_motionMode == WorkshopPreviewMotionMode.All);
            }

            if (entry.IsDisposed || IsClosingOrHidden || Volatile.Read(ref _hideEpoch) != hideEpoch)
                return;

            try
            {
                holder.Cover.Source = entry.Source;
            }
            catch (Exception ex) when (IsRoClosedOrWindowDestroyed(ex))
            {
                if (holder.PinnedPreviewId != 0)
                {
                    UnpinPreview(holder.PinnedPreviewId);
                    holder.PinnedPreviewId = 0;
                }
                holder.BoundPreview = null;
            }
        }
        catch (Exception ex) when (IsRoClosedOrWindowDestroyed(ex)) { }
        finally
        {
            // Dispose linked CTS immediately on completion so _windowCts does not accumulate dead registrations.
            if (ReferenceEquals(holder.LoadCts, loadCts))
            {
                holder.LoadCts = null;
                try { loadCts.Dispose(); } catch (ObjectDisposedException) { }
            }
        }
    }

    private async Task<WorkshopPreviewLoadResult<BoundedPreviewEntry>?> FetchAndDecodeCardPreviewAsync(
        WorkshopRemoteItem item,
        CancellationToken ct)
    {
        int hideEpoch = Volatile.Read(ref _hideEpoch);
        if (_isClosed || _isHidden || ct.IsCancellationRequested || _previewDownloader is null)
            return null;

        bool lowMem = _options.IsLowMemoryMode?.Invoke() == true;
        int decodeHeight = lowMem ? WorkshopPreviewCacheLimits.DefaultLowMemoryDecodeHeight : 320;
        int sizeTier = WorkshopPreviewCacheLimits.DefaultCardPreviewDimension;

        // 1. Verified disk-cache fast path (zero RAM when hidden; invalidated automatically on decode failure).
        byte[]? bytes = null;
        bool isGif = false;
        bool fromDiskCache = false;
        string? resolvedUrl = null;
        SoftwareBitmap? softBmp = null;

        if (_diskCache is { } diskCache)
        {
            // Single background hop: read disk cache AND decode static covers without a second Task.Run bounce.
            bool allowAnimatedGif = !lowMem
                && _motionMode == WorkshopPreviewMotionMode.All
                && (_inFlightGifDecodes + (_previewCache?.GetSnapshot().ActiveGifCount ?? 0)) < WorkshopPreviewCacheLimits.DefaultMaxActiveGifStreams;

            (byte[]? CachedBytes, bool CachedIsGif, SoftwareBitmap? Decoded) diskOutcome = await Task.Run(async () =>
            {
                if (!diskCache.TryGet(item.Id, item.UpdatedUnix, sizeTier, out byte[]? data) || data is not { Length: > 0 })
                    return ((byte[]?)null, false, (SoftwareBitmap?)null);
                bool cachedGif = WorkshopPreviewFormatHelper.IsGifBytes(data);
                if (cachedGif && allowAnimatedGif)
                    return (data, true, (SoftwareBitmap?)null);
                SoftwareBitmap? decoded = await DecodeStaticSoftwareBitmapCoreAsync(data, cachedGif, decodeHeight, ct).ConfigureAwait(false);
                return (data, cachedGif, decoded);
            }, ct).ConfigureAwait(false);

            if (diskOutcome.CachedBytes is { Length: > 0 })
            {
                bytes = diskOutcome.CachedBytes;
                isGif = diskOutcome.CachedIsGif;
                softBmp = diskOutcome.Decoded;
                fromDiskCache = true;
            }
        }
        if (bytes is null)
        {
            var dl = await _previewDownloader.DownloadCardPreviewAsync(item.PreviewUrl, ct).ConfigureAwait(false);
            if (dl.RejectedOversize)
                _previewCache?.RecordOversizeRejection();
            if (dl.Bytes is { Length: > 0 })
            {
                bytes = dl.Bytes;
                isGif = dl.IsGif;
                resolvedUrl = dl.ResolvedUrl;
            }
        }

        if (bytes is null || bytes.Length == 0 || _isClosed || _isHidden
            || Volatile.Read(ref _hideEpoch) != hideEpoch || ct.IsCancellationRequested)
        {
            softBmp?.Dispose();
            return null;
        }

        // HoverOnly decodes static covers off-thread via BitmapDecoder + non-blank GIF frame picker -> WriteableBitmap.
        // Only All mode eagerly retains animated GIF streams, atomically capped at MaxActiveGifStreams before UI hop.
        bool wantAnimatedGif = isGif
            && !lowMem
            && _motionMode == WorkshopPreviewMotionMode.All
            && WorkshopPreviewCachePolicy.TryReserveGifDecodeSlot(
                ref _inFlightGifDecodes,
                _previewCache?.GetSnapshot().ActiveGifCount ?? 0,
                WorkshopPreviewCacheLimits.DefaultMaxActiveGifStreams);

        if (wantAnimatedGif)
        {
            softBmp?.Dispose();
            return await DecodeAnimatedGifEntryOnUiThreadAsync(item, bytes, decodeHeight, hideEpoch, fromDiskCache, ct).ConfigureAwait(false);
        }

        // 2. Static off-thread decode (zero black Frame-0 freeze, zero LOH pixel buffer, zero closed-bitmap RO_E_CLOSED race).
        softBmp ??= await DecodeStaticSoftwareBitmapAsync(bytes, isGif, decodeHeight, ct).ConfigureAwait(false);

        // If disk-cached bytes failed decode, invalidate and re-fetch once from Steam CDN.
        if (softBmp is null && fromDiskCache && !ct.IsCancellationRequested && !_isClosed && !_isHidden)
        {
            _diskCache?.Invalidate(item.Id, item.UpdatedUnix, sizeTier);
            fromDiskCache = false;
            var dl = await _previewDownloader.DownloadCardPreviewAsync(item.PreviewUrl, ct).ConfigureAwait(false);
            if (dl.RejectedOversize)
                _previewCache?.RecordOversizeRejection();
            if (dl.Bytes is { Length: > 0 })
            {
                bytes = dl.Bytes;
                isGif = dl.IsGif;
                resolvedUrl = dl.ResolvedUrl;
                softBmp = await DecodeStaticSoftwareBitmapAsync(bytes, isGif, decodeHeight, ct).ConfigureAwait(false);
            }
        }

        // Decode-failure fallback: if a resized Steam CDN payload failed WIC decode, retry once with original URL.
        if (softBmp is null && !ct.IsCancellationRequested && !_isClosed && !_isHidden)
        {
            string originalUrl = WorkshopSubscriptions.StripResizeQueryParams(item.PreviewUrl);
            if (!string.IsNullOrWhiteSpace(originalUrl)
                && !string.Equals(resolvedUrl, originalUrl, StringComparison.OrdinalIgnoreCase))
            {
                var origDl = await _previewDownloader.DownloadOriginalPreviewAsync(item.PreviewUrl, ct).ConfigureAwait(false);
                if (origDl.RejectedOversize)
                    _previewCache?.RecordOversizeRejection();
                if (origDl.Bytes is { Length: > 0 })
                {
                    bytes = origDl.Bytes;
                    isGif = origDl.IsGif;
                    softBmp = await DecodeStaticSoftwareBitmapAsync(bytes, isGif, decodeHeight, ct).ConfigureAwait(false);
                }
            }
        }

        if (softBmp is null)
            return null;

        // Persist verified bytes to disk cache off UI thread (verify-before-cache).
        if (!fromDiskCache && bytes.Length <= WorkshopThumbnailDiskCache.MaxEntryBytes)
            _diskCache?.TryPut(item.Id, item.UpdatedUnix, sizeTier, bytes);

        if (_isClosed || _isHidden || Volatile.Read(ref _hideEpoch) != hideEpoch || ct.IsCancellationRequested)
        {
            softBmp.Dispose();
            return null;
        }

        long accountedBytes = (long)softBmp.PixelWidth * softBmp.PixelHeight * 4L;
        return await CreateStaticSurfaceOnUiThreadAsync(item, softBmp, isGif, accountedBytes, hideEpoch, ct).ConfigureAwait(false);
    }

    private bool TryGetCachedCardPreview(ulong id, out BoundedPreviewEntry entry)
    {
        if (id != 0 && _previewCache is not null
            && _previewCache.TryGet(id, out var cached)
            && !cached.IsDisposed
            && cached.Source is not null)
        {
            entry = cached;
            return true;
        }

        if (id != 0)
        {
            foreach (var holder in _realizedCards)
            {
                if (holder.BoundItem?.Id == id
                    && holder.BoundPreview is { IsDisposed: false, Source: not null } bound)
                {
                    entry = bound;
                    return true;
                }
            }
        }

        entry = null!;
        return false;
    }

    private async Task<SoftwareBitmap?> DecodeStaticSoftwareBitmapAsync(
        byte[] bytes,
        bool isGif,
        int decodeHeight,
        CancellationToken ct,
        bool boundBothAxes = false)
    {
        try
        {
            return await Task.Run(() => DecodeStaticSoftwareBitmapCoreAsync(bytes, isGif, decodeHeight, ct, boundBothAxes), ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (ObjectDisposedException)
        {
            return null;
        }
    }

    private async Task<SoftwareBitmap?> DecodeStaticSoftwareBitmapCoreAsync(
        byte[] bytes,
        bool isGif,
        int decodeHeight,
        CancellationToken ct,
        bool boundBothAxes = false)
    {
        bool acquired = false;
        try
        {
            await _coverDecodeGate.WaitAsync(ct).ConfigureAwait(false);
            acquired = true;
            return await DecodeStaticFrameCoreAsync(bytes, isGif, decodeHeight, ct, boundBothAxes).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (ObjectDisposedException)
        {
            return null;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine($"WorkshopBrowser static decode skipped: {ex.GetType().Name}");
            return null;
        }
        finally
        {
            if (acquired)
            {
                try { _coverDecodeGate.Release(); } catch (ObjectDisposedException) { }
            }
        }
    }

    private static async Task<SoftwareBitmap?> DecodeStaticFrameCoreAsync(
        byte[] imageBytes,
        bool isGif,
        int decodeHeight,
        CancellationToken ct,
        bool boundBothAxes = false)
    {
        ct.ThrowIfCancellationRequested();
        using var ras = await ThemeArtwork.ToNativeMemoryStreamAsync(imageBytes).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        var decoder = await BitmapDecoder.CreateAsync(ras);
        ct.ThrowIfCancellationRequested();
        if (decoder.FrameCount == 0)
            return null;

        var chosen = await decoder.GetFrameAsync(0);
        ct.ThrowIfCancellationRequested();
        if (isGif && decoder.FrameCount > 1 && await IsGifFrameNearlyBlankAsync(chosen))
        {
            uint count = decoder.FrameCount;
            uint[] sampleFrames = [1, count / 8, count / 4, count / 2, count - 1];
            foreach (uint index in sampleFrames.Distinct().Where(idx => idx > 0 && idx < count))
            {
                ct.ThrowIfCancellationRequested();
                var candidate = await decoder.GetFrameAsync(index);
                if (candidate.PixelWidth != chosen.PixelWidth || candidate.PixelHeight != chosen.PixelHeight
                    || await IsGifFrameNearlyBlankAsync(candidate))
                {
                    continue;
                }
                chosen = candidate;
                break;
            }
        }

        ct.ThrowIfCancellationRequested();
        uint srcW = chosen.PixelWidth;
        uint srcH = chosen.PixelHeight;
        if (srcW == 0 || srcH == 0)
            return null;

        double scale = 1.0;
        if (boundBothAxes)
        {
            uint maxAxis = Math.Max(srcW, srcH);
            if (maxAxis > (uint)decodeHeight)
                scale = (double)decodeHeight / maxAxis;
        }
        else
        {
            if (srcH > (uint)decodeHeight)
                scale = (double)decodeHeight / srcH;
            if (srcW * scale > decodeHeight * 2.0)
                scale = Math.Min(scale, (decodeHeight * 2.0) / srcW);
        }

        uint scaledW = Math.Max(1u, (uint)Math.Round(srcW * scale));
        uint scaledH = Math.Max(1u, (uint)Math.Round(srcH * scale));

        var transform = new BitmapTransform
        {
            ScaledWidth = scaledW,
            ScaledHeight = scaledH,
            InterpolationMode = BitmapInterpolationMode.Linear
        };

        var softwareBitmap = await chosen.GetSoftwareBitmapAsync(
            BitmapPixelFormat.Bgra8,
            BitmapAlphaMode.Premultiplied,
            transform,
            ExifOrientationMode.RespectExifOrientation,
            ColorManagementMode.DoNotColorManage).AsTask().ConfigureAwait(false);
        if (ct.IsCancellationRequested)
        {
            softwareBitmap.Dispose();
            return null;
        }
        return softwareBitmap;
    }

    private static async Task<bool> IsGifFrameNearlyBlankAsync(BitmapFrame frame)
    {
        if (frame.PixelWidth == 0 || frame.PixelHeight == 0) return true;
        var pixels = await frame.GetPixelDataAsync(
            BitmapPixelFormat.Bgra8,
            BitmapAlphaMode.Straight,
            new BitmapTransform
            {
                ScaledWidth = Math.Min(16u, frame.PixelWidth),
                ScaledHeight = Math.Min(16u, frame.PixelHeight)
            },
            ExifOrientationMode.IgnoreExifOrientation,
            ColorManagementMode.DoNotColorManage);
        byte[] data = pixels.DetachPixelData();
        int required = Math.Max(1, data.Length / (4 * 20));
        int visible = 0;
        for (int i = 0; i < data.Length; i += 4)
        {
            if (data[i + 3] > 32 && (data[i] > 24 || data[i + 1] > 24 || data[i + 2] > 24) && ++visible >= required)
                return false;
        }
        return true;
    }

    private async Task<WorkshopPreviewLoadResult<BoundedPreviewEntry>?> CreateStaticSurfaceOnUiThreadAsync(
        WorkshopRemoteItem item,
        SoftwareBitmap softBmp,
        bool isGif,
        long accountedBytes,
        int hideEpoch,
        CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<WorkshopPreviewLoadResult<BoundedPreviewEntry>?>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationTokenRegistration ctRegistration = default;
        if (ct.CanBeCanceled)
        {
            try
            {
                ctRegistration = ct.Register(static state => ((TaskCompletionSource<WorkshopPreviewLoadResult<BoundedPreviewEntry>?>)state!).TrySetResult(null), tcs);
            }
            catch (ObjectDisposedException)
            {
                softBmp.Dispose();
                return null;
            }
        }
        using var ctReg = ctRegistration;

        if (_isClosed || _isHidden || Volatile.Read(ref _hideEpoch) != hideEpoch || ct.IsCancellationRequested)
        {
            softBmp.Dispose();
            return null;
        }

        var work = new PendingStaticSurfaceBind(item, softBmp, isGif, accountedBytes, hideEpoch, ct, tcs);
        bool enqueued = true;
        if (_pendingSurfaceBinds.Enqueue(work))
        {
            try
            {
                enqueued = DispatcherQueue.TryEnqueue(PumpPendingStaticSurfaceBindsOnUiThread);
            }
            catch (Exception ex) when (IsRoClosedOrWindowDestroyed(ex))
            {
                enqueued = false;
            }

            if (!enqueued)
            {
                _pendingSurfaceBinds.MarkScheduleFailed();
                var aborted = new List<PendingStaticSurfaceBind>();
                _pendingSurfaceBinds.DrainAll(aborted);
                for (int i = 0; i < aborted.Count; i++)
                    aborted[i].CancelAndDisposeBitmap();
                return null;
            }
        }
        return await tcs.Task.ConfigureAwait(false);
    }

    private void PumpPendingStaticSurfaceBindsOnUiThread()
    {
        try
        {
            bool hasMore = _pendingSurfaceBinds.DrainBatch(_surfaceBindBatchScratch, MaxStaticSurfaceBindsPerUiTurn);
            if (_surfaceBindBatchScratch.Count == 0)
                return;

            var batch = _surfaceBindBatchScratch.ToArray();
            _surfaceBindBatchScratch.Clear();

            if (hasMore)
            {
                bool rescheduled = false;
                try
                {
                    rescheduled = !IsClosingOrHidden && DispatcherQueue.TryEnqueue(
                        Microsoft.UI.Dispatching.DispatcherQueuePriority.Low,
                        PumpPendingStaticSurfaceBindsOnUiThread);
                }
                catch (Exception ex) when (IsRoClosedOrWindowDestroyed(ex))
                {
                    rescheduled = false;
                }

                if (!rescheduled)
                {
                    _pendingSurfaceBinds.MarkScheduleFailed();
                    var remaining = new List<PendingStaticSurfaceBind>();
                    _pendingSurfaceBinds.DrainAll(remaining);
                    for (int i = 0; i < remaining.Count; i++)
                        remaining[i].CancelAndDisposeBitmap();
                }
            }

            for (int i = 0; i < batch.Length; i++)
            {
                var req = batch[i];
                try
                {
                    if (IsClosingOrHidden || Volatile.Read(ref _hideEpoch) != req.HideEpoch
                        || req.Ct.IsCancellationRequested || !CanPreview(req.Item.Rating))
                    {
                        req.Tcs.TrySetResult(null);
                        continue;
                    }

                    int w = req.SoftBmp.PixelWidth;
                    int h = req.SoftBmp.PixelHeight;
                    if (w <= 0 || h <= 0)
                    {
                        req.Tcs.TrySetResult(null);
                        continue;
                    }

                    // Copy decoded BGRA8 premultiplied pixels synchronously into an owned WriteableBitmap
                    // buffer before disposing SoftwareBitmap so WinUI never retains a closed WinRT bitmap
                    // across Maximize/Restore/Minimize surface evictions (eliminates RTMediaFrame.dll RO_E_CLOSED 0x80000013 -> 0xC000027B).
                    var bmp = new WriteableBitmap(w, h);
                    req.SoftBmp.CopyToBuffer(bmp.PixelBuffer);
                    bmp.Invalidate();

                    var entry = new BoundedPreviewEntry(stream: null)
                    {
                        Source = bmp,
                        IsAnimatedGif = false,
                        SourceIsGif = req.IsGif,
                        AccountedBytes = req.AccountedBytes
                    };
                    if (!req.Tcs.TrySetResult(new WorkshopPreviewLoadResult<BoundedPreviewEntry>(entry, req.AccountedBytes, false)))
                        entry.StopAndDispose();
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    System.Diagnostics.Debug.WriteLine($"WorkshopBrowser WriteableBitmap bind skipped ({req.Item.Id}): {ex.GetType().Name}");
                    req.Tcs.TrySetResult(null);
                }
                finally
                {
                    try { req.SoftBmp.Dispose(); } catch (Exception ex) when (IsRoClosedOrWindowDestroyed(ex)) { }
                }
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine($"WorkshopBrowser surface bind pump skipped: {ex.GetType().Name}");
        }
    }

    private async Task<WorkshopPreviewLoadResult<BoundedPreviewEntry>?> DecodeAnimatedGifEntryOnUiThreadAsync(
        WorkshopRemoteItem item,
        byte[] bytes,
        int decodeHeight,
        int hideEpoch,
        bool fromDiskCache,
        CancellationToken ct)
    {
        // Caller reserved one slot in _inFlightGifDecodes via TryReserveGifDecodeSlot; release exactly once.
        int slotReleased = 0;
        void ReleaseReservedSlot()
        {
            if (Interlocked.Exchange(ref slotReleased, 1) == 0)
                Interlocked.Decrement(ref _inFlightGifDecodes);
        }

        var tcs = new TaskCompletionSource<WorkshopPreviewLoadResult<BoundedPreviewEntry>?>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationTokenRegistration ctRegistration = default;
        if (ct.CanBeCanceled)
        {
            try
            {
                ctRegistration = ct.Register(static state => ((TaskCompletionSource<WorkshopPreviewLoadResult<BoundedPreviewEntry>?>)state!).TrySetResult(null), tcs);
            }
            catch (ObjectDisposedException)
            {
                ReleaseReservedSlot();
                return null;
            }
        }
        using var ctReg = ctRegistration;
        if (_isClosed || _isHidden || Volatile.Read(ref _hideEpoch) != hideEpoch || ct.IsCancellationRequested)
        {
            ReleaseReservedSlot();
            return null;
        }

        bool enqueued = false;
        try
        {
            enqueued = DispatcherQueue.TryEnqueue(async () =>
            {
                InMemoryRandomAccessStream? retainedStream = null;
                try
                {
                    if (IsClosingOrHidden || Volatile.Read(ref _hideEpoch) != hideEpoch
                        || ct.IsCancellationRequested || !CanPreview(item.Rating)
                        || _motionMode != WorkshopPreviewMotionMode.All)
                    {
                        tcs.TrySetResult(null);
                        return;
                    }

                    var bmp = new BitmapImage
                    {
                        DecodePixelHeight = decodeHeight,
                        DecodePixelType = DecodePixelType.Physical,
                        AutoPlay = true
                    };

                    retainedStream = new InMemoryRandomAccessStream();
                    await retainedStream.WriteAsync(bytes.AsBuffer());
                    if (IsClosingOrHidden || Volatile.Read(ref _hideEpoch) != hideEpoch || ct.IsCancellationRequested || !CanPreview(item.Rating))
                    {
                        retainedStream.Dispose();
                        retainedStream = null;
                        tcs.TrySetResult(null);
                        return;
                    }
                    await retainedStream.FlushAsync();
                    if (IsClosingOrHidden || Volatile.Read(ref _hideEpoch) != hideEpoch || ct.IsCancellationRequested || !CanPreview(item.Rating))
                    {
                        retainedStream.Dispose();
                        retainedStream = null;
                        tcs.TrySetResult(null);
                        return;
                    }
                    retainedStream.Seek(0);
                    await bmp.SetSourceAsync(retainedStream);

                    if (IsClosingOrHidden || Volatile.Read(ref _hideEpoch) != hideEpoch || ct.IsCancellationRequested || !CanPreview(item.Rating))
                    {
                        retainedStream.Dispose();
                        retainedStream = null;
                        tcs.TrySetResult(null);
                        return;
                    }

                    long decodedW = Math.Max(decodeHeight, bmp.PixelWidth);
                    long decodedH = Math.Max(decodeHeight, bmp.PixelHeight);
                    long decodedFrameBytes = decodedW * decodedH * 4L;
                    // Animated GIFs hold multi-frame native WIC/D2D surfaces plus the retained stream; budget realistically to cap native PM.
                    long nativeEstimate = Math.Max(decodedFrameBytes * 6L, bytes.Length * 4L);
                    long accounted = bytes.Length + nativeEstimate;
                    var entry = new BoundedPreviewEntry(retainedStream)
                    {
                        Source = bmp,
                        AnimatedBitmap = bmp,
                        IsAnimatedGif = true,
                        SourceIsGif = true,
                        AccountedBytes = accounted
                    };
                    retainedStream = null;
                    if (!fromDiskCache && bytes.Length <= WorkshopThumbnailDiskCache.MaxEntryBytes)
                    {
                        var diskCache = _diskCache;
                        if (diskCache is not null)
                            _ = Task.Run(() => diskCache.TryPut(item.Id, item.UpdatedUnix, WorkshopPreviewCacheLimits.DefaultCardPreviewDimension, bytes));
                    }
                    if (!tcs.TrySetResult(new WorkshopPreviewLoadResult<BoundedPreviewEntry>(entry, accounted, true)))
                        entry.StopAndDispose();
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    retainedStream?.Dispose();
                    System.Diagnostics.Debug.WriteLine($"WorkshopBrowser animated GIF decode skipped ({item.Id}): {ex.GetType().Name}");
                    tcs.TrySetResult(null);
                }
                finally
                {
                    ReleaseReservedSlot();
                }
            });
        }
        catch (Exception ex) when (IsRoClosedOrWindowDestroyed(ex))
        {
            enqueued = false;
        }
        if (!enqueued)
        {
            ReleaseReservedSlot();
            return null;
        }
        return await tcs.Task.ConfigureAwait(false);
    }
}
