using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using WallArchivist.Classification;
using WallArchivist.Services;
using Windows.Graphics.Imaging;
using Windows.UI;

namespace WallArchivist.Views;

/// <summary>
/// Shared W2 visual tokens and safe square-thumbnail decoding helpers.
/// Safely probes W1 Application.Current.Resources keys at runtime and falls back to
/// CardLayoutSpec / #307 palette constants so Wave B2 builds cleanly before W1 merges.
/// </summary>
internal static class ReviewSetVisuals
{
    private static readonly SolidColorBrush s_cardFallback = new();
    private static readonly SolidColorBrush s_metaFallback = new();
    private static readonly SolidColorBrush s_coverBadgeBgFallback = new(Color.FromArgb(0xB3, 0x0A, 0x0F, 0x18));
    private static readonly SolidColorBrush s_coverBadgeFgFallback = new(Color.FromArgb(0xFF, 0xF2, 0xF6, 0xFC));
    private static readonly SolidColorBrush s_hoverBorderFallback = new();
    private static readonly ConditionalWeakTable<Image, CancellationTokenSource> s_imageLoads = new();

    internal static void SyncThemeBrushes()
    {
        var palette = CapturePalette();
        WindowMaterialHelper.SetBrushColor(s_cardFallback, palette.Card);
        WindowMaterialHelper.SetBrushColor(
            s_metaFallback,
            palette.IsLight ? CardLayoutSpec.FooterDarkInkMeta : CardLayoutSpec.FooterLightInkMeta);
        WindowMaterialHelper.SetBrushColor(
            s_hoverBorderFallback,
            palette.IsLight ? CardLayoutSpec.HoverBorderLight : CardLayoutSpec.HoverBorderDark);
    }

    internal static SecondaryGlassSurfacePalette CapturePalette()
    {
        var signature = WindowMaterialHelper.CaptureSecondaryThemeSignature(ThemeService.Active);
        return WindowMaterialHelper.ComputeSurfacePalette(signature);
    }

    internal static SolidColorBrush ResolveCardBrush()
    {
        SyncThemeBrushes();
        return s_cardFallback;
    }

    internal static SolidColorBrush ResolveSecondaryMetaBrush()
    {
        SyncThemeBrushes();
        return s_metaFallback;
    }

    internal static Brush ResolveCoverBadgeBackgroundBrush() =>
        TryResourceBrush("CoverBadgeBackground") ?? s_coverBadgeBgFallback;

    internal static Brush ResolveCoverBadgeForegroundBrush() =>
        TryResourceBrush("CoverBadgeForeground") ?? s_coverBadgeFgFallback;

    internal static Brush ResolveHoverBorderBrush()
    {
        SyncThemeBrushes();
        return TryResourceBrush("HoverHairlineBrush") ?? s_hoverBorderFallback;
    }

    internal static CornerRadius ResolveCardCornerRadius() =>
        TryResource("CardCornerRadius") is CornerRadius cr ? cr : new CornerRadius(10);

    internal static CornerRadius ResolveBadgeCornerRadius() =>
        TryResource("BadgeCornerRadius") is CornerRadius cr ? cr : new CornerRadius(4);

    internal static Stretch ResolveImageStretch() =>
        ThemeService.Active.Current.FillPreviews ? Stretch.UniformToFill : Stretch.Uniform;

    internal static int ComputeDecodeWidth(double logicalSize, XamlRoot? root, int minPx = 80, int maxPx = 400)
    {
        double scale = root?.RasterizationScale ?? 1.0;
        if (!double.IsFinite(scale) || scale <= 0) scale = 1.0;
        int px = (int)Math.Ceiling(logicalSize * Math.Clamp(scale, 1.0, 2.5));
        return Math.Clamp(px, minPx, maxPx);
    }

    internal static void CancelAndClearImage(Image image)
    {
        if (s_imageLoads.TryGetValue(image, out var previous))
        {
            s_imageLoads.Remove(image);
            SafeCancel(previous);
        }
        image.Source = null;
    }

    internal static void ClearImagesInTree(DependencyObject? element)
    {
        if (element is null) return;
        if (element is Image image)
            CancelAndClearImage(image);
        int count = VisualTreeHelper.GetChildrenCount(element);
        for (int i = 0; i < count; i++)
            ClearImagesInTree(VisualTreeHelper.GetChild(element, i));
    }

    internal static async void LoadRowThumbnail(
        Image image,
        UIElement? placeholder,
        string? previewPath,
        int decodePixelWidth,
        IImageCacheService? imageCache,
        Func<bool> isAlive)
    {
        image.Stretch = ResolveImageStretch();
        if (string.IsNullOrWhiteSpace(previewPath) || !isAlive())
        {
            CancelAndClearImage(image);
            if (placeholder is not null) placeholder.Visibility = Visibility.Visible;
            return;
        }

        // Clear immediately so recycled rows never flash a previous wallpaper's frame.
        image.Source = null;
        if (placeholder is not null) placeholder.Visibility = Visibility.Visible;

        using var cts = ReplaceImageCts(image);
        var token = cts.Token;
        try
        {
            bool loaded = await LoadSquareThumbnailAsync(
                image, previewPath, decodePixelWidth, token, imageCache, isAlive);

            if (!token.IsCancellationRequested && isAlive() && placeholder is not null)
                placeholder.Visibility = loaded ? Visibility.Collapsed : Visibility.Visible;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine($"ReviewSetVisuals row thumbnail skipped: {ex.Message}");
        }
        finally
        {
            if (s_imageLoads.TryGetValue(image, out var current) && ReferenceEquals(current, cts))
                s_imageLoads.Remove(image);
        }
    }

    internal static async Task<bool> LoadSquareThumbnailAsync(
        Image target,
        string? previewPath,
        int decodePixelWidth,
        CancellationToken cancellationToken,
        IImageCacheService? imageCache = null,
        Func<bool>? isAlive = null)
    {
        if (cancellationToken.IsCancellationRequested || string.IsNullOrWhiteSpace(previewPath) || (isAlive is not null && !isAlive()))
            return false;

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(previewPath);
            if (!File.Exists(fullPath)) return false;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or IOException or UnauthorizedAccessException)
        {
            return false;
        }

        if (fullPath.EndsWith(".gif", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                ImageSource? gifSource = null;
                if (imageCache is { IsPaused: false })
                    gifSource = imageCache.GetThumbnail(fullPath) ?? await imageCache.GetThumbnailAsync(fullPath, cancellationToken);
                if (gifSource is null && !cancellationToken.IsCancellationRequested)
                    gifSource = await DecodeSingleGifFrameAsync(fullPath, decodePixelWidth, cancellationToken);

                if (gifSource is null || cancellationToken.IsCancellationRequested || (isAlive is not null && !isAlive()))
                    return false;

                target.Source = gifSource;
                return true;
            }
            catch (OperationCanceledException)
            {
                return false;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or COMException
                or InvalidOperationException or ArgumentException or NotSupportedException)
            {
                System.Diagnostics.Debug.WriteLine($"ReviewSetVisuals GIF decode skipped: {ex.Message}");
                return false;
            }
        }

        try
        {
            if (cancellationToken.IsCancellationRequested || (isAlive is not null && !isAlive()))
                return false;

            target.Source = new BitmapImage
            {
                AutoPlay = false,
                CreateOptions = BitmapCreateOptions.IgnoreImageCache,
                DecodePixelWidth = Math.Max(32, decodePixelWidth),
                DecodePixelType = DecodePixelType.Physical,
                UriSource = new Uri(fullPath)
            };
            return true;
        }
        catch (Exception ex) when (ex is UriFormatException or IOException or UnauthorizedAccessException
            or ArgumentException or COMException)
        {
            return false;
        }
    }

    private static async Task<WriteableBitmap?> DecodeSingleGifFrameAsync(
        string fullPath,
        int maxWidth,
        CancellationToken cancellationToken)
    {
        // Decode single frame on thread pool so the native StorageFile stream closes immediately
        // before copying premultiplied BGRA8 pixels directly into WriteableBitmap (zero PNG re-encode).
        using var softwareBitmap = await Task.Run(async () =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var fileStream = await ThemeArtwork.OpenNativeReadStreamAsync(fullPath, cancellationToken).ConfigureAwait(false);
            if (!NativeImageStreamGuard.IsReadableSize(fileStream.Size))
                return null;

            var decoder = await BitmapDecoder.CreateAsync(BitmapDecoder.GifDecoderId, fileStream)
                .AsTask(cancellationToken).ConfigureAwait(false);
            if (decoder.FrameCount == 0) return null;

            var frame = await decoder.GetFrameAsync(0).AsTask(cancellationToken).ConfigureAwait(false);
            if (frame.PixelWidth == 0 || frame.PixelHeight == 0) return null;

            double scale = Math.Min(1.0, (double)Math.Max(32, maxWidth) / Math.Max(1u, frame.PixelWidth));
            uint outW = Math.Max(1u, (uint)Math.Round(frame.PixelWidth * scale));
            uint outH = Math.Max(1u, (uint)Math.Round(frame.PixelHeight * scale));
            var transform = new BitmapTransform
            {
                ScaledWidth = outW,
                ScaledHeight = outH,
                InterpolationMode = BitmapInterpolationMode.Linear
            };
            return await frame.GetSoftwareBitmapAsync(
                BitmapPixelFormat.Bgra8,
                BitmapAlphaMode.Premultiplied,
                transform,
                ExifOrientationMode.IgnoreExifOrientation,
                ColorManagementMode.DoNotColorManage).AsTask(cancellationToken).ConfigureAwait(false);
        }, cancellationToken);

        if (softwareBitmap is null || cancellationToken.IsCancellationRequested)
            return null;

        int width = softwareBitmap.PixelWidth;
        int height = softwareBitmap.PixelHeight;
        if (width <= 0 || height <= 0) return null;

        var bitmap = new WriteableBitmap(width, height);
        softwareBitmap.CopyToBuffer(bitmap.PixelBuffer);
        bitmap.Invalidate();
        return bitmap;
    }

    internal static string FormatWallpaperMeta(WallpaperInfo wallpaper)
    {
        var parts = new List<string>(3);
        string type = CardLayoutSpec.FormatWallpaperTypeLabel(wallpaper.WallpaperType);
        if (type.Length > 0) parts.Add(type);
        if (wallpaper.CachedDiskBytes > 0)
            parts.Add(WallpaperDiskSize.FormatCompact(wallpaper.CachedDiskBytes));
        string rating = CardLayoutSpec.FormatRatingText(wallpaper.EffectiveRating);
        if (rating.Length > 0) parts.Add(rating);
        return string.Join(" · ", parts);
    }

    private static CancellationTokenSource ReplaceImageCts(Image image)
    {
        if (s_imageLoads.TryGetValue(image, out var previous))
            SafeCancel(previous);
        var next = new CancellationTokenSource();
        s_imageLoads.AddOrUpdate(image, next);
        return next;
    }

    private static void SafeCancel(CancellationTokenSource cts)
    {
        try { cts.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    private static Brush? TryResourceBrush(string key) =>
        TryResource(key) as Brush;

    private static object? TryResource(string key)
    {
        var resources = Application.Current?.Resources;
        return resources is not null && resources.TryGetValue(key, out var value) ? value : null;
    }
}

public sealed partial class WallpaperSetsView
{
    private string[] ResolveFolderCollagePaths(Guid folderId)
    {
        var paths = new List<string>(4);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in _store.WallpapersIn([folderId]))
        {
            if (!_library.TryGetValue(item.Key, out var wallpaper) || !_model.MatchesContentRating(wallpaper))
                continue;
            if (string.IsNullOrWhiteSpace(wallpaper.PreviewPath))
                continue;
            if (!seen.Add(wallpaper.PreviewPath))
                continue;
            paths.Add(wallpaper.PreviewPath);
            if (paths.Count == 4) break;
        }
        return [.. paths];
    }

    private void ApplyEmptyCardTheme()
    {
        DirectoryEmptyCard.Background = ReviewSetVisuals.ResolveCardBrush();
        DirectoryEmptyCard.CornerRadius = ReviewSetVisuals.ResolveCardCornerRadius();
        DirectoryEmptyIcon.Foreground = ReviewSetVisuals.ResolveSecondaryMetaBrush();
    }

    private void SetDetail_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is TextBlock detail)
            detail.Foreground = ReviewSetVisuals.ResolveSecondaryMetaBrush();
    }

    private void Thumbnail_Loaded(object sender, RoutedEventArgs e) => RefreshThumbnail((Image)sender);

    private void Thumbnail_DataContextChanged(FrameworkElement sender, DataContextChangedEventArgs args) =>
        RefreshThumbnail((Image)sender);

    private void Thumbnail_Unloaded(object sender, RoutedEventArgs e) =>
        ReviewSetVisuals.CancelAndClearImage((Image)sender);

    private void Collage_Loaded(object sender, RoutedEventArgs e) => RefreshFolderCollage((Grid)sender);

    private void Collage_DataContextChanged(FrameworkElement sender, DataContextChangedEventArgs args) =>
        RefreshFolderCollage((Grid)sender);

    private void Collage_Unloaded(object sender, RoutedEventArgs e) => ClearCollageImages((Grid)sender);

    private void RefreshThumbnail(Image image)
    {
        image.Stretch = ReviewSetVisuals.ResolveImageStretch();
        if (_isDisposed || _isUnloaded || App.Current.IsExiting)
        {
            ReviewSetVisuals.CancelAndClearImage(image);
            return;
        }

        var row = image.DataContext as WallpaperSetRow;
        string? path = row?.Wallpaper?.PreviewPath;
        if (_imageCache is null || _imageCache.IsPaused || string.IsNullOrWhiteSpace(path))
        {
            ReviewSetVisuals.CancelAndClearImage(image);
            return;
        }

        LoadCachedImageInto(image, image, row!, path, "thumbnail");
    }

    private void RefreshFolderCollage(Grid collageGrid)
    {
        if (_isDisposed || _isUnloaded || App.Current.IsExiting)
        {
            ClearCollageImages(collageGrid);
            return;
        }

        var row = collageGrid.DataContext as WallpaperSetRow;
        var paths = row?.CollagePaths ?? [];
        var stretch = ReviewSetVisuals.ResolveImageStretch();
        int slot = 0;
        foreach (var child in collageGrid.Children)
        {
            if (child is not Border cell || cell.Child is not Image img) continue;
            img.Stretch = stretch;
            string? path = slot < paths.Length ? paths[slot] : null;
            slot++;
            if (_imageCache is null || _imageCache.IsPaused || string.IsNullOrWhiteSpace(path))
            {
                ReviewSetVisuals.CancelAndClearImage(img);
                continue;
            }
            LoadCachedImageInto(collageGrid, img, row!, path, "collage cell");
        }
    }

    private async void LoadCachedImageInto(
        FrameworkElement host,
        Image image,
        WallpaperSetRow row,
        string path,
        string logLabel)
    {
        var immediate = _imageCache!.GetThumbnail(path);
        image.Source = immediate;
        if (immediate is null && Path.GetExtension(path).Equals(".gif", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                var asyncThumb = await _imageCache.GetThumbnailAsync(path);
                if (!_isDisposed && !_isUnloaded && !App.Current.IsExiting
                    && host.IsLoaded && ReferenceEquals(host.DataContext, row) && !_imageCache.IsPaused)
                    image.Source = asyncThumb;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                System.Diagnostics.Debug.WriteLine($"WallpaperSet {logLabel} skipped: {ex.Message}");
            }
        }
    }

    private static void ClearCollageImages(Grid collageGrid)
    {
        foreach (var child in collageGrid.Children)
        {
            if (child is Border { Child: Image img })
                ReviewSetVisuals.CancelAndClearImage(img);
        }
    }

    internal void RefreshThumbnails()
    {
        RefreshVisuals(SetDirectoryList.ItemsPanelRoot);
        RefreshVisuals(SetWallpaperPicker.ItemsPanelRoot);

        void RefreshVisuals(DependencyObject? element)
        {
            if (element is null) return;
            if (element is Image { Name: "SetThumbnail" } image) RefreshThumbnail(image);
            else if (element is Grid { Name: "SetCollageGrid" } collage) RefreshFolderCollage(collage);
            int count = VisualTreeHelper.GetChildrenCount(element);
            for (int i = 0; i < count; i++)
                RefreshVisuals(VisualTreeHelper.GetChild(element, i));
        }
    }
}
