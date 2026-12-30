using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using WallArchivist.Classification;

namespace WallArchivist.Services;

internal static partial class WorkshopSubscriptions
{
    internal readonly record struct WorkshopVoteHydration(uint VotesUp, uint VotesDown, float Score);

    private static string? _lastKnownExecutable;

    internal static bool PreferHttpDiscovery { get; set; } = true;
    internal static Func<string, WorkshopSearchSort, string?, WallpaperRatingFilter, uint, CancellationToken, WorkshopSearchPage>? NativeSearchTestOverride { get; set; }
    internal static Func<WorkshopSearchQuery, CancellationToken, WorkshopBrowsePage>? NativeBrowseTestOverride { get; set; }
    internal static Func<ulong, bool, bool, bool, CancellationToken, WorkshopBrowseItem?>? NativeItemDetailTestOverride { get; set; }
    internal static Func<IReadOnlyList<string>, int, WorkshopSearchSort, string?, WallpaperRatingFilter, IProgress<string>?, CancellationToken, IReadOnlyDictionary<string, IReadOnlyList<WorkshopRemoteItem>>>? NativeBatchSearchTestOverride { get; set; }
    internal static Func<IReadOnlyList<ulong>, CancellationToken, IReadOnlyDictionary<ulong, WorkshopVoteHydration>>? NativeVoteHydrationTestOverride { get; set; }

    internal static bool CanAttemptNativeVoteHydration =>
        NativeVoteHydrationTestOverride is not null
        || !string.IsNullOrWhiteSpace(Volatile.Read(ref _lastKnownExecutable));

    private static void RememberKnownExecutable(string? executable)
    {
        if (!string.IsNullOrWhiteSpace(executable) && Path.IsPathFullyQualified(executable))
            Volatile.Write(ref _lastKnownExecutable, executable.Trim());
    }

    internal static void ResetKnownExecutableForTesting() =>
        Volatile.Write(ref _lastKnownExecutable, null);

    private static bool CanUseNativeSteamFallback(string? executable) =>
        (!string.IsNullOrWhiteSpace(executable) && Path.IsPathFullyQualified(executable))
        || NativeSearchTestOverride is not null
        || NativeBrowseTestOverride is not null
        || NativeItemDetailTestOverride is not null
        || NativeBatchSearchTestOverride is not null;

    public static async Task<WorkshopDetailsLookupResult> QueryItemsByIdsAsync(
        string? executable,
        IReadOnlyList<ulong> ids,
        bool expandCollections,
        IProgress<string>? progress,
        CancellationToken cancellation)
    {
        RememberKnownExecutable(executable);
        if (PreferHttpDiscovery)
        {
            try
            {
                return await QueryItemsByIdsHttpAsync(ids, expandCollections, progress, cancellation).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { throw; }
            catch (Exception ex) when (CanUseNativeSteamFallback(executable) && ex is HttpRequestException or JsonException or OperationCanceledException or IOException)
            {
                Debug.WriteLine($"HTTP QueryItemsByIds fallback to persistent Steamworks: {ex.GetType().Name}");
            }
        }

        return await Task.Run(() =>
        {
            lock (Gate)
            {
                cancellation.ThrowIfCancellationRequested();
                var steam = AcquireClientLocked(executable);
                return steam.QueryItemsByIds(ids, expandCollections, progress, cancellation);
            }
        }, cancellation).ConfigureAwait(false);
    }

    public static Task<WorkshopSubscribeResult> SubscribeAsync(
        string? executable,
        IReadOnlyList<ulong> ids,
        bool expandCollections,
        bool triggerDownload,
        IProgress<int>? progress,
        CancellationToken cancellation) =>
        Task.Run(() =>
        {
            lock (Gate)
            {
                var steam = AcquireClientLocked(executable);
                return steam.Subscribe(ids, expandCollections, triggerDownload, progress, cancellation);
            }
        });

    public static async Task<WorkshopBrowsePage> BrowseWorkshopAsync(
        string? executable,
        WorkshopSearchQuery query,
        CancellationToken cancellation,
        HttpMessageHandler? httpHandlerOverride = null,
        Func<WorkshopSearchQuery, CancellationToken, WorkshopBrowsePage>? nativeBrowseOverride = null)
    {
        ArgumentNullException.ThrowIfNull(query);
        RememberKnownExecutable(executable);

        // Optional user-supplied Web API Key path (QueryFiles/v1 with cursor deep pagination).
        if (query.ApiKeyOptions is { IsEnabled: true }
            && query.Mode is WorkshopBrowseMode.Items or WorkshopBrowseMode.Collections)
        {
            return await WorkshopWebApiClient.QueryFilesAsync(
                query,
                async (uri, ct) =>
                {
                    var effectiveHandler = httpHandlerOverride ?? HttpTestHandlerOverride;
                    if (effectiveHandler is not null && HttpClientFactoryOverrideForTesting is null)
                    {
                        using var testClient = new HttpClient(effectiveHandler, disposeHandler: false)
                        {
                            Timeout = TimeSpan.FromSeconds(8)
                        };
                        return await testClient.GetAsync(uri, ct).ConfigureAwait(false);
                    }
                    return await SendWithFallbackAsync(client => client.GetAsync(uri, ct), ct, uri, httpHandlerOverride)
                        .ConfigureAwait(false);
                },
                cancellation).ConfigureAwait(false);
        }

        var resolvedNativeOverride = nativeBrowseOverride ?? NativeBrowseTestOverride;
        bool canFallback = resolvedNativeOverride is not null || CanUseNativeSteamFallback(executable);
        bool fellBackFromHttp = false;
        string? fallbackReasonNotice = null;
        WorkshopDiagnostic? httpFailureCause = null;

        if (PreferHttpDiscovery && !canFallback && IsHttpRateLimited)
        {
            long remainingMs = Math.Max(0L, Volatile.Read(ref _httpBrowseRateLimitedUntilTickMs) - CurrentTickMs());
            throw new WorkshopHttpRateLimitException(remainingMs > 0 ? TimeSpan.FromMilliseconds(remainingMs) : TimeSpan.Zero);
        }

        if (PreferHttpDiscovery && (!canFallback || !IsHttpBrowseCircuitOpen))
        {
            try
            {
                return await BrowseWorkshopHttpAsync(query, cancellation, httpHandlerOverride).ConfigureAwait(false);
            }
            catch (WorkshopHttpRateLimitException ex) when (canFallback)
            {
                fellBackFromHttp = true;
                httpFailureCause = WorkshopDiagnostics.Classify(ex);
                fallbackReasonNotice = ex.Message;
                Debug.WriteLine("HTTP BrowseWorkshop rate-limited -> native ISteamUGC fallback.");
            }
            catch (WorkshopHttpChallengeException ex) when (canFallback)
            {
                fellBackFromHttp = true;
                httpFailureCause = WorkshopDiagnostics.Classify(ex);
                fallbackReasonNotice = ex.Message;
                Debug.WriteLine("HTTP BrowseWorkshop challenge detected -> native ISteamUGC fallback.");
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { throw; }
            catch (Exception ex) when (canFallback && ex is HttpRequestException or JsonException or WorkshopHttpParseException or OperationCanceledException or IOException)
            {
                RecordHttpBrowseFailure(tripImmediately: true);
                fellBackFromHttp = true;
                httpFailureCause = WorkshopDiagnostics.Classify(ex);
                fallbackReasonNotice = $"HTTP SSR failed ({httpFailureCause.Code}); fell back to native ISteamUGC.";
                Debug.WriteLine($"HTTP BrowseWorkshop tripped circuit -> native ISteamUGC fallback: {httpFailureCause.Code}");
            }
        }
        else if (PreferHttpDiscovery && canFallback && IsHttpBrowseCircuitOpen)
        {
            fellBackFromHttp = true;
            fallbackReasonNotice = "HTTP SSR circuit is open; served by native ISteamUGC.";
        }

        WorkshopBrowsePage nativePage;
        try
        {
            if (resolvedNativeOverride is not null)
            {
                nativePage = resolvedNativeOverride(query, cancellation);
            }
            else
            {
                nativePage = await Task.Run(() =>
                {
                    lock (Gate)
                    {
                        cancellation.ThrowIfCancellationRequested();
                        var steam = AcquireClientLocked(executable);
                        return steam.BrowseWorkshopExtended(query, cancellation);
                    }
                }, cancellation).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { throw; }
        catch (Exception nativeEx) when (fellBackFromHttp && httpFailureCause is not null && nativeEx is not OutOfMemoryException)
        {
            var nativeDiag = WorkshopDiagnostics.Classify(nativeEx);
            if (nativeDiag.Code == WorkshopErrorCodes.SteamNotRunning)
                throw new WorkshopDiagnosticException(WorkshopDiagnostics.SteamNotRunning(httpFailureCause), nativeEx);
            if (nativeDiag.Code == WorkshopErrorCodes.SteamInitFailed)
                throw new WorkshopDiagnosticException(WorkshopDiagnostics.SteamInitFailed(nativeDiag.TechnicalDetail, httpFailureCause), nativeEx);
            throw new WorkshopDiagnosticException(nativeDiag with { SecondaryCode = httpFailureCause.Code }, nativeEx);
        }

        if (fellBackFromHttp)
        {
            var mergedReasons = nativePage.DowngradeReasons | WorkshopDowngradeReason.HttpCircuitFallbackToNative;
            string mergedNotice = string.IsNullOrWhiteSpace(nativePage.DowngradeNotice)
                ? (fallbackReasonNotice ?? "HTTP SSR circuit opened; fell back to native ISteamUGC.")
                : $"{nativePage.DowngradeNotice} {fallbackReasonNotice}";
            nativePage = nativePage with
            {
                BackendSource = WorkshopSearchBackend.NativeSteamUgc,
                PageSize = nativePage.PageSize > 0 ? nativePage.PageSize : WorkshopPagination.NativeSteamPageSize,
                DowngradeReasons = mergedReasons,
                DowngradeNotice = mergedNotice
            };
        }
        else if (nativePage.BackendSource == WorkshopSearchBackend.Unknown)
        {
            nativePage = nativePage with
            {
                BackendSource = WorkshopSearchBackend.NativeSteamUgc,
                PageSize = nativePage.PageSize > 0 ? nativePage.PageSize : WorkshopPagination.NativeSteamPageSize
            };
        }

        return nativePage;
    }

    public static async Task<WorkshopBrowseItem?> GetItemDetailAsync(
        string? executable,
        ulong workshopId,
        bool includeAdditionalPreviews,
        bool includeLongDescription,
        bool includeChildren,
        CancellationToken cancellation,
        HttpMessageHandler? httpHandlerOverride = null,
        Func<ulong, bool, bool, bool, CancellationToken, WorkshopBrowseItem?>? nativeDetailOverride = null)
    {
        if (workshopId == 0) return null;
        RememberKnownExecutable(executable);

        var resolvedNativeOverride = nativeDetailOverride ?? NativeItemDetailTestOverride;
        bool wantsNativeEnhancement = includeAdditionalPreviews || includeLongDescription;
        if (wantsNativeEnhancement && resolvedNativeOverride is not null)
        {
            var overrideItem = resolvedNativeOverride(workshopId, includeAdditionalPreviews, includeLongDescription, includeChildren, cancellation);
            if (overrideItem is not null)
                return overrideItem;
        }

        WorkshopBrowseItem? httpItem = null;
        if (PreferHttpDiscovery)
        {
            try
            {
                var parentLookup = await QueryItemsByIdsHttpAsync(
                    [workshopId], expandCollections: false, progress: null, cancellation, browseHints: null, httpHandlerOverride).ConfigureAwait(false);
                var parent = parentLookup.Items.FirstOrDefault(i => i.Id == workshopId);
                if (parent is not null)
                {
                    ulong[] childIds = [];
                    bool isCollection = false;
                    if (includeChildren && parent.FileSizeBytes == 0)
                    {
                        var expanded = await QueryItemsByIdsHttpAsync(
                            [workshopId], expandCollections: true, progress: null, cancellation, browseHints: null, httpHandlerOverride).ConfigureAwait(false);
                        childIds = expanded.Items
                            .Select(static i => i.Id)
                            .Where(id => id != 0 && id != workshopId)
                            .Distinct()
                            .ToArray();
                        isCollection = childIds.Length > 0;
                    }

                    httpItem = WorkshopBrowseItem.FromRemoteItem(
                        parent,
                        childIds: childIds.Length > 0 ? childIds : null,
                        isCollection: isCollection,
                        numChildren: isCollection ? (uint)childIds.Length : null);
                }
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { throw; }
            catch (Exception ex) when (ex is HttpRequestException or JsonException or WorkshopHttpParseException or OperationCanceledException or IOException)
            {
                Debug.WriteLine($"HTTP GetItemDetail skipped: {ex.GetType().Name}");
            }
        }

        // Enrich with native ISteamUGC when previews / long description / fallback detail is needed and Steam is running.
        bool canTryNative = !string.IsNullOrWhiteSpace(executable)
            && Path.IsPathFullyQualified(executable)
            && File.Exists(executable)
            && IsSteamClientRunning();

        if (canTryNative && (httpItem is null || wantsNativeEnhancement))
        {
            try
            {
                var nativeItem = await Task.Run(() =>
                {
                    lock (Gate)
                    {
                        cancellation.ThrowIfCancellationRequested();
                        var steam = AcquireClientLocked(executable);
                        return steam.GetItemDetailNative(workshopId, includeAdditionalPreviews, includeLongDescription, includeChildren, cancellation);
                    }
                }, cancellation).ConfigureAwait(false);

                if (nativeItem is not null)
                {
                    if (httpItem is null)
                        return nativeItem;

                    return httpItem with
                    {
                        CreatorNameOverride = httpItem.CreatorName ?? nativeItem.CreatorName,
                        AdditionalPreviews = nativeItem.AdditionalPreviews ?? httpItem.AdditionalPreviews,
                        LongDescription = nativeItem.LongDescription ?? httpItem.LongDescription,
                        ChildIds = nativeItem.ChildIds ?? httpItem.ChildIds,
                        IsCollection = httpItem.IsCollection || nativeItem.IsCollection,
                        NumChildren = httpItem.NumChildren ?? nativeItem.NumChildren
                    };
                }
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { throw; }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Debug.WriteLine($"Native GetItemDetail skipped gracefully: {ex.GetType().Name}");
            }
        }

        return httpItem;
    }

    public static async Task<WorkshopSearchPage> SearchWorkshopAsync(
        string? executable,
        string searchText,
        WorkshopSearchSort sort,
        string? requiredTypeTag,
        WallpaperRatingFilter ratingFilter,
        uint page,
        CancellationToken cancellation)
    {
        RememberKnownExecutable(executable);
        bool canFallback = CanUseNativeSteamFallback(executable);
        if (PreferHttpDiscovery && (!canFallback || !IsHttpBrowseCircuitOpen))
        {
            try
            {
                return await SearchWorkshopHttpAsync(searchText, sort, requiredTypeTag, ratingFilter, page, cancellation).ConfigureAwait(false);
            }
            catch (WorkshopHttpRateLimitException) when (canFallback)
            {
                Debug.WriteLine("HTTP SearchWorkshop rate-limited -> persistent Steamworks fallback.");
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { throw; }
            catch (Exception ex) when (canFallback && ex is HttpRequestException or JsonException or WorkshopHttpParseException or OperationCanceledException or IOException)
            {
                RecordHttpBrowseFailure(tripImmediately: true);
                Debug.WriteLine($"HTTP SearchWorkshop tripped circuit -> persistent Steamworks fallback: {ex.GetType().Name}");
            }
        }

        if (NativeSearchTestOverride is { } testSearch)
            return testSearch(searchText, sort, requiredTypeTag, ratingFilter, page, cancellation);

        return await Task.Run(() =>
        {
            lock (Gate)
            {
                cancellation.ThrowIfCancellationRequested();
                var steam = AcquireClientLocked(executable);
                return steam.SearchWorkshop(searchText, sort, requiredTypeTag, ratingFilter, page, cancellation);
            }
        }, cancellation).ConfigureAwait(false);
    }

    public static async Task<IReadOnlyDictionary<string, IReadOnlyList<WorkshopRemoteItem>>> BatchSearchGroupedAsync(
        string? executable,
        IReadOnlyList<string> queries,
        int maxPerQuery,
        WorkshopSearchSort sort,
        string? requiredTypeTag,
        WallpaperRatingFilter ratingFilter,
        IProgress<string>? progress,
        CancellationToken cancellation)
    {
        RememberKnownExecutable(executable);
        bool canFallback = CanUseNativeSteamFallback(executable);
        if (PreferHttpDiscovery && (!canFallback || !IsHttpBrowseCircuitOpen))
        {
            try
            {
                return await BatchSearchGroupedHttpAsync(
                    queries, maxPerQuery, sort, requiredTypeTag, ratingFilter, progress, cancellation, abortOnCircuitTrip: canFallback).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { throw; }
            catch (Exception ex) when (canFallback && ex is HttpRequestException or JsonException or WorkshopHttpParseException or OperationCanceledException or IOException)
            {
                RecordHttpBrowseFailure(tripImmediately: true);
                Debug.WriteLine($"HTTP BatchSearchGrouped tripped circuit -> persistent Steamworks BatchSearchParallel fallback: {ex.GetType().Name}");
            }
        }

        if (NativeBatchSearchTestOverride is { } testBatch)
            return testBatch(queries, maxPerQuery, sort, requiredTypeTag, ratingFilter, progress, cancellation);

        return await Task.Run<IReadOnlyDictionary<string, IReadOnlyList<WorkshopRemoteItem>>>(() =>
        {
            lock (Gate)
            {
                cancellation.ThrowIfCancellationRequested();
                var steam = AcquireClientLocked(executable);
                return steam.BatchSearchParallel(queries, maxPerQuery, sort, requiredTypeTag, ratingFilter, progress, cancellation, maxInFlight: 8);
            }
        }, cancellation).ConfigureAwait(false);
    }

    public static async Task<IReadOnlyList<WorkshopRemoteItem>> BatchSearchByNamesAsync(
        string? executable,
        IReadOnlyList<string> queries,
        int candidatesPerQuery,
        WorkshopSearchSort sort,
        string? requiredTypeTag,
        WallpaperRatingFilter ratingFilter,
        IProgress<string>? progress,
        CancellationToken cancellation)
    {
        int limit = Math.Clamp(candidatesPerQuery, 1, 10);
        var grouped = await BatchSearchGroupedAsync(
            executable, queries, limit, sort, requiredTypeTag, ratingFilter, progress, cancellation).ConfigureAwait(false);

        var results = new List<WorkshopRemoteItem>();
        var seen = new HashSet<ulong>();
        foreach (string rawTerm in queries)
        {
            string term = (rawTerm ?? "").Trim();
            if (term.Length == 0 || !grouped.TryGetValue(term, out var list)) continue;
            int added = 0;
            foreach (var item in list)
            {
                if (!seen.Add(item.Id)) continue;
                results.Add(item with { SourceHint = term });
                if (++added >= limit) break;
            }
        }
        return results;
    }

    public static Task<IReadOnlyDictionary<ulong, WorkshopDownloadStatus>> GetDownloadStatusesAsync(
        string? executable,
        IReadOnlyList<ulong> ids,
        CancellationToken cancellation) =>
        Task.Run<IReadOnlyDictionary<ulong, WorkshopDownloadStatus>>(() =>
        {
            lock (Gate)
            {
                cancellation.ThrowIfCancellationRequested();
                var steam = AcquireClientLocked(executable);
                return steam.GetDownloadStatuses(ids);
            }
        }, cancellation);

    internal static Task<WorkshopBrowsePage> BrowseWorkshopWebOnlyAsync(
        WorkshopSearchQuery query,
        CancellationToken cancellation,
        HttpMessageHandler? httpHandlerOverride = null)
    {
        if (IsHttpRateLimited)
        {
            long remainingMs = Math.Max(0L, Volatile.Read(ref _httpBrowseRateLimitedUntilTickMs) - CurrentTickMs());
            throw new WorkshopHttpRateLimitException(remainingMs > 0 ? TimeSpan.FromMilliseconds(remainingMs) : TimeSpan.Zero);
        }
        ResetHttpBrowseCircuitForRetry();
        return BrowseWorkshopHttpAsync(query, cancellation, httpHandlerOverride);
    }

    internal static bool IsSteamClientRunning()
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam\ActiveProcess");
            if (key is null) return false;
            return key.GetValue("pid") is int pid && pid > 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Best-effort single-batch hydration of honest VotesUp/VotesDown/Score via the persistent
    /// SteamWorkshopClient for shortlisted Valve SSR items (capped at 50 IDs = 1 RPC, 3s timeout).
    /// Skips gracefully in 0ms when Steam is not running or Wallpaper Engine path is unavailable.
    /// </summary>
    internal static async Task<IReadOnlyDictionary<ulong, WorkshopVoteHydration>> TryHydrateVoteCountsNativeAsync(
        string? executable,
        IReadOnlyList<ulong> rawIds,
        CancellationToken cancellation)
    {
        const int maxNativeDetailsBatch = 50;
        var distinct = rawIds.Where(id => id != 0).Distinct().Take(maxNativeDetailsBatch).ToArray();
        if (distinct.Length == 0)
            return new Dictionary<ulong, WorkshopVoteHydration>();

        if (NativeVoteHydrationTestOverride is { } testOverride)
            return testOverride(distinct, cancellation);

        string? resolvedExe = !string.IsNullOrWhiteSpace(executable)
            ? executable.Trim()
            : Volatile.Read(ref _lastKnownExecutable);
        if (string.IsNullOrWhiteSpace(resolvedExe)
            || !Path.IsPathFullyQualified(resolvedExe)
            || !File.Exists(resolvedExe)
            || !IsSteamClientRunning())
        {
            return new Dictionary<ulong, WorkshopVoteHydration>();
        }

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(3));
            var token = timeoutCts.Token;

            return await Task.Run<IReadOnlyDictionary<ulong, WorkshopVoteHydration>>(() =>
            {
                var map = new Dictionary<ulong, WorkshopVoteHydration>(distinct.Length);
                lock (Gate)
                {
                    token.ThrowIfCancellationRequested();
                    var steam = AcquireClientLocked(resolvedExe);
                    var lookup = steam.QueryItemsByIds(distinct, expandCollections: false, progress: null, token);
                    foreach (var it in lookup.Items)
                    {
                        if (it.HasVoteCounts == true)
                            map[it.Id] = new WorkshopVoteHydration(it.VotesUp, it.VotesDown, it.Score);
                    }
                }
                return map;
            }, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Debug.WriteLine($"Native vote-count hydration skipped gracefully: {ex.GetType().Name}");
            return new Dictionary<ulong, WorkshopVoteHydration>();
        }
    }
}
