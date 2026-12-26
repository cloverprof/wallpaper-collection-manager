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

    internal static Stretch ResolveImageStretch() => Stretch.Uniform;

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
            cancellationToken.ThrowIfCancellationRequested();
            if (!NativeImageStreamGuard.IsReadableSize(fileStream.Size))
                return null;

            var decoder = await BitmapDecoder.CreateAsync(BitmapDecoder.GifDecoderId, fileStream)
                .AsTask().ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (decoder.FrameCount == 0) return null;

            var frame = await decoder.GetFrameAsync(0).AsTask().ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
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
            var sb = await frame.GetSoftwareBitmapAsync(
                BitmapPixelFormat.Bgra8,
                BitmapAlphaMode.Premultiplied,
                transform,
                ExifOrientationMode.IgnoreExifOrientation,
                ColorManagementMode.DoNotColorManage).AsTask().ConfigureAwait(false);
            if (cancellationToken.IsCancellationRequested)
            {
                sb.Dispose();
                return null;
            }
            return sb;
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
        string rating = CardLayoutSpec.FormatRatingText(wallpaper.EffectiveArchiveRating);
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
    private readonly SolidColorBrush _setInputBgBrush = new();
    private readonly SolidColorBrush _setInputBorderBrush = new();
    private readonly SolidColorBrush _setControlBgBrush = new();
    private readonly SolidColorBrush _setControlBorderBrush = new();
    private readonly SolidColorBrush _setControlHoverBgBrush = new();
    private readonly SolidColorBrush _setControlHoverBorderBrush = new();
    private readonly SolidColorBrush _setControlPressedBgBrush = new();
    private readonly SolidColorBrush _setControlFgBrush = new();
    private readonly SolidColorBrush _setPlaceholderFgBrush = new();
    private readonly SolidColorBrush _setToolbarBtnBgBrush = new();
    private readonly SolidColorBrush _setToolbarBtnBorderBrush = new();
    private bool _setChromeWired;
    private Border? _focusedSearchBorder;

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
        ApplySetsChromeTheme();
    }

    private void ApplySetsChromeTheme()
    {
        var theme = ThemeService.Active;
        bool light = theme.Mode == ElementTheme.Light;
        bool highContrast = theme.IsHighContrast;
        bool darkTranslucent = !light && !highContrast && theme.Translucent;

        var transparent = Color.FromArgb(0, 0, 0, 0);
        var textPrimary = ThemeService.Brush("TextPrimaryBrush").Color;
        var textSecondary = ThemeService.Brush("TextSecondaryBrush").Color;
        var surfaceColor = ThemeService.Brush("SurfaceBrush").Color;
        var borderColor = ThemeService.Brush("BorderBrush").Color;

        if (darkTranslucent)
        {
            int surface = Math.Clamp(theme.Current.Surface, 0, 100);
            byte inputAlpha = (byte)Math.Clamp((int)Math.Round(surface * 2.16), 0, 216);
            byte toolbarAlpha = (byte)Math.Clamp((int)Math.Round(surface * 2.10), 0, 210);

            _setInputBgBrush.Color = Color.FromArgb(inputAlpha, 0x08, 0x0D, 0x16);
            _setInputBorderBrush.Color = Color.FromArgb(0x56, 0xFF, 0xFF, 0xFF);
            _setControlBgBrush.Color = Color.FromArgb(inputAlpha, 0x08, 0x0D, 0x16);
            _setControlBorderBrush.Color = Color.FromArgb(0x56, 0xFF, 0xFF, 0xFF);
            _setControlHoverBgBrush.Color = Color.FromArgb((byte)Math.Min(232, inputAlpha + 24), 0x0E, 0x17, 0x26);
            _setControlHoverBorderBrush.Color = Color.FromArgb(0x78, 0xFF, 0xFF, 0xFF);
            _setControlPressedBgBrush.Color = Color.FromArgb((byte)Math.Min(240, inputAlpha + 40), 0x06, 0x0B, 0x14);
            _setToolbarBtnBgBrush.Color = Color.FromArgb(toolbarAlpha, 0x08, 0x0D, 0x16);
            _setToolbarBtnBorderBrush.Color = Color.FromArgb(0x54, 0xFF, 0xFF, 0xFF);
            _setControlFgBrush.Color = Color.FromArgb(0xFF, 0xF5, 0xF9, 0xFF);
            _setPlaceholderFgBrush.Color = Color.FromArgb(0xDC, 0xDE, 0xE8, 0xF7);
        }
        else if (highContrast)
        {
            var winBg = ThemeService.Brush("BackgroundBrush").Color;
            _setInputBgBrush.Color = winBg;
            _setInputBorderBrush.Color = textPrimary;
            _setControlBgBrush.Color = winBg;
            _setControlBorderBrush.Color = textPrimary;
            _setControlHoverBgBrush.Color = surfaceColor;
            _setControlHoverBorderBrush.Color = textPrimary;
            _setControlPressedBgBrush.Color = surfaceColor;
            _setToolbarBtnBgBrush.Color = winBg;
            _setToolbarBtnBorderBrush.Color = textPrimary;
            _setControlFgBrush.Color = textPrimary;
            _setPlaceholderFgBrush.Color = textSecondary;
        }
        else if (light)
        {
            _setInputBgBrush.Color = theme.Translucent ? Color.FromArgb(0xC2, 0xFF, 0xFF, 0xFF) : surfaceColor;
            _setInputBorderBrush.Color = Color.FromArgb(0x26, 0x00, 0x00, 0x00);
            _setControlBgBrush.Color = _setInputBgBrush.Color;
            _setControlBorderBrush.Color = _setInputBorderBrush.Color;
            _setControlHoverBgBrush.Color = Color.FromArgb(0xD8, 0xFF, 0xFF, 0xFF);
            _setControlHoverBorderBrush.Color = Color.FromArgb(0x3A, 0x00, 0x00, 0x00);
            _setControlPressedBgBrush.Color = Color.FromArgb(0xE8, 0xF4, 0xF6, 0xFA);
            _setToolbarBtnBgBrush.Color = theme.Translucent ? Color.FromArgb(0x88, 0xFF, 0xFF, 0xFF) : transparent;
            _setToolbarBtnBorderBrush.Color = theme.Translucent ? Color.FromArgb(0x22, 0x00, 0x00, 0x00) : transparent;
            _setControlFgBrush.Color = textPrimary;
            _setPlaceholderFgBrush.Color = textSecondary;
        }
        else
        {
            // Dark solid mode: native crisp surfaces without translucent glass chrome.
            _setInputBgBrush.Color = surfaceColor;
            _setInputBorderBrush.Color = borderColor;
            _setControlBgBrush.Color = surfaceColor;
            _setControlBorderBrush.Color = borderColor;
            _setControlHoverBgBrush.Color = Color.FromArgb(0xFF, (byte)Math.Min(255, surfaceColor.R + 12), (byte)Math.Min(255, surfaceColor.G + 12), (byte)Math.Min(255, surfaceColor.B + 12));
            _setControlHoverBorderBrush.Color = borderColor;
            _setControlPressedBgBrush.Color = surfaceColor;
            _setToolbarBtnBgBrush.Color = transparent;
            _setToolbarBtnBorderBrush.Color = transparent;
            _setControlFgBrush.Color = textPrimary;
            _setPlaceholderFgBrush.Color = textSecondary;
        }

        if (!_setChromeWired)
        {
            _setChromeWired = true;
            WireSetSearchChrome(SetDirectorySearchBorder, SetDirectorySearch, SetDirectorySearchIcon);
            WireSetSearchChrome(SetPickerSearchBorder, SetPickerSearch, SetPickerSearchIcon);
            WireSetSearchChrome(SetSourceSearchBorder, SetSourceSearch, SetSourceSearchIcon);
            WireSetComboChrome(SetSortMode);
            WireSetComboChrome(SetSourceKind);
            WireSetToolbarControl(SetBackButton);
            WireSetToolbarControl(ChooseImportButton);
            WireSetToolbarControl(NewSetFolderButton);
            WireSetToolbarControl(SelectSetRowsButton);
            WireSetToolbarControl(SetRatingButton);
            WireSetToolbarControl(SetRandomButton);
            WireSetToolbarControl(SelectAllSetRowsButton);
            WireSetToolbarControl(FreezeSelectedSmartSetsButton);
            WireSetToolbarControl(MoveSelectedSetRowsButton);
            WireSetToolbarControl(RemoveSelectedFromSetButton);
            WireSetToolbarControl(SelectPickerResultsButton);
        }

        if (_focusedSearchBorder is not null)
            _focusedSearchBorder.BorderBrush = ThemeService.Brush("PrimaryBrush");
    }

    private void WireSetSearchChrome(Border host, TextBox box, FontIcon icon)
    {
        host.Background = _setInputBgBrush;
        host.BorderBrush = _setInputBorderBrush;
        icon.Foreground = _setPlaceholderFgBrush;
        box.Foreground = _setControlFgBrush;
        box.Resources["TextSecondaryBrush"] = _setPlaceholderFgBrush;
    }

    private void WireSetComboChrome(ComboBox combo)
    {
        combo.Background = _setControlBgBrush;
        combo.BorderBrush = _setControlBorderBrush;
        combo.Foreground = _setControlFgBrush;
        combo.Resources["ComboBoxBackground"] = _setControlBgBrush;
        combo.Resources["ComboBoxBackgroundPointerOver"] = _setControlHoverBgBrush;
        combo.Resources["ComboBoxBackgroundPressed"] = _setControlPressedBgBrush;
        combo.Resources["ComboBoxBackgroundDisabled"] = _setControlBgBrush;
        combo.Resources["ComboBoxBorderBrush"] = _setControlBorderBrush;
        combo.Resources["ComboBoxBorderBrushPointerOver"] = _setControlHoverBorderBrush;
        combo.Resources["ComboBoxBorderBrushPressed"] = _setControlHoverBorderBrush;
        combo.Resources["ComboBoxBorderBrushDisabled"] = _setControlBorderBrush;
        combo.Resources["ComboBoxForeground"] = _setControlFgBrush;
        combo.Resources["ComboBoxForegroundPointerOver"] = _setControlFgBrush;
        combo.Resources["ComboBoxForegroundPressed"] = _setControlFgBrush;
        combo.Resources["ComboBoxForegroundDisabled"] = _setPlaceholderFgBrush;
        combo.Resources["ComboBoxDropDownGlyphForeground"] = _setControlFgBrush;
        combo.Resources["ComboBoxDropDownGlyphForegroundPointerOver"] = _setControlFgBrush;
        combo.Resources["ComboBoxDropDownGlyphForegroundPressed"] = _setControlFgBrush;
        combo.Resources["ComboBoxDropDownGlyphForegroundDisabled"] = _setPlaceholderFgBrush;
    }

    private void WireSetToolbarControl(Control control)
    {
        control.Background = _setToolbarBtnBgBrush;
        control.BorderBrush = _setToolbarBtnBorderBrush;
        control.Foreground = _setControlFgBrush;
    }

    private Border? SearchBorderFor(object sender) => sender switch
    {
        var s when ReferenceEquals(s, SetDirectorySearch) => SetDirectorySearchBorder,
        var s when ReferenceEquals(s, SetPickerSearch) => SetPickerSearchBorder,
        var s when ReferenceEquals(s, SetSourceSearch) => SetSourceSearchBorder,
        _ => null
    };

    private void SetSearchBox_GotFocus(object sender, RoutedEventArgs e)
    {
        if (SearchBorderFor(sender) is { } host)
        {
            _focusedSearchBorder = host;
            host.BorderBrush = ThemeService.Brush("PrimaryBrush");
        }
    }

    private void SetSearchBox_LostFocus(object sender, RoutedEventArgs e)
    {
        if (SearchBorderFor(sender) is { } host)
        {
            if (ReferenceEquals(_focusedSearchBorder, host))
                _focusedSearchBorder = null;
            host.BorderBrush = _setInputBorderBrush;
        }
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
