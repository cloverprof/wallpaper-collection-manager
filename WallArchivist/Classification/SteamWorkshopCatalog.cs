using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Xml;
using WallArchivist.Services;

namespace WallArchivist.Classification;

internal sealed record WorkshopItemMetadata(string? AuthorId, string[]? Tags, DateTimeOffset CheckedAt);
internal sealed class WorkshopCache
{
    public Dictionary<string, WorkshopItemMetadata> Items { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, string> Names { get; set; } = new(StringComparer.Ordinal);
}

internal static partial class SteamWorkshopCatalog
{
    private static readonly Uri DetailsUrl = new("https://api.steampowered.com/ISteamRemoteStorage/GetPublishedFileDetails/v1/");
    private static readonly HttpClient SystemClient = CreateClient(useProxy: true);
    private static readonly HttpClient DirectClient = CreateClient(useProxy: false);
    private static readonly ConcurrentDictionary<ulong, string> SessionAuthorNames = new();
    private static readonly SemaphoreSlim SingleAuthorGate = new(2, 2);
    private static long _authorRateLimitedUntilTickMs;

    private static HttpClient CreateClient(bool useProxy) => new(new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        UseCookies = false,
        UseProxy = useProxy,
        Proxy = useProxy ? HttpClient.DefaultProxy : null,
        AutomaticDecompression = DecompressionMethods.All
    }) { Timeout = TimeSpan.FromSeconds(18) };

    public static void RememberAuthorName(ulong ownerSteamId, string? creatorName)
    {
        if (ownerSteamId == 0 || string.IsNullOrWhiteSpace(creatorName)) return;
        string trimmed = creatorName.Trim();
        if (trimmed.Length is > 0 and <= 200 && SessionAuthorNames.Count < 8192)
            SessionAuthorNames[ownerSteamId] = trimmed;
    }

    public static bool TryGetCachedAuthorName(ulong ownerSteamId, out string? creatorName)
    {
        if (ownerSteamId != 0 && SessionAuthorNames.TryGetValue(ownerSteamId, out string? cached) && !string.IsNullOrWhiteSpace(cached))
        {
            creatorName = cached;
            return true;
        }
        creatorName = null;
        return false;
    }

    public static (ulong Id, string Name)[] SnapshotSessionAuthors(int max = 8192)
    {
        if (max <= 0 || SessionAuthorNames.IsEmpty) return [];
        int cap = Math.Min(max, SessionAuthorNames.Count);
        var list = new List<(ulong Id, string Name)>(cap);
        foreach (var kv in SessionAuthorNames)
        {
            if (kv.Key != 0 && !string.IsNullOrWhiteSpace(kv.Value))
                list.Add((kv.Key, kv.Value));
            if (list.Count >= max) break;
        }
        return list.ToArray();
    }

    public static async Task<string?> LookupAuthorNameAsync(ulong ownerSteamId, CancellationToken ct)
    {
        if (ownerSteamId == 0) return null;
        if (TryGetCachedAuthorName(ownerSteamId, out string? cached))
            return cached;
        if (Volatile.Read(ref _authorRateLimitedUntilTickMs) > Environment.TickCount64)
            return null;

        await SingleAuthorGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (TryGetCachedAuthorName(ownerSteamId, out cached))
                return cached;
            if (Volatile.Read(ref _authorRateLimitedUntilTickMs) > Environment.TickCount64)
                return null;

            string author = ownerSteamId.ToString(System.Globalization.CultureInfo.InvariantCulture);
            foreach (var client in new[] { SystemClient, DirectClient })
            {
                try
                {
                    using var response = await client.GetAsync(
                        $"https://steamcommunity.com/profiles/{author}?xml=1", ct).ConfigureAwait(false);
                    if ((int)response.StatusCode == 429)
                    {
                        Interlocked.Exchange(ref _authorRateLimitedUntilTickMs, Environment.TickCount64 + 60_000L);
                        return null;
                    }
                    if (!response.IsSuccessStatusCode) continue;
                    string xml = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                    string? parsed = ParseProfileName(xml, author);
                    if (!string.IsNullOrWhiteSpace(parsed))
                    {
                        RememberAuthorName(ownerSteamId, parsed);
                        return parsed;
                    }
                    return null;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception ex) when (ex is HttpRequestException or XmlException or OperationCanceledException)
                {
                    // Fall through to next transport cleanly
                }
            }
            return null;
        }
        finally
        {
            SingleAuthorGate.Release();
        }
    }

    public static async Task RefreshAsync(IEnumerable<string> workshopIds, WorkshopCache cache,
        Action<WorkshopCache> checkpoint, IProgress<string>? progress, CancellationToken cancellationToken,
        bool direct = false, int maximumProfileLookups = 800)
    {
        var client = direct ? DirectClient : SystemClient;
        var ids = workshopIds.Where(id => ulong.TryParse(id, out _)).Distinct(StringComparer.Ordinal).ToArray();
        var stale = ids.Where(id => !cache.Items.TryGetValue(id, out var entry)
            || entry.CheckedAt < DateTimeOffset.UtcNow.AddDays(entry.AuthorId is null ? -7 : -30)).ToArray();
        int checkedCount = 0;
        foreach (var batch in stale.Chunk(75))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var fields = new List<KeyValuePair<string, string>> { new("itemcount", batch.Length.ToString()) };
            for (int i = 0; i < batch.Length; i++)
                fields.Add(new($"publishedfileids[{i}]", batch[i]));
            using var form = new FormUrlEncodedContent(fields);
            using var response = await client.PostAsync(DetailsUrl, form, cancellationToken).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
            var results = document.RootElement.GetProperty("response").GetProperty("publishedfiledetails");
            var requested = batch.ToHashSet(StringComparer.Ordinal);
            foreach (var result in results.EnumerateArray())
            {
                string? itemId = ReadString(result, "publishedfileid");
                if (itemId is null || !requested.Contains(itemId)) continue;
                bool available = result.TryGetProperty("result", out var state) && state.TryGetInt32(out int code)
                    && code == 1 && result.TryGetProperty("consumer_app_id", out var app)
                    && app.TryGetInt32(out int appId) && appId == 431960;
                if (!available)
                {
                    if (!cache.Items.ContainsKey(itemId))
                        cache.Items[itemId] = new WorkshopItemMetadata(null, null, DateTimeOffset.UtcNow);
                    continue;
                }
                string? author = ReadString(result, "creator");
                string[] tags = result.TryGetProperty("tags", out var tagsValue) && tagsValue.ValueKind == JsonValueKind.Array
                    ? tagsValue.EnumerateArray().Select(tag => ReadString(tag, "tag"))
                        .Where(tag => !string.IsNullOrWhiteSpace(tag)).Cast<string>().ToArray() : [];
                cache.Items[itemId] = new WorkshopItemMetadata(
                    ulong.TryParse(author, out ulong owner) && owner != 0 ? author : null, tags, DateTimeOffset.UtcNow);
            }
            checkpoint(cache);
            checkedCount += batch.Length;
            progress?.Report(UiText.Format($"查询工坊项目 {checkedCount:N0}/{stale.Length:N0}"));
            await Task.Delay(100, cancellationToken).ConfigureAwait(false);
        }

        // Bounded concurrent creator lookups, starting with authors that occur most often in this library.
        var authors = ids.Select(id => cache.Items.GetValueOrDefault(id)?.AuthorId)
            .Where(id => id is not null).Cast<string>()
            .GroupBy(id => id, StringComparer.Ordinal)
            .OrderByDescending(group => group.Count()).ThenBy(group => group.Key, StringComparer.Ordinal)
            .Select(group => group.Key).Where(id => !cache.Names.ContainsKey(id)).Take(maximumProfileLookups).ToArray();
        int profileCount = 0;
        int hitRateLimit = 0;
        object cacheLock = new();
        using var gate = new SemaphoreSlim(6);
        var tasks = authors.Select(async author =>
        {
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (Volatile.Read(ref hitRateLimit) != 0) return;
                cancellationToken.ThrowIfCancellationRequested();
                string? name = null;
                try
                {
                    var fallbackClient = ReferenceEquals(client, SystemClient) ? DirectClient : SystemClient;
                    HttpResponseMessage? response = null;
                    try
                    {
                        response = await client.GetAsync($"https://steamcommunity.com/profiles/{author}?xml=1",
                            cancellationToken).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException && !cancellationToken.IsCancellationRequested)
                    {
                        response = await fallbackClient.GetAsync($"https://steamcommunity.com/profiles/{author}?xml=1",
                            cancellationToken).ConfigureAwait(false);
                    }
                    using (response)
                    {
                        if ((int)response.StatusCode == 429)
                        {
                            Interlocked.Exchange(ref hitRateLimit, 1);
                            return;
                        }
                        if (!response.IsSuccessStatusCode) return;
                        string xml = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                        name = ParseProfileName(xml, author);
                    }
                }
                catch (Exception ex) when ((ex is HttpRequestException or XmlException or OperationCanceledException)
                    && !cancellationToken.IsCancellationRequested)
                {
                    return;
                }
                // Empty value records an unavailable name. The stable author ID still works as a filter.
                int done;
                lock (cacheLock)
                {
                    cache.Names[author] = name ?? "";
                    done = ++profileCount;
                    if (done % 24 == 0) checkpoint(cache);
                }
                progress?.Report(UiText.Format($"读取作者名称 {done:N0}/{authors.Length:N0}"));
            }
            finally { gate.Release(); }
        }).ToArray();
        await Task.WhenAll(tasks).ConfigureAwait(false);
        checkpoint(cache);
    }

    internal static string? ParseProfileName(string xml, string expectedAuthor)
    {
        try
        {
            using var reader = XmlReader.Create(new StringReader(xml), new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                MaxCharactersInDocument = 512_000
            });
            var profile = System.Xml.Linq.XDocument.Load(reader).Root;
            if (profile?.Name.LocalName != "profile" || profile.Element("steamID64")?.Value.Trim() != expectedAuthor)
                return null;
            string? name = profile.Element("steamID")?.Value.Trim();
            return name is { Length: > 0 and <= 200 } ? name : null;
        }
        catch (XmlException) { return null; }
    }

    private static string? ReadString(JsonElement item, string property) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(property, out var value)
            && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
