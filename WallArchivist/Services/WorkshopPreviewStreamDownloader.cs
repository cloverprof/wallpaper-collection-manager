using System.Buffers;
using System.IO;
using System.Net;
using System.Net.Http;

namespace WallArchivist.Services;

/// <summary>
/// Hard memory/count/download budgets for <see cref="WorkshopPreviewCachePolicy"/> and
/// <see cref="WorkshopPreviewStreamDownloader"/>.
/// </summary>
internal sealed record WorkshopPreviewCacheLimits
{
    public const long DefaultMaxTotalBytes = 48L * 1024 * 1024;
    public const int DefaultMaxStaticEntries = 96;
    public const int DefaultMaxActiveGifStreams = 10;
    public const int DefaultMaxStaticDownloadBytes = 2 * 1024 * 1024;
    public const int DefaultMaxGifDownloadBytes = 4 * 1024 * 1024;
    public const int DefaultCardPreviewDimension = 512;
    public const int DefaultDetailPreviewDimension = 1280;
    public const int DefaultNormalDecodeHeight = 240;
    public const int DefaultLowMemoryDecodeHeight = 160;

    public long MaxTotalBytes { get; init; } = DefaultMaxTotalBytes;
    public int MaxStaticEntries { get; init; } = DefaultMaxStaticEntries;
    public int MaxActiveGifStreams { get; init; } = DefaultMaxActiveGifStreams;
    public int MaxStaticDownloadBytes { get; init; } = DefaultMaxStaticDownloadBytes;
    public int MaxGifDownloadBytes { get; init; } = DefaultMaxGifDownloadBytes;
    public int CardPreviewDimension { get; init; } = DefaultCardPreviewDimension;
    public int DetailPreviewDimension { get; init; } = DefaultDetailPreviewDimension;
    public int NormalDecodeHeight { get; init; } = DefaultNormalDecodeHeight;
    public int LowMemoryDecodeHeight { get; init; } = DefaultLowMemoryDecodeHeight;

    public WorkshopPreviewCacheLimits ForLowMemory() => this with
    {
        MaxTotalBytes = Math.Max(1024, MaxTotalBytes / 2),
        MaxStaticEntries = Math.Max(1, MaxStaticEntries / 2),
        MaxActiveGifStreams = 0
    };
}

/// <summary>
/// Result of a bounded streaming preview download.
/// </summary>
internal sealed record WorkshopPreviewDownloadResult(
    byte[]? Bytes,
    bool IsGif,
    bool RejectedOversize,
    long? ContentLength,
    string? FailureReason,
    string ResolvedUrl,
    bool UsedFallbackChannel,
    HttpStatusCode? StatusCode = null,
    bool InvalidImageHeader = false)
{
    /// <summary>
    /// Only retry the alternate channel on transport/timeout, 5xx, or invalid proxy HTML responses;
    /// never retry 4xx (400/403/404/410/429) or oversize rejections.
    /// </summary>
    internal bool CanFallbackRetry =>
        Bytes is null
        && !RejectedOversize
        && (InvalidImageHeader || StatusCode is null || (int)StatusCode.Value >= 500);
}

/// <summary>
/// URL normalization and image-format sniffing helpers shared across preview cache and downloader.
/// </summary>
internal static class WorkshopPreviewFormatHelper
{
    public const int MagicHeaderLength = 12;

    public static bool IsGifBytes(ReadOnlySpan<byte> data) =>
        data.Length >= 6
        && data[0] == (byte)'G'
        && data[1] == (byte)'I'
        && data[2] == (byte)'F'
        && data[3] == (byte)'8'
        && (data[4] == (byte)'7' || data[4] == (byte)'9')
        && data[5] == (byte)'a';

    /// <summary>
    /// Zero-allocation magic-byte validation rejecting HTML error pages, JSON payloads, or truncated blobs.
    /// Matches <see cref="BilibiliImagePipeline.IsValidImageHeader(byte[])"/> for JPEG, PNG, GIF, WebP, BMP, AVIF/HEIF.
    /// </summary>
    public static bool IsValidImageHeader(ReadOnlySpan<byte> data)
    {
        if (data.Length < MagicHeaderLength) return false;
        // JPEG: FF D8 FF
        if (data[0] == 0xFF && data[1] == 0xD8 && data[2] == 0xFF) return true;
        // PNG: 89 50 4E 47 0D 0A 1A 0A
        if (data[0] == 0x89 && data[1] == 0x50 && data[2] == 0x4E && data[3] == 0x47
            && data[4] == 0x0D && data[5] == 0x0A && data[6] == 0x1A && data[7] == 0x0A) return true;
        // GIF: GIF87a / GIF89a
        if (IsGifBytes(data)) return true;
        // WebP: RIFF....WEBP
        if (data[0] == (byte)'R' && data[1] == (byte)'I' && data[2] == (byte)'F' && data[3] == (byte)'F'
            && data[8] == (byte)'W' && data[9] == (byte)'E' && data[10] == (byte)'B' && data[11] == (byte)'P') return true;
        // BMP: BM
        if (data[0] == (byte)'B' && data[1] == (byte)'M') return true;
        // AVIF / HEIF / ISO BMFF: ....ftyp
        if (data[4] == (byte)'f' && data[5] == (byte)'t' && data[6] == (byte)'y' && data[7] == (byte)'p') return true;
        return false;
    }

    public static bool IsGifContentType(string? mediaType) =>
        string.Equals(mediaType?.Trim(), "image/gif", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Builds a letterbox-free card preview URL (default 512px) eliminating Steam black sidebars.
    /// </summary>
    public static string BuildCardPreviewUrl(string? rawPreviewUrl, int maxDimension = WorkshopPreviewCacheLimits.DefaultCardPreviewDimension) =>
        WorkshopSubscriptions.BuildCardPreviewUrl(rawPreviewUrl, maxDimension);

    /// <summary>
    /// Builds a letterbox-free on-demand detail hero URL (default 1280px).
    /// </summary>
    public static string BuildDetailPreviewUrl(string? rawPreviewUrl, int maxDimension = WorkshopPreviewCacheLimits.DefaultDetailPreviewDimension)
    {
        int dim = Math.Clamp(maxDimension, 512, 2048);
        return WorkshopSubscriptions.BuildResizedPreviewUrl(rawPreviewUrl, dim, dim, letterbox: false);
    }
}

/// <summary>
/// Bounded streaming HTTP preview downloader enforcing strict static (2 MB) and GIF (4 MB) byte caps
/// via <see cref="HttpCompletionOption.ResponseHeadersRead"/> (never calls unbounded <c>ReadAsByteArrayAsync</c>).
/// Enforces per-request total deadlines, 4.5s per-read body stall timeouts, magic-byte fast-fail,
/// bounded transient retry (&lt;= 2), 429 host cooldown, and Steam CDN URL fallback ladder (512 -&gt; 256 letterbox / original).
/// </summary>
internal sealed class WorkshopPreviewStreamDownloader : IDisposable
{
    private const int ReadBufferSize = 16 * 1024;
    private const int PooledChunkSize = 64 * 1024; // Strictly below 85,000 B LOH threshold.
    private static readonly TimeSpan ChannelPreferenceTtl = TimeSpan.FromMinutes(5);
    private static readonly Lazy<HttpClient> SharedProxyClient = new(() => CreateDefaultClient(useProxy: true));
    private static readonly Lazy<HttpClient> SharedDirectClient = new(() => CreateDefaultClient(useProxy: false));

    private readonly HttpClient _primaryClient;
    private readonly HttpClient? _fallbackClient;
    private readonly bool _ownsClients;
    private readonly TimeProvider _timeProvider;
    private readonly WorkshopPreviewCacheLimits _limits;
    private readonly TimeSpan _cardTotalTimeout;
    private readonly TimeSpan _detailTotalTimeout;
    private readonly TimeSpan _bodyStallTimeout;
    private readonly Func<int, TimeSpan>? _retryDelayFactory;
    private readonly SemaphoreSlim _concurrencyGate = new(6);
    private readonly WorkshopCdnCooldown _cdnCooldown = new();

    // 0 = prefer primary; > nowUtcTicks = prefer fallback until that UTC tick timestamp.
    private long _fallbackPreferredUntilUtcTicks;
    private long _rejectedOversizeCount;
    private volatile bool _disposed;

    public WorkshopPreviewStreamDownloader(
        WorkshopPreviewCacheLimits? limits = null,
        TimeProvider? timeProvider = null)
    {
        _limits = limits ?? new WorkshopPreviewCacheLimits();
        _timeProvider = timeProvider ?? TimeProvider.System;
        _primaryClient = SharedProxyClient.Value;
        _fallbackClient = SharedDirectClient.Value;
        _ownsClients = false;
        _cardTotalTimeout = WorkshopCoverRetryPolicy.DefaultCardTotalTimeout;
        _detailTotalTimeout = WorkshopCoverRetryPolicy.DefaultDetailTotalTimeout;
        _bodyStallTimeout = WorkshopCoverRetryPolicy.DefaultBodyStallTimeout;
    }

    internal WorkshopPreviewStreamDownloader(
        HttpClient primaryClient,
        HttpClient? fallbackClient = null,
        WorkshopPreviewCacheLimits? limits = null,
        TimeProvider? timeProvider = null,
        bool ownsClients = false,
        TimeSpan? bodyStallTimeout = null,
        TimeSpan? cardTotalTimeout = null,
        TimeSpan? detailTotalTimeout = null,
        Func<int, TimeSpan>? retryDelayFactory = null)
    {
        ArgumentNullException.ThrowIfNull(primaryClient);
        _primaryClient = primaryClient;
        _fallbackClient = fallbackClient;
        _limits = limits ?? new WorkshopPreviewCacheLimits();
        _timeProvider = timeProvider ?? TimeProvider.System;
        _ownsClients = ownsClients;
        _bodyStallTimeout = bodyStallTimeout ?? WorkshopCoverRetryPolicy.DefaultBodyStallTimeout;
        _cardTotalTimeout = cardTotalTimeout ?? WorkshopCoverRetryPolicy.DefaultCardTotalTimeout;
        _detailTotalTimeout = detailTotalTimeout ?? WorkshopCoverRetryPolicy.DefaultDetailTotalTimeout;
        _retryDelayFactory = retryDelayFactory;
    }

    public long RejectedOversizeCount => Interlocked.Read(ref _rejectedOversizeCount);

    public async Task<WorkshopPreviewDownloadResult> DownloadCardPreviewAsync(string? rawPreviewUrl, CancellationToken ct = default)
    {
        if (_disposed || string.IsNullOrWhiteSpace(rawPreviewUrl))
            return new(null, false, false, null, "Empty or disposed URL.", rawPreviewUrl ?? "", false);

        string currentUrl = WorkshopPreviewFormatHelper.BuildCardPreviewUrl(rawPreviewUrl, _limits.CardPreviewDimension);
        if (string.IsNullOrWhiteSpace(currentUrl))
            return new(null, false, false, null, "Invalid preview URL.", rawPreviewUrl, false);

        var currentTier = WorkshopCoverUrlTier.Primary512;
        WorkshopPreviewDownloadResult? lastResult = null;

        while (true)
        {
            lastResult = await DownloadUrlWithBoundedRetriesAsync(currentUrl, _cardTotalTimeout, ct).ConfigureAwait(false);
            if (lastResult.Bytes is not null || ct.IsCancellationRequested || _disposed)
                return lastResult;
            if (lastResult.StatusCode == HttpStatusCode.TooManyRequests)
                return lastResult;

            var next = WorkshopCoverRetryPolicy.BuildNextFallbackUrl(
                rawPreviewUrl,
                currentUrl,
                currentTier,
                lastResult.RejectedOversize,
                lastResult.StatusCode,
                lastResult.InvalidImageHeader,
                decodeFailed: false);
            if (next is null)
                return lastResult;

            currentUrl = next.Value.Url;
            currentTier = next.Value.Tier;
        }
    }

    public async Task<WorkshopPreviewDownloadResult> DownloadOriginalPreviewAsync(string? rawPreviewUrl, CancellationToken ct = default)
    {
        string original = WorkshopSubscriptions.StripResizeQueryParams(rawPreviewUrl);
        if (_disposed || string.IsNullOrWhiteSpace(original))
            return new(null, false, false, null, "Empty or disposed URL.", original, false);

        return await DownloadUrlWithBoundedRetriesAsync(original, _cardTotalTimeout, ct).ConfigureAwait(false);
    }

    public async Task<WorkshopPreviewDownloadResult> DownloadDetailPreviewAsync(string? rawPreviewUrl, CancellationToken ct = default)
    {
        if (_disposed || string.IsNullOrWhiteSpace(rawPreviewUrl))
            return new(null, false, false, null, "Empty or disposed URL.", rawPreviewUrl ?? "", false);

        string detailUrl = WorkshopPreviewFormatHelper.BuildDetailPreviewUrl(rawPreviewUrl, _limits.DetailPreviewDimension);
        if (string.IsNullOrWhiteSpace(detailUrl))
            return new(null, false, false, null, "Invalid preview URL.", rawPreviewUrl, false);

        var result = await DownloadUrlWithBoundedRetriesAsync(detailUrl, _detailTotalTimeout, ct).ConfigureAwait(false);
        if (result.Bytes is not null || ct.IsCancellationRequested || _disposed || result.RejectedOversize
            || result.StatusCode == HttpStatusCode.TooManyRequests)
        {
            return result;
        }

        string original = WorkshopSubscriptions.StripResizeQueryParams(rawPreviewUrl);
        if (!string.IsNullOrWhiteSpace(original) && !string.Equals(original, detailUrl, StringComparison.OrdinalIgnoreCase))
            return await DownloadUrlWithBoundedRetriesAsync(original, _detailTotalTimeout, ct).ConfigureAwait(false);

        return result;
    }

    public Task<WorkshopPreviewDownloadResult> DownloadBoundedAsync(string url, CancellationToken ct = default) =>
        DownloadBoundedCoreAsync(url, _cardTotalTimeout, ct);

    private async Task<WorkshopPreviewDownloadResult> DownloadUrlWithBoundedRetriesAsync(
        string url,
        TimeSpan totalTimeout,
        CancellationToken ct)
    {
        WorkshopPreviewDownloadResult last = new(null, false, false, null, "Not attempted.", url, false);
        for (int attempt = 0; attempt <= WorkshopCoverRetryPolicy.MaxTransientRetries; attempt++)
        {
            if (ct.IsCancellationRequested || _disposed)
                return new(null, false, false, null, "Cancelled.", url, false);

            // Honor any active HTTP 429 cooldown OUTSIDE _concurrencyGate (zero timers, zero slot starvation).
            TimeSpan remainingCooldown = _cdnCooldown.GetRemaining(_timeProvider.GetUtcNow().UtcTicks);
            if (remainingCooldown > TimeSpan.Zero)
            {
                try
                {
                    await Task.Delay(remainingCooldown, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return new(null, false, false, null, "Cancelled.", url, false);
                }
            }

            last = await DownloadBoundedCoreAsync(url, totalTimeout, ct).ConfigureAwait(false);
            if (last.Bytes is not null || ct.IsCancellationRequested || _disposed)
                return last;

            if (!WorkshopCoverRetryPolicy.ShouldRetryTransient(
                last.StatusCode,
                last.RejectedOversize,
                last.InvalidImageHeader,
                attempt))
            {
                return last;
            }

            TimeSpan delay = _retryDelayFactory is not null
                ? _retryDelayFactory(attempt)
                : WorkshopCoverRetryPolicy.ComputeRetryDelay(attempt);
            if (delay > TimeSpan.Zero)
            {
                try
                {
                    await Task.Delay(delay, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return new(null, false, false, null, "Cancelled.", url, false);
                }
            }
        }
        return last;
    }

    private async Task<WorkshopPreviewDownloadResult> DownloadBoundedCoreAsync(
        string url,
        TimeSpan totalTimeout,
        CancellationToken ct)
    {
        if (_disposed || string.IsNullOrWhiteSpace(url))
            return new(null, false, false, null, "Empty or disposed URL.", url ?? "", false);

        bool acquired = false;
        try
        {
            await _concurrencyGate.WaitAsync(ct).ConfigureAwait(false);
            acquired = true;

            long nowTicks = _timeProvider.GetUtcNow().UtcTicks;
            long preferredUntilTicks = Interlocked.Read(ref _fallbackPreferredUntilUtcTicks);
            bool tryFallbackFirst = _fallbackClient is not null && nowTicks < preferredUntilTicks;

            var firstClient = tryFallbackFirst ? _fallbackClient! : _primaryClient;
            var secondClient = tryFallbackFirst ? _primaryClient : _fallbackClient;

            var first = await FetchOnceAsync(firstClient, url, usedFallback: tryFallbackFirst, totalTimeout, ct).ConfigureAwait(false);
            if (!first.CanFallbackRetry || ct.IsCancellationRequested || secondClient is null)
                return first;

            TimeSpan fallbackTimeout = first.StatusCode is null
                && totalTimeout > TimeSpan.FromSeconds(5)
                ? TimeSpan.FromSeconds(5)
                : totalTimeout;
            var second = await FetchOnceAsync(secondClient, url, usedFallback: !tryFallbackFirst, fallbackTimeout, ct).ConfigureAwait(false);
            if (second.Bytes is not null)
            {
                long nextTicks = !tryFallbackFirst
                    ? (_timeProvider.GetUtcNow() + ChannelPreferenceTtl).UtcTicks
                    : 0L;
                Interlocked.Exchange(ref _fallbackPreferredUntilUtcTicks, nextTicks);
            }
            return second;
        }
        catch (OperationCanceledException)
        {
            return new(null, false, false, null, "Cancelled.", url, false);
        }
        catch (ObjectDisposedException)
        {
            return new(null, false, false, null, "Downloader disposed.", url, false);
        }
        finally
        {
            if (acquired)
            {
                try { _concurrencyGate.Release(); }
                catch (ObjectDisposedException) { }
            }
        }
    }

    private async Task<WorkshopPreviewDownloadResult> FetchOnceAsync(
        HttpClient client,
        string url,
        bool usedFallback,
        TimeSpan totalTimeout,
        CancellationToken ct)
    {
        using var reqCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (totalTimeout > TimeSpan.Zero && totalTimeout != Timeout.InfiniteTimeSpan)
            reqCts.CancelAfter(totalTimeout);
        var reqToken = reqCts.Token;

        try
        {
            using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, reqToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                if (response.StatusCode == HttpStatusCode.TooManyRequests)
                {
                    TimeSpan cooldown = WorkshopCoverRetryPolicy.ParseRateLimitCooldown(response, _timeProvider);
                    _cdnCooldown.RecordCooldown(_timeProvider.GetUtcNow().UtcTicks, cooldown);
                }
                return new(null, false, false, response.Content.Headers.ContentLength,
                    $"HTTP {(int)response.StatusCode}", url, usedFallback, response.StatusCode);
            }

            string? mediaType = response.Content.Headers.ContentType?.MediaType;
            bool headerIndicatesGif = WorkshopPreviewFormatHelper.IsGifContentType(mediaType);
            bool headerClearlyStatic = !string.IsNullOrWhiteSpace(mediaType)
                && mediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase)
                && !headerIndicatesGif;

            long? contentLength = response.Content.Headers.ContentLength;
            int maxGif = Math.Max(64, _limits.MaxGifDownloadBytes);
            int maxStatic = Math.Max(64, _limits.MaxStaticDownloadBytes);
            int upfrontCap = headerClearlyStatic ? maxStatic : maxGif;

            if (contentLength is { } declared && declared > upfrontCap)
            {
                Interlocked.Increment(ref _rejectedOversizeCount);
                return new(null, headerIndicatesGif, true, declared,
                    $"Content-Length {declared} exceeds {upfrontCap} byte limit.", url, usedFallback, response.StatusCode);
            }

            await using var stream = await response.Content.ReadAsStreamAsync(reqToken).ConfigureAwait(false);
            bool hasStallTimeout = _bodyStallTimeout > TimeSpan.Zero && _bodyStallTimeout != Timeout.InfiniteTimeSpan;
            using var stallCts = hasStallTimeout ? CancellationTokenSource.CreateLinkedTokenSource(reqToken) : null;
            var readToken = stallCts?.Token ?? reqToken;

            byte[] rented = ArrayPool<byte>.Shared.Rent(ReadBufferSize + WorkshopPreviewFormatHelper.MagicHeaderLength);
            int headerScratchOffset = ReadBufferSize;
            byte[]? exactBuffer = null;
            int exactOffset = 0;
            List<(byte[] Buffer, int Length)>? pooledChunks = null;
            byte[]? activeChunk = null;
            int activeChunkFilled = 0;
            int pooledTotalBytes = 0;
            int headerFilled = 0;
            bool headerValidated = false;
            bool isGif = headerIndicatesGif;
            int activeCap = headerClearlyStatic ? maxStatic : maxGif;
            int declaredLength = contentLength is > 0 and <= int.MaxValue ? (int)contentLength.Value : -1;

            void AppendToPooledChunks(byte[] src, int srcOffset, int count)
            {
                pooledChunks ??= new List<(byte[] Buffer, int Length)>(4);
                int remaining = count;
                int offset = srcOffset;
                while (remaining > 0)
                {
                    if (activeChunk is null)
                    {
                        activeChunk = ArrayPool<byte>.Shared.Rent(PooledChunkSize);
                        activeChunkFilled = 0;
                    }
                    int capacity = Math.Min(PooledChunkSize, activeChunk.Length);
                    int space = capacity - activeChunkFilled;
                    int copy = Math.Min(space, remaining);
                    Buffer.BlockCopy(src, offset, activeChunk, activeChunkFilled, copy);
                    activeChunkFilled += copy;
                    offset += copy;
                    remaining -= copy;
                    pooledTotalBytes += copy;
                    if (activeChunkFilled == capacity)
                    {
                        pooledChunks.Add((activeChunk, activeChunkFilled));
                        activeChunk = null;
                        activeChunkFilled = 0;
                    }
                }
            }

            try
            {
                while (true)
                {
                    if (stallCts is not null)
                        stallCts.CancelAfter(_bodyStallTimeout);
                    int read = await stream.ReadAsync(rented.AsMemory(0, ReadBufferSize), readToken).ConfigureAwait(false);
                    if (read == 0) break;

                    // Fill initial 12-byte magic header before committing any large buffer allocation.
                    if (!headerValidated)
                    {
                        int toCopy = Math.Min(WorkshopPreviewFormatHelper.MagicHeaderLength - headerFilled, read);
                        Buffer.BlockCopy(rented, 0, rented, headerScratchOffset + headerFilled, toCopy);
                        headerFilled += toCopy;

                        if (headerFilled >= WorkshopPreviewFormatHelper.MagicHeaderLength)
                        {
                            ReadOnlySpan<byte> headerSpan = rented.AsSpan(headerScratchOffset, WorkshopPreviewFormatHelper.MagicHeaderLength);
                            if (!WorkshopPreviewFormatHelper.IsValidImageHeader(headerSpan))
                            {
                                return new(null, false, false, contentLength,
                                    "Invalid image header.", url, usedFallback, response.StatusCode, InvalidImageHeader: true);
                            }

                            headerValidated = true;
                            isGif = headerIndicatesGif || WorkshopPreviewFormatHelper.IsGifBytes(headerSpan);
                            activeCap = isGif ? maxGif : maxStatic;

                            if (declaredLength > activeCap)
                            {
                                Interlocked.Increment(ref _rejectedOversizeCount);
                                return new(null, isGif, true, contentLength,
                                    $"Content-Length {declaredLength} exceeds {activeCap} byte limit.", url, usedFallback, response.StatusCode);
                            }
                            if (read > activeCap)
                            {
                                Interlocked.Increment(ref _rejectedOversizeCount);
                                return new(null, isGif, true, contentLength,
                                    $"Stream exceeded {activeCap} byte limit.", url, usedFallback, response.StatusCode);
                            }

                            // Single-allocation fast path when exact Content-Length is known (eliminates LOH double-copy).
                            if (declaredLength >= WorkshopPreviewFormatHelper.MagicHeaderLength && declaredLength <= activeCap)
                            {
                                int totalFirst = headerFilled + (read - toCopy);
                                if (totalFirst <= declaredLength)
                                {
                                    exactBuffer = new byte[declaredLength];
                                    Buffer.BlockCopy(rented, headerScratchOffset, exactBuffer, 0, headerFilled);
                                    if (read > toCopy)
                                        Buffer.BlockCopy(rented, toCopy, exactBuffer, headerFilled, read - toCopy);
                                    exactOffset = totalFirst;
                                    continue;
                                }
                            }

                            AppendToPooledChunks(rented, headerScratchOffset, headerFilled);
                            if (read > toCopy)
                                AppendToPooledChunks(rented, toCopy, read - toCopy);
                            continue;
                        }

                        // Still fewer than 12 bytes accumulated (tiny initial TCP segment).
                        continue;
                    }

                    if (exactBuffer is not null)
                    {
                        if (exactOffset + read > activeCap)
                        {
                            Interlocked.Increment(ref _rejectedOversizeCount);
                            return new(null, isGif, true, contentLength,
                                $"Stream exceeded {activeCap} byte limit.", url, usedFallback, response.StatusCode);
                        }

                        if (exactOffset + read <= exactBuffer.Length)
                        {
                            Buffer.BlockCopy(rented, 0, exactBuffer, exactOffset, read);
                            exactOffset += read;
                            continue;
                        }

                        // Server sent more bytes than Content-Length: spill safely into SOH pooled chunks.
                        AppendToPooledChunks(exactBuffer, 0, exactOffset);
                        exactBuffer = null;
                        AppendToPooledChunks(rented, 0, read);
                        continue;
                    }

                    if (pooledTotalBytes + read > activeCap)
                    {
                        Interlocked.Increment(ref _rejectedOversizeCount);
                        return new(null, isGif, true, contentLength,
                            $"Stream exceeded {activeCap} byte limit.", url, usedFallback, response.StatusCode);
                    }
                    AppendToPooledChunks(rented, 0, read);
                }

                if (!headerValidated)
                {
                    if (headerFilled == 0)
                        return new(null, isGif, false, 0, "Empty preview response.", url, usedFallback, response.StatusCode);
                    return new(null, false, false, contentLength,
                        "Truncated or invalid image header.", url, usedFallback, response.StatusCode, InvalidImageHeader: true);
                }

                byte[] resultBytes;
                if (exactBuffer is not null)
                {
                    resultBytes = exactOffset == exactBuffer.Length
                        ? exactBuffer
                        : exactBuffer.AsSpan(0, exactOffset).ToArray();
                }
                else if (pooledTotalBytes > 0)
                {
                    resultBytes = new byte[pooledTotalBytes];
                    int dstOffset = 0;
                    if (pooledChunks is not null)
                    {
                        for (int i = 0; i < pooledChunks.Count; i++)
                        {
                            var (buf, len) = pooledChunks[i];
                            Buffer.BlockCopy(buf, 0, resultBytes, dstOffset, len);
                            dstOffset += len;
                        }
                    }
                    if (activeChunk is not null && activeChunkFilled > 0)
                        Buffer.BlockCopy(activeChunk, 0, resultBytes, dstOffset, activeChunkFilled);
                }
                else
                {
                    return new(null, isGif, false, 0, "Empty preview response.", url, usedFallback, response.StatusCode);
                }

                int finalCap = isGif ? maxGif : maxStatic;
                if (resultBytes.Length > finalCap)
                {
                    Interlocked.Increment(ref _rejectedOversizeCount);
                    return new(null, isGif, true, contentLength,
                        $"Preview exceeded {finalCap} byte limit.", url, usedFallback, response.StatusCode);
                }

                return new(resultBytes, isGif, false, contentLength, null, url, usedFallback, response.StatusCode);
            }
            finally
            {
                if (activeChunk is not null)
                    ArrayPool<byte>.Shared.Return(activeChunk);
                if (pooledChunks is not null)
                {
                    for (int i = 0; i < pooledChunks.Count; i++)
                        ArrayPool<byte>.Shared.Return(pooledChunks[i].Buffer);
                }
                ArrayPool<byte>.Shared.Return(rented);
            }
        }
        catch (HttpRequestException ex)
        {
            return new(null, false, false, null, ex.Message, url, usedFallback, ex.StatusCode);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new(null, false, false, null, "Timeout or body stall.", url, usedFallback);
        }
        catch (IOException ex)
        {
            return new(null, false, false, null, ex.Message, url, usedFallback);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _concurrencyGate.Dispose(); }
        catch (ObjectDisposedException) { }
        if (_ownsClients)
        {
            _primaryClient.Dispose();
            _fallbackClient?.Dispose();
        }
    }

    private static HttpClient CreateDefaultClient(bool useProxy)
    {
        var handler = new SocketsHttpHandler
        {
            UseCookies = false,
            UseProxy = useProxy,
            Proxy = useProxy ? HttpClient.DefaultProxy : null,
            AutomaticDecompression = DecompressionMethods.All,
            ConnectTimeout = TimeSpan.FromSeconds(3),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
            MaxConnectionsPerServer = 8
        };
        // Explicit per-attempt CTS enforces total deadline (10s card / 15s detail) + 4.5s body stall timeout.
        return new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
    }
}
