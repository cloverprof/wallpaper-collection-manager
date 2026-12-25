using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using Microsoft.UI.Windowing;
using WallArchivist.Services;
using WallArchivist.ViewModels;

namespace WallArchivist.Views;

public sealed partial class MainPage
{
    private BilibiliHarvestWindow? _bilibiliHarvestWindow;
    private bool _autoMinimizedMainForBilibili;

    internal void ShutdownBilibiliHarvestWindow()
    {
        _autoMinimizedMainForBilibili = false;
        if (_bilibiliHarvestWindow is { } win)
        {
            _bilibiliHarvestWindow = null;
            try { win.Close(); }
            catch (Exception ex) when (ex is COMException or InvalidOperationException) { }
        }
    }

    private void MinimizeMainWindowForBilibili()
    {
        if (App.Current.MainWindow.AppWindow.Presenter is OverlappedPresenter mainPresenter
            && mainPresenter.State != OverlappedPresenterState.Minimized)
        {
            mainPresenter.Minimize();
            _autoMinimizedMainForBilibili = true;
        }
    }

    private void RestoreMainWindowAfterBilibili()
    {
        if (!_autoMinimizedMainForBilibili) return;
        _autoMinimizedMainForBilibili = false;
        if (App.Current.MainWindow.AppWindow.Presenter is OverlappedPresenter mainPresenter
            && mainPresenter.State == OverlappedPresenterState.Minimized)
        {
            mainPresenter.Restore();
            App.Current.MainWindow.Activate();
        }
    }

    private void BilibiliHarvestButton_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel.IsLoading) return;

        if (_bilibiliHarvestWindow is { } existing)
        {
            if (existing.AppWindow.Presenter is OverlappedPresenter ep
                && ep.State == OverlappedPresenterState.Minimized)
            {
                ep.Restore();
            }
            existing.Activate();
            MinimizeMainWindowForBilibili();
            return;
        }

        var wallpaperService = App.Current.Services.GetService(typeof(IWallpaperService)) as IWallpaperService;
        string? engineExecutable = wallpaperService?.GetWallpaperEnginePath();

        var gateway = new BilibiliWorkshopGateway(engineExecutable, ViewModel);
        var options = new BilibiliHarvestWindowOptions
        {
            Gateway = gateway,
            GetRules = () => ViewModel.CurrentClassificationRules,
            CoverOcrAsync = ScreenshotOcrService.RecognizeTextFromImageAsync,
            DownloadPreviewBytesAsync = BilibiliWorkshopGateway.DownloadPreviewBytesStaticAsync,
            IsOwnedLocally = id => ViewModel.FindInstalledWallpaperByWorkshopId(id) is not null,
            OnSubscribedRefreshAsync = async ct =>
            {
                if (ViewModel.IsLoading) return;
                try
                {
                    await ViewModel.CheckNewSubscriptionsAsync();
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"Post-Bilibili-harvest refresh skipped: {ex.Message}");
                }
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (!IsLoaded) return;
                    UpdateUI();
                    ShowToastNotification(
                        UiText.Get("B 站收藏导入完成"),
                        UiText.Get("已触发 Steam 下载并刷新壁纸库。"));
                });
            },
            ShowToast = (title, body) => DispatcherQueue.TryEnqueue(() =>
            {
                if (!IsLoaded) return;
                ShowToastNotification(title, body);
            })
        };

        var win = new BilibiliHarvestWindow(options);
        win.Closed += (_, _) =>
        {
            if (ReferenceEquals(_bilibiliHarvestWindow, win))
                _bilibiliHarvestWindow = null;
            RestoreMainWindowAfterBilibili();
        };
        _bilibiliHarvestWindow = win;
        win.Activate();
        MinimizeMainWindowForBilibili();
    }

    private sealed class BilibiliWorkshopGateway(
        string? engineExecutable,
        MainViewModel viewModel) : IWorkshopSearchGateway
    {
        private static readonly Lazy<HttpClient> SystemPreviewClient = new(() => CreatePreviewClient(useProxy: true));
        private static readonly Lazy<HttpClient> DirectPreviewClient = new(() => CreatePreviewClient(useProxy: false));

        public Task<IReadOnlyDictionary<string, IReadOnlyList<WorkshopRemoteItem>>> BatchSearchGroupedAsync(
            IReadOnlyList<string> queries,
            int maxPerQuery,
            WorkshopSearchSort sort,
            string? requiredTypeTag,
            WallpaperRatingFilter ratingFilter,
            IProgress<string>? progress,
            CancellationToken ct) =>
            WorkshopSubscriptions.BatchSearchGroupedAsync(
                engineExecutable, queries, maxPerQuery, sort, requiredTypeTag, ratingFilter, progress, ct);

        public Task<WorkshopSearchPage> SearchAsync(
            string query,
            WorkshopSearchSort sort,
            string? requiredTypeTag,
            WallpaperRatingFilter ratingFilter,
            uint page,
            CancellationToken ct) =>
            WorkshopSubscriptions.SearchWorkshopAsync(
                engineExecutable, query, sort, requiredTypeTag, ratingFilter, page, ct);

        public Task<WorkshopDetailsLookupResult> QueryByIdsAsync(
            IReadOnlyList<ulong> ids,
            bool expandCollections,
            IProgress<string>? progress,
            CancellationToken ct) =>
            WorkshopSubscriptions.QueryItemsByIdsAsync(
                engineExecutable, ids, expandCollections, progress, ct);

        public Task<byte[]?> DownloadPreviewBytesAsync(string previewUrl, CancellationToken ct) =>
            DownloadPreviewBytesStaticAsync(previewUrl, ct);

        public Task<DecodedImageBuffer?> DecodeImageBytesAsync(byte[] encodedBytes, CancellationToken ct) =>
            ScreenshotOcrService.DecodeImageBytesAsync(encodedBytes, ct);

        public Task<WorkshopSubscribeResult> SubscribeAsync(
            IReadOnlyList<ulong> ids,
            bool expandCollections,
            bool triggerDownload,
            IProgress<int>? progress,
            CancellationToken ct) =>
            WorkshopSubscriptions.SubscribeAsync(
                engineExecutable, ids, expandCollections, triggerDownload, progress, ct);

        public bool IsLocallyInstalled(ulong workshopId) =>
            viewModel.FindInstalledWallpaperByWorkshopId(workshopId) is not null;

        public string? GetCachedAuthorName(ulong ownerSteamId) =>
            viewModel.CachedWorkshopAuthorName(ownerSteamId);

        public static async Task<byte[]?> DownloadPreviewBytesStaticAsync(string url, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(url)) return null;
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)
                || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
                return null;

            const int maxBytes = 4 * 1024 * 1024;
            foreach (var lazyClient in new[] { SystemPreviewClient, DirectPreviewClient })
            {
                try
                {
                    using var resp = await lazyClient.Value.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                    if (!resp.IsSuccessStatusCode) continue;
                    if (resp.Content.Headers.ContentLength is { } len && len > maxBytes) continue;

                    await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                    using var ms = new System.IO.MemoryStream();
                    var buffer = new byte[16 * 1024];
                    int total = 0;
                    while (true)
                    {
                        int read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false);
                        if (read <= 0) break;
                        total += read;
                        if (total > maxBytes)
                        {
                            ms.SetLength(0);
                            break;
                        }
                        ms.Write(buffer, 0, read);
                    }
                    if (ms.Length > 0)
                        return ms.ToArray();
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or System.IO.IOException)
                {
                    System.Diagnostics.Debug.WriteLine($"Workshop preview fetch skipped ({uri.Host}): {ex.GetType().Name}");
                }
            }
            return null;
        }

        private static HttpClient CreatePreviewClient(bool useProxy) => new(new HttpClientHandler
        {
            UseCookies = false,
            UseProxy = useProxy,
            Proxy = useProxy ? HttpClient.DefaultProxy : null,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli
        }) { Timeout = TimeSpan.FromSeconds(10) };
    }
}
