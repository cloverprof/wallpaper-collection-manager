using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using WallArchivist.Classification;
using WallArchivist.Services;
using Windows.Graphics.Imaging;
using Windows.UI;
using static WallArchivist.Views.WindowMaterialHelper;

namespace WallArchivist.Views;

internal static class ReviewSetVisuals
{
    internal static readonly Color DefaultCoverBadgeBackgroundColor = Color.FromArgb(0xB3, 0x0A, 0x0F, 0x18);
    internal static readonly Color DefaultCoverBadgeForegroundColor = Color.FromArgb(0xFF, 0xF2, 0xF6, 0xFC);
    private static readonly ConditionalWeakTable<Image, CancellationTokenSource> s_imageLoads = new();

    internal static SecondaryGlassSurfacePalette CapturePalette()
    {
        var theme = ThemeService.Active;
        bool highContrast = theme.IsHighContrast;
        var signature = WindowMaterialHelper.CaptureSecondaryThemeSignature(theme);
        if (highContrast || theme.Glass.Attached)
        {
            signature = signature with
            {
                Material = signature.Material with
                {
                    Translucent = !highContrast && theme.Translucent,
                    LiveGlassAttached = !highContrast && theme.Glass.Attached
                }
            };
        }
        return WindowMaterialHelper.ComputeSurfacePalette(signature);
    }

    internal static Color ResolveCardColor(SecondaryGlassSurfacePalette palette, bool highContrast) =>
        highContrast ? ThemeService.Brush("BackgroundBrush").Color : ToWinUiColor(palette.Card);

    internal static Color ResolveSecondaryMetaColor(SecondaryGlassSurfacePalette palette, bool highContrast) =>
        highContrast
            ? ThemeService.Brush("TextSecondaryBrush").Color
            : ToWinUiColor(palette.IsLight ? CardLayoutSpec.FooterDarkInkMeta : CardLayoutSpec.FooterLightInkMeta);

    internal static Color ResolveCoverBadgeBackgroundColor(bool highContrast) =>
        highContrast ? ThemeService.Brush("BackgroundBrush").Color : DefaultCoverBadgeBackgroundColor;

    internal static Color ResolveCoverBadgeForegroundColor(bool highContrast) =>
        highContrast ? ThemeService.Brush("TextPrimaryBrush").Color : DefaultCoverBadgeForegroundColor;

    internal static Color ResolveHoverBorderColor(SecondaryGlassSurfacePalette palette, bool highContrast) =>
        highContrast
            ? ThemeService.Brush("TextPrimaryBrush").Color
            : ToWinUiColor(palette.IsLight ? CardLayoutSpec.HoverBorderLight : CardLayoutSpec.HoverBorderDark);

    internal static SolidColorBrush ResolveCardBrush() =>
        new(ResolveCardColor(CapturePalette(), ThemeService.Active.IsHighContrast));

    internal static SolidColorBrush ResolveSecondaryMetaBrush() =>
        new(ResolveSecondaryMetaColor(CapturePalette(), ThemeService.Active.IsHighContrast));

    internal static Brush ResolveCoverBadgeBackgroundBrush() =>
        TryResourceBrush("CoverBadgeBackground")
        ?? new SolidColorBrush(ResolveCoverBadgeBackgroundColor(ThemeService.Active.IsHighContrast));

    internal static Brush ResolveCoverBadgeForegroundBrush() =>
        TryResourceBrush("CoverBadgeForeground")
        ?? new SolidColorBrush(ResolveCoverBadgeForegroundColor(ThemeService.Active.IsHighContrast));

    internal static Brush ResolveHoverBorderBrush() =>
        TryResourceBrush("HoverHairlineBrush")
        ?? new SolidColorBrush(ResolveHoverBorderColor(CapturePalette(), ThemeService.Active.IsHighContrast));

    internal static CornerRadius ResolveCardCornerRadius() =>
        TryResource("CardCornerRadius") is CornerRadius cr ? cr : new CornerRadius(10);

    internal static CornerRadius ResolveBadgeCornerRadius() =>
        TryResource("BadgeCornerRadius") is CornerRadius cr ? cr : new CornerRadius(4);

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
        image.Stretch = Stretch.Uniform;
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

    internal static async Task<WriteableBitmap?> DecodeSingleGifFrameAsync(
        string fullPath,
        int maxWidth,
        CancellationToken cancellationToken,
        bool namingPreview = false)
    {
        // Decode single frame on thread pool so the native StorageFile stream closes immediately
        // before copying premultiplied BGRA8 pixels directly into WriteableBitmap (zero PNG re-encode).
        using var softwareBitmap = await Task.Run(async () =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            ulong limit = namingPreview ? NativeImageStreamGuard.PreviewMaxImageBytes : NativeImageStreamGuard.DefaultMaxImageBytes;
            if (namingPreview && !NativeImageStreamGuard.IsReadableSize((ulong)new FileInfo(fullPath).Length, limit))
                return null;
            using var fileStream = await ThemeArtwork.OpenNativeReadStreamAsync(fullPath, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (!NativeImageStreamGuard.IsReadableSize(fileStream.Size, limit))
                return null;

            var decoder = await BitmapDecoder.CreateAsync(BitmapDecoder.GifDecoderId, fileStream)
                .AsTask().ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (decoder.FrameCount == 0) return null;

            var frame = await decoder.GetFrameAsync(0).AsTask().ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            // Naming previews preserve the GIF canvas, even when frame 0 is a sub-rectangle.
            uint width = namingPreview ? decoder.PixelWidth : frame.PixelWidth;
            uint height = namingPreview ? decoder.PixelHeight : frame.PixelHeight;
            if (width == 0 || height == 0) return null;

            double scale = Math.Min(1.0, (double)Math.Max(32, maxWidth) / width);
            uint outW = Math.Max(1u, (uint)Math.Round(width * scale));
            uint outH = Math.Max(1u, (uint)Math.Round(height * scale));
            var transform = new BitmapTransform
            {
                ScaledWidth = outW,
                ScaledHeight = outH,
                InterpolationMode = namingPreview ? BitmapInterpolationMode.Fant : BitmapInterpolationMode.Linear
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

        if (softwareBitmap.PixelWidth <= 0 || softwareBitmap.PixelHeight <= 0) return null;

        var bitmap = new WriteableBitmap(softwareBitmap.PixelWidth, softwareBitmap.PixelHeight);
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
            parts.Add(MetricFormat.Size(wallpaper.CachedDiskBytes).FullText);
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
    private readonly SolidColorBrush _setCardBrush = new();
    private readonly SolidColorBrush _setSecondaryMetaBrush = new();
    private readonly SolidColorBrush _setControlBgBrush = new();
    private readonly SolidColorBrush _setControlBorderBrush = new();
    private readonly SolidColorBrush _setControlHoverBgBrush = new();
    private readonly SolidColorBrush _setControlHoverBorderBrush = new();
    private readonly SolidColorBrush _setControlPressedBgBrush = new();
    private readonly SolidColorBrush _setControlFgBrush = new();
    private readonly SolidColorBrush _setPlaceholderFgBrush = new();
    private readonly SolidColorBrush _setToolbarBtnBgBrush = new();
    private readonly SolidColorBrush _setToolbarBtnBorderBrush = new();
    private LinearGradientBrush? _setsGlassRimBrush;
    private LinearGradientBrush? _setsTopScrimBrush;
    private LinearGradientBrush? _setsBottomScrimBrush;
    private TextShadowHelper? _setsTextShadowHelper;
    private bool _setChromeWired;
    private bool _setsPaletteTranslucent;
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
        if (_isDisposed || App.Current.IsExiting) return;
        DirectoryEmptyCard.Background = _setCardBrush;
        DirectoryEmptyCard.CornerRadius = ReviewSetVisuals.ResolveCardCornerRadius();
        DirectoryEmptyIcon.Foreground = _setSecondaryMetaBrush;
        ApplySetsChromeTheme();
    }

    private void ApplySetsChromeTheme()
    {
        if (_isDisposed || App.Current.IsExiting) return;
        var theme = ThemeService.Active;
        bool light = theme.Mode == ElementTheme.Light;
        bool highContrast = theme.IsHighContrast;
        var palette = ReviewSetVisuals.CapturePalette();
        var text = ThemeService.Brush("TextPrimaryBrush").Color;
        var meta = ThemeService.Brush("TextSecondaryBrush").Color;
        var surface = ThemeService.Brush("SurfaceBrush").Color;
        var border = ThemeService.Brush("BorderBrush").Color;
        Color input = surface, hover = surface, pressed = surface, hoverBorder = border;
        Color toolbar = default, toolbarBorder = default;

        if (highContrast)
        {
            input = toolbar = ThemeService.Brush("BackgroundBrush").Color;
            border = hoverBorder = toolbarBorder = text;
        }
        else if (light)
        {
            if (theme.Translucent)
            {
                input = Color.FromArgb(0xC2, 255, 255, 255);
                toolbar = Color.FromArgb(0x88, 255, 255, 255);
                toolbarBorder = Color.FromArgb(0x22, 0, 0, 0);
            }
            border = Color.FromArgb(0x26, 0, 0, 0);
            hover = Color.FromArgb(0xD8, 255, 255, 255);
            hoverBorder = Color.FromArgb(0x3A, 0, 0, 0);
            pressed = Color.FromArgb(0xE8, 0xF4, 0xF6, 0xFA);
        }
        else if (theme.Translucent)
        {
            // Keep both resting surfaces fully transparent at zero.
            int opacity = Math.Clamp(theme.Current.Surface, 0, 100);
            byte alpha = (byte)Math.Round(opacity * 2.16);
            input = Color.FromArgb(alpha, 0x08, 0x0D, 0x16);
            border = Color.FromArgb(0x56, 255, 255, 255);
            hover = Color.FromArgb((byte)Math.Min(232, alpha + 24), 0x0E, 0x17, 0x26);
            hoverBorder = Color.FromArgb(0x78, 255, 255, 255);
            pressed = Color.FromArgb((byte)Math.Min(240, alpha + 40), 0x06, 0x0B, 0x14);
            toolbar = Color.FromArgb((byte)Math.Round(opacity * 2.10), 0x08, 0x0D, 0x16);
            toolbarBorder = Color.FromArgb(0x54, 255, 255, 255);
            text = Color.FromArgb(255, 0xF5, 0xF9, 255);
            meta = Color.FromArgb(0xDC, 0xDE, 0xE8, 0xF7);
        }
        else
        {
            static byte Lift(byte channel) => (byte)Math.Min(255, channel + 12);
            hover = Color.FromArgb(255, Lift(surface.R), Lift(surface.G), Lift(surface.B));
        }

        WindowMaterialHelper.SetBrushColor(_setCardBrush, ReviewSetVisuals.ResolveCardColor(palette, highContrast));
        WindowMaterialHelper.SetBrushColor(_setSecondaryMetaBrush, ReviewSetVisuals.ResolveSecondaryMetaColor(palette, highContrast));
        WindowMaterialHelper.SetBrushColor(_setControlBgBrush, input);
        WindowMaterialHelper.SetBrushColor(_setControlBorderBrush, border);
        WindowMaterialHelper.SetBrushColor(_setControlHoverBgBrush, hover);
        WindowMaterialHelper.SetBrushColor(_setControlHoverBorderBrush, hoverBorder);
        WindowMaterialHelper.SetBrushColor(_setControlPressedBgBrush, pressed);
        WindowMaterialHelper.SetBrushColor(_setToolbarBtnBgBrush, toolbar);
        WindowMaterialHelper.SetBrushColor(_setToolbarBtnBorderBrush, toolbarBorder);
        WindowMaterialHelper.SetBrushColor(_setControlFgBrush, text);
        WindowMaterialHelper.SetBrushColor(_setPlaceholderFgBrush, meta);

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
            WireSetToolbarControl(NewSetButton);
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

        DirectoryEmptyCard.BorderBrush = WindowMaterialHelper.UpdateGlassRimBrush(
            ref _setsGlassRimBrush,
            palette.IsTranslucent,
            palette.IsLight,
            _setControlBorderBrush);
        _setsPaletteTranslucent = palette.IsTranslucent;
        SetsTopScrim.Background = UpdateFeatheredHeroScrimBrush(ref _setsTopScrimBrush, palette);
        SetsBottomScrim.Background = WindowMaterialHelper.UpdateAdaptiveTextScrimBrush(
            ref _setsBottomScrimBrush,
            palette,
            bottomToTop: true);
        UpdateSetsBottomScrimVisibility();
        var readability = WindowMaterialHelper.ComputeSecondaryReadability(theme, palette);
        if (!_isUnloaded && SetsRootGrid.XamlRoot is not null)
        {
            WindowMaterialHelper.ApplyReadabilityTextShadows(
                ref _setsTextShadowHelper,
                SetsRootGrid,
                "WallpaperSetsTextShadowHost",
                readability,
                [ImportSourceLocation, ImportRulesSummary, PickedCount, SetStatusText]);
        }
    }

    private void UpdateSetsBottomScrimVisibility()
    {
        if (SetsBottomScrim is null) return;
        bool needBottomScrim = _setsPaletteTranslucent
            && (SetStatusText.Visibility == Visibility.Visible || _page != Page.Directory);
        SetsBottomScrim.Visibility = needBottomScrim ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>
    /// Smooth 64px eased alpha-feathered transition gradient (α=0 at top edge and α=0 at bottom edge)
    /// so the hero photo melts cleanly into the translucent glass backdrop with zero hard horizontal seam at y≈190.
    /// </summary>
    private static Brush? UpdateFeatheredHeroScrimBrush(
        ref LinearGradientBrush? cached,
        SecondaryGlassSurfacePalette palette)
    {
        if (!palette.IsTranslucent)
            return null;

        byte peak = palette.IsLight ? (byte)24 : (byte)36;
        byte r = palette.IsLight ? (byte)248 : (byte)10;
        byte g = palette.IsLight ? (byte)250 : (byte)14;
        byte b = palette.IsLight ? (byte)253 : (byte)22;

        ReadOnlySpan<(double Offset, double Weight)> stops =
        [
            (0.00, 0.00),
            (0.18, 0.35),
            (0.38, 1.00),
            (0.64, 0.52),
            (0.84, 0.14),
            (1.00, 0.00)
        ];

        if (cached is null || cached.GradientStops.Count != stops.Length)
        {
            cached = new LinearGradientBrush
            {
                StartPoint = new Windows.Foundation.Point(0, 0),
                EndPoint = new Windows.Foundation.Point(0, 1)
            };
            for (int i = 0; i < stops.Length; i++)
            {
                byte alpha = (byte)Math.Round(peak * stops[i].Weight);
                cached.GradientStops.Add(new GradientStop
                {
                    Offset = stops[i].Offset,
                    Color = Color.FromArgb(alpha, r, g, b)
                });
            }
            return cached;
        }

        for (int i = 0; i < stops.Length; i++)
        {
            var stop = cached.GradientStops[i];
            byte alpha = (byte)Math.Round(peak * stops[i].Weight);
            var nextColor = Color.FromArgb(alpha, r, g, b);
            if (stop.Offset != stops[i].Offset) stop.Offset = stops[i].Offset;
            if (stop.Color != nextColor) stop.Color = nextColor;
        }
        return cached;
    }

    private void WireSetSearchChrome(Border host, TextBox box, FontIcon icon)
    {
        host.Background = _setControlBgBrush;
        host.BorderBrush = _setControlBorderBrush;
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
            host.BorderBrush = _setControlBorderBrush;
        }
    }

    private void SetDetail_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is TextBlock detail)
            detail.Foreground = _setSecondaryMetaBrush;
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
        image.Stretch = Stretch.Uniform;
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
        var stretch = Stretch.Uniform;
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
