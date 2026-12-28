using System.Buffers;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace WallArchivist.Services;

/// <summary>
/// Normalized face bounding box in full-image coordinates [0..1].
/// </summary>
internal readonly record struct DetectedFace(
    float CenterX,
    float CenterY,
    float Width,
    float Height,
    float Confidence,
    float? EyeY = null,
    bool IsAnime = false)
{
    internal float Left => Math.Clamp(CenterX - Width * 0.5f, 0f, 1f);
    internal float Top => Math.Clamp(CenterY - Height * 0.5f, 0f, 1f);
    internal float Right => Math.Clamp(CenterX + Width * 0.5f, 0f, 1f);
    internal float Bottom => Math.Clamp(CenterY + Height * 0.5f, 0f, 1f);
    internal float Area => Math.Max(0f, Width * Height);

    /// <summary>
    /// Normalized vertical eye line [0..1]. Uses YuNet eye landmarks when available;
    /// otherwise uses the anatomical upper-middle eye line (~41% down the face box).
    /// </summary>
    internal float ResolvedEyeY => EyeY is { } ey && float.IsFinite(ey)
        ? Math.Clamp(ey, 0f, 1f)
        : Math.Clamp(Top + Height * (IsAnime ? 0.42f : 0.39f), 0f, 1f);
}

/// <summary>
/// Dual-model local ONNX face detector covering both anime/2D illustrations (deepghs face_detect_v1.4_n)
/// and real human / 3D portraits (OpenCV YuNet 2023mar with eye landmarks).
/// Uses ArrayPool&lt;float&gt; for zero LOH churn and auto-unloads sessions when idle.
/// </summary>
internal sealed class LocalFaceDetector : IDisposable
{
    internal static readonly LocalFaceDetector Shared = new();

    private const int AnimeInputSize = 640;
    private const int YuNetInputSize = 640;
    private const float AnimeConfidenceThreshold = 0.42f;
    private const float AnimeFallbackConfidenceThreshold = 0.30f;
    private const float AnimeCropFallbackConfidenceThreshold = 0.34f;
    private const float AnimeStrongSkipYuNetThreshold = 0.58f;
    private const float YuNetConfidenceThreshold = 0.52f;
    private const float NmsIouThreshold = 0.45f;
    private const float MinFaceNormalizedSize = 0.025f;
    private const float MaxFallbackFaceWidth = 0.72f;
    private const float MaxFallbackFaceHeight = 0.82f;
    private const float MinFallbackPixelAspect = 0.45f;
    private const float MaxFallbackPixelAspect = 2.20f;

    private readonly LazyOnnxSession _animeSession;
    private readonly LazyOnnxSession _yunetSession;

    internal LocalFaceDetector(string? modelsDirectory = null, TimeSpan? idleTimeout = null)
    {
        int threads = Math.Clamp(Environment.ProcessorCount / 4, 1, 2);
        _animeSession = new LazyOnnxSession(
            LocalVisionModels.ResolvePath(LocalVisionModels.AnimeFaceModelFile, modelsDirectory),
            idleTimeout,
            intraOpThreads: threads);
        _yunetSession = new LazyOnnxSession(
            LocalVisionModels.ResolvePath(LocalVisionModels.HumanFaceModelFile, modelsDirectory),
            idleTimeout,
            intraOpThreads: threads);
    }

    internal bool HasAnyModel => _animeSession.ModelExists || _yunetSession.ModelExists;
    internal bool IsAnimeSessionLoaded => _animeSession.IsLoaded;
    internal bool IsHumanSessionLoaded => _yunetSession.IsLoaded;

    internal void UnloadSessions()
    {
        _animeSession.UnloadNow();
        _yunetSession.UnloadNow();
    }

    public void Dispose()
    {
        _animeSession.Dispose();
        _yunetSession.Dispose();
    }

    /// <summary>
    /// Detects anime and/or real human faces in a BGRA8 image buffer.
    /// Returns an empty list cleanly if no confident faces exist or models are unavailable.
    /// </summary>
    internal IReadOnlyList<DetectedFace> DetectFaces(
        ReadOnlySpan<byte> bgra,
        int width,
        int height,
        double primaryRegionRightFraction = 1.0)
    {
        if (width < 16 || height < 16 || bgra.Length < width * height * 4)
            return [];

        int regionRightPx = primaryRegionRightFraction is > 0.1 and < 0.99
            ? Math.Max(16, (int)Math.Round(width * primaryRegionRightFraction))
            : width;
        double regionScaleX = (double)regionRightPx / width;

        List<DetectedFace>? candidates = null;

        // 1. Run compact anime face detector first (native 640x640 covers anime/2D/stylized wallpapers).
        if (_animeSession.ModelExists)
        {
            var animeFaces = RunAnimeDetector(bgra, width, height, regionRightPx);
            if (animeFaces.Count > 0)
            {
                candidates = animeFaces;
                // Skip YuNet when anime detector already found a high-confidence hero face.
                if (animeFaces.Any(f => f.Confidence >= AnimeStrongSkipYuNetThreshold && f.Area >= 0.004f))
                    return ApplyNms(candidates);
            }
        }

        // 2. Run ultra-light YuNet (0.22 MB, ~3-8ms) for real human / 3D portraits or borderline cases.
        if (_yunetSession.ModelExists)
        {
            var humanFaces = RunYuNetDetector(bgra, width, height, regionRightPx, regionScaleX);
            if (humanFaces.Count > 0)
            {
                candidates ??= [];
                candidates.AddRange(humanFaces);
            }
        }

        // 3. Zero-hit fallback pass (ONLY when both primary passes found 0 faces so the hot path stays fast):
        //    horizontal flip TTA + upper-region overlapping tiles with strict pixel-space geometry filtering
        //    to recover small / side-profile anime heads without introducing false positives on scenery.
        if (candidates is not { Count: > 0 } && _animeSession.ModelExists)
        {
            var fallbackFaces = RunAnimeZeroHitFallback(bgra, width, height, regionRightPx);
            if (fallbackFaces.Count > 0)
                candidates = fallbackFaces;
        }

        return candidates is { Count: > 0 } ? ApplyNms(candidates) : [];
    }

    private List<DetectedFace> RunAnimeDetector(
        ReadOnlySpan<byte> bgra, int fullWidth, int fullHeight, int regionWidth)
    {
        int tensorLen = 3 * AnimeInputSize * AnimeInputSize;
        float[] buffer = ArrayPool<float>.Shared.Rent(tensorLen);
        try
        {
            return RunAnimeCropPass(
                bgra, fullWidth, fullHeight,
                cropX: 0, cropY: 0, cropW: regionWidth, cropH: fullHeight,
                flipX: false, confidenceThreshold: AnimeConfidenceThreshold,
                applyFallbackFilter: false, buffer);
        }
        finally
        {
            ArrayPool<float>.Shared.Return(buffer);
        }
    }

    private List<DetectedFace> RunAnimeZeroHitFallback(
        ReadOnlySpan<byte> bgra, int fullWidth, int fullHeight, int regionWidth)
    {
        int tensorLen = 3 * AnimeInputSize * AnimeInputSize;
        float[] buffer = ArrayPool<float>.Shared.Rent(tensorLen);
        try
        {
            // Pass 2a: horizontal-flip TTA on the full primary region at slightly relaxed confidence.
            var flipped = RunAnimeCropPass(
                bgra, fullWidth, fullHeight,
                cropX: 0, cropY: 0, cropW: regionWidth, cropH: fullHeight,
                flipX: true, confidenceThreshold: AnimeFallbackConfidenceThreshold,
                applyFallbackFilter: true, buffer);
            if (flipped.Count > 0)
                return flipped;

            // Pass 2b: overlapping upper-left and upper-right crops (characters' heads in wide 16:9
            // wallpapers are frequently small ~5-8% width in the upper 62% of the frame).
            int upperH = Math.Max(16, (int)Math.Round(fullHeight * 0.62));
            int tileW = Math.Max(16, (int)Math.Round(regionWidth * 0.58));
            int rightX = Math.Max(0, regionWidth - tileW);

            var results = RunAnimeCropPass(
                bgra, fullWidth, fullHeight,
                cropX: 0, cropY: 0, cropW: tileW, cropH: upperH,
                flipX: false, confidenceThreshold: AnimeCropFallbackConfidenceThreshold,
                applyFallbackFilter: true, buffer);
            if (rightX > 0)
            {
                var rightTile = RunAnimeCropPass(
                    bgra, fullWidth, fullHeight,
                    cropX: rightX, cropY: 0, cropW: tileW, cropH: upperH,
                    flipX: false, confidenceThreshold: AnimeCropFallbackConfidenceThreshold,
                    applyFallbackFilter: true, buffer);
                if (rightTile.Count > 0)
                    results.AddRange(rightTile);
            }
            return results;
        }
        finally
        {
            ArrayPool<float>.Shared.Return(buffer);
        }
    }

    private List<DetectedFace> RunAnimeCropPass(
        ReadOnlySpan<byte> bgra,
        int fullWidth,
        int fullHeight,
        int cropX,
        int cropY,
        int cropW,
        int cropH,
        bool flipX,
        float confidenceThreshold,
        bool applyFallbackFilter,
        float[] buffer)
    {
        try
        {
            int tensorLen = 3 * AnimeInputSize * AnimeInputSize;
            var (scale, padX, padY) = FillLetterboxRgb01(
                bgra, fullWidth, fullHeight, cropX, cropY, cropW, cropH, AnimeInputSize, flipX, buffer);
            var tensor = new DenseTensor<float>(buffer.AsMemory(0, tensorLen), [1, 3, AnimeInputSize, AnimeInputSize]);

            if (!_animeSession.TryExecute(session =>
            {
                using var outputs = session.Run([NamedOnnxValue.CreateFromTensor("images", tensor)]);
                var raw = outputs.First().AsTensor<float>();
                return DecodeYoloV8Faces(
                    raw, fullWidth, fullHeight, cropX, cropY, cropW, cropH,
                    scale, padX, padY, flipX, confidenceThreshold, applyFallbackFilter);
            }, out var detected))
            {
                return [];
            }
            return detected;
        }
        catch (Exception ex) when (ex is OnnxRuntimeException or InvalidOperationException)
        {
            System.Diagnostics.Debug.WriteLine($"Anime face inference skipped: {ex.Message}");
            return [];
        }
    }

    private List<DetectedFace> RunYuNetDetector(
        ReadOnlySpan<byte> bgra, int fullWidth, int fullHeight, int regionWidth, double regionScaleX)
    {
        int tensorLen = 3 * YuNetInputSize * YuNetInputSize;
        float[] buffer = ArrayPool<float>.Shared.Rent(tensorLen);
        try
        {
            var (scale, padX, padY) = FillLetterboxBgr255(bgra, fullWidth, fullHeight, regionWidth, YuNetInputSize, buffer);
            var tensor = new DenseTensor<float>(buffer.AsMemory(0, tensorLen), [1, 3, YuNetInputSize, YuNetInputSize]);

            if (!_yunetSession.TryExecute(session =>
            {
                using var outputs = session.Run([NamedOnnxValue.CreateFromTensor("input", tensor)]);
                return DecodeYuNetFaces(outputs, regionWidth, fullHeight, regionScaleX, scale, padX, padY);
            }, out var detected))
            {
                return [];
            }
            return detected;
        }
        catch (Exception ex) when (ex is OnnxRuntimeException or InvalidOperationException)
        {
            System.Diagnostics.Debug.WriteLine($"YuNet face inference skipped: {ex.Message}");
            return [];
        }
        finally
        {
            ArrayPool<float>.Shared.Return(buffer);
        }
    }

    internal static bool IsPlausibleFallbackFace(float normW, float normH, int fullW, int fullH)
    {
        if (normW < MinFaceNormalizedSize || normH < MinFaceNormalizedSize) return false;
        if (normW > MaxFallbackFaceWidth || normH > MaxFallbackFaceHeight) return false;
        float pxW = normW * Math.Max(1, fullW);
        float pxH = normH * Math.Max(1, fullH);
        if (pxH <= 1e-4f) return false;
        float pxAspect = pxW / pxH;
        return pxAspect is >= MinFallbackPixelAspect and <= MaxFallbackPixelAspect;
    }

    internal static List<DetectedFace> DecodeYoloV8Faces(
        Tensor<float> output,
        int fullW,
        int fullH,
        int cropX,
        int cropY,
        int cropW,
        int cropH,
        float scale,
        int padX,
        int padY,
        bool flipX = false,
        float confidenceThreshold = AnimeConfidenceThreshold,
        bool applyFallbackFilter = false)
    {
        var results = new List<DetectedFace>();
        if (output.Rank != 3 || output.Dimensions[1] < 5) return results;

        int anchors = output.Dimensions[2];
        float invScale = 1f / Math.Max(scale, 1e-6f);
        float invCropW = 1f / Math.Max(1, cropW);
        float invCropH = 1f / Math.Max(1, cropH);
        float invFullW = 1f / Math.Max(1, fullW);
        float invFullH = 1f / Math.Max(1, fullH);

        for (int i = 0; i < anchors; i++)
        {
            float conf = output[0, 4, i];
            if (conf < confidenceThreshold) continue;

            float cxCrop = (output[0, 0, i] - padX) * invScale * invCropW;
            float cyCrop = (output[0, 1, i] - padY) * invScale * invCropH;
            float bwCrop = output[0, 2, i] * invScale * invCropW;
            float bhCrop = output[0, 3, i] * invScale * invCropH;
            if (cxCrop is < 0f or > 1f || cyCrop is < 0f or > 1f) continue;

            if (flipX) cxCrop = 1f - cxCrop;

            float fullCx = (cropX + cxCrop * cropW) * invFullW;
            float fullCy = (cropY + cyCrop * cropH) * invFullH;
            float fullBw = (bwCrop * cropW) * invFullW;
            float fullBh = (bhCrop * cropH) * invFullH;

            if (fullBw < MinFaceNormalizedSize || fullBh < MinFaceNormalizedSize) continue;
            if (fullCx is < 0f or > 1f || fullCy is < 0f or > 1f) continue;
            if (applyFallbackFilter && !IsPlausibleFallbackFace(fullBw, fullBh, fullW, fullH)) continue;

            results.Add(new DetectedFace(
                Math.Clamp(fullCx, 0f, 1f),
                Math.Clamp(fullCy, 0f, 1f),
                Math.Clamp(fullBw, 0f, 1f),
                Math.Clamp(fullBh, 0f, 1f),
                Math.Clamp(conf, 0f, 1f),
                EyeY: null,
                IsAnime: true));
        }

        return results;
    }

    private static List<DetectedFace> DecodeYuNetFaces(
        IDisposableReadOnlyCollection<DisposableNamedOnnxValue> outputs,
        int regionW, int fullH, double regionScaleX, float scale, int padX, int padY)
    {
        var results = new List<DetectedFace>();
        Tensor<float>? cls8 = null, cls16 = null, cls32 = null;
        Tensor<float>? obj8 = null, obj16 = null, obj32 = null;
        Tensor<float>? bbox8 = null, bbox16 = null, bbox32 = null;
        Tensor<float>? kps8 = null, kps16 = null, kps32 = null;

        foreach (var item in outputs)
        {
            switch (item.Name)
            {
                case "cls_8": cls8 = item.AsTensor<float>(); break;
                case "cls_16": cls16 = item.AsTensor<float>(); break;
                case "cls_32": cls32 = item.AsTensor<float>(); break;
                case "obj_8": obj8 = item.AsTensor<float>(); break;
                case "obj_16": obj16 = item.AsTensor<float>(); break;
                case "obj_32": obj32 = item.AsTensor<float>(); break;
                case "bbox_8": bbox8 = item.AsTensor<float>(); break;
                case "bbox_16": bbox16 = item.AsTensor<float>(); break;
                case "bbox_32": bbox32 = item.AsTensor<float>(); break;
                case "kps_8": kps8 = item.AsTensor<float>(); break;
                case "kps_16": kps16 = item.AsTensor<float>(); break;
                case "kps_32": kps32 = item.AsTensor<float>(); break;
            }
        }

        float invScale = 1f / Math.Max(scale, 1e-6f);
        float invW = 1f / Math.Max(1, regionW);
        float invH = 1f / Math.Max(1, fullH);

        DecodeYuNetStride(8, cls8, obj8, bbox8, kps8, regionScaleX, padX, padY, invScale, invW, invH, results);
        DecodeYuNetStride(16, cls16, obj16, bbox16, kps16, regionScaleX, padX, padY, invScale, invW, invH, results);
        DecodeYuNetStride(32, cls32, obj32, bbox32, kps32, regionScaleX, padX, padY, invScale, invW, invH, results);
        return results;
    }

    private static void DecodeYuNetStride(
        int stride,
        Tensor<float>? cls,
        Tensor<float>? obj,
        Tensor<float>? bbox,
        Tensor<float>? kps,
        double regionScaleX,
        int padX,
        int padY,
        float invScale,
        float invW,
        float invH,
        List<DetectedFace> results)
    {
        if (cls is null || obj is null || bbox is null) return;

        int cols = YuNetInputSize / stride;
        int count = cls.Dimensions[1];
        for (int i = 0; i < count; i++)
        {
            float cScore = Math.Clamp(cls[0, i, 0], 0f, 1f);
            float oScore = Math.Clamp(obj[0, i, 0], 0f, 1f);
            float score = MathF.Sqrt(cScore * oScore);
            if (score < YuNetConfidenceThreshold) continue;

            int col = i % cols;
            int row = i / cols;
            float cxIn = (col + bbox[0, i, 0]) * stride;
            float cyIn = (row + bbox[0, i, 1]) * stride;
            float bwIn = MathF.Exp(bbox[0, i, 2]) * stride;
            float bhIn = MathF.Exp(bbox[0, i, 3]) * stride;

            float cx = (cxIn - padX) * invScale * invW;
            float cy = (cyIn - padY) * invScale * invH;
            float bw = bwIn * invScale * invW;
            float bh = bhIn * invScale * invH;
            if (bw < MinFaceNormalizedSize || bh < MinFaceNormalizedSize) continue;
            if (cx is < 0f or > 1f || cy is < 0f or > 1f) continue;

            float? eyeY = null;
            if (kps is not null)
            {
                // YuNet kps layout: (right_eye_x, right_eye_y, left_eye_x, left_eye_y, nose_x, nose_y, ...)
                float rEyeYIn = (row + kps[0, i, 1]) * stride;
                float lEyeYIn = (row + kps[0, i, 3]) * stride;
                float avgEyeY = (((rEyeYIn + lEyeYIn) * 0.5f) - padY) * invScale * invH;
                if (float.IsFinite(avgEyeY) && avgEyeY >= cy - bh * 0.6f && avgEyeY <= cy + bh * 0.6f)
                    eyeY = Math.Clamp(avgEyeY, 0f, 1f);
            }

            results.Add(new DetectedFace(
                Math.Clamp((float)(cx * regionScaleX), 0f, 1f),
                Math.Clamp(cy, 0f, 1f),
                Math.Clamp((float)(bw * regionScaleX), 0f, 1f),
                Math.Clamp(bh, 0f, 1f),
                score,
                EyeY: eyeY,
                IsAnime: false));
        }
    }

    private static (float Scale, int PadX, int PadY) FillLetterboxRgb01(
        ReadOnlySpan<byte> bgra,
        int fullWidth,
        int fullHeight,
        int cropX,
        int cropY,
        int cropW,
        int cropH,
        int target,
        bool flipX,
        float[] dst)
    {
        float scale = Math.Min((float)target / cropW, (float)target / cropH);
        int nw = Math.Max(1, (int)MathF.Round(cropW * scale));
        int nh = Math.Max(1, (int)MathF.Round(cropH * scale));
        int padX = (target - nw) / 2;
        int padY = (target - nh) / 2;
        int plane = target * target;
        dst.AsSpan(0, plane * 3).Fill(114f / 255f);

        const float inv255 = 1f / 255f;
        for (int y = 0; y < nh; y++)
        {
            int sy = Math.Clamp(cropY + (int)((y + 0.5f) * cropH / nh), 0, fullHeight - 1);
            int srcRow = sy * fullWidth;
            int dstRow = (y + padY) * target + padX;
            for (int x = 0; x < nw; x++)
            {
                int localX = Math.Clamp((int)((x + 0.5f) * cropW / nw), 0, cropW - 1);
                if (flipX) localX = cropW - 1 - localX;
                int sx = Math.Clamp(cropX + localX, 0, fullWidth - 1);
                int si = (srcRow + sx) * 4;
                int di = dstRow + x;
                dst[di] = bgra[si + 2] * inv255;
                dst[plane + di] = bgra[si + 1] * inv255;
                dst[plane * 2 + di] = bgra[si] * inv255;
            }
        }
        return (scale, padX, padY);
    }

    private static (float Scale, int PadX, int PadY) FillLetterboxBgr255(
        ReadOnlySpan<byte> bgra, int fullWidth, int fullHeight, int regionWidth, int target, float[] dst)
    {
        float scale = Math.Min((float)target / regionWidth, (float)target / fullHeight);
        int nw = Math.Max(1, (int)MathF.Round(regionWidth * scale));
        int nh = Math.Max(1, (int)MathF.Round(fullHeight * scale));
        int padX = (target - nw) / 2;
        int padY = (target - nh) / 2;
        int plane = target * target;
        dst.AsSpan(0, plane * 3).Clear();

        for (int y = 0; y < nh; y++)
        {
            int sy = Math.Clamp((int)((y + 0.5f) * fullHeight / nh), 0, fullHeight - 1);
            int srcRow = sy * fullWidth;
            int dstRow = (y + padY) * target + padX;
            for (int x = 0; x < nw; x++)
            {
                int sx = Math.Clamp((int)((x + 0.5f) * regionWidth / nw), 0, regionWidth - 1);
                int si = (srcRow + sx) * 4;
                int di = dstRow + x;
                dst[di] = bgra[si];
                dst[plane + di] = bgra[si + 1];
                dst[plane * 2 + di] = bgra[si + 2];
            }
        }
        return (scale, padX, padY);
    }

    internal static List<DetectedFace> ApplyNms(List<DetectedFace> candidates, float iouThreshold = NmsIouThreshold)
    {
        if (candidates.Count <= 1) return candidates;
        candidates.Sort((a, b) => b.Confidence.CompareTo(a.Confidence));
        var kept = new List<DetectedFace>(Math.Min(candidates.Count, 8));
        foreach (var cand in candidates)
        {
            bool suppressed = false;
            for (int i = 0; i < kept.Count; i++)
            {
                if (ComputeIou(cand, kept[i]) >= iouThreshold)
                {
                    // If a YuNet detection with real eye landmarks overlaps a slightly higher-scoring anime box,
                    // preserve the eye landmark on the kept box for sharper banner framing.
                    if (kept[i].EyeY is null && cand.EyeY is { } eyeY)
                        kept[i] = kept[i] with { EyeY = eyeY };
                    suppressed = true;
                    break;
                }
            }
            if (!suppressed)
            {
                kept.Add(cand);
                if (kept.Count >= 8) break;
            }
        }
        return kept;
    }

    internal static float ComputeIou(DetectedFace a, DetectedFace b)
    {
        float x1 = Math.Max(a.Left, b.Left);
        float y1 = Math.Max(a.Top, b.Top);
        float x2 = Math.Min(a.Right, b.Right);
        float y2 = Math.Min(a.Bottom, b.Bottom);
        float inter = Math.Max(0f, x2 - x1) * Math.Max(0f, y2 - y1);
        if (inter <= 0f) return 0f;
        float union = a.Area + b.Area - inter;
        return union > 1e-6f ? inter / union : 0f;
    }
}
