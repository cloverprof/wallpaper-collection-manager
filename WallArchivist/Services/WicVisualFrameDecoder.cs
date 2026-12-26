using System.Buffers;
using System.Collections.Concurrent;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Channels;

namespace WallArchivist.Services;

/// <summary>
/// Thread-local native WIC COM decoder producing 224x224 center-cropped BGRA8 frames directly into
/// caller-supplied/pooled buffers with zero WinRT StorageFile IPC and zero per-wallpaper LOH allocations.
/// </summary>
internal static class WicVisualFrameDecoder
{
    internal const int TargetDimension = 224;
    internal const int FrameByteLength = TargetDimension * TargetDimension * 4; // 200,704 bytes

    internal sealed class DecodeSession : IDisposable
    {
        private IWICImagingFactory? _factory;
        private bool _disposed;

        internal DecodeSession()
        {
            _factory = CreateWicFactory();
        }

        internal bool IsAvailable => !_disposed && _factory is not null;

        /// <summary>
        /// Decodes frame 0 of <paramref name="previewPath"/> into <paramref name="destinationBgra"/>
        /// (at least <see cref="FrameByteLength"/> bytes), scaling shortest edge to 224px, honoring EXIF
        /// orientation, and center-cropping to 224x224 BGRA8.
        /// </summary>
        internal bool TryDecodeCenterCrop224(string? previewPath, byte[] destinationBgra)
        {
            if (_disposed || _factory is null || string.IsNullOrWhiteSpace(previewPath)
                || destinationBgra.Length < FrameByteLength)
                return false;

            try
            {
                var info = new FileInfo(previewPath);
                if (!info.Exists || !NativeImageStreamGuard.IsReadableSize((ulong)info.Length, NativeImageStreamGuard.PreviewMaxImageBytes))
                    return false;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                return false;
            }

            IWICBitmapDecoder? decoder = null;
            IWICBitmapFrameDecode? frame = null;
            IWICMetadataQueryReader? metadata = null;
            IWICBitmapScaler? scaler = null;
            IWICFormatConverter? preConverter = null;
            IWICBitmapFlipRotator? rotator = null;
            IWICFormatConverter? converter = null;

            try
            {
                const uint genericRead = 0x80000000u;
                const uint decodeMetadataCacheOnDemand = 0u;
                if (_factory.CreateDecoderFromFilename(previewPath, IntPtr.Zero, genericRead, decodeMetadataCacheOnDemand, out decoder) != 0
                    || decoder is null)
                    return false;

                if (decoder.GetFrame(0, out frame) != 0 || frame is null)
                    return false;

                if (frame.GetSize(out uint fw, out uint fh) != 0 || fw < 16 || fh < 16)
                    return false;

                uint orientation = frame.GetMetadataQueryReader(out metadata) == 0 && metadata is not null
                    ? ReadExifOrientation(metadata)
                    : 1u;

                const uint target = TargetDimension;
                uint minRaw = Math.Min(fw, fh);
                double scale = (double)target / Math.Max(1u, minRaw);
                uint sw = Math.Max(target, (uint)Math.Round(fw * scale));
                uint sh = Math.Max(target, (uint)Math.Round(fh * scale));

                // Prefer scaler-first so WIC JPEG decoder uses fast DCT downscaling;
                // fall back to convert-then-scale for indexed/palette GIF or PNG frames.
                const uint interpLinear = 1u;
                Guid dstFmt = WicNative.GuidWicPixelFormat32bppBgra;
                IWICBitmapSource? current = null;

                if (_factory.CreateBitmapScaler(out scaler) == 0 && scaler is not null
                    && scaler.Initialize(frame, sw, sh, interpLinear) == 0)
                {
                    current = scaler;
                }
                else
                {
                    ReleaseCom(scaler);
                    scaler = null;
                    if (_factory.CreateFormatConverter(out preConverter) == 0 && preConverter is not null
                        && preConverter.Initialize(frame, in dstFmt, 0, IntPtr.Zero, 0.0, 0) == 0
                        && _factory.CreateBitmapScaler(out scaler) == 0 && scaler is not null
                        && scaler.Initialize(preConverter, sw, sh, interpLinear) == 0)
                    {
                        current = scaler;
                    }
                }

                if (current is null) return false;

                uint rotateOpt = orientation switch
                {
                    2 => 8u,  // FlipHorizontal
                    3 => 2u,  // Rotate180
                    4 => 16u, // FlipVertical
                    5 => 9u,  // Rotate90 | FlipHorizontal
                    6 => 1u,  // Rotate90
                    7 => 11u, // Rotate270 | FlipHorizontal
                    8 => 3u,  // Rotate270
                    _ => 0u
                };
                if (rotateOpt != 0
                    && _factory.CreateBitmapFlipRotator(out rotator) == 0 && rotator is not null
                    && rotator.Initialize(current, rotateOpt) == 0)
                {
                    current = rotator;
                }

                if (_factory.CreateFormatConverter(out converter) != 0 || converter is null
                    || converter.Initialize(current, in dstFmt, 0, IntPtr.Zero, 0.0, 0) != 0)
                    return false;

                if (converter.GetSize(out uint cw, out uint ch) != 0 || cw < target || ch < target)
                    return false;

                int ox = cw > target ? (int)((cw - target) / 2) : 0;
                int oy = ch > target ? (int)((ch - target) / 2) : 0;
                var cropRect = new WICRect { X = ox, Y = oy, Width = TargetDimension, Height = TargetDimension };

                const uint stride = target * 4;
                var pin = GCHandle.Alloc(destinationBgra, GCHandleType.Pinned);
                try
                {
                    if (converter.CopyPixels(ref cropRect, stride, FrameByteLength, pin.AddrOfPinnedObject()) != 0)
                        return false;
                }
                finally
                {
                    pin.Free();
                }

                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or COMException
                or InvalidOperationException or ArgumentException or NotSupportedException)
            {
                return false;
            }
            finally
            {
                ReleaseCom(converter);
                ReleaseCom(rotator);
                ReleaseCom(scaler);
                ReleaseCom(preConverter);
                ReleaseCom(metadata);
                ReleaseCom(frame);
                ReleaseCom(decoder);
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            ReleaseCom(_factory);
            _factory = null;
        }
    }

    private readonly record struct PipelineItem<TItem>(TItem Item, byte[]? PooledBuffer);

    /// <summary>
    /// Runs bounded parallel native-WIC pre-decoding into <see cref="ArrayPool{T}.Shared"/> buffers
    /// feeding a serialized consumer (e.g., ONNX inference), guaranteeing bounded memory, immediate
    /// cancellation, and deterministic buffer return on every exit path.
    /// </summary>
    internal static async Task RunBoundedPipelineAsync<TItem>(
        IReadOnlyList<TItem> items,
        Func<TItem, string?> getPreviewPath,
        Action<TItem, ReadOnlySpan<byte>, int, int> onDecoded,
        Action<TItem> onSkipped,
        CancellationToken cancellationToken,
        int maxBuffered = 6,
        int decodeWorkers = 0)
    {
        if (items.Count == 0) return;

        int workerCount = decodeWorkers > 0
            ? Math.Min(decodeWorkers, items.Count)
            : Math.Min(Math.Clamp(Environment.ProcessorCount / 2, 2, 4), items.Count);
        int channelCapacity = Math.Clamp(maxBuffered, 2, 16);

        var channel = Channel.CreateBounded<PipelineItem<TItem>>(new BoundedChannelOptions(channelCapacity)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait
        });

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var linkedToken = linkedCts.Token;
        int nextIndex = -1;

        var producerTasks = new Task[workerCount];
        for (int w = 0; w < workerCount; w++)
        {
            producerTasks[w] = Task.Run(async () =>
            {
                using var session = new DecodeSession();
                while (!linkedToken.IsCancellationRequested)
                {
                    int idx = Interlocked.Increment(ref nextIndex);
                    if (idx >= items.Count) break;

                    TItem item = items[idx];
                    string? previewPath = getPreviewPath(item);
                    byte[]? rented = null;
                    bool transferred = false;

                    try
                    {
                        if (!string.IsNullOrWhiteSpace(previewPath) && session.IsAvailable)
                        {
                            rented = ArrayPool<byte>.Shared.Rent(FrameByteLength);
                            if (!session.TryDecodeCenterCrop224(previewPath, rented))
                            {
                                ArrayPool<byte>.Shared.Return(rented);
                                rented = null;
                            }
                        }

                        await channel.Writer.WriteAsync(new PipelineItem<TItem>(item, rented), linkedToken).ConfigureAwait(false);
                        transferred = true;
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                    finally
                    {
                        if (!transferred && rented is not null)
                            ArrayPool<byte>.Shared.Return(rented);
                    }
                }
            }, CancellationToken.None);
        }

        _ = Task.WhenAll(producerTasks).ContinueWith(
            _ => channel.Writer.TryComplete(),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

        try
        {
            await foreach (var entry in channel.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                if (entry.PooledBuffer is { } buf)
                {
                    try
                    {
                        onDecoded(entry.Item, buf.AsSpan(0, FrameByteLength), TargetDimension, TargetDimension);
                    }
                    finally
                    {
                        ArrayPool<byte>.Shared.Return(buf);
                    }
                }
                else
                {
                    onSkipped(entry.Item);
                }
            }
        }
        finally
        {
            linkedCts.Cancel();
            try { await Task.WhenAll(producerTasks).ConfigureAwait(false); } catch { }
            while (channel.Reader.TryRead(out var leftover))
            {
                if (leftover.PooledBuffer is { } buf)
                    ArrayPool<byte>.Shared.Return(buf);
            }
        }
    }

    private static uint ReadExifOrientation(IWICMetadataQueryReader metadata) =>
        (TryReadUInt16Metadata(metadata, "System.Photo.Orientation", out ushort o) && o is >= 1 and <= 8) ? o
        : (TryReadUInt16Metadata(metadata, "/app1/ifd/{ushort=274}", out ushort j) && j is >= 1 and <= 8) ? j : 1u;

    private static bool TryReadUInt16Metadata(IWICMetadataQueryReader metadata, string query, out ushort value)
    {
        value = 1;
        var pv = default(PropVariant);
        try
        {
            if (metadata.GetMetadataByName(query, ref pv) != 0 || (pv.vt != 18 && pv.vt != 2))
                return false;
            value = pv.uiVal;
            return true;
        }
        catch (COMException)
        {
            return false;
        }
        finally
        {
            _ = WicNative.PropVariantClear(ref pv);
        }
    }

    private static IWICImagingFactory? CreateWicFactory()
    {
        try
        {
            if (Type.GetTypeFromCLSID(WicNative.ClsidWicImagingFactory) is not { } factoryType) return null;
            return Activator.CreateInstance(factoryType) as IWICImagingFactory;
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException)
        {
            return null;
        }
    }

    private static void ReleaseCom(object? obj)
    {
        if (obj is not null && Marshal.IsComObject(obj))
            Marshal.ReleaseComObject(obj);
    }

    private static class WicNative
    {
        public static readonly Guid ClsidWicImagingFactory = new("cacaf262-9370-4615-a13b-9f5539da4c0a");
        public static readonly Guid GuidWicPixelFormat32bppBgra = new("6fddc324-4e03-4bfe-b185-3d77768dc90f");
        [DllImport("ole32.dll")] public static extern int PropVariantClear(ref PropVariant pvar);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WICRect
    {
        public int X;
        public int Y;
        public int Width;
        public int Height;
    }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct PropVariant
    {
        [FieldOffset(0)] public ushort vt;
        [FieldOffset(8)] public ushort uiVal;
    }

    [ComImport, Guid("ec5ec8a9-c395-4314-9c77-54d7a935ff70"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IWICImagingFactory
    {
        [PreserveSig] int CreateDecoderFromFilename([MarshalAs(UnmanagedType.LPWStr)] string f, IntPtr v, uint a, uint m, out IWICBitmapDecoder d);
        [PreserveSig] int CreateDecoderFromStream(IntPtr s, IntPtr v, uint m, out IntPtr d);
        [PreserveSig] int CreateDecoderFromFileHandle(IntPtr h, IntPtr v, uint m, out IntPtr d);
        [PreserveSig] int CreateComponentInfo(in Guid c, out IntPtr i);
        [PreserveSig] int CreateDecoder(in Guid g, IntPtr v, out IntPtr d);
        [PreserveSig] int CreateEncoder(in Guid g, IntPtr v, out IntPtr e);
        [PreserveSig] int CreatePalette(out IntPtr p);
        [PreserveSig] int CreateFormatConverter(out IWICFormatConverter c);
        [PreserveSig] int CreateBitmapScaler(out IWICBitmapScaler s);
        [PreserveSig] int CreateBitmapClipper(out IntPtr c);
        [PreserveSig] int CreateBitmapFlipRotator(out IWICBitmapFlipRotator r);
        [PreserveSig] int CreateStream(out IntPtr s);
    }

    [ComImport, Guid("9edde9e7-8dee-47ea-99df-e6faf2ed44bf"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IWICBitmapDecoder
    {
        [PreserveSig] int QueryCapability(IntPtr s, out uint c);
        [PreserveSig] int Initialize(IntPtr s, uint o);
        [PreserveSig] int GetContainerFormat(out Guid g);
        [PreserveSig] int GetDecoderInfo(out IntPtr i);
        [PreserveSig] int CopyPalette(IntPtr p);
        [PreserveSig] int GetMetadataQueryReader(out IWICMetadataQueryReader r);
        [PreserveSig] int GetPreview(out IntPtr s);
        [PreserveSig] int GetColorContexts(uint c, IntPtr cc, out uint a);
        [PreserveSig] int GetThumbnail(out IntPtr t);
        [PreserveSig] int GetFrameCount(out uint count);
        [PreserveSig] int GetFrame(uint index, out IWICBitmapFrameDecode frame);
    }

    [ComImport, Guid("00000120-a8f2-4877-ba0a-fd2b6645fb94"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IWICBitmapSource
    {
        [PreserveSig] int GetSize(out uint w, out uint h);
        [PreserveSig] int GetPixelFormat(out Guid f);
        [PreserveSig] int GetResolution(out double dx, out double dy);
        [PreserveSig] int CopyPalette(IntPtr p);
        [PreserveSig] int CopyPixels(ref WICRect prc, uint cbStride, uint cbBufferSize, IntPtr pbBuffer);
    }

    [ComImport, Guid("3b16811b-6a43-4ec9-a813-3d930c13b940"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IWICBitmapFrameDecode : IWICBitmapSource
    {
        [PreserveSig] new int GetSize(out uint w, out uint h);
        [PreserveSig] new int GetPixelFormat(out Guid f);
        [PreserveSig] new int GetResolution(out double dx, out double dy);
        [PreserveSig] new int CopyPalette(IntPtr p);
        [PreserveSig] new int CopyPixels(ref WICRect prc, uint cbStride, uint cbBufferSize, IntPtr pbBuffer);
        [PreserveSig] int GetMetadataQueryReader(out IWICMetadataQueryReader r);
    }

    [ComImport, Guid("00000301-a8f2-4877-ba0a-fd2b6645fb94"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IWICFormatConverter : IWICBitmapSource
    {
        [PreserveSig] new int GetSize(out uint w, out uint h);
        [PreserveSig] new int GetPixelFormat(out Guid f);
        [PreserveSig] new int GetResolution(out double dx, out double dy);
        [PreserveSig] new int CopyPalette(IntPtr p);
        [PreserveSig] new int CopyPixels(ref WICRect prc, uint cbStride, uint cbBufferSize, IntPtr pbBuffer);
        [PreserveSig] int Initialize([MarshalAs(UnmanagedType.Interface)] IWICBitmapSource s, in Guid dst, uint d, IntPtr p, double a, uint pt);
    }

    [ComImport, Guid("00000302-a8f2-4877-ba0a-fd2b6645fb94"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IWICBitmapScaler : IWICBitmapSource
    {
        [PreserveSig] new int GetSize(out uint w, out uint h);
        [PreserveSig] new int GetPixelFormat(out Guid f);
        [PreserveSig] new int GetResolution(out double dx, out double dy);
        [PreserveSig] new int CopyPalette(IntPtr p);
        [PreserveSig] new int CopyPixels(ref WICRect prc, uint cbStride, uint cbBufferSize, IntPtr pbBuffer);
        [PreserveSig] int Initialize([MarshalAs(UnmanagedType.Interface)] IWICBitmapSource s, uint w, uint h, uint m);
    }

    [ComImport, Guid("5009834f-2d6a-41ce-9e1b-17c5aff7a782"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IWICBitmapFlipRotator : IWICBitmapSource
    {
        [PreserveSig] new int GetSize(out uint w, out uint h);
        [PreserveSig] new int GetPixelFormat(out Guid f);
        [PreserveSig] new int GetResolution(out double dx, out double dy);
        [PreserveSig] new int CopyPalette(IntPtr p);
        [PreserveSig] new int CopyPixels(ref WICRect prc, uint cbStride, uint cbBufferSize, IntPtr pbBuffer);
        [PreserveSig] int Initialize([MarshalAs(UnmanagedType.Interface)] IWICBitmapSource s, uint o);
    }

    [ComImport, Guid("30989668-e1c9-4597-b395-458eedb808df"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IWICMetadataQueryReader
    {
        [PreserveSig] int GetContainerFormat(out Guid g);
        [PreserveSig] int GetLocation(uint c, IntPtr s, out uint a);
        [PreserveSig] int GetMetadataByName([MarshalAs(UnmanagedType.LPWStr)] string name, ref PropVariant pv);
        [PreserveSig] int GetEnumerator(out IntPtr e);
    }
}
