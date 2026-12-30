using System.IO;
using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using WallArchivist.Classification;
using WallArchivist.Services;
using Windows.Graphics.Imaging;

namespace WallArchivist.Views;

public sealed partial class WorkshopBrowserWindow
{
    private WorkshopAuthorResolver? _authorResolver;
    private CancellationTokenSource? _mediaCts;
    private string? _heroUrl;
    private int _heroGeneration;
    private ulong _detailHeroPinnedCardId;

    private void PinDetailHeroCard(ulong id)
    {
        if (_detailHeroPinnedCardId == id) return;
        UnpinDetailHeroCard();
        if (id != 0)
        {
            _detailHeroPinnedCardId = id;
            PinPreview(id);
        }
    }

    private void UnpinDetailHeroCard()
    {
        if (_detailHeroPinnedCardId == 0) return;
        ulong prev = _detailHeroPinnedCardId;
        _detailHeroPinnedCardId = 0;
        UnpinPreview(prev);
    }

    private bool TryShowCachedGridPreview(WorkshopBrowseItem detail)
    {
        if (IsClosingOrHidden || _detailHeroImage is null || !CanPreview(detail.Item.Rating))
            return false;

        if (_detailHeroItemId == detail.Id && _detailHeroImage.Source is not null)
            return true;

        if (!TryGetCachedCardPreview(detail.Id, out var cached) || cached.IsDisposed || cached.Source is null)
            return false;

        try
        {
            PinDetailHeroCard(detail.Id);
            _detailHeroItemId = detail.Id;
            if (cached.Source is BitmapSource { PixelWidth: > 0, PixelHeight: > 0 } bmpSrc)
            {
                _detailHeroAspect = (double)bmpSrc.PixelHeight / bmpSrc.PixelWidth;
                if (_detailHeroFrame is { ActualWidth: >= 1 } frame)
                    UpdateDetailHeroHeight(frame.ActualWidth);
            }
            _detailHeroImage.Source = cached.Source;
            return true;
        }
        catch (Exception ex) when (IsRoClosedOrWindowDestroyed(ex) || ex is COMException or InvalidOperationException)
        {
            UnpinDetailHeroCard();
            return false;
        }
    }

    private void InitializeAuthorResolver() =>
        _authorResolver = new WorkshopAuthorResolver(_options.Gateway, _windowCts.Token);

    private void StartAuthorResolve(CardHolder holder, WorkshopBrowseItem browseItem, int gen)
    {
        if (IsClosingOrHidden || _authorResolver is null || browseItem.OwnerSteamId == 0 || !holder.Root.IsLoaded) return;
        if (holder.AuthorCts is not null || FriendlyAuthor(browseItem) is not null) return;
        var cts = holder.AuthorCts = CancellationTokenSource.CreateLinkedTokenSource(_windowCts.Token);
        _ = ResolveCardAuthorAsync(holder, browseItem, gen, cts);
    }

    private async Task ResolveCardAuthorAsync(CardHolder holder, WorkshopBrowseItem browseItem, int gen, CancellationTokenSource authorCts)
    {
        var ct = authorCts.Token;
        int hideEpoch = Volatile.Read(ref _hideEpoch);
        try
        {
            if (_authorResolver is null) return;
            string? resolved = await _authorResolver.ResolveAsync(browseItem.Item, ct);
            if (IsClosingOrHidden || Volatile.Read(ref _hideEpoch) != hideEpoch || ct.IsCancellationRequested || holder.BindGeneration != gen || !holder.Root.IsLoaded) return;
            string? clean = DisplayName(resolved);
            if (clean is not null)
                ApplyResolvedAuthorName(browseItem.OwnerSteamId, clean);
            else if (holder.BoundItem?.OwnerSteamId == browseItem.OwnerSteamId && FriendlyAuthor(holder.BoundItem) is null)
                holder.AuthorText.Text = UiText.Get("未知作者");
        }
        catch (Exception ex) when (IsRoClosedOrWindowDestroyed(ex)) { }
        finally
        {
            if (ReferenceEquals(holder.AuthorCts, authorCts))
            {
                holder.AuthorCts = null;
                try { authorCts.Dispose(); } catch (ObjectDisposedException) { }
            }
        }
    }

    private async Task ResolveDetailAuthorAsync(WorkshopBrowseItem detail, CancellationToken ct)
    {
        if (IsClosingOrHidden || _authorResolver is null || detail.OwnerSteamId == 0 || FriendlyAuthor(detail) is not null) return;
        int hideEpoch = Volatile.Read(ref _hideEpoch);
        try
        {
            string? resolved = await _authorResolver.ResolveAsync(detail.Item, ct);
            if (IsClosingOrHidden || Volatile.Read(ref _hideEpoch) != hideEpoch || ct.IsCancellationRequested) return;
            if (DisplayName(resolved) is { } clean)
                ApplyResolvedAuthorName(detail.OwnerSteamId, clean);
        }
        catch (Exception ex) when (IsRoClosedOrWindowDestroyed(ex)) { }
    }

    private void ApplyResolvedAuthorName(ulong ownerId, string name)
    {
        if (ownerId == 0 || IsClosingOrHidden) return;
        foreach (var holder in _realizedCards)
        {
            if (holder.Root.IsLoaded && holder.BoundItem?.OwnerSteamId == ownerId)
                holder.AuthorText.Text = name;
        }
        if (_activeDetailItem?.OwnerSteamId == ownerId && _detailAuthorButton is not null)
        {
            _detailAuthorButton.Content = new TextBlock
            {
                Text = UiText.Format($"作者：{name}"),
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxWidth = 286
            };
        }
        if (_currentMode == WorkshopBrowseMode.AuthorPublished && _currentAuthorSteamId == ownerId && _currentAuthorName != name)
        {
            _currentAuthorName = name;
            RenderContextHeader(_currentPageData);
        }
    }

    private static string RatingLabel(WallpaperContentRating rating) =>
        RatingLabels.WorkshopName(rating);

    private void ReconcileRating(WorkshopBrowseItem detail)
    {
        int index = _rawPageItems.FindIndex(i => i.Id == detail.Id);
        if (index < 0 || _rawPageItems[index].Item.Rating == detail.Item.Rating) return;
        DetachPreviewElements([detail.Id]);
        PurgePreviewEntries([detail.Id]);
        _rawPageItems[index] = detail;
        if (!_ratingFilter.Allows(detail.Item.Rating)) _selectedItems.Remove(detail.Id);
        else if (_selectedItems.ContainsKey(detail.Id)) _selectedItems[detail.Id] = detail;
        RebuildVisibleItems();
    }

    private void ShowDetailMedia(WorkshopBrowseItem detail)
    {
        if (IsClosingOrHidden || _detailHeroImage is null || _detailFrost is null || _detailExtraPreviewsHost is null) return;
        if (!CanPreview(detail.Item.Rating))
        {
            ReleaseDetailHeroResources();
            _detailFrost.Visibility = Visibility.Visible;
            return;
        }
        _detailFrost.Visibility = Visibility.Collapsed;
        // Immediately hand off the already-loaded grid cover as instant first frame (zero black flash).
        TryShowCachedGridPreview(detail);
        if (!_detailDrawerOpen || !Root.IsLoaded) return;

        _mediaCts ??= CancellationTokenSource.CreateLinkedTokenSource(_windowCts.Token);
        var token = _mediaCts.Token;
        int hideEpoch = Volatile.Read(ref _hideEpoch);
        bool sameHeroAsset = WorkshopDetailFormatting.AreSamePreviewAsset(_heroUrl, detail.Item.PreviewUrl);
        if (_heroUrl is null || (_detailExtraPreviewsHost.Children.Count == 0 && !sameHeroAsset))
            SelectPreview(detail.Id, detail.Item.PreviewUrl, token, isPrimaryPreview: true);

        if (detail.Previews.Count == 0 || _detailExtraPreviewsHost.Children.Count > 0) return;
        var thumbs = new List<(Image Image, string Url)>(9);
        foreach (var preview in detail.Previews.Take(8).Prepend(new WorkshopAdditionalPreview(detail.Item.PreviewUrl)))
        {
            string url = preview.Url;
            if (string.IsNullOrWhiteSpace(url)) continue;
            bool image = preview.Kind == WorkshopPreviewKind.Image;
            var face = new Grid { Width = 56, Height = 56, Background = _coverFallbackBrush };
            face.Children.Add(new FontIcon { Glyph = image ? "\uEB9F" : "\uE768", FontSize = 14, Foreground = _textSecondaryBrush });
            if (image)
            {
                var thumb = new Image { Stretch = Stretch.Uniform };
                face.Children.Add(thumb);
                thumbs.Add((thumb, url));
            }
            bool isSelected = WorkshopDetailFormatting.AreSamePreviewAsset(url, _heroUrl) || string.Equals(url, _heroUrl, StringComparison.OrdinalIgnoreCase);
            var button = new Button
            {
                Tag = url, Padding = new Thickness(2), CornerRadius = new CornerRadius(9),
                BorderThickness = new Thickness(2), BorderBrush = isSelected ? _accentBrush : _transparentBrush,
                Background = _panelSubtleBrush, Content = new Border { CornerRadius = new CornerRadius(6), Child = face }
            };
            string label = image ? UiText.Get("附加预览") : UiText.Get("视频预览");
            NameAction(button, $"{label}  {_detailExtraPreviewsHost.Children.Count + 1}");
            ulong id = detail.Id;
            bool isPrimary = WorkshopDetailFormatting.AreSamePreviewAsset(url, detail.Item.PreviewUrl);
            button.Click += (_, _) =>
            {
                if (!CanShowMedia(id, hideEpoch, token)) return;
                if (image) SelectPreview(id, url, token, isPrimaryPreview: isPrimary);
                else if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http")
                    _ = Windows.System.Launcher.LaunchUriAsync(uri);
            };
            _detailExtraPreviewsHost.Children.Add(button);
        }
        _ = LoadThumbnailsAsync(detail.Id, thumbs, hideEpoch, token);
    }

    private bool CanShowMedia(ulong id, int hideEpoch, CancellationToken token) =>
        !IsClosingOrHidden
        && Volatile.Read(ref _hideEpoch) == hideEpoch
        && !token.IsCancellationRequested
        && _detailDrawerOpen
        && _detailHeroImage is not null
        && Root.IsLoaded
        && _activeDetailItem is { } item
        && item.Id == id
        && CanPreview(item.Item.Rating);

    private void SelectPreview(ulong id, string url, CancellationToken token, bool isPrimaryPreview = false)
    {
        if (string.IsNullOrWhiteSpace(url) || _detailExtraPreviewsHost is null) return;
        _heroUrl = url;
        foreach (Button button in _detailExtraPreviewsHost.Children)
        {
            string? tagUrl = button.Tag as string;
            bool selected = WorkshopDetailFormatting.AreSamePreviewAsset(tagUrl, url)
                || string.Equals(tagUrl, url, StringComparison.OrdinalIgnoreCase);
            button.BorderBrush = selected ? _accentBrush : _transparentBrush;
        }

        if (isPrimaryPreview && _activeDetailItem is { } active && active.Id == id)
        {
            // Keep the already-loaded grid cover painted while upgrading to HD (zero black flash).
            if (_detailHeroItemId != id || _detailHeroImage?.Source is null)
                TryShowCachedGridPreview(active);
        }
        else if (_detailHeroItemId != id)
        {
            ClearHeroBitmap();
        }

        _ = LoadDetailHeroAsync(id, url, isPrimaryPreview, ++_heroGeneration, Volatile.Read(ref _hideEpoch), token);
    }

    // One bounded CDN request at a time. Decodes off-thread with non-blank GIF frame selection into WriteableBitmap.
    private async Task LoadThumbnailsAsync(ulong id, List<(Image Image, string Url)> thumbs, int hideEpoch, CancellationToken token)
    {
        foreach (var (image, url) in thumbs)
        {
            if (!CanShowMedia(id, hideEpoch, token) || _previewDownloader is null) return;
            try
            {
                var dl = await _previewDownloader.DownloadCardPreviewAsync(url, token);
                if (!CanShowMedia(id, hideEpoch, token)) return;
                if (dl.RejectedOversize) _previewCache?.RecordOversizeRejection();
                if (dl.Bytes is not { Length: > 0 }) continue;
                var bitmap = await DecodeDetailStillWriteableBitmapAsync(dl.Bytes, dl.IsGif, maxDimension: 152, hideEpoch, token);
                if (bitmap is null || !CanShowMedia(id, hideEpoch, token)) return;
                if (image.IsLoaded) image.Source = bitmap;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                System.Diagnostics.Debug.WriteLine($"Workshop thumbnail skipped: {ex.GetType().Name}");
            }
        }
    }

    private async Task<WriteableBitmap?> DecodeDetailStillWriteableBitmapAsync(
        byte[] bytes,
        bool isGif,
        int maxDimension,
        int hideEpoch,
        CancellationToken ct)
    {
        bool actualGif = isGif || WorkshopPreviewFormatHelper.IsGifBytes(bytes);
        SoftwareBitmap? softBmp = await DecodeStaticSoftwareBitmapAsync(
            bytes,
            actualGif,
            maxDimension,
            ct,
            boundBothAxes: true);
        if (softBmp is null)
            return null;

        try
        {
            if (IsClosingOrHidden || Volatile.Read(ref _hideEpoch) != hideEpoch || ct.IsCancellationRequested)
                return null;

            int w = softBmp.PixelWidth;
            int h = softBmp.PixelHeight;
            if (w <= 0 || h <= 0)
                return null;

            var bitmap = new WriteableBitmap(w, h);
            softBmp.CopyToBuffer(bitmap.PixelBuffer);
            bitmap.Invalidate();
            return bitmap;
        }
        catch (Exception ex) when (IsRoClosedOrWindowDestroyed(ex) || ex is COMException or InvalidOperationException)
        {
            return null;
        }
        finally
        {
            try { softBmp.Dispose(); } catch (Exception ex) when (IsRoClosedOrWindowDestroyed(ex)) { }
        }
    }

    private async Task LoadDetailHeroAsync(
        ulong id,
        string url,
        bool isPrimaryPreview,
        int generation,
        int hideEpoch,
        CancellationToken token)
    {
        if (_previewDownloader is null || !CanShowMedia(id, hideEpoch, token)) return;
        try
        {
            WriteableBitmap? bitmap = null;
            bool decodedIsGif = false;

            var dl = await _previewDownloader.DownloadDetailPreviewAsync(url, token);
            if (!CanShowMedia(id, hideEpoch, token) || generation != _heroGeneration) return;
            if (dl.RejectedOversize) _previewCache?.RecordOversizeRejection();
            if (dl.Bytes is { Length: > 0 })
            {
                decodedIsGif = dl.IsGif || WorkshopPreviewFormatHelper.IsGifBytes(dl.Bytes);
                bitmap = await DecodeDetailStillWriteableBitmapAsync(dl.Bytes, decodedIsGif, maxDimension: 680, hideEpoch, token);
                if (!CanShowMedia(id, hideEpoch, token) || generation != _heroGeneration) return;
            }

            // Fallback ladder when 1280px detail fails, exceeds byte budget, or fails WIC decode:
            // preserve any already-displayed cached grid cover, or fall back to verified disk cache / 512px card URL.
            if (bitmap is null)
            {
                bool alreadyShowingItem = isPrimaryPreview && _detailHeroItemId == id && _detailHeroImage?.Source is not null;
                if (alreadyShowingItem)
                    return;

                if (isPrimaryPreview
                    && _diskCache is { } diskCache
                    && _activeDetailItem is { } active
                    && active.Id == id)
                {
                    byte[]? cachedBytes = await Task.Run(() =>
                        diskCache.TryGet(id, active.Item.UpdatedUnix, WorkshopPreviewCacheLimits.DefaultCardPreviewDimension, out byte[]? data)
                            ? data
                            : null,
                        token);
                    if (!CanShowMedia(id, hideEpoch, token) || generation != _heroGeneration) return;
                    if (cachedBytes is { Length: > 0 })
                    {
                        decodedIsGif = WorkshopPreviewFormatHelper.IsGifBytes(cachedBytes);
                        bitmap = await DecodeDetailStillWriteableBitmapAsync(cachedBytes, decodedIsGif, maxDimension: 680, hideEpoch, token);
                        if (!CanShowMedia(id, hideEpoch, token) || generation != _heroGeneration) return;
                    }
                }

                if (bitmap is null)
                {
                    var cardDl = await _previewDownloader.DownloadCardPreviewAsync(url, token);
                    if (!CanShowMedia(id, hideEpoch, token) || generation != _heroGeneration) return;
                    if (cardDl.RejectedOversize) _previewCache?.RecordOversizeRejection();
                    if (cardDl.Bytes is { Length: > 0 })
                    {
                        decodedIsGif = cardDl.IsGif || WorkshopPreviewFormatHelper.IsGifBytes(cardDl.Bytes);
                        bitmap = await DecodeDetailStillWriteableBitmapAsync(cardDl.Bytes, decodedIsGif, maxDimension: 680, hideEpoch, token);
                    }
                }
            }

            if (bitmap is null || !CanShowMedia(id, hideEpoch, token) || generation != _heroGeneration || _detailHeroImage is null)
                return;

            long accounted = 4L * Math.Max(1, bitmap.PixelWidth) * Math.Max(1, bitmap.PixelHeight);
            var entry = new BoundedPreviewEntry(null)
            {
                Source = bitmap,
                IsAnimatedGif = false,
                SourceIsGif = decodedIsGif,
                AccountedBytes = accounted
            };
            _detailHeroItemId = id;
            _detailHeroAspect = bitmap.PixelWidth > 0 && bitmap.PixelHeight > 0
                ? (double)bitmap.PixelHeight / bitmap.PixelWidth
                : null;
            if (_detailHeroFrame is { ActualWidth: >= 1 } frame)
                UpdateDetailHeroHeight(frame.ActualWidth);
            _detailHeroImage.Source = bitmap;
            _previewCache?.SetDetailHero(id, entry, accounted);
            UnpinDetailHeroCard();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested || IsClosingOrHidden) { }
        catch (Exception ex) when (IsRoClosedOrWindowDestroyed(ex) && IsClosingOrHidden) { }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine($"Workshop detail hero skipped: {ex.GetType().Name}");
        }
    }
}
