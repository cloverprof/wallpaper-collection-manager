using WallArchivist.Classification;
using WallArchivist.Services;

namespace WallArchivist.ClassificationChecks;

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

internal class StubWorkshopSearchGateway : IWorkshopSearchGateway
{
    public virtual Task<WorkshopSearchPage> SearchAsync(
        string query,
        WorkshopSearchSort sort,
        string? requiredTypeTag,
        WallpaperRatingFilter ratingFilter,
        uint page,
        CancellationToken ct) =>
        Task.FromResult(new WorkshopSearchPage([], 0, page));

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
        throw new InvalidOperationException();

    public virtual bool IsLocallyInstalled(ulong workshopId) => false;
    public virtual string? GetCachedAuthorName(ulong ownerSteamId) => null;
}
