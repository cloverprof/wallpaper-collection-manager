using System.Net.Http;
using WallArchivist.Classification;
using WallArchivist.Services;

namespace WallArchivist.ClassificationChecks;

internal sealed class DelegateHttpHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder) : HttpMessageHandler
{
    public DelegateHttpHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> responder)
        : this((req, _) => responder(req)) { }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
        responder(request, cancellationToken);
}

internal class StubBilibiliApiClient : IBilibiliApiClient
{
    public virtual bool HasSavedSession => false;
    public virtual bool IsLoggedIn => false;
    public virtual Task<BilibiliQrGenerateResult> GenerateQrCodeAsync(CancellationToken ct) =>
        throw new InvalidOperationException();
    public virtual Task<BilibiliQrPollResult> PollQrCodeAsync(string qrcodeKey, CancellationToken ct) =>
        throw new InvalidOperationException();
    public virtual Task<BilibiliAccountInfo> GetAccountInfoAsync(CancellationToken ct) =>
        throw new InvalidOperationException();
    public virtual Task<IReadOnlyList<BilibiliFavoriteFolder>> GetFavoriteFoldersAsync(long mid, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<BilibiliFavoriteFolder>>([]);
    public virtual Task<IReadOnlyList<BilibiliVideoItem>> GetWatchLaterAsync(CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<BilibiliVideoItem>>([]);
    public virtual Task<BilibiliFavoritePage> GetFavoriteFolderItemsAsync(long mediaId, int page, int pageSize, CancellationToken ct) =>
        Task.FromResult(new BilibiliFavoritePage([], false, 0));
    public virtual Task<BilibiliVideoDetail?> GetVideoDetailAsync(string bvid, CancellationToken ct) =>
        Task.FromResult<BilibiliVideoDetail?>(null);
    public virtual Task<string?> GetPinnedCommentTextAsync(long aid, CancellationToken ct) =>
        Task.FromResult<string?>(null);
    public virtual Task<byte[]?> DownloadCoverBytesAsync(string coverUrl, CancellationToken ct) =>
        Task.FromResult<byte[]?>(null);
    public virtual Task<BilibiliCleanupResult> RemoveFromWatchLaterAsync(long aid, CancellationToken ct) =>
        Task.FromResult(new BilibiliCleanupResult(true, 0, "ok"));
    public virtual Task<BilibiliCleanupResult> RemoveFromFavoriteFolderAsync(long aid, long mediaId, CancellationToken ct) =>
        Task.FromResult(new BilibiliCleanupResult(true, 0, "ok"));
    public virtual void Logout() { }
}

internal class SignedInBilibiliClient : StubBilibiliApiClient
{
    public override bool HasSavedSession => true;
    public override bool IsLoggedIn => true;
    public override Task<BilibiliQrGenerateResult> GenerateQrCodeAsync(CancellationToken ct) => throw new NotSupportedException();
    public override Task<BilibiliQrPollResult> PollQrCodeAsync(string qrcodeKey, CancellationToken ct) => throw new NotSupportedException();
    public override Task<BilibiliAccountInfo> GetAccountInfoAsync(CancellationToken ct) =>
        Task.FromResult(new BilibiliAccountInfo(1, "Mock", "", true));
}

internal class StubWorkshopSearchGateway(
    IReadOnlyDictionary<string, IReadOnlyList<WorkshopRemoteItem>>? responses = null,
    bool emptySubscription = false) : IWorkshopSearchGateway
{
    protected static Task<WorkshopDetailsLookupResult> Lookup(
        IEnumerable<ulong> ids, IReadOnlyDictionary<ulong, WorkshopRemoteItem> responsesById)
    {
        var found = new List<WorkshopRemoteItem>();
        var missing = new List<ulong>();
        foreach (ulong id in ids)
        {
            if (responsesById.TryGetValue(id, out var item)) found.Add(item);
            else missing.Add(id);
        }
        return Task.FromResult(new WorkshopDetailsLookupResult(found, missing.ToArray(), 0));
    }

    protected Task<IReadOnlyDictionary<string, IReadOnlyList<WorkshopRemoteItem>>> BatchResults(
        IReadOnlyList<string> queries, int maxPerQuery)
    {
        var map = new Dictionary<string, IReadOnlyList<WorkshopRemoteItem>>(StringComparer.OrdinalIgnoreCase);
        foreach (string query in queries)
            map[query] = responses is not null && responses.TryGetValue(query, out var list)
                ? list.Take(maxPerQuery).ToArray() : [];
        return Task.FromResult<IReadOnlyDictionary<string, IReadOnlyList<WorkshopRemoteItem>>>(map);
    }

    public virtual Task<WorkshopSearchPage> SearchAsync(
        string query,
        WorkshopSearchSort sort,
        string? requiredTypeTag,
        WallpaperRatingFilter ratingFilter,
        uint page,
        CancellationToken ct)
    {
        var items = responses is not null && responses.TryGetValue(query, out var list) ? list : [];
        return Task.FromResult(new WorkshopSearchPage(items, (uint)items.Count, page));
    }

    public virtual Task<WorkshopDetailsLookupResult> QueryByIdsAsync(
        IReadOnlyList<ulong> ids,
        bool expandCollections,
        IProgress<string>? progress,
        CancellationToken ct) =>
        Task.FromResult(new WorkshopDetailsLookupResult([], ids.ToArray(), 0));

    public virtual Task<byte[]?> DownloadPreviewBytesAsync(string previewUrl, CancellationToken ct) =>
        Task.FromResult<byte[]?>(null);

    public virtual Task<DecodedImageBuffer?> DecodeImageBytesAsync(byte[] encodedBytes, CancellationToken ct) =>
        Task.FromResult<DecodedImageBuffer?>(null);

    public virtual Task<WorkshopSubscribeResult> SubscribeAsync(
        IReadOnlyList<ulong> ids,
        bool expandCollections,
        bool triggerDownload,
        IProgress<int>? progress,
        CancellationToken ct) =>
        emptySubscription
            ? Task.FromResult(new WorkshopSubscribeResult(new HashSet<ulong>(), new HashSet<ulong>(), new HashSet<ulong>(), new HashSet<ulong>(), new HashSet<ulong>()))
            : throw new InvalidOperationException();

    public virtual bool IsLocallyInstalled(ulong workshopId) => false;
    public virtual string? GetCachedAuthorName(ulong ownerSteamId) => null;
}

// Fail all remote operations with the supplied diagnostic while keeping local lookups inert.
internal sealed class StubWorkshopBrowserGateway(Exception error) : StubWorkshopSearchGateway, IWorkshopBrowserGateway
{
    public WorkshopGatewayCapabilities Capabilities => new();
    public Task<IReadOnlyDictionary<string, IReadOnlyList<WorkshopRemoteItem>>> BatchSearchGroupedAsync(
        IReadOnlyList<string> queries, int maxPerQuery, WorkshopSearchSort sort, string? requiredTypeTag, WallpaperRatingFilter ratingFilter,
        IProgress<string>? progress, CancellationToken ct) =>
        Task.FromException<IReadOnlyDictionary<string, IReadOnlyList<WorkshopRemoteItem>>>(error);
    public Task<WorkshopBrowsePage> BrowseAsync(WorkshopSearchQuery query, CancellationToken ct) =>
        Task.FromException<WorkshopBrowsePage>(error);
    public Task<WorkshopBrowsePage> BrowseCollectionsAsync(WorkshopSearchQuery query, CancellationToken ct) =>
        Task.FromException<WorkshopBrowsePage>(error);
    public Task<WorkshopBrowsePage> GetAuthorPublishedAsync(
        ulong authorSteamId, WorkshopSearchQuery query, CancellationToken ct) =>
        Task.FromException<WorkshopBrowsePage>(error);
    public Task<WorkshopBrowsePage> GetCollectionChildrenAsync(
        ulong collectionId, uint page, WallpaperRatingFilter ratingFilter, CancellationToken ct) =>
        Task.FromException<WorkshopBrowsePage>(error);
    public Task<IReadOnlyDictionary<ulong, WorkshopDownloadStatus>> GetDownloadStatusesAsync(
        IReadOnlyList<ulong> ids, CancellationToken ct) =>
        Task.FromException<IReadOnlyDictionary<ulong, WorkshopDownloadStatus>>(error);
    public Task<WorkshopBrowseItem?> GetItemDetailAsync(
        ulong workshopId, bool includeAdditionalPreviews, bool includeLongDescription, bool includeChildren, CancellationToken ct) =>
        Task.FromException<WorkshopBrowseItem?>(error);
    public override Task<WorkshopDetailsLookupResult> QueryByIdsAsync(
        IReadOnlyList<ulong> ids, bool expandCollections, IProgress<string>? progress, CancellationToken ct) =>
        Task.FromException<WorkshopDetailsLookupResult>(error);
    public override Task<WorkshopSearchPage> SearchAsync(
        string query, WorkshopSearchSort sort, string? requiredTypeTag, WallpaperRatingFilter ratingFilter, uint page, CancellationToken ct) =>
        Task.FromException<WorkshopSearchPage>(error);
    public override Task<WorkshopSubscribeResult> SubscribeAsync(
        IReadOnlyList<ulong> ids, bool expandCollections, bool triggerDownload, IProgress<int>? progress, CancellationToken ct) =>
        Task.FromException<WorkshopSubscribeResult>(error);
    public Task<WorkshopSubscribeResult> SubscribeChunkedAsync(
        IReadOnlyList<ulong> ids, bool expandCollections, bool triggerDownload,
        int chunkSize, IProgress<int>? progress, CancellationToken ct) =>
        Task.FromException<WorkshopSubscribeResult>(error);
    public Task<WorkshopUnsubscribeResult> UnsubscribeAsync(
        IReadOnlyList<ulong> ids, IProgress<int>? progress, CancellationToken ct) =>
        Task.FromException<WorkshopUnsubscribeResult>(error);
}
