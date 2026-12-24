using System.IO;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml.Media.Imaging;
using WallArchivist.Services;
using Windows.Storage.Streams;

namespace WallArchivist.Views;

internal sealed partial class WorkshopSubscribeDialog
{
    private sealed class CachedPreviewEntry : IDisposable
    {
        public required BitmapImage Bitmap { get; init; }
        public required bool IsAnimatedGif { get; init; }
        public InMemoryRandomAccessStream? BackingStream { get; private set; }

        public CachedPreviewEntry(InMemoryRandomAccessStream? backingStream)
        {
            BackingStream = backingStream;
        }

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

    private static readonly HttpClient SystemPreviewClient = CreatePreviewClient(useProxy: true);
    private static readonly HttpClient DirectPreviewClient = CreatePreviewClient(useProxy: false);

    private const int MaxPreviewCacheCount = 80;
    private readonly Dictionary<ulong, CachedPreviewEntry> _previewCache = new();
    private readonly Dictionary<ulong, Task<CachedPreviewEntry?>> _inflightPreviews = new();
    private readonly Dictionary<ulong, List<WeakReference<Image>>> _boundPreviewImages = new();
    private readonly HashSet<ulong> _animatedPreviewIds = new();
    private readonly Queue<ulong> _previewCacheOrder = new();
    private readonly SemaphoreSlim _previewGate = new(6);
    private bool _previewGateDisposed;

    private void AttachCachedBitmap(ulong itemId, Image target, BitmapImage bitmap)
    {
        if (_dialogClosed) return;
        target.Source = bitmap;
        if (!_boundPreviewImages.TryGetValue(itemId, out var list))
        {
            list = new List<WeakReference<Image>>(2);
            _boundPreviewImages[itemId] = list;
        }
        for (int i = list.Count - 1; i >= 0; i--)
        {
            if (!list[i].TryGetTarget(out var existing) || ReferenceEquals(existing, target))
                list.RemoveAt(i);
        }
        list.Add(new WeakReference<Image>(target));
    }

    private bool IsPreviewLiveBound(ulong itemId, BitmapImage bitmap)
    {
        if (!_boundPreviewImages.TryGetValue(itemId, out var list)) return false;
        bool live = false;
        for (int i = list.Count - 1; i >= 0; i--)
        {
            if (!list[i].TryGetTarget(out var img))
            {
                list.RemoveAt(i);
                continue;
            }
            if (ReferenceEquals(img.Source, bitmap))
                live = true;
            else
                list.RemoveAt(i);
        }
        if (list.Count == 0) _boundPreviewImages.Remove(itemId);
        return live;
    }

    private void DetachAllBoundPreviewImages()
    {
        foreach (var entry in _previewCache.Values)
        {
            if (!entry.IsAnimatedGif) continue;
            try
            {
                entry.Bitmap.AutoPlay = false;
                entry.Bitmap.Stop();
            }
            catch (Exception ex) when (ex is COMException or InvalidOperationException or ObjectDisposedException) { }
        }

        foreach (var list in _boundPreviewImages.Values)
        {
            foreach (var weak in list)
            {
                if (weak.TryGetTarget(out var img))
                {
                    try { img.Source = null; }
                    catch (Exception ex) when (ex is COMException or InvalidOperationException) { }
                }
            }
        }
        _boundPreviewImages.Clear();

        foreach (var binding in _cardBindings.Values)
        {
            try { binding.Cover.Source = null; }
            catch (Exception ex) when (ex is COMException or InvalidOperationException) { }
        }
    }

    private void DisposePreviewGate()
    {
        if (_previewGateDisposed) return;
        _previewGateDisposed = true;
        try { _previewGate.Dispose(); }
        catch (ObjectDisposedException) { }
    }

    private bool TryGetCachedBitmap(ulong itemId, out BitmapImage bitmap)
    {
        if (_previewCache.TryGetValue(itemId, out var entry))
        {
            bitmap = entry.Bitmap;
            return true;
        }
        bitmap = null!;
        return false;
    }

    private async Task LoadWorkshopPreviewAsync(
        WorkshopRemoteItem item,
        Image target,
        int decodeHeight,
        byte[]? preloadedBytes,
        CancellationToken ct)
    {
        if (_dialogClosed || ct.IsCancellationRequested) return;

        bool targetDetached = false;
        void OnTargetUnloaded(object sender, RoutedEventArgs e) => targetDetached = true;
        target.Unloaded += OnTargetUnloaded;
        try
        {
            if (TryGetCachedBitmap(item.Id, out var existing))
            {
                if (!_dialogClosed && !ct.IsCancellationRequested && !targetDetached)
                    AttachCachedBitmap(item.Id, target, existing);
                return;
            }

            if (!_inflightPreviews.TryGetValue(item.Id, out var task))
            {
                task = DecodeAndCachePreviewAsync(item, decodeHeight, preloadedBytes, ct);
                _inflightPreviews[item.Id] = task;
            }

            CachedPreviewEntry? entry;
            try
            {
                entry = await task;
            }
            finally
            {
                if (_inflightPreviews.TryGetValue(item.Id, out var current) && ReferenceEquals(current, task))
                    _inflightPreviews.Remove(item.Id);
            }

            if (entry is null || _dialogClosed || ct.IsCancellationRequested || targetDetached) return;
            AttachCachedBitmap(item.Id, target, entry.Bitmap);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Workshop preview attach skipped ({item.Id}): {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            target.Unloaded -= OnTargetUnloaded;
        }
    }

    private async Task<CachedPreviewEntry?> DecodeAndCachePreviewAsync(
        WorkshopRemoteItem item,
        int decodeHeight,
        byte[]? preloadedBytes,
        CancellationToken ct)
    {
        if (_dialogClosed || ct.IsCancellationRequested) return null;
        if (_previewCache.TryGetValue(item.Id, out var existing)) return existing;

        byte[]? data = preloadedBytes is { Length: > 0 } ? preloadedBytes : null;
        if (data is null)
        {
            string url = WorkshopSubscriptions.BuildResizedPreviewUrl(item.PreviewUrl, 320, 200);
            if (string.IsNullOrEmpty(url)) return null;

            bool acquired = false;
            try
            {
                if (_previewGateDisposed) return null;
                await _previewGate.WaitAsync(ct);
                acquired = true;
                if (_dialogClosed || ct.IsCancellationRequested) return null;
                data = await DownloadPreviewBytesAsync(url, ct);
            }
            catch (OperationCanceledException)
            {
                return null;
            }
            catch (ObjectDisposedException)
            {
                return null;
            }
            finally
            {
                if (acquired)
                {
                    try { _previewGate.Release(); }
                    catch (ObjectDisposedException) { }
                }
            }
        }

        if (_dialogClosed || ct.IsCancellationRequested || data is null || data.Length == 0) return null;

        bool isGif = IsGifBytes(data);
        if (isGif) _animatedPreviewIds.Add(item.Id);

        InMemoryRandomAccessStream? retainedStream = null;
        try
        {
            var bitmap = new BitmapImage
            {
                DecodePixelHeight = decodeHeight,
                DecodePixelType = DecodePixelType.Physical,
                AutoPlay = isGif && _autoPlayGifCheck.IsChecked == true
            };

            if (isGif)
            {
                // Keep animated GIF backing stream alive until LRU eviction or dialog close so
                // WinUI's native GIF decoder never reads from a disposed stream (0xc000027b).
                retainedStream = new InMemoryRandomAccessStream();
                await retainedStream.WriteAsync(data.AsBuffer());
                await retainedStream.FlushAsync();
                retainedStream.Seek(0);
                await bitmap.SetSourceAsync(retainedStream);
            }
            else
            {
                using var ras = await ThemeArtwork.ToNativeMemoryStreamAsync(data);
                if (_dialogClosed || ct.IsCancellationRequested)
                    return null;
                await bitmap.SetSourceAsync(ras);
            }

            if (_dialogClosed || ct.IsCancellationRequested)
            {
                if (isGif)
                {
                    try { bitmap.AutoPlay = false; bitmap.Stop(); }
                    catch (Exception ex) when (ex is COMException or InvalidOperationException or ObjectDisposedException) { }
                }
                retainedStream?.Dispose();
                return null;
            }

            if (_previewCache.TryGetValue(item.Id, out var raced))
            {
                if (isGif)
                {
                    try { bitmap.AutoPlay = false; bitmap.Stop(); }
                    catch (Exception ex) when (ex is COMException or InvalidOperationException or ObjectDisposedException) { }
                }
                retainedStream?.Dispose();
                return raced;
            }

            int scanLimit = _previewCacheOrder.Count;
            int scanned = 0;
            while (_previewCache.Count >= MaxPreviewCacheCount && scanned < scanLimit && _previewCacheOrder.TryDequeue(out ulong evictedId))
            {
                scanned++;
                if (!_previewCache.TryGetValue(evictedId, out var evicted))
                    continue;
                if (evicted.IsAnimatedGif && IsPreviewLiveBound(evictedId, evicted.Bitmap))
                {
                    _previewCacheOrder.Enqueue(evictedId);
                    continue;
                }
                _previewCache.Remove(evictedId);
                evicted.StopAndDispose();
                _animatedPreviewIds.Remove(evictedId);
                _boundPreviewImages.Remove(evictedId);
            }

            var entry = new CachedPreviewEntry(retainedStream)
            {
                Bitmap = bitmap,
                IsAnimatedGif = isGif
            };
            retainedStream = null;
            _previewCache[item.Id] = entry;
            _previewCacheOrder.Enqueue(item.Id);
            return entry;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            retainedStream?.Dispose();
            System.Diagnostics.Debug.WriteLine($"Workshop preview decode failed ({item.Id}): {ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }

    private void RefreshGifPlayback()
    {
        if (_dialogClosed) return;
        bool play = _autoPlayGifCheck.IsChecked == true;
        foreach (var (id, entry) in _previewCache)
        {
            if (!entry.IsAnimatedGif || entry.BackingStream is null || !_animatedPreviewIds.Contains(id))
                continue;
            try
            {
                entry.Bitmap.AutoPlay = play;
                if (play) entry.Bitmap.Play();
                else entry.Bitmap.Stop();
            }
            catch (Exception ex) when (ex is COMException or InvalidOperationException or ObjectDisposedException)
            {
                System.Diagnostics.Debug.WriteLine($"GIF playback toggle skipped ({id}): {ex.GetType().Name}");
            }
        }
    }

    private void ClearPreviewCache()
    {
        _inflightPreviews.Clear();
        foreach (var entry in _previewCache.Values)
            entry.StopAndDispose();
        _previewCache.Clear();
        _boundPreviewImages.Clear();
        _animatedPreviewIds.Clear();
        _previewCacheOrder.Clear();
    }

    private static async Task<byte[]?> DownloadPreviewBytesAsync(string url, CancellationToken ct)
    {
        try
        {
            using var resp = await SystemPreviewClient.GetAsync(url, ct).ConfigureAwait(false);
            if (resp.IsSuccessStatusCode)
                return await resp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            System.Diagnostics.Debug.WriteLine($"Workshop preview proxy fetch failed ({url}): {ex.Message}");
        }

        try
        {
            using var resp = await DirectPreviewClient.GetAsync(url, ct).ConfigureAwait(false);
            if (resp.IsSuccessStatusCode)
                return await resp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            System.Diagnostics.Debug.WriteLine($"Workshop preview direct fetch failed ({url}): {ex.Message}");
        }
        return null;
    }

    private static HttpClient CreatePreviewClient(bool useProxy) => new(new HttpClientHandler
    {
        UseCookies = false,
        UseProxy = useProxy,
        Proxy = useProxy ? HttpClient.DefaultProxy : null,
        AutomaticDecompression = DecompressionMethods.All
    }) { Timeout = TimeSpan.FromSeconds(10) };

    private static bool IsGifBytes(byte[] data) =>
        data.Length >= 6 && data[0] == (byte)'G' && data[1] == (byte)'I' && data[2] == (byte)'F'
        && data[3] == (byte)'8' && (data[4] == (byte)'7' || data[4] == (byte)'9') && data[5] == (byte)'a';
}
