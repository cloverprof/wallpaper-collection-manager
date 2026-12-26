using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using WallArchivist.Services;
using Windows.Graphics.Imaging;
using Windows.UI;

namespace WallArchivist.Views;

internal sealed partial class WallpaperNamingDialog
{
    private const int PreviewLimit = 8;
    private const int PreviewThumbDip = 32;
    private const int PreviewDecodeWidthPx = 64;
    private const ulong MaxPreviewGifBytes = 32UL * 1024 * 1024;

    private readonly List<Image> _trackedPreviewImages = [];
    private CancellationTokenSource? _previewDecodeCts;
    private int _previewGeneration;
    private bool _dialogClosed;

    private SolidColorBrush _cardBrush = new(Color.FromArgb(200, 20, 27, 38));
    private SolidColorBrush _borderBrush = new(Color.FromArgb(62, 255, 255, 255));
    private SolidColorBrush _primaryBrush = new(Color.FromArgb(255, 245, 247, 251));
    private SolidColorBrush _secondaryBrush = new(Color.FromArgb(184, 245, 247, 251));
    private SolidColorBrush _accentBrush = new(Color.FromArgb(255, 245, 247, 251));
    private SolidColorBrush _thumbFallbackBrush = new(Color.FromArgb(40, 128, 128, 128));
    private CornerRadius _cardCornerRadius = new(10);
    private Stretch _previewStretch = Stretch.Uniform;

    private void RefreshThemeTokens()
    {
        var theme = ThemeService.Active;
        var palette = WindowMaterialHelper.ComputeSurfacePalette(
            WindowMaterialHelper.CaptureSecondaryThemeSignature(theme));
        var cardColor = WindowMaterialHelper.ToWinUiColor(palette.Card);
        var borderColor = WindowMaterialHelper.ToWinUiColor(palette.BorderHairline);
        var ink = WindowMaterialHelper.ToWinUiColor(palette.TextPrimary);
        var secondaryColor = WindowMaterialHelper.ToWinUiColor(palette.TextSecondary);
        var accent = theme.AccentColor;
        if (accent.A == 0 && ThemeService.Brush("PrimaryBrush") is SolidColorBrush primaryBrush && primaryBrush.Color.A > 0)
            accent = primaryBrush.Color;
        if (accent.A == 0)
            accent = ink;

        WindowMaterialHelper.SetBrushColor(_cardBrush, cardColor);
        WindowMaterialHelper.SetBrushColor(_borderBrush, borderColor);
        WindowMaterialHelper.SetBrushColor(_primaryBrush, ink);
        WindowMaterialHelper.SetBrushColor(_secondaryBrush, secondaryColor);
        WindowMaterialHelper.SetBrushColor(_accentBrush, accent);
        WindowMaterialHelper.SetBrushColor(_thumbFallbackBrush, WindowMaterialHelper.ToWinUiColor(palette.PanelSubtle));

        _previewStretch = Stretch.Uniform;
        if (Application.Current?.Resources.TryGetValue("CardCornerRadius", out var radiusRes) == true)
        {
            if (radiusRes is CornerRadius cr) _cardCornerRadius = cr;
            else if (radiusRes is double d) _cardCornerRadius = new CornerRadius(d);
        }
        else
        {
            _cardCornerRadius = new CornerRadius(10);
        }
    }

    private CancellationToken ResetPreviewDecodeScope(out int generation)
    {
        CancelPreviewDecodes();
        ClearTrackedPreviewImages();
        generation = _previewGeneration;
        _previewDecodeCts = new CancellationTokenSource();
        return _previewDecodeCts.Token;
    }

    private void CancelPreviewDecodes()
    {
        _previewGeneration++;
        try { _previewDecodeCts?.Cancel(); }
        catch (ObjectDisposedException) { }
        try { _previewDecodeCts?.Dispose(); }
        catch (ObjectDisposedException) { }
        _previewDecodeCts = null;
    }

    private void ClearTrackedPreviewImages()
    {
        foreach (var img in _trackedPreviewImages)
        {
            try { img.Source = null; }
            catch (Exception ex) when (ex is COMException or InvalidOperationException) { }
        }
        _trackedPreviewImages.Clear();
    }

    private void DisposePreviewResources()
    {
        if (_dialogClosed) return;
        _dialogClosed = true;
        CancelPreviewDecodes();
        ClearTrackedPreviewImages();
    }

    private Border BuildPreviewCard(TextBlock heading, UIElement summaryElement, StackPanel listHost)
    {
        heading.FontSize = 13;
        heading.FontWeight = FontWeights.SemiBold;
        var body = new StackPanel { Spacing = 8 };
        body.Children.Add(heading);
        body.Children.Add(summaryElement);
        body.Children.Add(listHost);
        return new Border
        {
            Background = _cardBrush,
            BorderBrush = _borderBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = _cardCornerRadius,
            Padding = new Thickness(12),
            VerticalAlignment = VerticalAlignment.Top,
            Child = body
        };
    }

    private void RenderPreviewRows(
        StackPanel host,
        IReadOnlyList<(string? PreviewPath, string Before, string After)> entries,
        int totalCount)
    {
        var token = ResetPreviewDecodeScope(out int generation);
        host.Children.Clear();

        if (entries.Count == 0)
        {
            host.Children.Add(new TextBlock
            {
                Text = UiText.Get("暂无可预览壁纸"),
                FontSize = 12,
                Foreground = _secondaryBrush
            });
            return;
        }

        int takeCount = Math.Min(PreviewLimit, entries.Count);
        for (int i = 0; i < takeCount; i++)
        {
            var (previewPath, before, after) = entries[i];
            host.Children.Add(BuildDiffPreviewRow(previewPath, before, after, generation, token));
        }

        if (totalCount > PreviewLimit)
        {
            host.Children.Add(new TextBlock
            {
                Text = UiText.Format($"…共 {totalCount:N0} 项"),
                FontSize = 12,
                Foreground = _secondaryBrush,
                Margin = new Thickness(0, 2, 0, 0)
            });
        }
    }

    private Grid BuildDiffPreviewRow(
        string? previewPath,
        string before,
        string after,
        int generation,
        CancellationToken token)
    {
        var row = new Grid { ColumnSpacing = 10 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(PreviewThumbDip) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var placeholder = new FontIcon
        {
            Glyph = "\uE91B",
            FontSize = 13,
            Foreground = _secondaryBrush,
            Opacity = 0.65,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        var image = new Image
        {
            Width = PreviewThumbDip,
            Height = PreviewThumbDip,
            Stretch = _previewStretch
        };
        _trackedPreviewImages.Add(image);

        var thumb = new Border
        {
            Width = PreviewThumbDip,
            Height = PreviewThumbDip,
            CornerRadius = new CornerRadius(4),
            Background = _thumbFallbackBrush,
            VerticalAlignment = VerticalAlignment.Center,
            Child = new Grid { Children = { placeholder, image } }
        };

        if (!string.IsNullOrWhiteSpace(previewPath) && File.Exists(previewPath))
            _ = LoadPreviewThumbnailAsync(image, placeholder, previewPath, generation, token);

        var diffText = BuildDiffTextBlock(before, after);
        var beforeText = new TextBlock
        {
            Text = before,
            FontSize = 12,
            Foreground = _secondaryBrush,
            MaxLines = 1,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        ToolTipService.SetToolTip(beforeText, before);
        ToolTipService.SetToolTip(diffText, after);

        var textCol = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
        textCol.Children.Add(beforeText);
        textCol.Children.Add(diffText);

        row.Children.Add(thumb);
        Grid.SetColumn(textCol, 1);
        row.Children.Add(textCol);
        return row;
    }

    private TextBlock BuildDiffTextBlock(string before, string after)
    {
        var (prefix, changed, suffix) = ComputeDiffSegments(before, after);
        bool hasChange = !string.Equals(before, after, StringComparison.Ordinal);
        var tb = new TextBlock
        {
            FontSize = 13,
            Foreground = _primaryBrush,
            MaxLines = 2,
            TextWrapping = TextWrapping.Wrap,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        tb.Inlines.Add(new Run
        {
            Text = "→ ",
            Foreground = hasChange ? _accentBrush : _secondaryBrush,
            FontWeight = hasChange ? FontWeights.SemiBold : FontWeights.Normal
        });
        if (prefix.Length > 0)
            tb.Inlines.Add(new Run { Text = prefix, Foreground = _primaryBrush });
        if (changed.Length > 0)
            tb.Inlines.Add(new Run { Text = changed, Foreground = _accentBrush, FontWeight = FontWeights.SemiBold });
        if (suffix.Length > 0)
            tb.Inlines.Add(new Run { Text = suffix, Foreground = _primaryBrush });
        return tb;
    }

    internal static (string Prefix, string Changed, string Suffix) ComputeDiffSegments(string before, string after)
    {
        if (string.IsNullOrEmpty(after))
            return ("", "", "");
        if (string.IsNullOrEmpty(before) || string.Equals(before, after, StringComparison.Ordinal))
            return (after, "", "");

        int minLen = Math.Min(before.Length, after.Length);
        int prefixLen = 0;
        while (prefixLen < minLen && before[prefixLen] == after[prefixLen])
            prefixLen++;

        int suffixLen = 0;
        int maxSuffix = minLen - prefixLen;
        while (suffixLen < maxSuffix
            && before[before.Length - 1 - suffixLen] == after[after.Length - 1 - suffixLen])
            suffixLen++;

        int changedLen = after.Length - prefixLen - suffixLen;
        if (changedLen <= 0)
            return (after, "", "");

        return (
            after[..prefixLen],
            after.Substring(prefixLen, changedLen),
            suffixLen > 0 ? after[(after.Length - suffixLen)..] : "");
    }

    private async Task LoadPreviewThumbnailAsync(
        Image image,
        FontIcon placeholder,
        string path,
        int generation,
        CancellationToken token)
    {
        try
        {
            if (token.IsCancellationRequested || _dialogClosed || generation != _previewGeneration)
                return;

            if (path.EndsWith(".gif", StringComparison.OrdinalIgnoreCase))
            {
                var wb = await DecodeGifFirstFrameAsync(path, PreviewDecodeWidthPx, token);
                if (wb is null || token.IsCancellationRequested || _dialogClosed || generation != _previewGeneration)
                    return;
                image.Source = wb;
                placeholder.Visibility = Visibility.Collapsed;
                return;
            }

            var bmp = new BitmapImage
            {
                DecodePixelWidth = PreviewDecodeWidthPx,
                DecodePixelType = DecodePixelType.Physical,
                CreateOptions = BitmapCreateOptions.IgnoreImageCache
            };
            bmp.ImageOpened += (_, _) =>
            {
                if (!_dialogClosed && generation == _previewGeneration)
                    placeholder.Visibility = Visibility.Collapsed;
            };
            bmp.UriSource = new Uri(path);
            if (!token.IsCancellationRequested && !_dialogClosed && generation == _previewGeneration)
                image.Source = bmp;
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or UnauthorizedAccessException or COMException or ArgumentException or NotSupportedException)
        {
            // Keep placeholder gracefully on cancellation or unreadable image.
        }
    }

    private static async Task<WriteableBitmap?> DecodeGifFirstFrameAsync(string path, int targetWidth, CancellationToken token)
    {
        var fi = new FileInfo(path);
        if (!fi.Exists || !NativeImageStreamGuard.IsReadableSize((ulong)fi.Length, MaxPreviewGifBytes))
            return null;

        using var ras = await ThemeArtwork.OpenNativeReadStreamAsync(path, token);
        token.ThrowIfCancellationRequested();
        if (!NativeImageStreamGuard.IsReadableSize(ras.Size, MaxPreviewGifBytes))
            return null;

        var decoder = await BitmapDecoder.CreateAsync(BitmapDecoder.GifDecoderId, ras);
        token.ThrowIfCancellationRequested();
        if (decoder.FrameCount == 0 || decoder.PixelWidth == 0 || decoder.PixelHeight == 0)
            return null;

        uint scaledW = Math.Max(1u, Math.Min((uint)Math.Max(1, targetWidth), decoder.PixelWidth));
        uint scaledH = Math.Max(1u, (uint)Math.Round(decoder.PixelHeight * ((double)scaledW / decoder.PixelWidth)));
        var frame = await decoder.GetFrameAsync(0);
        token.ThrowIfCancellationRequested();
        var pixels = await frame.GetPixelDataAsync(
            BitmapPixelFormat.Bgra8,
            BitmapAlphaMode.Premultiplied,
            new BitmapTransform
            {
                ScaledWidth = scaledW,
                ScaledHeight = scaledH,
                InterpolationMode = BitmapInterpolationMode.Fant
            },
            ExifOrientationMode.IgnoreExifOrientation,
            ColorManagementMode.DoNotColorManage);

        byte[] bgra = pixels.DetachPixelData();
        if (token.IsCancellationRequested)
            return null;

        var wb = new WriteableBitmap((int)scaledW, (int)scaledH);
        using (var pixelStream = wb.PixelBuffer.AsStream())
            await pixelStream.WriteAsync(bgra, 0, bgra.Length, token);
        wb.Invalidate();
        return wb;
    }
}
