using System.Net;
using System.Net.Http;

namespace WallArchivist.Services;

/// <summary>
/// URL fallback ladder tiers for Steam Workshop card covers.
/// </summary>
internal enum WorkshopCoverUrlTier
{
    Primary512 = 0,
    Rasterized256Letterbox = 1,
    Original = 2
}

/// <summary>
/// Pure-.NET deterministic retry, backoff, 429 cooldown, and URL fallback policy
/// for Workshop cover downloads. Zero WinUI dependency and zero timer allocations.
/// </summary>
internal static class WorkshopCoverRetryPolicy
{
    public const int MaxTransientRetries = 2;
    public static readonly TimeSpan DefaultCardTotalTimeout = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan DefaultDetailTotalTimeout = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan DefaultBodyStallTimeout = TimeSpan.FromMilliseconds(4500);
    public static readonly TimeSpan MaxRateLimitCooldown = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan DefaultRateLimitCooldown = TimeSpan.FromSeconds(5);

    private static readonly int[] BaseBackoffMs = [350, 1100];

    /// <summary>
    /// Returns true only for bounded transient transport/timeout/5xx failures.
    /// Never retries 4xx (400/403/404/410/429), oversize rejections, or invalid image headers on the same URL.
    /// </summary>
    public static bool ShouldRetryTransient(
        HttpStatusCode? statusCode,
        bool rejectedOversize,
        bool invalidImageHeader,
        int attemptIndex)
    {
        if (attemptIndex < 0 || attemptIndex >= MaxTransientRetries)
            return false;
        if (rejectedOversize || invalidImageHeader)
            return false;
        if (statusCode is { } code)
            return (int)code >= 500;
        return true;
    }

    /// <summary>
    /// Computes the next URL tier in the Steam CDN fallback ladder:
    /// - On <paramref name="rejectedOversize"/> from Primary512: step to 256px Letterbox (forces Steam CDN to rasterize oversized GIFs).
    /// - On 400/403/404/410, invalid magic bytes, or WIC decode failure on a resized URL: step to original URL with resize params stripped.
    /// - Never steps to Original after an oversize rejection (original would be even larger).
    /// </summary>
    public static (string Url, WorkshopCoverUrlTier Tier)? BuildNextFallbackUrl(
        string? rawPreviewUrl,
        string currentUrl,
        WorkshopCoverUrlTier currentTier,
        bool rejectedOversize,
        HttpStatusCode? statusCode,
        bool invalidImageHeader,
        bool decodeFailed)
    {
        if (string.IsNullOrWhiteSpace(rawPreviewUrl))
            return null;

        bool isFallbackStatus = statusCode is HttpStatusCode.BadRequest
            or HttpStatusCode.Forbidden
            or HttpStatusCode.NotFound
            or HttpStatusCode.Gone;

        if (currentTier == WorkshopCoverUrlTier.Primary512)
        {
            if (rejectedOversize)
            {
                string smallLetterbox = WorkshopSubscriptions.BuildResizedPreviewUrl(rawPreviewUrl, 256, 256, letterbox: true);
                if (!string.IsNullOrWhiteSpace(smallLetterbox)
                    && !string.Equals(smallLetterbox, currentUrl, StringComparison.OrdinalIgnoreCase))
                {
                    return (smallLetterbox, WorkshopCoverUrlTier.Rasterized256Letterbox);
                }
                return null;
            }

            if (invalidImageHeader || decodeFailed || isFallbackStatus)
            {
                string original = WorkshopSubscriptions.StripResizeQueryParams(rawPreviewUrl);
                if (!string.IsNullOrWhiteSpace(original)
                    && !string.Equals(original, currentUrl, StringComparison.OrdinalIgnoreCase))
                {
                    return (original, WorkshopCoverUrlTier.Original);
                }
            }

            return null;
        }

        if (currentTier == WorkshopCoverUrlTier.Rasterized256Letterbox
            && !rejectedOversize
            && (invalidImageHeader || decodeFailed || isFallbackStatus))
        {
            string original = WorkshopSubscriptions.StripResizeQueryParams(rawPreviewUrl);
            if (!string.IsNullOrWhiteSpace(original)
                && !string.Equals(original, currentUrl, StringComparison.OrdinalIgnoreCase))
            {
                return (original, WorkshopCoverUrlTier.Original);
            }
        }

        return null;
    }

    /// <summary>
    /// Computes bounded jittered backoff delay (350ms -> 1100ms + jitter) for attempt 0/1.
    /// Pass <paramref name="jitterUnit"/> in [0, 1) for deterministic testing.
    /// </summary>
    public static TimeSpan ComputeRetryDelay(int attemptIndex, double? jitterUnit = null)
    {
        int clamped = Math.Clamp(attemptIndex, 0, BaseBackoffMs.Length - 1);
        int baseMs = BaseBackoffMs[clamped];
        double u = jitterUnit is { } v ? Math.Clamp(v, 0.0, 0.9999) : Random.Shared.NextDouble();
        int jitterMs = (int)Math.Round(40.0 + u * 140.0);
        return TimeSpan.FromMilliseconds(baseMs + jitterMs);
    }

    /// <summary>
    /// Parses HTTP 429 Retry-After header clamped strictly to [0, 15s].
    /// </summary>
    public static TimeSpan ParseRateLimitCooldown(HttpResponseMessage response, TimeProvider? timeProvider = null)
    {
        var retryAfter = response.Headers.RetryAfter;
        if (retryAfter?.Delta is { } delta)
        {
            if (delta <= TimeSpan.Zero) return TimeSpan.Zero;
            return delta > MaxRateLimitCooldown ? MaxRateLimitCooldown : delta;
        }
        if (retryAfter?.Date is { } date)
        {
            var now = (timeProvider ?? TimeProvider.System).GetUtcNow();
            var remaining = date - now;
            if (remaining <= TimeSpan.Zero) return TimeSpan.Zero;
            return remaining > MaxRateLimitCooldown ? MaxRateLimitCooldown : remaining;
        }
        return DefaultRateLimitCooldown;
    }
}

/// <summary>
/// Lock-free, timer-free single-long cooldown timestamp tracker for HTTP 429 rate-limit backoff.
/// </summary>
internal sealed class WorkshopCdnCooldown
{
    private long _cooldownUntilUtcTicks;

    public TimeSpan GetRemaining(long nowUtcTicks)
    {
        long until = Interlocked.Read(ref _cooldownUntilUtcTicks);
        long delta = until - nowUtcTicks;
        return delta > 0 ? TimeSpan.FromTicks(delta) : TimeSpan.Zero;
    }

    public void RecordCooldown(long nowUtcTicks, TimeSpan cooldown)
    {
        if (cooldown <= TimeSpan.Zero) return;
        TimeSpan clamped = cooldown > WorkshopCoverRetryPolicy.MaxRateLimitCooldown
            ? WorkshopCoverRetryPolicy.MaxRateLimitCooldown
            : cooldown;
        long targetTicks = nowUtcTicks + clamped.Ticks;
        while (true)
        {
            long current = Interlocked.Read(ref _cooldownUntilUtcTicks);
            if (targetTicks <= current) return;
            if (Interlocked.CompareExchange(ref _cooldownUntilUtcTicks, targetTicks, current) == current)
                return;
        }
    }
}
