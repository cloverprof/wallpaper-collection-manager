using System.IO;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using WallArchivist.Classification;
using WallArchivist.Services;

namespace WallArchivist.Views;

public sealed partial class WorkshopBrowserWindow
{
    private WorkshopAuthorResolver? _authorResolver;
    private CancellationTokenSource? _mediaCts;
    private string? _heroUrl;
    private int _heroGeneration;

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
        WallpaperContentRatings.WorkshopDisplayName(rating);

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
        if (!_detailHeroImage.IsLoaded || !_detailDrawerOpen) return;

        _mediaCts ??= CancellationTokenSource.CreateLinkedTokenSource(_windowCts.Token);
        var token = _mediaCts.Token;
        if (_heroUrl is null || (_detailExtraPreviewsHost.Children.Count == 0 && _heroUrl != detail.Item.PreviewUrl))
            SelectPreview(detail.Id, detail.Item.PreviewUrl, token);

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
            var button = new Button
            {
                Tag = url, Padding = new Thickness(2), CornerRadius = new CornerRadius(9),
                BorderThickness = new Thickness(2), BorderBrush = url == _heroUrl ? _accentBrush : _transparentBrush,
                Background = _panelSubtleBrush, Content = new Border { CornerRadius = new CornerRadius(6), Child = face }
            };
            string label = image ? UiText.Get("附加预览") : UiText.Get("视频预览");
            NameAction(button, $"{label}  {_detailExtraPreviewsHost.Children.Count + 1}");
            ulong id = detail.Id;
            button.Click += (_, _) =>
            {
                if (!CanShowMedia(id, token)) return;
                if (image) SelectPreview(id, url, token);
                else if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http")
                    _ = Windows.System.Launcher.LaunchUriAsync(uri);
            };
            _detailExtraPreviewsHost.Children.Add(button);
        }
        _ = LoadThumbnailsAsync(detail.Id, thumbs, token);
    }

    private bool CanShowMedia(ulong id, CancellationToken token) =>
        !IsClosingOrHidden && !token.IsCancellationRequested && _detailDrawerOpen && _detailHeroImage?.IsLoaded == true
        && _activeDetailItem is { } item && item.Id == id && CanPreview(item.Item.Rating);

    private void SelectPreview(ulong id, string url, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(url) || _detailExtraPreviewsHost is null) return;
        _heroUrl = url;
        foreach (Button button in _detailExtraPreviewsHost.Children)
            button.BorderBrush = Equals(button.Tag, url) ? _accentBrush : _transparentBrush;
        ClearHeroBitmap();
        _ = LoadDetailHeroAsync(id, url, ++_heroGeneration, token);
    }

    // One bounded CDN request at a time. No animated streams or compressed buffers kept by the strip.
    private async Task LoadThumbnailsAsync(ulong id, List<(Image Image, string Url)> thumbs, CancellationToken token)
    {
        foreach (var (image, url) in thumbs)
        {
            if (!CanShowMedia(id, token) || _previewDownloader is null) return;
            try
            {
                var dl = await _previewDownloader.DownloadCardPreviewAsync(url, token);
                if (!CanShowMedia(id, token)) return;
                if (dl.RejectedOversize) _previewCache?.RecordOversizeRejection();
                if (dl.Bytes is not { Length: > 0 }) continue;
                var bitmap = await DecodeStillAsync(dl.Bytes, 152);
                if (!CanShowMedia(id, token)) return;
                if (image.IsLoaded) image.Source = bitmap;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                System.Diagnostics.Debug.WriteLine($"Workshop thumbnail skipped: {ex.GetType().Name}");
            }
        }
    }

    private static async Task<BitmapImage> DecodeStillAsync(byte[] bytes, int width)
    {
        using var input = await ThemeArtwork.ToNativeMemoryStreamAsync(bytes);
        var bitmap = new BitmapImage
        {
            DecodePixelWidth = width, DecodePixelType = DecodePixelType.Physical, AutoPlay = false
        };
        await bitmap.SetSourceAsync(input);
        return bitmap;
    }

    private async Task LoadDetailHeroAsync(ulong id, string url, int generation, CancellationToken token)
    {
        if (_previewDownloader is null || !CanShowMedia(id, token)) return;
        try
        {
            var dl = await _previewDownloader.DownloadDetailPreviewAsync(url, token);
            if (!CanShowMedia(id, token) || generation != _heroGeneration) return;
            if (dl.RejectedOversize) _previewCache?.RecordOversizeRejection();
            if (dl.Bytes is not { Length: > 0 }) return;
            var bitmap = await DecodeStillAsync(dl.Bytes, 680);
            if (!CanShowMedia(id, token) || generation != _heroGeneration || _detailHeroImage is null) return;

            long accounted = 4L * Math.Max(1, bitmap.PixelWidth) * Math.Max(1, bitmap.PixelHeight);
            var entry = new BoundedPreviewEntry(null)
            {
                Source = bitmap, IsAnimatedGif = false, AccountedBytes = accounted
            };
            _detailHeroItemId = id;
            _detailHeroAspect = bitmap.PixelWidth > 0 && bitmap.PixelHeight > 0
                ? (double)bitmap.PixelHeight / bitmap.PixelWidth
                : null;
            if (_detailHeroFrame is { ActualWidth: >= 1 } frame)
                UpdateDetailHeroHeight(frame.ActualWidth);
            _detailHeroImage.Source = bitmap;
            _previewCache?.SetDetailHero(id, entry, accounted);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine($"Workshop detail hero skipped: {ex.GetType().Name}");
        }
    }
}
