using System.Buffers;
using System.IO;
using System.Text;
using System.Text.Json;

namespace WallArchivist.Services;

/// <summary>
/// Extracts the crisp primary background artwork directly from a Wallpaper Engine scene.pkg / scene.mpkg
/// archive using pure C# PKG + TEX decoding (zero external processes, zero pop-out windows, zero LOH retention).
/// Prevents desktop-follow themes from getting stuck on 200x200 preview.gif mosaics when Wallpaper Engine
/// delays or skips writing WallpaperEngineOverride.jpg.
/// </summary>
internal static class ScenePkgArtworkExtractor
{
    private const int MaxSceneJsonBytes = 4 * 1024 * 1024;
    private const int MaxAuxJsonBytes = 256 * 1024;
    private const int MinCandidateLongEdge = 480;
    private const int MinCandidateShortEdge = 270;
    private const int MinDecodedLongEdge = 400;
    private const int MinDecodedShortEdge = 220;
    private const int MinRawImageFallbackBytes = 16 * 1024;
    private const int MaxDecodeAttempts = 4;

    private sealed record CandidateInfo(
        PkgEntryInfo Entry,
        bool FromSceneJson,
        bool IsBackgroundNamed,
        int DrawOrder,
        long CanvasCoverageScore,
        long PixelArea,
        bool IsRootMaterial);

    internal static BgraFrame? TryExtractPrimaryArtwork(string? pkgPath, int maxEdge = 2048)
    {
        if (string.IsNullOrWhiteSpace(pkgPath) || !File.Exists(pkgPath))
            return null;

        try
        {
            string fullPath = Path.GetFullPath(pkgPath);
            var pkg = PkgTexUnpacker.InspectPackage(fullPath);
            if (pkg.Entries.Count == 0)
                return null;

            List<CandidateInfo> candidates;
            using (var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                candidates = SelectPrimaryCandidates(pkg, stream);
            }

            if (candidates.Count == 0)
                return null;

            int boundedEdge = Math.Clamp(maxEdge, 512, 2048);
            BgraFrame? semiTransparentFallback = null;
            int attempts = 0;

            foreach (var candidate in candidates)
            {
                if (attempts >= MaxDecodeAttempts) break;
                attempts++;

                var frame = PkgTexUnpacker.DecodeEntryPreviewBgra(fullPath, candidate.Entry, boundedEdge);
                if (frame is null || frame.Pixels.Length < frame.Width * frame.Height * 4)
                    continue;

                int longEdge = Math.Max(frame.Width, frame.Height);
                int shortEdge = Math.Min(frame.Width, frame.Height);
                if (longEdge < MinDecodedLongEdge || shortEdge < MinDecodedShortEdge)
                    continue;

                var (lumaRange, opaqueRatio) = InspectVisualQuality(frame);
                if (lumaRange < 16)
                    continue;

                if (opaqueRatio >= 0.35)
                {
                    CompositeOpaqueOverDark(frame.Pixels);
                    return frame;
                }

                semiTransparentFallback ??= frame;
            }

            if (semiTransparentFallback is not null)
            {
                CompositeOpaqueOverDark(semiTransparentFallback.Pixels);
                return semiTransparentFallback;
            }

            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException
            or NotSupportedException or JsonException or ArgumentException or OverflowException)
        {
            System.Diagnostics.Debug.WriteLine($"ScenePkgArtworkExtractor skipped '{pkgPath}': {ex.Message}");
            return null;
        }
    }

    private static List<CandidateInfo> SelectPrimaryCandidates(PkgPackageInfo pkg, Stream stream)
    {
        var byPath = new Dictionary<string, PkgEntryInfo>(pkg.Entries.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var entry in pkg.Entries)
            byPath.TryAdd(entry.FullPath, entry);

        var sceneJsonMatches = new Dictionary<string, (bool IsBgNamed, int DrawOrder, long CanvasScore)>(StringComparer.OrdinalIgnoreCase);
        TryCollectSceneJsonReferences(byPath, stream, sceneJsonMatches);

        var candidates = new List<CandidateInfo>();
        foreach (var entry in pkg.Entries)
        {
            if (!IsEligibleVisualEntry(entry))
                continue;

            bool fromScene = sceneJsonMatches.TryGetValue(entry.FullPath, out var meta);
            int w = entry.Width ?? 0;
            int h = entry.Height ?? 0;
            if (w > 0 && h > 0)
            {
                if (Math.Max(w, h) < MinCandidateLongEdge || Math.Min(w, h) < MinCandidateShortEdge)
                    continue;
            }
            else if (entry.Category != PkgEntryCategory.Image || entry.Length < MinRawImageFallbackBytes)
            {
                continue;
            }

            long area = (long)w * h;
            bool isRootMaterial = entry.FullPath.StartsWith("materials/", StringComparison.OrdinalIgnoreCase)
                && entry.FullPath.IndexOf('/', "materials/".Length) < 0;

            candidates.Add(new CandidateInfo(
                Entry: entry,
                FromSceneJson: fromScene,
                IsBackgroundNamed: fromScene && meta.IsBgNamed,
                DrawOrder: fromScene ? meta.DrawOrder : int.MaxValue,
                CanvasCoverageScore: fromScene ? meta.CanvasScore : 0,
                PixelArea: area,
                IsRootMaterial: isRootMaterial));
        }

        candidates.Sort((a, b) =>
        {
            int cmp = b.FromSceneJson.CompareTo(a.FromSceneJson);
            if (cmp != 0) return cmp;
            if (a.FromSceneJson)
            {
                cmp = b.CanvasCoverageScore.CompareTo(a.CanvasCoverageScore);
                if (cmp != 0) return cmp;
                cmp = b.IsBackgroundNamed.CompareTo(a.IsBackgroundNamed);
                if (cmp != 0) return cmp;
                cmp = b.PixelArea.CompareTo(a.PixelArea);
                if (cmp != 0) return cmp;
                cmp = a.DrawOrder.CompareTo(b.DrawOrder);
                if (cmp != 0) return cmp;
            }
            else
            {
                cmp = b.PixelArea.CompareTo(a.PixelArea);
                if (cmp != 0) return cmp;
                cmp = b.IsRootMaterial.CompareTo(a.IsRootMaterial);
                if (cmp != 0) return cmp;
            }
            return b.Entry.Length.CompareTo(a.Entry.Length);
        });

        return candidates;
    }

    private static bool IsEligibleVisualEntry(PkgEntryInfo entry)
    {
        if (entry.Length <= 0 || entry.Length > PkgTexUnpacker.MaxTexEntryBytes)
            return false;

        if (entry.Category is not (PkgEntryCategory.Texture or PkgEntryCategory.Image))
            return false;

        if (entry.TexInfo is { } tex)
        {
            if (tex.IsVideoTexture || tex.EmbeddedFormat == TexContainerFormat.Mp4)
                return false;
            // R8 and RG88 are grayscale/alpha effect masks (bloom/pulse/blur masks), never full-color artwork.
            if (tex.EmbeddedFormat == TexContainerFormat.Raw
                && tex.Format is TexPixelFormat.R8 or TexPixelFormat.Rg88 or TexPixelFormat.Unknown)
                return false;
        }

        string lower = entry.FullPath.ToLowerInvariant();
        if (lower.Contains("/masks/", StringComparison.Ordinal)
            || lower.Contains("/particle", StringComparison.Ordinal)
            || lower.Contains("/effects/", StringComparison.Ordinal)
            || lower.Contains("/presets/", StringComparison.Ordinal)
            || lower.Contains("/util/", StringComparison.Ordinal)
            || lower.Contains("mask_", StringComparison.Ordinal)
            || lower.Contains("_mask.", StringComparison.Ordinal)
            || lower.Contains("_normal.", StringComparison.Ordinal)
            || lower.Contains("_depth.", StringComparison.Ordinal)
            || lower.Contains("/lut", StringComparison.Ordinal))
        {
            return false;
        }

        return true;
    }

    private static void TryCollectSceneJsonReferences(
        Dictionary<string, PkgEntryInfo> byPath,
        Stream stream,
        Dictionary<string, (bool IsBgNamed, int DrawOrder, long CanvasScore)> results)
    {
        if (!byPath.TryGetValue("scene.json", out var sceneEntry)
            || sceneEntry.Length <= 0
            || sceneEntry.Length > MaxSceneJsonBytes)
            return;

        string? sceneText = TryReadUtf8Entry(stream, sceneEntry);
        if (string.IsNullOrWhiteSpace(sceneText)) return;

        using var doc = TryParseJson(sceneText);
        if (doc is null || doc.RootElement.ValueKind != JsonValueKind.Object) return;

        double canvasW = 0, canvasH = 0;
        if (doc.RootElement.TryGetProperty("general", out var genEl) && genEl.ValueKind == JsonValueKind.Object
            && genEl.TryGetProperty("orthogonalprojection", out var orthoEl) && orthoEl.ValueKind == JsonValueKind.Object)
        {
            if (orthoEl.TryGetProperty("width", out var wEl) && wEl.TryGetDouble(out double w) && w > 0) canvasW = w;
            if (orthoEl.TryGetProperty("height", out var hEl) && hEl.TryGetDouble(out double h) && h > 0) canvasH = h;
        }

        if (!doc.RootElement.TryGetProperty("objects", out var objectsEl) || objectsEl.ValueKind != JsonValueKind.Array)
            return;

        var modelTexCache = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        int drawOrder = 0;
        foreach (var obj in objectsEl.EnumerateArray())
        {
            int currentOrder = drawOrder++;
            if (obj.ValueKind != JsonValueKind.Object) continue;
            if (!IsObjectVisible(obj)) continue;
            if (!obj.TryGetProperty("image", out var imageEl) || imageEl.ValueKind != JsonValueKind.String) continue;

            string modelRel = NormalizePkgRelPath(imageEl.GetString());
            if (string.IsNullOrEmpty(modelRel)
                || modelRel.Contains("util/", StringComparison.OrdinalIgnoreCase)
                || modelRel.Contains("fullscreenlayer", StringComparison.OrdinalIgnoreCase))
                continue;

            string objName = obj.TryGetProperty("name", out var nameEl) && nameEl.ValueKind == JsonValueKind.String
                ? nameEl.GetString() ?? ""
                : "";
            bool isBgNamed = objName.Contains("background", StringComparison.OrdinalIgnoreCase)
                || objName.Equals("bg", StringComparison.OrdinalIgnoreCase)
                || objName.Contains("背景", StringComparison.Ordinal);

            long canvasScore = ComputeCanvasMatchScore(obj, canvasW, canvasH);

            if (!modelTexCache.TryGetValue(modelRel, out string? texEntryPath))
            {
                texEntryPath = ResolveTexturePathFromModel(byPath, stream, modelRel);
                modelTexCache[modelRel] = texEntryPath;
            }
            if (texEntryPath is null) continue;

            if (!results.TryGetValue(texEntryPath, out var existing)
                || canvasScore > existing.CanvasScore
                || (canvasScore == existing.CanvasScore && isBgNamed && !existing.IsBgNamed))
            {
                results[texEntryPath] = (isBgNamed || existing.IsBgNamed,
                    Math.Min(currentOrder, existing.DrawOrder == 0 && !results.ContainsKey(texEntryPath) ? currentOrder : existing.DrawOrder),
                    Math.Max(canvasScore, existing.CanvasScore));
            }
        }
    }

    private static bool IsObjectVisible(JsonElement obj)
    {
        if (!obj.TryGetProperty("visible", out var visEl)) return true;
        if (visEl.ValueKind == JsonValueKind.False) return false;
        if (visEl.ValueKind == JsonValueKind.True) return true;
        if (visEl.ValueKind == JsonValueKind.Object
            && visEl.TryGetProperty("value", out var valEl)
            && valEl.ValueKind == JsonValueKind.False)
            return false;
        return true;
    }

    private static long ComputeCanvasMatchScore(JsonElement obj, double canvasW, double canvasH)
    {
        if (canvasW <= 0 || canvasH <= 0) return 0;
        if (!obj.TryGetProperty("size", out var sizeEl) || sizeEl.ValueKind != JsonValueKind.String)
            return 0;

        string? raw = sizeEl.GetString();
        if (string.IsNullOrWhiteSpace(raw)) return 0;
        var parts = raw.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2
            || !double.TryParse(parts[0], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double ow)
            || !double.TryParse(parts[1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double oh)
            || ow <= 0 || oh <= 0)
            return 0;

        double ratioW = ow / canvasW;
        double ratioH = oh / canvasH;
        // Full-canvas background layers span >= 85% of the orthogonal projection in both axes.
        if (ratioW >= 0.85 && ratioH >= 0.85)
            return 2;
        if (ratioW >= 0.60 && ratioH >= 0.60)
            return 1;
        return 0;
    }

    private static string? ResolveTexturePathFromModel(
        Dictionary<string, PkgEntryInfo> byPath,
        Stream stream,
        string modelRel)
    {
        if (!byPath.TryGetValue(modelRel, out var modelEntry) || modelEntry.Length is <= 0 or > MaxAuxJsonBytes)
            return null;

        string? modelText = TryReadUtf8Entry(stream, modelEntry);
        using var modelDoc = TryParseJson(modelText);
        if (modelDoc is null || modelDoc.RootElement.ValueKind != JsonValueKind.Object)
            return null;

        if (!modelDoc.RootElement.TryGetProperty("material", out var matEl) || matEl.ValueKind != JsonValueKind.String)
            return null;

        string matRel = NormalizePkgRelPath(matEl.GetString());
        if (string.IsNullOrEmpty(matRel)
            || !byPath.TryGetValue(matRel, out var matEntry)
            || matEntry.Length is <= 0 or > MaxAuxJsonBytes)
            return null;

        string? matText = TryReadUtf8Entry(stream, matEntry);
        using var matDoc = TryParseJson(matText);
        if (matDoc is null || matDoc.RootElement.ValueKind != JsonValueKind.Object)
            return null;

        if (!matDoc.RootElement.TryGetProperty("passes", out var passesEl) || passesEl.ValueKind != JsonValueKind.Array)
            return null;

        foreach (var pass in passesEl.EnumerateArray())
        {
            if (pass.ValueKind != JsonValueKind.Object) continue;
            if (!pass.TryGetProperty("textures", out var texturesEl) || texturesEl.ValueKind != JsonValueKind.Array) continue;

            foreach (var texEl in texturesEl.EnumerateArray())
            {
                if (texEl.ValueKind != JsonValueKind.String) continue;
                string rawTex = NormalizePkgRelPath(texEl.GetString());
                if (string.IsNullOrEmpty(rawTex)) continue;

                string[] probes =
                [
                    rawTex.EndsWith(".tex", StringComparison.OrdinalIgnoreCase) ? rawTex : $"materials/{rawTex}.tex",
                    $"{rawTex}.tex",
                    rawTex,
                    $"materials/{rawTex}",
                    $"materials/{rawTex}.png",
                    $"materials/{rawTex}.jpg",
                    $"materials/{rawTex}.jpeg",
                    $"materials/{rawTex}.webp"
                ];

                foreach (string probe in probes)
                {
                    if (byPath.TryGetValue(probe, out var matched) && IsEligibleVisualEntry(matched))
                        return matched.FullPath;
                }
                break; // First texture slot of pass 0 is the diffuse/albedo map; subsequent slots are effect masks.
            }
            break;
        }

        return null;
    }

    private static string NormalizePkgRelPath(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        return raw.Trim().Replace('\\', '/').TrimStart('/');
    }

    private static string? TryReadUtf8Entry(Stream stream, PkgEntryInfo entry)
    {
        if (entry.AbsoluteOffset < 0 || entry.Length <= 0 || entry.AbsoluteOffset > stream.Length - entry.Length)
            return null;
        byte[] buf = ArrayPool<byte>.Shared.Rent(entry.Length);
        try
        {
            stream.Position = entry.AbsoluteOffset;
            stream.ReadExactly(buf, 0, entry.Length);
            return Encoding.UTF8.GetString(buf, 0, entry.Length);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buf);
        }
    }

    private static JsonDocument? TryParseJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            return JsonDocument.Parse(json, new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip
            });
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static (int LumaRange, double OpaqueRatio) InspectVisualQuality(BgraFrame frame)
    {
        byte[] px = frame.Pixels;
        int totalPixels = frame.Width * frame.Height;
        int step = Math.Max(1, totalPixels / 2048);
        int minLuma = 255;
        int maxLuma = 0;
        int sampled = 0;
        int opaque = 0;

        for (int i = 0; i < totalPixels; i += step)
        {
            int o = i * 4;
            byte b = px[o];
            byte g = px[o + 1];
            byte r = px[o + 2];
            byte a = px[o + 3];
            sampled++;
            if (a >= 32)
            {
                opaque++;
                int luma = (r * 77 + g * 150 + b * 29) >> 8;
                if (luma < minLuma) minLuma = luma;
                if (luma > maxLuma) maxLuma = luma;
            }
        }

        if (sampled == 0 || opaque == 0)
            return (0, 0d);

        return (maxLuma - minLuma, (double)opaque / sampled);
    }

    private static void CompositeOpaqueOverDark(byte[] bgra)
    {
        for (int i = 0; i < bgra.Length; i += 4)
        {
            byte a = bgra[i + 3];
            if (a == 255) continue;
            if (a == 0)
            {
                bgra[i] = 0;
                bgra[i + 1] = 0;
                bgra[i + 2] = 0;
                bgra[i + 3] = 255;
            }
            else
            {
                bgra[i] = (byte)((bgra[i] * a + 127) / 255);
                bgra[i + 1] = (byte)((bgra[i + 1] * a + 127) / 255);
                bgra[i + 2] = (byte)((bgra[i + 2] * a + 127) / 255);
                bgra[i + 3] = 255;
            }
        }
    }
}
