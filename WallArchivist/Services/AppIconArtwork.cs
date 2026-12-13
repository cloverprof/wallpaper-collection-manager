using System.IO;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.Storage.Streams;

namespace WallArchivist.Services;

// Keep a normalized square to allow cropping again, even after the original file is moved.
internal sealed record AppIconArtwork(int Side, byte[] Pixels, BitmapImage Image, byte[] SourcePng)
{
    private static readonly string[] Extensions = [".source.png", ".png", ".ico"];

    internal static async Task<AppIconArtwork> LoadAsync(string path, bool saved = false)
    {
        var file = await StorageFile.GetFileFromPathAsync(Path.GetFullPath(path));
        using var stream = await file.OpenReadAsync();
        var decoder = await BitmapDecoder.CreateAsync(stream);
        var frame = await decoder.GetFrameAsync(0);
        if (file.FileType.Equals(".ico", StringComparison.OrdinalIgnoreCase))
        {
            for (uint i = 1; i < Math.Min(256, decoder.FrameCount); i++)
            {
                var next = await decoder.GetFrameAsync(i);
                if (next.PixelWidth > frame.PixelWidth) frame = next;
            }
        }
        if (frame.PixelWidth == 0 || frame.PixelHeight == 0) throw new InvalidDataException();
        double factor = Math.Min(1, 1024d / Math.Max(frame.PixelWidth, frame.PixelHeight));
        int w = Math.Max(1, (int)Math.Round(frame.PixelWidth * factor));
        int h = Math.Max(1, (int)Math.Round(frame.PixelHeight * factor));
        var data = await frame.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight,
            new BitmapTransform { ScaledWidth = (uint)w, ScaledHeight = (uint)h, InterpolationMode = BitmapInterpolationMode.Fant },
            ExifOrientationMode.RespectExifOrientation, ColorManagementMode.ColorManageToSRgb);
        if (frame.OrientedPixelWidth != frame.PixelWidth) (w, h) = (h, w);
        var pixels = data.DetachPixelData();
        int left = 0, top = 0, right = w - 1, bottom = h - 1;
        if (!saved)
        {
            left = w; top = h; right = bottom = -1;
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    if (pixels[(y * w + x) * 4 + 3] < 12) continue;
                    left = Math.Min(x, left); right = Math.Max(x, right);
                    top = Math.Min(y, top); bottom = Math.Max(y, bottom);
                }
            if (right < left || bottom < top) throw new InvalidDataException();
        }
        int width = right - left + 1, height = bottom - top + 1;
        int side = Math.Max(width, height);
        byte[] square = new byte[side * side * 4];
        for (int y = 0; y < height; y++)
            System.Buffer.BlockCopy(pixels, ((top + y) * w + left) * 4, square,
                (((side - height) / 2 + y) * side + (side - width) / 2) * 4, width * 4);
        var normalized = await ThemeArtwork.EncodeAsync(new WallpaperFrame(side, side, square));
        return new(side, square, normalized.Image, normalized.Png!);
    }

    private static async Task<byte[]> EncodeAsync(byte[] pixels, int side, int size)
    {
        using var stream = new InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight, (uint)side, (uint)side, 96, 96, pixels);
        encoder.BitmapTransform.ScaledWidth = encoder.BitmapTransform.ScaledHeight = (uint)size;
        encoder.BitmapTransform.InterpolationMode = BitmapInterpolationMode.Fant;
        await encoder.FlushAsync();
        using var reader = new DataReader(stream.GetInputStreamAt(0));
        var bytes = new byte[checked((int)stream.Size)];
        await reader.LoadAsync((uint)bytes.Length);
        reader.ReadBytes(bytes);
        return bytes;
    }

    internal async Task StageAsync(string directory, IconCrop crop)
    {
        int size = Math.Clamp((int)Math.Round(Side * 100d / crop.Zoom), 1, Side);
        int Start(int shift) => Math.Clamp((int)Math.Round((Side - size) / 2d - shift * size / 1000d), 0, Side - size);
        int left = Start(crop.X), top = Start(crop.Y);
        byte[] square = new byte[size * size * 4];
        for (int y = 0; y < size; y++)
            System.Buffer.BlockCopy(Pixels, ((top + y) * Side + left) * 4, square, y * size * 4, size * 4);
        if (!Enumerable.Range(0, size * size).Any(i => square[4 * i + 3] >= 12))
            throw new InvalidDataException(UiText.Get("取景范围是透明的，请重新取景。"));

        int[] sizes = [16, 20, 24, 28, 30, 32, 36, 40, 42, 48, 60, 64, 96, 128, 256];
        var frames = new List<byte[]>();
        foreach (int s in sizes) frames.Add(await EncodeAsync(square, size, s));
        using var output = new MemoryStream();
        using var writer = new BinaryWriter(output);
        writer.Write((ushort)0); writer.Write((ushort)1); writer.Write((ushort)sizes.Length);
        int offset = 6 + sizes.Length * 16;
        for (int i = 0; i < sizes.Length; i++)
        {
            writer.Write((byte)(sizes[i] % 256)); writer.Write((byte)(sizes[i] % 256));
            writer.Write((ushort)0); writer.Write((ushort)1); writer.Write((ushort)32);
            writer.Write(frames[i].Length); writer.Write(offset);
            offset += frames[i].Length;
        }
        foreach (var frame in frames) writer.Write(frame);
        Directory.CreateDirectory(directory);
        var created = new List<string>();
        void Stage(string ext, byte[] data)
        {
            string path = crop.PathIn(directory, ext);
            using var target = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
            created.Add(path);
            target.Write(data);
        }
        try
        {
            Stage(".source.png", SourcePng);
            Stage(".png", frames[^1]);
            Stage(".ico", output.ToArray());
        }
        catch
        {
            foreach (var file in created) Remove(file);
            throw;
        }
    }

    internal static void Discard(IconCrop? icon, string directory)
    {
        if (icon is null) return;
        foreach (string extension in Extensions) Remove(icon.PathIn(directory, extension));
    }

    private static void Remove(string path)
    {
        try { File.Delete(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        { System.Diagnostics.Debug.WriteLine(e); }
    }
}
