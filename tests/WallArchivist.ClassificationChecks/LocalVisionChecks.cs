using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.ML.OnnxRuntime.Tensors;
using WallArchivist.Classification;
using WallArchivist.Services;

namespace WallArchivist.ClassificationChecks;

internal static class LocalVisionChecks
{
    private static readonly (string FileName, string ExpectedSha256)[] ExpectedModels =
    [
        ("anime_face_v1.4_n.onnx", "fd860b650a4377046842c3cd80d01b0b408bdfbdb4acee5759630f82c6ef04a9"),
        ("yunet_2023mar.onnx", "8f2383e4dd3cfbb4553ea8718107fc0423210dc964f9f4280604804ed2552fa4"),
        ("tinyclip_vit8m_uint8.onnx", "10921310ddef06557ec1598d1260470a0a4db53f70ffe0deb60b946dcad6d27a"),
        ("visual-scenery-bank.json", "5296a788a80fdf41728b99054fb98df5f1c0508d580b4b8a024561d9fe5520db"),
        ("visual-object-bank.json", "22049351110d8a5cebc668e33754f29b05ebba28587d74a8e1f77dcc11155ff6")
    ];

    internal static void Run(Action<bool, string> check)
    {
        CheckModelAssetIntegrity(check);
        CheckFaceToFramingMath(check);
        CheckHeaderCropSaliencyAndWideAspects(check);
        CheckYoloDecodeAndFallbackGeometry(check);
        CheckNoFaceAndMissingModelFallback(check);
        CheckLazyLoadAndIdleUnloadSafety(check);
        CheckVisualClassifierConfidenceGating(check);
        CheckNonDestructiveMergeRules(check);
        CheckSmartFaceFramingSettingsPersistence(check);
    }

    private static string LocateModelsDir(Action<bool, string> check)
    {
        string resolved = Path.GetDirectoryName(LocalVisionModels.ResolvePath(LocalVisionModels.HumanFaceModelFile))!;
        check(Directory.Exists(resolved), "Bundled Assets/Models directory is discoverable");
        return resolved;
    }

    private static void CheckModelAssetIntegrity(Action<bool, string> check)
    {
        string modelsDir = LocateModelsDir(check);
        long totalBytes = 0;

        foreach (var (fileName, expectedSha) in ExpectedModels)
        {
            string fullPath = Path.Combine(modelsDir, fileName);
            check(File.Exists(fullPath), $"Bundled model asset exists: {fileName}");
            byte[] bytes = File.ReadAllBytes(fullPath);
            totalBytes += bytes.Length;
            string actualSha = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
            check(string.Equals(actualSha, expectedSha, StringComparison.Ordinal),
                $"Bundled model SHA-256 matches verified release: {fileName}");
        }

        check(totalBytes <= 36_800_000, $"Total bundled model payload stays <= 35.1 MB ({totalBytes / (1024.0 * 1024.0):F2} MB)");

        // Verify precomputed visual scenery bank covers every built-in scenery category.
        string rulesPath = Path.GetFullPath(Path.Combine(modelsDir, "..", "ClassificationRules.json"));
        var builtInRules = ClassificationRules.Parse(File.ReadAllText(rulesPath));
        using var classifier = new LocalVisualClassifier(modelsDir, TimeSpan.FromMilliseconds(150));
        var bankIds = classifier.SupportedSceneryIds().ToHashSet(StringComparer.Ordinal);
        check(builtInRules.Scenery is { Length: > 0 } && builtInRules.Scenery.All(s => bankIds.Contains(s.Id)),
            "Precomputed visual scenery bank covers all built-in ClassificationRules scenery categories");
    }

    private static void CheckFaceToFramingMath(Action<bool, string> check)
    {
        var fallback = new ThemeFraming(50, 50, 100, 50, 50, 100);

        // 1. Upper anime portrait face: banner locks FocusY onto eye line without clipping forehead.
        var upperFace = new DetectedFace(CenterX: 0.50f, CenterY: 0.24f, Width: 0.16f, Height: 0.18f, Confidence: 0.85f, IsAnime: true);
        var upperFraming = ThemeVisualAnalyzer.ComputeFaceAwareFraming([upperFace], 16d / 9, fallback, false, 1.0, out bool usedUpper);
        check(usedUpper
            && upperFraming.BannerFocusY == upperFraming.FocusY
            && upperFraming.RailFocusX == upperFraming.RailX
            && upperFraming.FocusY is >= 4 and <= 24
            && upperFraming.FocusX == 50
            && upperFraming.RailX is >= 45 and <= 55,
            $"Upper anime face locks banner FocusY={upperFraming.FocusY} cleanly on eye line without clipping forehead");

        // Verify SceneBackdrop visible vertical slice genuinely contains the face's forehead & eyes.
        double fv = (16d / 9) / 4.8;
        double yTop = (upperFraming.FocusY / 100.0) * (1.0 - fv);
        double yBot = yTop + fv;
        check(yTop <= upperFace.Top + 0.01 && yBot >= upperFace.Bottom - 0.02,
            $"Banner vertical slice [{yTop:F2}..{yBot:F2}] preserves forehead and chin of upper face [{upperFace.Top:F2}..{upperFace.Bottom:F2}]");

        // 2. Right-side character face: left sidebar RailX solves UniformToFill offset (> face X) so face is centered in the rail.
        var rightFace = new DetectedFace(CenterX: 0.75f, CenterY: 0.30f, Width: 0.15f, Height: 0.18f, Confidence: 0.88f, IsAnime: true);
        var rightFraming = ThemeVisualAnalyzer.ComputeFaceAwareFraming([rightFace], 16d / 9, fallback);
        check(rightFraming.RailX > 76 && rightFraming.FocusX is >= 70 and <= 80,
            $"Off-center right face centers left sidebar cleanly (RailX={rightFraming.RailX}, FocusX={rightFraming.FocusX})");

        // 3. Left-side character face: RailX pulls left (< face X) to keep face centered in the sidebar.
        var leftFace = new DetectedFace(CenterX: 0.22f, CenterY: 0.30f, Width: 0.15f, Height: 0.18f, Confidence: 0.86f, IsAnime: true);
        var leftFraming = ThemeVisualAnalyzer.ComputeFaceAwareFraming([leftFace], 16d / 9, fallback);
        check(leftFraming.RailX < 20 && leftFraming.FocusX is >= 18 and <= 26,
            $"Off-center left face centers left sidebar cleanly (RailX={leftFraming.RailX}, FocusX={leftFraming.FocusX})");

        // 4. Lower face triggers downward banner focus and subtle rail zoom so face rises toward upper-middle sweet spot.
        var lowFace = new DetectedFace(CenterX: 0.50f, CenterY: 0.68f, Width: 0.16f, Height: 0.18f, Confidence: 0.82f, IsAnime: true);
        var lowFraming = ThemeVisualAnalyzer.ComputeFaceAwareFraming([lowFace], 16d / 9, fallback);
        check(lowFraming.FocusY >= 64 && lowFraming.RailZoom >= 110,
            $"Low face shifts banner down (FocusY={lowFraming.FocusY}) and gently zooms rail (RailZoom={lowFraming.RailZoom})");

        // 5. YuNet explicit EyeY landmark overrides default box heuristic.
        var explicitEyeFace = new DetectedFace(CenterX: 0.50f, CenterY: 0.45f, Width: 0.20f, Height: 0.24f, Confidence: 0.90f, EyeY: 0.35f, IsAnime: false);
        check(Math.Abs(explicitEyeFace.ResolvedEyeY - 0.35f) < 1e-4f, "YuNet explicit EyeY landmark is honored");

        // 6. Hero selection picks prominent foreground face over tiny background face.
        var tinyBg = new DetectedFace(CenterX: 0.12f, CenterY: 0.50f, Width: 0.04f, Height: 0.04f, Confidence: 0.70f, IsAnime: true);
        var heroFg = new DetectedFace(CenterX: 0.66f, CenterY: 0.32f, Width: 0.24f, Height: 0.28f, Confidence: 0.84f, IsAnime: true);
        var multiFraming = ThemeVisualAnalyzer.ComputeFaceAwareFraming([tinyBg, heroFg], 16d / 9, fallback);
        check(multiFraming.FocusX is >= 62 and <= 70 && multiFraming.RailX > 65,
            "Multi-face framing locks onto the prominent foreground hero face");

        // 7. Ultrawide primary monitor region ignores faces on the secondary monitor.
        var secondaryMonitorFace = new DetectedFace(CenterX: 0.82f, CenterY: 0.30f, Width: 0.12f, Height: 0.18f, Confidence: 0.92f, IsAnime: true);
        var ignoredFraming = ThemeVisualAnalyzer.ComputeFaceAwareFraming([secondaryMonitorFace], 32d / 9, fallback, false, 0.5, out bool usedSecondary);
        check(!usedSecondary && ignoredFraming == fallback,
            "Ultrawide primary-region filter ignores faces located on the secondary monitor");
    }

    private static void CheckHeaderCropSaliencyAndWideAspects(Action<bool, string> check)
    {
        // A. Saliency fallback round-trip: synthetic bright high-contrast subject band centered at y=0.31
        //    must map to alignment FocusY such that ThemeCropMath.FromFraming(...).CenterY ≈ 0.31 (not 0.38!).
        const int w = 160, h = 90;
        byte[] bandImg = new byte[w * h * 4];
        int bandY0 = (int)Math.Round(0.24 * h);
        int bandY1 = (int)Math.Round(0.38 * h); // midpoint = 0.31
        for (int y = 0; y < h; y++)
        {
            bool inBand = y >= bandY0 && y <= bandY1;
            for (int x = 0; x < w; x++)
            {
                int i = (y * w + x) * 4;
                if (inBand && x is >= 24 and <= 136)
                {
                    // High-contrast alternating detail inside the y=0.31 band
                    bool hi = ((x + y) & 1) == 0;
                    bandImg[i] = hi ? (byte)220 : (byte)40;
                    bandImg[i + 1] = hi ? (byte)170 : (byte)55;
                    bandImg[i + 2] = hi ? (byte)90 : (byte)210;
                }
                else
                {
                    // Calm uniform dark backdrop elsewhere
                    bandImg[i] = 36;
                    bandImg[i + 1] = 28;
                    bandImg[i + 2] = 22;
                }
                bandImg[i + 3] = 255;
            }
        }
        var bandAnalysis = ThemeVisualAnalyzer.Analyze(bandImg, w, h, 16d / 9);
        var bannerCrop = ThemeCropMath.FromFraming(
            bandAnalysis.Framing.FocusX, bandAnalysis.Framing.FocusY, bandAnalysis.Framing.Zoom,
            imageAspect: 16d / 9, targetAspect: ThemeVisualAnalyzer.TypicalBannerAspect);
        check(Math.Abs(bannerCrop.CenterY - 0.31) <= 0.035 && bandAnalysis.Framing.FocusY <= 25,
            $"Saliency fallback converts center→alignment accurately (FocusY={bandAnalysis.Framing.FocusY}, CenterY={bannerCrop.CenterY:F3} ≈ 0.31)");

        // B. Left-rail saliency round-trip on off-center subject (x ≈ 0.78) using real vertical rail aspect (0.24):
        byte[] rightSubjImg = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int i = (y * w + x) * 4;
                bool inSubject = x is >= 112 and <= 138 && y is >= 14 and <= 64;
                if (inSubject)
                {
                    bool hi = ((x + y) & 1) == 0;
                    rightSubjImg[i] = hi ? (byte)230 : (byte)30;
                    rightSubjImg[i + 1] = hi ? (byte)190 : (byte)45;
                    rightSubjImg[i + 2] = hi ? (byte)120 : (byte)225;
                }
                else
                {
                    rightSubjImg[i] = 32;
                    rightSubjImg[i + 1] = 26;
                    rightSubjImg[i + 2] = 20;
                }
                rightSubjImg[i + 3] = 255;
            }
        }
        var rightSubjAnalysis = ThemeVisualAnalyzer.Analyze(rightSubjImg, w, h, 16d / 9);
        var railCrop = ThemeCropMath.FromFraming(
            rightSubjAnalysis.Framing.RailX, rightSubjAnalysis.Framing.RailY, rightSubjAnalysis.Framing.RailZoom,
            imageAspect: 16d / 9, targetAspect: ThemeVisualAnalyzer.TypicalRailAspect);
        check(Math.Abs(railCrop.CenterX - 0.78) <= 0.06,
            $"Vertical rail saliency centers off-center subject accurately (RailX={rightSubjAnalysis.Framing.RailX}, CenterX={railCrop.CenterX:F3} ≈ 0.78)");

        // C. ComputeFaceAwareFraming across normal (4.8:1), 1080p (6.8:1), and maximized (9.2:1) banner aspects:
        //    Verify BOTH default single framing (survives window resize!) AND explicit targetBannerAspect keep
        //    the eye line inside the sharp un-faded band [0.14..0.64] and never crop off the top of the head.
        var fallback = new ThemeFraming(50, 36, 100, 50, 35, 100);
        var testFaces = new (string Name, DetectedFace Face)[]
        {
            ("high-small-profile (97b31064-like)", new DetectedFace(0.642f, 0.148f, 0.043f, 0.108f, 0.48f, IsAnime: true)),
            ("upper-portrait", new DetectedFace(0.50f, 0.24f, 0.16f, 0.18f, 0.85f, IsAnime: true)),
            ("mid-portrait", new DetectedFace(0.52f, 0.32f, 0.12f, 0.22f, 0.82f, IsAnime: true)),
            ("lower-portrait", new DetectedFace(0.50f, 0.68f, 0.16f, 0.18f, 0.82f, IsAnime: true))
        };
        double[] bannerAspects = [4.8, 6.8, 9.2];

        foreach (var (name, face) in testFaces)
        {
            var singleFraming = ThemeVisualAnalyzer.ComputeFaceAwareFraming([face], 16d / 9, fallback, false, 1.0, out bool usedSingle);
            check(usedSingle, $"Single framing uses detected face for {name}");
            foreach (double ba in bannerAspects)
            {
                var crop = ThemeCropMath.FromFraming(singleFraming.FocusX, singleFraming.FocusY, singleFraming.Zoom, 16d / 9, ba);
                double eyeRel = (face.ResolvedEyeY - crop.Y) / crop.Height;
                check(eyeRel is >= 0.22 and <= 0.64 && crop.Y <= face.Top + 0.015,
                    $"Single framing for {name} @ {ba:F1}:1 keeps eyeRel={eyeRel:F2} in sharp band & preserves head top (cropY={crop.Y:F3} <= top={face.Top:F3})");

                var explicitFraming = ThemeVisualAnalyzer.ComputeFaceAwareFraming([face], 16d / 9, fallback, false, 1.0, out bool usedExplicit, targetBannerAspect: ba);
                var explicitCrop = ThemeCropMath.FromFraming(explicitFraming.FocusX, explicitFraming.FocusY, explicitFraming.Zoom, 16d / 9, ba);
                double expEyeRel = (face.ResolvedEyeY - explicitCrop.Y) / explicitCrop.Height;
                check(usedExplicit && expEyeRel is >= 0.32 and <= 0.56 && explicitCrop.Y <= face.Top + 0.01,
                    $"Explicit {ba:F1}:1 framing for {name} centers eyeRel={expEyeRel:F2} in sharp midpoint & preserves head top");
            }
        }

        // D. Verify zero-hit fallback confidence (~0.32) is accepted by ComputeFaceAwareFraming while 0.20 noise is still rejected.
        var fallbackConfFace = new DetectedFace(0.64f, 0.15f, 0.05f, 0.10f, Confidence: 0.32f, IsAnime: true);
        var fallbackConfFraming = ThemeVisualAnalyzer.ComputeFaceAwareFraming([fallbackConfFace], 16d / 9, fallback, false, 1.0, out bool usedFallbackConf);
        check(usedFallbackConf && fallbackConfFraming.FocusY <= 8,
            $"Fallback-confidence anime detection (0.32) drives upper head framing cleanly (FocusY={fallbackConfFraming.FocusY})");
    }

    private static void CheckYoloDecodeAndFallbackGeometry(Action<bool, string> check)
    {
        // 1. Verify horizontal-flip + upper-right sub-crop coordinate unmapping in DecodeYoloV8Faces:
        //    Full image 640x360, crop upper-right (cropX=269, cropY=0, cropW=371, cropH=223), letterboxed into 640x640.
        //    scale = min(640/371, 640/223) = 1.725067, nw = 640, nh = 385, padX = 0, padY = 127.
        const int fullW = 640, fullH = 360;
        const int cropX = 269, cropY = 0, cropW = 371, cropH = 223;
        float scale = Math.Min(640f / cropW, 640f / cropH);
        int padX = (640 - (int)MathF.Round(cropW * scale)) / 2;
        int padY = (640 - (int)MathF.Round(cropH * scale)) / 2;

        // Place a flipped detection corresponding to original full-image face at cx=0.642, cy=0.148, bw=0.045, bh=0.105.
        float origCropCx = (0.642f * fullW - cropX) / cropW; // ~0.382
        float flippedCropCx = 1f - origCropCx;               // ~0.618
        float origCropCy = (0.148f * fullH - cropY) / cropH; // ~0.239
        float cropBw = (0.045f * fullW) / cropW;
        float cropBh = (0.105f * fullH) / cropH;

        var tensor = new DenseTensor<float>([1, 5, 2]);
        // Anchor 0: valid flipped fallback detection (conf=0.35)
        tensor[0, 0, 0] = flippedCropCx * cropW * scale + padX;
        tensor[0, 1, 0] = origCropCy * cropH * scale + padY;
        tensor[0, 2, 0] = cropBw * cropW * scale;
        tensor[0, 3, 0] = cropBh * cropH * scale;
        tensor[0, 4, 0] = 0.35f;
        // Anchor 1: absurdly flat ribbon box (aspect 5.0 in pixel space) -> must be rejected by fallback geometry filter
        tensor[0, 0, 1] = 0.5f * cropW * scale + padX;
        tensor[0, 1, 1] = 0.5f * cropH * scale + padY;
        tensor[0, 2, 1] = 0.6f * cropW * scale;
        tensor[0, 3, 1] = 0.08f * cropH * scale;
        tensor[0, 4, 1] = 0.40f;

        var decoded = LocalFaceDetector.DecodeYoloV8Faces(
            tensor, fullW, fullH, cropX, cropY, cropW, cropH,
            scale, padX, padY, flipX: true, confidenceThreshold: 0.30f, applyFallbackFilter: true);
        check(decoded.Count == 1
            && Math.Abs(decoded[0].CenterX - 0.642f) < 0.005f
            && Math.Abs(decoded[0].CenterY - 0.148f) < 0.005f
            && Math.Abs(decoded[0].Width - 0.045f) < 0.005f
            && Math.Abs(decoded[0].Height - 0.105f) < 0.005f,
            $"DecodeYoloV8Faces unmaps flipped sub-crop coordinates accurately and filters malformed boxes (count={decoded.Count}, cx={decoded.FirstOrDefault().CenterX:F3}, cy={decoded.FirstOrDefault().CenterY:F3})");

        // 2. Verify pixel-space geometry filter accepts small 16:9 side-profile anime face and rejects extreme aspect ratios.
        check(LocalFaceDetector.IsPlausibleFallbackFace(0.043f, 0.108f, 640, 360)
            && !LocalFaceDetector.IsPlausibleFallbackFace(0.40f, 0.04f, 640, 360)
            && !LocalFaceDetector.IsPlausibleFallbackFace(0.03f, 0.50f, 640, 360)
            && !LocalFaceDetector.IsPlausibleFallbackFace(0.80f, 0.85f, 640, 360),
            "IsPlausibleFallbackFace accepts 16:9 side-profile faces (pxAspect ~0.71) and rejects extreme ribbon/oversized boxes");
    }

    private static void CheckNoFaceAndMissingModelFallback(Action<bool, string> check)
    {
        var fallback = new ThemeFraming(42, 31, 100, 48, 33, 100);
        var emptyResult = ThemeVisualAnalyzer.ComputeFaceAwareFraming([], 16d / 9, fallback, false, 1.0, out bool usedEmpty);
        check(!usedEmpty && emptyResult == fallback, "Empty face list returns saliency fallback unchanged");

        var lowConfFace = new DetectedFace(0.80f, 0.80f, 0.20f, 0.20f, Confidence: 0.20f, IsAnime: true);
        var lowConfResult = ThemeVisualAnalyzer.ComputeFaceAwareFraming([lowConfFace], 16d / 9, fallback, false, 1.0, out bool usedLow);
        check(!usedLow && lowConfResult == fallback, "Low-confidence face below gate returns saliency fallback unchanged");

        // Missing model directory must cleanly fall back to saliency without throwing.
        string missingDir = Path.Combine(Path.GetTempPath(), $"wallarchivist-missing-models-{Guid.NewGuid():N}");
        using var missingDetector = new LocalFaceDetector(missingDir, TimeSpan.FromMilliseconds(100));
        check(!missingDetector.HasAnyModel, "Detector reports HasAnyModel=false when models directory is absent");

        byte[] synthetic = CreateSyntheticLandscapeBgra(160, 90);
        var baseline = ThemeVisualAnalyzer.Analyze(synthetic, 160, 90);
        var withMissingModels = ThemeVisualAnalyzer.AnalyzeWithFaces(synthetic, 160, 90, faceDetector: missingDetector, enableFaceDetection: true);
        check(withMissingModels.Framing == baseline.Framing && withMissingModels.Palette == baseline.Palette,
            "AnalyzeWithFaces matches saliency baseline cleanly when models are unavailable");
    }

    private static void CheckLazyLoadAndIdleUnloadSafety(Action<bool, string> check)
    {
        string modelsDir = LocateModelsDir(check);
        string yunetPath = Path.Combine(modelsDir, LocalVisionModels.HumanFaceModelFile);

        using var lazy = new LazyOnnxSession(yunetPath, idleTimeout: TimeSpan.FromMilliseconds(120), intraOpThreads: 2);
        check(!lazy.IsLoaded && lazy.LoadCount == 0 && lazy.UnloadCount == 0,
            "LazyOnnxSession starts unloaded (0 MB resting RAM before first use)");

        // Trigger lazy load via real session access + verify deferred unload while in-flight.
        bool unloadedDuringFlight = false;
        bool ok1 = lazy.TryExecute(session =>
        {
            // Calling UnloadNow while in-flight must defer disposal until TryExecute exits.
            lazy.UnloadNow();
            unloadedDuringFlight = !lazy.IsLoaded;
            return session.InputMetadata.ContainsKey("input");
        }, out bool hasInput);
        check(ok1 && hasInput && !unloadedDuringFlight && !lazy.IsLoaded && lazy.LoadCount == 1 && lazy.UnloadCount == 1,
            "In-flight UnloadNow safely defers session disposal until execution finishes");

        // Trigger second load and verify automatic idle timer unloads cleanly.
        bool ok2 = lazy.TryExecute(session => session.OutputMetadata.Count > 0, out bool hasOutputs);
        check(ok2 && hasOutputs && lazy.IsLoaded && lazy.LoadCount == 2,
            "LazyOnnxSession cleanly reloads after previous unload");

        var sw = Stopwatch.StartNew();
        while (lazy.IsLoaded && sw.ElapsedMilliseconds < 2000)
            Thread.Sleep(25);
        check(!lazy.IsLoaded && lazy.UnloadCount == 2,
            "LazyOnnxSession auto-unloads after idle timeout");

        // Post-dispose UnloadNow (e.g., queued idle timer callback or shutdown) must never throw ObjectDisposedException.
        lazy.Dispose();
        lazy.UnloadNow();
        check(!lazy.TryExecute(_ => true, out _), "Disposed LazyOnnxSession ignores UnloadNow and rejects TryExecute cleanly");

        // Wave B5 P0-2 regression: native ONNX loader failures & corrupt model files are classified and handled without crashing.
        check(LazyOnnxSession.IsNativeLoadException(new DllNotFoundException("onnxruntime.dll"))
            && LazyOnnxSession.IsNativeLoadException(new BadImageFormatException("onnxruntime.dll"))
            && LazyOnnxSession.IsNativeLoadException(new EntryPointNotFoundException("OrtGetApiBase"))
            && LazyOnnxSession.IsNativeLoadException(new TypeInitializationException("Microsoft.ML.OnnxRuntime.NativeMethods", new DllNotFoundException()))
            && !LazyOnnxSession.IsNativeLoadException(new IOException("disk"))
            && !LazyOnnxSession.IsNativeLoadException(new InvalidOperationException("state")),
            "LazyOnnxSession.IsNativeLoadException accurately identifies native ONNX loader failures");
        check(LazyOnnxSession.IsRecoverableSessionException(new DllNotFoundException("onnxruntime.dll"))
            && LazyOnnxSession.IsRecoverableSessionException(new TypeInitializationException("NativeMethods", null))
            && LazyOnnxSession.IsRecoverableSessionException(new InvalidDataException("corrupt"))
            && !LazyOnnxSession.IsRecoverableSessionException(new OutOfMemoryException()),
            "LazyOnnxSession.IsRecoverableSessionException includes native load failures while excluding OOM");

        string corruptModel = Path.Combine(Path.GetTempPath(), $"wallarchivist-corrupt-{Guid.NewGuid():N}.onnx");
        try
        {
            File.WriteAllBytes(corruptModel, [0x01, 0x02, 0x03, 0x04, 0xFF]);
            using var corruptSession = new LazyOnnxSession(corruptModel, idleTimeout: TimeSpan.FromMilliseconds(100));
            bool ranCorrupt = corruptSession.TryExecute(_ => true, out _);
            check(!ranCorrupt && !corruptSession.IsLoaded && corruptSession.LoadCount == 0,
                "Corrupt ONNX model file fails gracefully in TryExecute without throwing");
        }
        finally
        {
            if (File.Exists(corruptModel)) File.Delete(corruptModel);
        }

        // Real CPU inference smoke test for both face detector & visual classifier + immediate unload.
        byte[] synthetic = CreateSyntheticLandscapeBgra(256, 144);
        using var faceDetector = new LocalFaceDetector(modelsDir, TimeSpan.FromMilliseconds(200));
        var faces = faceDetector.DetectFaces(synthetic, 256, 144);
        check(faces.Count == 0, "Real CPU face detector produces zero false positives on synthetic gradient scenery");
        faceDetector.UnloadSessions();
        check(!faceDetector.IsAnimeSessionLoaded && !faceDetector.IsHumanSessionLoaded,
            "Face detector unloads both native ONNX sessions cleanly");

        using var classifier = new LocalVisualClassifier(modelsDir, TimeSpan.FromMilliseconds(200));
        check(!classifier.IsSessionLoaded, "Visual classifier starts unloaded");
        var visualRes = classifier.ClassifyBgra(synthetic, 256, 144);
        check(classifier.IsSessionLoaded && visualRes.TopCandidate is not null,
            "Real CPU TinyCLIP inference executes cleanly and produces scored candidates");
        classifier.UnloadSession();
        check(!classifier.IsSessionLoaded, "Visual classifier unloads native ONNX session cleanly");
    }

    private static void CheckVisualClassifierConfidenceGating(Action<bool, string> check)
    {
        float[] Basis(int index)
        {
            var v = new float[512];
            v[index] = 1f;
            return v;
        }

        var scenery = new (string Id, float[] Vector)[]
        {
            ("cherry-blossom", Basis(0)),
            ("night", Basis(1)),
            ("snow", Basis(2)),
            ("cyberpunk", Basis(3))
        };
        var anchors = new (string Id, float[] Vector)[]
        {
            ("_anchor_character", Basis(4))
        };

        // 1. Confident scenery vector (cos=0.60 on cherry-blossom, 0 on anchor) -> accepted.
        var sakuraImg = new float[512];
        sakuraImg[0] = 0.60f;
        sakuraImg[10] = 0.80f;
        var sakuraRes = LocalVisualClassifier.ScoreAgainstVectors(sakuraImg, scenery, anchors);
        check(!sakuraRes.SuppressedByAnchor && sakuraRes.Accepted.Count == 1 && sakuraRes.Accepted[0].SceneryId == "cherry-blossom",
            "High-confidence scenery vector passes confidence gate");

        // 2. Character portrait anchor outscoring scenery -> suppressed cleanly.
        var portraitImg = new float[512];
        portraitImg[0] = 0.38f;
        portraitImg[4] = 0.45f; // character anchor stronger than scenery
        portraitImg[11] = 0.808f;
        var portraitRes = LocalVisualClassifier.ScoreAgainstVectors(portraitImg, scenery, anchors);
        check(portraitRes.SuppressedByAnchor && portraitRes.Accepted.Count == 0,
            "Portrait anchor outscoring scenery suppresses spurious scenery suggestions");

        // 3. Low cosine below threshold -> rejected cleanly.
        var weakImg = new float[512];
        weakImg[1] = 0.22f;
        weakImg[12] = 0.975f;
        var weakRes = LocalVisualClassifier.ScoreAgainstVectors(weakImg, scenery, anchors);
        check(!weakRes.SuppressedByAnchor && weakRes.Accepted.Count == 0,
            "Weak cosine below threshold is cleanly gated out");

        // 4. Close dual scenery match (night + cyberpunk both strong and within gap) -> accepts top-2.
        var cyberNightImg = new float[512];
        cyberNightImg[1] = 0.48f;
        cyberNightImg[3] = 0.46f;
        cyberNightImg[13] = MathF.Sqrt(1f - 0.48f * 0.48f - 0.46f * 0.46f);
        var dualRes = LocalVisualClassifier.ScoreAgainstVectors(cyberNightImg, scenery, anchors);
        check(dualRes.Accepted.Count == 2
            && dualRes.Accepted[0].SceneryId == "night"
            && dualRes.Accepted[1].SceneryId == "cyberpunk",
            "Close dual high-confidence scenery signals return both tags");
    }

    private static void CheckNonDestructiveMergeRules(Action<bool, string> check)
    {
        var rules = ClassificationRules.Parse("""
        {
          "version": 1,
          "works": [
            { "id": "genshin", "name": "原神", "characters": [
              { "id": "hu-tao", "name": "胡桃" }
            ] }
          ],
          "scenery": [
            { "id": "night", "name": "夜景", "aliases": ["Night Sky"] },
            { "id": "cherry-blossom", "name": "樱花" },
            { "id": "cyberpunk", "name": "赛博朋克" }
          ],
          "items": {
            "1001": {
              "workIds": ["genshin"],
              "characters": [{ "workId": "genshin", "characterId": "hu-tao" }],
              "customTags": ["精修"],
              "vision": { "source": "人工校验", "clue": "保留原依据" }
            },
            "1002": {
              "sceneryIds": ["night"]
            }
          }
        }
        """);

        var inputs = new[]
        {
            new ClassificationInput("p1001", "1001", "Untitled 1", null, "scene", [], [], "a", "a"),
            new ClassificationInput("p1002", "1002", "Untitled 2", null, "scene", [], [], "a", "a"),
            new ClassificationInput("p1003", "1003", "Night Sky Demo", null, "scene", [], [], "a", "a"),
            new ClassificationInput("p1004", "1004", "Untitled 4", null, "scene", [], [], "a", "a"),
            new ClassificationInput("p1005", "1005", "Untitled 5", null, "scene", [], [], "a", "a"),
            new ClassificationInput("p1006", "1006", "Untitled 6", null, "scene", [], [], "a", "a")
        };
        var index = new ClassificationIndex(inputs, rules);

        var manualOverrides = new Dictionary<string, WallpaperTagOverrides>(StringComparer.OrdinalIgnoreCase)
        {
            // 1004 has a manual scenery addition -> must NOT be touched.
            ["workshop:1004"] = new([new ClassificationTag(new FacetKey(FacetKind.Scenery, "night"), "夜景", "手动添加")], []),
            // 1005 manually removed cherry-blossom -> must NOT re-suggest cherry-blossom.
            ["workshop:1005"] = new([], [new FacetKey(FacetKind.Scenery, "cherry-blossom")])
        };

        var suggestions = new[]
        {
            new LocalVisualSuggestion("1001", "p1001", "Item 1001", ["cyberpunk"], [new("cyberpunk", 0.40f, 0.42f)], "赛博朋克 42% (0.40)"),
            new LocalVisualSuggestion("1002", "p1002", "Item 1002", ["cyberpunk"], [new("cyberpunk", 0.41f, 0.44f)], "赛博朋克 44% (0.41)"),
            new LocalVisualSuggestion("1003", "p1003", "Item 1003", ["cyberpunk"], [new("cyberpunk", 0.42f, 0.45f)], "赛博朋克 45% (0.42)"),
            new LocalVisualSuggestion("1004", "p1004", "Item 1004", ["cyberpunk"], [new("cyberpunk", 0.42f, 0.45f)], "赛博朋克 45% (0.42)"),
            new LocalVisualSuggestion("1005", "p1005", "Item 1005", ["cherry-blossom"], [new("cherry-blossom", 0.39f, 0.38f)], "樱花 38% (0.39)"),
            new LocalVisualSuggestion("1006", "p1006", "Item 1006", ["unknown-scenery"], [new("unknown-scenery", 0.50f, 0.50f)], "unknown")
        };

        var decision = LocalVisualClassifier.BuildNonDestructivePatch(suggestions, rules, rules, index, manualOverrides);
        check(decision.IncludedCount == 1
            && decision.SkippedManualOverrideCount == 2
            && decision.SkippedExistingSceneryCount == 2
            && decision.SkippedUnknownSceneryCount == 1,
            $"Non-destructive merge gate counts exact (inc={decision.IncludedCount}, manual={decision.SkippedManualOverrideCount}, existing={decision.SkippedExistingSceneryCount}, unknown={decision.SkippedUnknownSceneryCount})");

        var (merged, summary) = rules.MergeWithPatch(decision.PatchJson);
        check(summary.UpsertedItems == 1 && merged.Items is not null, "Generated visual patch merges cleanly via ClassificationRules.MergeWithPatch");

        var item1001 = merged.Items!["1001"];
        check(item1001.SceneryIds is ["cyberpunk"]
            && item1001.WorkIds is ["genshin"]
            && item1001.Characters?.Length == 1
            && item1001.CustomTags is ["精修"]
            && item1001.Vision?.Source == "人工校验",
            "Visual merge fills missing scenery while preserving existing works, characters, custom tags, and prior Vision evidence");
        check(merged.Items["1002"].SceneryIds is ["night"], "Existing item scenery is never overwritten");
        check(!merged.Items.ContainsKey("1003") && !merged.Items.ContainsKey("1004") && !merged.Items.ContainsKey("1005"),
            "Title-matched scenery and manually overridden wallpapers are untouched");
    }

    private static void CheckSmartFaceFramingSettingsPersistence(Action<bool, string> check)
    {
        var temp = Directory.CreateTempSubdirectory("wallarchivist-smartface-");
        try
        {
            // Older appearance.json without smartFaceFraming defaults to true.
            File.WriteAllText(Path.Combine(temp.FullName, AppearanceSettings.FileName), """{"scene":"city"}""");
            check(AppearanceSettings.Read(temp.FullName).SmartFaceFraming,
                "Legacy appearance.json without smartFaceFraming defaults to enabled");

            (new AppearanceSettings { SmartFaceFraming = false }).Save(temp.FullName);
            check(!AppearanceSettings.Read(temp.FullName).SmartFaceFraming,
                "SmartFaceFraming=false persists cleanly across save/read");
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    private static byte[] CreateSyntheticLandscapeBgra(int w, int h)
    {
        byte[] bgra = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            byte b = (byte)(200 - y * 120 / h);
            byte g = (byte)(120 + y * 50 / h);
            byte r = (byte)(40 + y * 60 / h);
            for (int x = 0; x < w; x++)
            {
                int i = (y * w + x) * 4;
                bgra[i] = b;
                bgra[i + 1] = g;
                bgra[i + 2] = r;
                bgra[i + 3] = 255;
            }
        }
        return bgra;
    }
}
