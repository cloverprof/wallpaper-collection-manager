using System.IO;
using Windows.Storage.Streams;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics.Imaging;
using Windows.Storage;

namespace WallArchivist.Services;

// Frame selection is shared with catalog previews. Keep just a single static, metadata-free
// frame locally so a change of subscription, path or playback settings cannot change the skin.
internal sealed record ThemeArtwork(string Id, string Tint, double Aspect, BitmapImage Image, byte[] Png, bool FromEngine = false)
{
    internal static async Task<ThemeArtwork> ImportAsync(string path)
    {
        var file = await StorageFile.GetFileFromPathAsync(Path.GetFullPath(path));
        using var input = await file.OpenReadAsync();
        return await DecodeAsync(input);
    }

    internal static async Task<ThemeArtwork> DecodeAsync(IRandomAccessStream input)
    {
        var decoder = await BitmapDecoder.CreateAsync(input);
        var frame = await decoder.GetFrameAsync(0);
        if (decoder.FrameCount > 1 && await ContactSheetExporter.IsNearlyBlankAsync(frame))
        {
            uint count = decoder.FrameCount;
            uint[] indices = [1, count / 4, count / 2, count - 1];
            foreach (var index in indices.Distinct().Where(i => i > 0))
            {
                var candidate = await decoder.GetFrameAsync(index);
                if (candidate.PixelWidth == frame.PixelWidth && candidate.PixelHeight == frame.PixelHeight &&
                    !await ContactSheetExporter.IsNearlyBlankAsync(candidate)) { frame = candidate; break; }
            }
        }

        if (frame.PixelWidth == 0 || frame.PixelHeight == 0) throw new InvalidDataException();
        double scale = Math.Min(1, Math.Min(3840d / frame.OrientedPixelWidth, 2160d / frame.OrientedPixelHeight));
        uint w = Math.Max(1, (uint)Math.Round(frame.PixelWidth * scale));
        uint h = Math.Max(1, (uint)Math.Round(frame.PixelHeight * scale));
        var data = await frame.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight,
            new BitmapTransform { ScaledWidth = w, ScaledHeight = h, InterpolationMode = BitmapInterpolationMode.Fant },
            ExifOrientationMode.RespectExifOrientation, ColorManagementMode.ColorManageToSRgb);
        if (frame.OrientedPixelWidth != frame.PixelWidth) (w, h) = (h, w);
        return await EncodeAsync(new WallpaperFrame((int)w, (int)h, data.DetachPixelData()));
    }

    internal static async Task<ThemeArtwork> EncodeAsync(WallpaperFrame frame)
    {
        var pixels = frame.Pixels;
        uint w = (uint)frame.Width, h = (uint)frame.Height;
        string tint = SampleTint(pixels);

        using var stream = new InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight, w, h, 96, 96, pixels);
        await encoder.FlushAsync();
        stream.Seek(0);
        var image = new BitmapImage { AutoPlay = false };
        await image.SetSourceAsync(stream);
        using var reader = new DataReader(stream.GetInputStreamAt(0));
        var bytes = new byte[checked((int)stream.Size)];
        await reader.LoadAsync((uint)bytes.Length);
        reader.ReadBytes(bytes);
        return new(Guid.NewGuid().ToString("N"), tint, (double)w / h, image, bytes);
    }

    private static string SampleTint(byte[] bgra)
    {
        // Quantize to 4 levels per channel. Prefer a frequently occurring, colorful midtone
        // over bright highlights or black letterboxing. Keep neutral photos neutral.
        var weights = new long[64];
        var sums = new long[64, 3];
        int stride = Math.Max(1, bgra.Length / 4 / 32000);
        for (int i = 0; i < bgra.Length; i += stride * 4)
        {
            if (bgra[i + 3] < 128) continue;
            int b = bgra[i], g = bgra[i + 1], r = bgra[i + 2];
            int bin = (r >> 6) * 16 + (g >> 6) * 4 + (b >> 6);
            int high = Math.Max(r, Math.Max(g, b)), low = Math.Min(r, Math.Min(g, b));
            int vote = (high - low + 12) * (Math.Min(high, 255 - low) + 10);
            weights[bin] += vote;
            for (int c = 0; c < 3; c++) sums[bin, c] += bgra[i + 2 - c] * vote;
        }
        int winner = Array.IndexOf(weights, weights.Max());
        if (weights[winner] == 0) return "728DA2";
        return string.Concat(Enumerable.Range(0, 3).Select(c => (sums[winner, c] / weights[winner]).ToString("X2")));
    }

    internal void Save(string directory, AppearanceSettings next, string? previous)
    {
        Directory.CreateDirectory(directory);
        string path = AppearanceSettings.ArtworkPath(directory, Id);
        var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
        try
        {
            using (output) output.Write(Png);
            next.Save(directory);
        }
        catch { File.Delete(path); throw; }
        if (previous is null || previous == Id) return;
        try { File.Delete(AppearanceSettings.ArtworkPath(directory, previous)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Debug.WriteLine(e.Message);
        }
    }
}
