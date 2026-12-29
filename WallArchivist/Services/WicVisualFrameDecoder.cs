using System.Buffers;
using System.Collections.Concurrent;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Channels;

namespace WallArchivist.Services;

using static WicNative;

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
                Guid dstFmt = GuidWicPixelFormat32bppBgra;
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

                return CopyBgra(converter, cropRect, destinationBgra);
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

        /// <summary>
        /// Decodes frame 0 preserving full aspect ratio (longest edge clamped to <paramref name="maxSide"/>)
        /// into an <see cref="ArrayPool{T}.Shared"/> BGRA8 buffer for 5-crop inference.
        /// Caller MUST return <paramref name="rentedBgra"/> to <see cref="ArrayPool{T}.Shared"/> immediately after use.
        /// </summary>
        internal bool TryDecodeFitMaxSide(
            string? previewPath,
            int maxSide,
            out byte[]? rentedBgra,
            out int width,
            out int height)
        {
            rentedBgra = null;
            width = 0;
            height = 0;

            if (_disposed || _factory is null || string.IsNullOrWhiteSpace(previewPath) || maxSide < 64)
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

                uint maxRaw = Math.Max(fw, fh);
                uint sw = fw;
                uint sh = fh;
                if (maxRaw > (uint)maxSide)
                {
                    double scale = (double)maxSide / maxRaw;
                    sw = Math.Max(16u, (uint)Math.Round(fw * scale));
                    sh = Math.Max(16u, (uint)Math.Round(fh * scale));
                }

                const uint interpLinear = 1u;
                Guid dstFmt = GuidWicPixelFormat32bppBgra;
                IWICBitmapSource? current = frame;

                if (sw != fw || sh != fh)
                {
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
                        else
                        {
                            return false;
                        }
                    }
                }

                uint rotateOpt = orientation switch
                {
                    2 => 8u,
                    3 => 2u,
                    4 => 16u,
                    5 => 9u,
                    6 => 1u,
                    7 => 11u,
                    8 => 3u,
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

                if (converter.GetSize(out uint cw, out uint ch) != 0 || cw < 16 || ch < 16)
                    return false;

                int byteLen = checked((int)cw * (int)ch * 4);
                byte[] rented = ArrayPool<byte>.Shared.Rent(byteLen);
                var rect = new WICRect { X = 0, Y = 0, Width = (int)cw, Height = (int)ch };
                if (!CopyBgra(converter, rect, rented))
                {
                    ArrayPool<byte>.Shared.Return(rented);
                    return false;
                }

                rentedBgra = rented;
                width = (int)cw;
                height = (int)ch;
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or COMException
                or InvalidOperationException or ArgumentException or NotSupportedException or OverflowException)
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
    private readonly record struct FullFramePipelineItem<TItem>(TItem Item, byte[]? PooledBuffer, int Width, int Height);

    /// <summary>
    /// Runs bounded parallel native-WIC full-aspect pre-decoding into <see cref="ArrayPool{T}.Shared"/> buffers
    /// for 5-crop inference, returning every pooled buffer immediately after the consumer runs (zero LOH retention).
    /// </summary>
    internal static async Task RunBoundedFullFramePipelineAsync<TItem>(
        IReadOnlyList<TItem> items,
        Func<TItem, string?> getPreviewPath,
        int maxSide,
        Action<TItem, ReadOnlySpan<byte>, int, int> onDecoded,
        Action<TItem> onSkipped,
        CancellationToken cancellationToken,
        int maxBuffered = 4,
        int decodeWorkers = 0)
    {
        if (items.Count == 0) return;

        int workerCount = decodeWorkers > 0
            ? Math.Min(decodeWorkers, items.Count)
            : Math.Min(Math.Clamp(Environment.ProcessorCount / 2, 2, 4), items.Count);
        int channelCapacity = Math.Clamp(maxBuffered, 2, 8);

        var channel = Channel.CreateBounded<FullFramePipelineItem<TItem>>(new BoundedChannelOptions(channelCapacity)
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
                    int width = 0, height = 0;
                    bool transferred = false;

                    try
                    {
                        if (!string.IsNullOrWhiteSpace(previewPath) && session.IsAvailable)
                            session.TryDecodeFitMaxSide(previewPath, maxSide, out rented, out width, out height);

                        await channel.Writer.WriteAsync(new FullFramePipelineItem<TItem>(item, rented, width, height), linkedToken).ConfigureAwait(false);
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
                        onDecoded(entry.Item, buf.AsSpan(0, entry.Width * entry.Height * 4), entry.Width, entry.Height);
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
            _ = PropVariantClear(ref pv);
        }
    }
}
