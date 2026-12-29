using System;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using WallArchivist.Services;

namespace WallArchivist.Classification;

internal static partial class SteamWorkshopCatalog
{
    private const int MaxProfileXmlBytes = 64 * 1024;
    private static readonly TimeSpan PositiveProfileTtl = TimeSpan.FromHours(24);
    private static readonly TimeSpan NegativeProfileTtl = TimeSpan.FromMinutes(10);

    private sealed record CachedProfileEntry(WorkshopProfileResult Result, DateTimeOffset ExpiresUtc);

    private static readonly BoundedFifoCache<string, CachedProfileEntry> ProfileCache =
        new(256, StringComparer.OrdinalIgnoreCase);

    public static Task<WorkshopProfileResult> ResolveVanityAsync(string vanity, CancellationToken ct)
    {
        string clean = (vanity ?? "").Trim().Trim('/');
        if (clean.Length is < 2 or > 64)
            return Task.FromResult(new WorkshopProfileResult(WorkshopProfileStatus.NotFound));

        string cacheKey = "v:" + clean;
        string url = $"https://steamcommunity.com/id/{Uri.EscapeDataString(clean)}/?xml=1";
        return FetchProfileInternalAsync(cacheKey, url, expectedId64: 0, ct);
    }

    private static async Task<WorkshopProfileResult> FetchProfileInternalAsync(
        string cacheKey,
        string url,
        ulong expectedId64,
        CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        if (ProfileCache.TryGetValue(cacheKey, out var cached) && cached.ExpiresUtc > now)
            return cached.Result;

        long limitedUntil = Volatile.Read(ref _authorRateLimitedUntilTickMs);
        long nowTick = Environment.TickCount64;
        if (limitedUntil > nowTick)
        {
            return new WorkshopProfileResult(
                WorkshopProfileStatus.RateLimited,
                RetryAfter: TimeSpan.FromMilliseconds(limitedUntil - nowTick));
        }

        await SingleAuthorGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            now = DateTimeOffset.UtcNow;
            if (ProfileCache.TryGetValue(cacheKey, out cached) && cached.ExpiresUtc > now)
                return cached.Result;

            limitedUntil = Volatile.Read(ref _authorRateLimitedUntilTickMs);
            nowTick = Environment.TickCount64;
            if (limitedUntil > nowTick)
            {
                return new WorkshopProfileResult(
                    WorkshopProfileStatus.RateLimited,
                    RetryAfter: TimeSpan.FromMilliseconds(limitedUntil - nowTick));
            }

            foreach (var client in new[] { SystemClient, DirectClient })
            {
                try
                {
                    using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                    if ((int)response.StatusCode == 429)
                    {
                        var retry = WorkshopSsrParser.ParseRetryAfter(response, TimeSpan.FromSeconds(60));
                        long cooldownMs = Math.Max(60_000L, (long)retry.TotalMilliseconds);
                        Interlocked.Exchange(ref _authorRateLimitedUntilTickMs, Environment.TickCount64 + cooldownMs);
                        return new WorkshopProfileResult(WorkshopProfileStatus.RateLimited, RetryAfter: retry);
                    }
                    if (!response.IsSuccessStatusCode) continue;

                    string? body = await ReadBoundedUtf8Async(response.Content, MaxProfileXmlBytes, ct).ConfigureAwait(false);
                    if (string.IsNullOrWhiteSpace(body))
                        continue;

                    var result = ParseProfileXml(body, expectedId64);
                    if (result.Status is WorkshopProfileStatus.Ok or WorkshopProfileStatus.Private)
                    {
                        if (result.SteamId64 != 0 && !string.IsNullOrWhiteSpace(result.Persona))
                            RememberAuthorName(result.SteamId64, result.Persona);

                        var ttlEntry = new CachedProfileEntry(result, DateTimeOffset.UtcNow + PositiveProfileTtl);
                        ProfileCache.Set(cacheKey, ttlEntry);
                        if (result.SteamId64 != 0)
                            ProfileCache.Set("id:" + result.SteamId64.ToString(CultureInfo.InvariantCulture), ttlEntry);
                        return result;
                    }

                    if (result.Status == WorkshopProfileStatus.NotFound)
                    {
                        ProfileCache.Set(cacheKey, new CachedProfileEntry(result, DateTimeOffset.UtcNow + NegativeProfileTtl));
                        return result;
                    }

                    // Transient (challenge/consent/age page) -> fall through or return Transient
                    return result;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception ex) when (ex is HttpRequestException or XmlException or OperationCanceledException or IOException)
                {
                    // Fall through to next transport cleanly
                }
            }

            return new WorkshopProfileResult(WorkshopProfileStatus.Transient);
        }
        finally
        {
            SingleAuthorGate.Release();
        }
    }

    internal static WorkshopProfileResult ParseProfileXml(string body, ulong expectedId64 = 0)
    {
        if (string.IsNullOrWhiteSpace(body))
            return new WorkshopProfileResult(WorkshopProfileStatus.Transient);

        string trimmed = body.TrimStart();
        if (trimmed.StartsWith("<!DOCTYPE html", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("<html", StringComparison.OrdinalIgnoreCase)
            || WorkshopSsrParser.IsChallengeHtml(trimmed))
        {
            return new WorkshopProfileResult(WorkshopProfileStatus.Transient);
        }

        try
        {
            // Streaming XmlReader stops as soon as <steamID64>, <steamID>, and <privacyState> are read,
            // so even >64 KB profile XMLs with long <groups> tails parse cleanly without truncation failure.
            using var reader = XmlReader.Create(new StringReader(body), new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                MaxCharactersInDocument = MaxProfileXmlBytes
            });

            string? rootName = null;
            string? idText = null;
            string? persona = null;
            string? privacy = null;
            bool sawError = false;

            while (reader.Read())
            {
                if (reader.NodeType != XmlNodeType.Element) continue;
                if (rootName is null)
                {
                    rootName = reader.LocalName;
                    if (!string.Equals(rootName, "profile", StringComparison.OrdinalIgnoreCase)
                        && !string.Equals(rootName, "response", StringComparison.OrdinalIgnoreCase))
                    {
                        return new WorkshopProfileResult(WorkshopProfileStatus.Transient);
                    }
                    continue;
                }

                if (reader.Depth == 1)
                {
                    if (string.Equals(rootName, "response", StringComparison.OrdinalIgnoreCase)
                        && string.Equals(reader.LocalName, "error", StringComparison.OrdinalIgnoreCase))
                    {
                        sawError = true;
                        break;
                    }
                    if (string.Equals(reader.LocalName, "steamID64", StringComparison.OrdinalIgnoreCase))
                        idText = reader.ReadElementContentAsString().Trim();
                    else if (string.Equals(reader.LocalName, "steamID", StringComparison.OrdinalIgnoreCase))
                        persona = reader.ReadElementContentAsString().Trim();
                    else if (string.Equals(reader.LocalName, "privacyState", StringComparison.OrdinalIgnoreCase))
                        privacy = reader.ReadElementContentAsString().Trim();

                    if (idText is not null && persona is not null && privacy is not null)
                        break;
                }
            }

            if (sawError)
                return new WorkshopProfileResult(WorkshopProfileStatus.NotFound);

            if (!string.Equals(rootName, "profile", StringComparison.OrdinalIgnoreCase))
                return new WorkshopProfileResult(WorkshopProfileStatus.Transient);

            if (!ulong.TryParse(idText, NumberStyles.None, CultureInfo.InvariantCulture, out ulong parsedId)
                || !WorkshopCreatorInputParser.IsValidSteamId64(parsedId))
            {
                return new WorkshopProfileResult(WorkshopProfileStatus.NotFound);
            }
            if (expectedId64 != 0 && parsedId != expectedId64)
                return new WorkshopProfileResult(WorkshopProfileStatus.Transient);

            if (persona is { Length: > 200 }) persona = persona[..200];

            bool isPrivate = !string.IsNullOrEmpty(privacy)
                && !string.Equals(privacy, "public", StringComparison.OrdinalIgnoreCase);

            return new WorkshopProfileResult(
                Status: isPrivate ? WorkshopProfileStatus.Private : WorkshopProfileStatus.Ok,
                SteamId64: parsedId,
                Persona: string.IsNullOrWhiteSpace(persona) ? null : persona,
                PrivacyState: privacy);
        }
        catch (XmlException)
        {
            return new WorkshopProfileResult(WorkshopProfileStatus.Transient);
        }
    }

    private static async Task<string?> ReadBoundedUtf8Async(HttpContent content, int maxBytes, CancellationToken ct)
    {
        await using var stream = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var ms = new MemoryStream(Math.Min(maxBytes, 8192));
        byte[] buffer = new byte[4096];
        int total = 0;
        while (total < maxBytes)
        {
            int toRead = Math.Min(buffer.Length, maxBytes - total);
            int read = await stream.ReadAsync(buffer.AsMemory(0, toRead), ct).ConfigureAwait(false);
            if (read <= 0) break;
            ms.Write(buffer, 0, read);
            total += read;
        }
        return total == 0 ? null : Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
    }
}
