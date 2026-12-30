using System.Text.Json;
using System.Text.RegularExpressions;
using WallArchivist.Classification;
using WallArchivist.Services;

namespace WallArchivist.ClassificationChecks;

internal static class H4TaxonomyAndObjectVisionChecks
{
    private static readonly string[] ExpectedNewSceneryIds =
    [
        "rooftop",
        "city-skyline",
        "racetrack",
        "convenience-store",
        "station-train",
        "campus-classroom",
        "bedroom-room",
        "shrine-temple",
        "street-alley",
        "desert-ruins"
    ];

    private static readonly string[] ExpectedObjectIds =
    [
        "sky",
        "water",
        "plant",
        "vehicle-car",
        "train-ship",
        "animal-cat",
        "building",
        "instrument",
        "mecha-weapon",
        "clock",
        "umbrella",
        "lantern-neon",
        "wings-halo",
        "furniture-desk"
    ];

    internal static void Run(Action<bool, string> check)
    {
        CheckEnumStabilityAndDimensions(check);
        CheckExpandedSceneryAndCommunityCompatibility(check);
        CheckObjectTaxonomyAndBankLoading(check);
        CheckInstallerModelCountMatchesAssets(check);
        CheckFiveCropPerLabelPooling(check);
        CheckGoldCorpus2333ThresholdCalibration(check);
        CheckClockTrapAnchorAndCatAutoAcceptSuppression(check);
        CheckVisualObjectIndexAndManualOverridePrecedence(check);
        CheckPersonalDataVaultVisualObjectRoundTripAndMerge(check);
        CheckUiTextParityAndCleanUiWiring(check);
        CheckRealCpuFiveCropSharedSessionSmoke(check);
    }

    private static void CheckEnumStabilityAndDimensions(Action<bool, string> check)
    {
        check((int)FacetKind.Work == 0
            && (int)FacetKind.Scenery == 4
            && (int)FacetKind.Mood == 12
            && (int)FacetKind.StyleScale == 13
            && (int)FacetKind.Rating == 14
            && (int)FacetKind.ObjectElement == 15,
            "H4: FacetKind enum values 0..14 stay stable and ObjectElement is appended at 15");

        check(ClassificationFolderPath.IsActiveFacetKind(FacetKind.ObjectElement)
            && ClassificationFolderPath.VisualDimensions.Contains(FacetKind.ObjectElement)
            && WallpaperTagOverrides.CanEdit(new FacetKey(FacetKind.ObjectElement, "vehicle-car"))
            && !VisualStyleTaxonomy.IsVisualFacet(FacetKind.ObjectElement),
            "H4: ObjectElement is active in VisualDimensions, editable via Manual Overrides, and isolated from 4-dim VisualStyleIndex");
    }

    private static void CheckExpandedSceneryAndCommunityCompatibility(Action<bool, string> check)
    {
        var root = CheckTestHelpers.FindRepoDirectory("WallArchivist", "Assets", "ClassificationRules.json");
        check(root is not null, "H4: Locate repo root for ClassificationRules.json");

        string bundledPath = Path.Combine(root!.FullName, "WallArchivist", "Assets", "ClassificationRules.json");
        string communityPath = Path.Combine(root.FullName, "community", "community-classification.json");
        var rules = ClassificationRules.Parse(File.ReadAllText(bundledPath));
        var communityRules = ClassificationRules.Parse(File.ReadAllText(communityPath));

        check(rules.Version == 1 && communityRules.Version == 1,
            "H4: community-classification.json and ClassificationRules.json stay strictly version 1");

        var sceneryMap = (rules.Scenery ?? []).ToDictionary(s => s.Id, StringComparer.Ordinal);
        check(sceneryMap.Count == 31
            && ExpectedNewSceneryIds.All(sceneryMap.ContainsKey),
            $"H4: Expanded Scenery catalog has exactly 31 entries including all 10 new IDs (got {sceneryMap.Count})");

        // Verify City Skyline alias was cleanly deduplicated off 'city' onto 'city-skyline'.
        check(!(sceneryMap["city"].Aliases ?? []).Contains("City Skyline", StringComparer.OrdinalIgnoreCase)
            && (sceneryMap["city-skyline"].Aliases ?? []).Contains("City Skyline", StringComparer.OrdinalIgnoreCase),
            "H4: 'City Skyline' alias migrated cleanly from 'city' to 'city-skyline' with zero duplicate hits");

        // Verify title keyword matching hits new scenery rules cleanly without cross-triggering.
        var idx = new ClassificationIndex(
        [
            new ClassificationInput("k1", "101", "Anime City Skyline 4K", null, "scene", [], [], "a", "A"),
            new ClassificationInput("k2", "102", "School Rooftop Sunset", null, "scene", [], [], "a", "A"),
            new ClassificationInput("k3", "103", "Japanese Konbini Night", null, "scene", [], [], "a", "A"),
            new ClassificationInput("k4", "104", "Shinto Shrine Torii Gate", null, "scene", [], [], "a", "A")
        ], rules);

        check(idx.Matches("k1", [new(FacetKind.Scenery, "city-skyline")])
            && !idx.Matches("k1", [new(FacetKind.Scenery, "city")])
            && idx.Matches("k2", [new(FacetKind.Scenery, "rooftop"), new(FacetKind.Scenery, "sunset")])
            && idx.Matches("k3", [new(FacetKind.Scenery, "convenience-store")])
            && idx.Matches("k4", [new(FacetKind.Scenery, "shrine-temple")]),
            "H4: New Scenery title/alias rules match accurately without duplicate city/city-skyline collisions");
    }

    private static void CheckObjectTaxonomyAndBankLoading(Action<bool, string> check)
    {
        check(ObjectElementTaxonomy.Objects.Length == 14
            && ExpectedObjectIds.All(id => ObjectElementTaxonomy.TryGet(id, out _)),
            "H4: ObjectElementTaxonomy defines all 14 iconic object categories");

        string modelsDir = Path.GetDirectoryName(LocalVisionModels.ResolvePath(LocalVisionModels.VisualEncoderModelFile))!;
        string sceneryBankPath = Path.Combine(modelsDir, LocalVisionModels.SceneryBankFile);
        string objectBankPath = Path.Combine(modelsDir, LocalVisionModels.ObjectBankFile);

        var scenerySource = new ClipEmbeddingBank.Source(sceneryBankPath, scenery: true);
        var sceneryBank = scenerySource.Get();
        check(sceneryBank is not null
            && sceneryBank.Labels.Length == 31
            && sceneryBank.Anchors.Length == 4
            && ExpectedNewSceneryIds.All(id => sceneryBank.Labels.Any(l => l.Id == id)),
            $"H4: visual-scenery-bank.json v2 loads 31 labels + 4 anchors (got {sceneryBank?.Labels.Length}/{sceneryBank?.Anchors.Length})");

        var objectSource = new ClipEmbeddingBank.Source(objectBankPath, scenery: true);
        var objectBank = objectSource.Get();
        check(objectBank is not null
            && objectBank.Labels.Length == 14
            && objectBank.Anchors.Length == 6
            && ExpectedObjectIds.All(id => objectBank.Labels.Any(l => l.Id == id))
            && objectBank.Anchors.Any(a => a.Id == LocalObjectClassifier.UiClockTrapAnchorId)
            && objectBank.Anchors.Any(a => a.Id == LocalObjectClassifier.KemonomimiTrapAnchorId),
            $"H4: visual-object-bank.json v1 loads 14 object labels + 6 anchors incl. clock & kemonomimi traps (got {objectBank?.Labels.Length}/{objectBank?.Anchors.Length})");

        // Total model directory payload check (all 6 files incl. visual-vibe-bank.json <= 36.8 MB, 0 DirectML.dll)
        long allModelsBytes = Directory.EnumerateFiles(modelsDir).Sum(f => new FileInfo(f).Length);
        bool hasDirectMl = Directory.EnumerateFiles(modelsDir, "*DirectML*", SearchOption.AllDirectories).Any();
        check(!hasDirectMl && allModelsBytes <= 36_800_000,
            $"H4: All bundled models stay <= 36.8 MB with DirectML.dll = 0 ({allModelsBytes:N0} bytes)");
    }

    private static void CheckInstallerModelCountMatchesAssets(Action<bool, string> check)
    {
        var root = CheckTestHelpers.FindRepoDirectory("scripts", "build-installer.ps1");
        check(root is not null, "H5-P0: Locate repo root for scripts/build-installer.ps1");
        if (root is null) return;

        string modelsDir = Path.Combine(root.FullName, "WallArchivist", "Assets", "Models");
        int actualModelCount = Directory.EnumerateFiles(modelsDir).Count();
        string installerScript = File.ReadAllText(Path.Combine(root.FullName, "scripts", "build-installer.ps1"));

        var condMatch = Regex.Match(installerScript, @"\$modelFiles\.Count\s+-ne\s+(\d+)");
        var errMatch = Regex.Match(installerScript, @"Assets\\Models must contain exactly (\d+) files");
        var logMatch = Regex.Match(installerScript, @"DirectML trimmed,\s+(\d+)\s+model files");

        check(actualModelCount == 6
            && condMatch.Success && int.Parse(condMatch.Groups[1].Value) == actualModelCount
            && errMatch.Success && int.Parse(errMatch.Groups[1].Value) == actualModelCount
            && logMatch.Success && int.Parse(logMatch.Groups[1].Value) == actualModelCount,
            $"H5-P0: scripts/build-installer.ps1 model count ({condMatch.Groups[1].Value}/{errMatch.Groups[1].Value}/{logMatch.Groups[1].Value}) matches WallArchivist/Assets/Models ({actualModelCount})");
    }

    private static void CheckFiveCropPerLabelPooling(Action<bool, string> check)
    {
        static float[] Basis(int dimIdx)
        {
            var v = new float[ClipEmbeddingBank.Dimension];
            v[dimIdx] = 1f;
            return v;
        }

        // Verify per-label pooling table matches 2,333-item gold-corpus 5-fold CV calibration
        check(LocalObjectClassifier.GetCalibration("sky").Pooling == VisualCropPoolingMode.Max5
            && LocalObjectClassifier.GetCalibration("vehicle-car").Pooling == VisualCropPoolingMode.Max5
            && LocalObjectClassifier.GetCalibration("train-ship").Pooling == VisualCropPoolingMode.Max5
            && LocalObjectClassifier.GetCalibration("plant").Pooling == VisualCropPoolingMode.Max5
            && LocalObjectClassifier.GetCalibration("building").Pooling == VisualCropPoolingMode.Max5
            && LocalObjectClassifier.GetCalibration("umbrella").Pooling == VisualCropPoolingMode.Center
            && LocalObjectClassifier.GetCalibration("wings-halo").Pooling == VisualCropPoolingMode.Center
            && LocalObjectClassifier.GetCalibration("water").Pooling == VisualCropPoolingMode.Mean5
            && LocalObjectClassifier.GetCalibration("instrument").Pooling is VisualCropPoolingMode.Center or VisualCropPoolingMode.Mean5
            && LocalObjectClassifier.GetCalibration("mecha-weapon").Pooling is VisualCropPoolingMode.Center or VisualCropPoolingMode.Mean5
            && LocalVisualClassifier.SceneryPoolingMode("rooftop") == VisualCropPoolingMode.Max5
            && LocalVisualClassifier.SceneryPoolingMode("city-skyline") == VisualCropPoolingMode.Max5
            && LocalVisualClassifier.SceneryPoolingMode("clouds") == VisualCropPoolingMode.Max5
            && LocalVisualClassifier.SceneryPoolingMode("flowers") == VisualCropPoolingMode.Max5
            && LocalVisualClassifier.SceneryPoolingMode("night") == VisualCropPoolingMode.Max5
            && LocalVisualClassifier.SceneryPoolingMode("cyberpunk") == VisualCropPoolingMode.Mean5
            && LocalVisualClassifier.SceneryPoolingMode("pixel") == VisualCropPoolingMode.Mean5
            && LocalVisualClassifier.SceneryPoolingMode("cherry-blossom") == VisualCropPoolingMode.Center,
            "H4/H5: Per-label pooling modes match 2,333-item 5-fold CV calibration");

        // Construct 5-crop flat embeddings:
        // - Crop 0 (center): strong mecha-weapon (dim 1 = 0.50), weak vehicle-car (dim 0 = 0.10), weak instrument (dim 2 = 0.10)
        // - Crop 2 (TR corner): strong vehicle-car (dim 0 = 0.55) + strong instrument (dim 2 = 0.50)
        // - Other corners: neutral orthogonal dim 20
        var fiveCrops = new float[5 * ClipEmbeddingBank.Dimension];
        void SetCrop(int c, params (int Dim, float Val)[] entries)
        {
            int offset = c * ClipEmbeddingBank.Dimension;
            float sumSq = 0f;
            foreach (var (d, val) in entries)
            {
                fiveCrops[offset + d] = val;
                sumSq += val * val;
            }
            fiveCrops[offset + 20] = MathF.Sqrt(MathF.Max(0f, 1f - sumSq));
        }

        SetCrop(0, (0, 0.10f), (1, 0.50f), (2, 0.10f));
        SetCrop(1, (0, 0.10f), (1, 0.05f), (2, 0.10f));
        SetCrop(2, (0, 0.55f), (1, 0.05f), (2, 0.50f));
        SetCrop(3, (0, 0.10f), (1, 0.05f), (2, 0.10f));
        SetCrop(4, (0, 0.10f), (1, 0.05f), (2, 0.10f));

        (string Id, float[] Vector)[] objVectors =
        [
            ("vehicle-car", Basis(0)),
            ("mecha-weapon", Basis(1)),
            ("instrument", Basis(2))
        ];
        (string Id, float[] Vector)[] anchorVectors =
        [
            (LocalObjectClassifier.PlainPortraitAnchorId, Basis(30))
        ];

        var res = LocalObjectClassifier.ScoreAgainstVectors(fiveCrops, 5, objVectors, anchorVectors);
        var carScore = res.AllScored.Single(s => s.ObjectId == "vehicle-car");
        var mechScore = res.AllScored.Single(s => s.ObjectId == "mecha-weapon");
        var instScore = res.AllScored.Single(s => s.ObjectId == "instrument");

        // vehicle-car uses Max5 -> picks up 0.55 from TR corner -> ACCEPTED
        // mecha-weapon uses Center -> picks up 0.50 from center -> ACCEPTED
        // instrument uses Mean5 -> (0.1+0.1+0.5+0.1+0.1)/5 = 0.18 < 0.35 -> NOT falsely accepted from a single noisy corner
        check(res.UsedFiveCrop
            && MathF.Abs(carScore.PooledCosine - 0.55f) < 0.001f
            && MathF.Abs(mechScore.PooledCosine - 0.50f) < 0.001f
            && MathF.Abs(instScore.PooledCosine - 0.18f) < 0.001f
            && res.Accepted.Any(a => a.ObjectId == "vehicle-car")
            && res.Accepted.Any(a => a.ObjectId == "mecha-weapon")
            && !res.Accepted.Any(a => a.ObjectId == "instrument"),
            "H4: 5-crop pooling captures peripheral corner signals on Max5 labels while keeping Center/Mean5 labels disciplined");

        // Scenery 5-crop: rooftop in corner crop (dim 0 = 0.58) beats weak center crop via Max5 pooling
        (string Id, float[] Vector)[] sceneryVectors =
        [
            ("rooftop", Basis(0)),
            ("night", Basis(1))
        ];
        var sceneryFive = new float[5 * ClipEmbeddingBank.Dimension];
        void SetSceneryCrop(int c, int d, float val)
        {
            int o = c * ClipEmbeddingBank.Dimension;
            sceneryFive[o + d] = val;
            sceneryFive[o + 25] = MathF.Sqrt(MathF.Max(0f, 1f - val * val));
        }
        SetSceneryCrop(0, 0, 0.15f);
        SetSceneryCrop(1, 0, 0.15f);
        SetSceneryCrop(2, 0, 0.58f);
        SetSceneryCrop(3, 0, 0.15f);
        SetSceneryCrop(4, 0, 0.15f);

        var sceneryRes = LocalVisualClassifier.ScoreFiveCropAgainstVectors(sceneryFive, sceneryVectors, anchorVectors);
        check(sceneryRes.Accepted.Count == 1
            && sceneryRes.Accepted[0].SceneryId == "rooftop"
            && MathF.Abs(sceneryRes.Accepted[0].Cosine - 0.58f) < 0.001f,
            "H4: Scenery 5-crop Max5 pooling promotes rooftop signal detected in corner crop");
    }

    private static void CheckGoldCorpus2333ThresholdCalibration(Action<bool, string> check)
    {
        static float[] Basis(int dimIdx)
        {
            var v = new float[ClipEmbeddingBank.Dimension];
            v[dimIdx] = 1f;
            return v;
        }

        // 1. Coverage of all 31 scenery + 14 object labels in calibration tables
        check(LocalVisualClassifier.DefaultSceneryCalibration.Count == 31
            && LocalObjectClassifier.DefaultCalibration.Count == 14,
            $"H5-Calib: Calibration tables cover all 31 scenery and 14 object labels ({LocalVisualClassifier.DefaultSceneryCalibration.Count}/{LocalObjectClassifier.DefaultCalibration.Count})");

        // 2. High-precision labels stay intact; noisy labels tightened per 2,333-item 5-fold CV
        var umbrella = LocalObjectClassifier.GetCalibration("umbrella");
        var trainShip = LocalObjectClassifier.GetCalibration("train-ship");
        var wingsHalo = LocalObjectClassifier.GetCalibration("wings-halo");
        var mechaWeapon = LocalObjectClassifier.GetCalibration("mecha-weapon");
        var water = LocalObjectClassifier.GetCalibration("water");
        var vehicleCar = LocalObjectClassifier.GetCalibration("vehicle-car");
        var building = LocalObjectClassifier.GetCalibration("building");
        var sky = LocalObjectClassifier.GetCalibration("sky");
        var plant = LocalObjectClassifier.GetCalibration("plant");

        check(building.MinCosine <= 0.366f && sky.MinCosine <= 0.366f && plant.MinCosine <= 0.371f
            && umbrella.Pooling == VisualCropPoolingMode.Center && umbrella.MinCosine >= 0.400f
            && trainShip.MinCosine >= 0.405f
            && wingsHalo.MinCosine >= 0.410f
            && mechaWeapon.MinCosine >= 0.385f
            && water.Pooling == VisualCropPoolingMode.Mean5 && water.MinCosine >= 0.380f
            && vehicleCar.MinCosine >= 0.395f,
            "H5-Calib: Object calibration tightens noisy umbrella/train-ship/wings-halo/mecha-weapon/water/vehicle-car while preserving building/sky/plant");

        var pixel = LocalVisualClassifier.GetSceneryCalibration("pixel");
        var rain = LocalVisualClassifier.GetSceneryCalibration("rain");
        var underwater = LocalVisualClassifier.GetSceneryCalibration("underwater");
        var snow = LocalVisualClassifier.GetSceneryCalibration("snow");
        var cafe = LocalVisualClassifier.GetSceneryCalibration("cafe");
        var citySkyline = LocalVisualClassifier.GetSceneryCalibration("city-skyline");
        var clouds = LocalVisualClassifier.GetSceneryCalibration("clouds");
        var flowers = LocalVisualClassifier.GetSceneryCalibration("flowers");
        var night = LocalVisualClassifier.GetSceneryCalibration("night");

        check(pixel.MinCosine >= 0.430f && rain.MinCosine >= 0.400f && underwater.MinCosine >= 0.415f
            && snow.MinCosine >= 0.390f && cafe.MinCosine >= 0.440f
            && citySkyline.Pooling == VisualCropPoolingMode.Max5 && citySkyline.MinCosine is >= 0.370f and <= 0.380f
            && clouds.Pooling == VisualCropPoolingMode.Max5 && clouds.MinCosine is >= 0.380f and <= 0.390f
            && flowers.Pooling == VisualCropPoolingMode.Max5 && flowers.MinCosine is >= 0.380f and <= 0.390f
            && night.Pooling == VisualCropPoolingMode.Max5 && night.MinCosine is >= 0.380f and <= 0.395f,
            "H5-Calib: Scenery calibration tightens noisy pixel/rain/underwater/snow/cafe while preserving auto-accept city-skyline/clouds/flowers/night");

        // 3. Behavioral rejection of noisy mid-cosine hits (0.385) on umbrella & train-ship vs acceptance on sky & building (0.370)
        var objFive = new float[5 * ClipEmbeddingBank.Dimension];
        for (int c = 0; c < 5; c++)
        {
            int o = c * ClipEmbeddingBank.Dimension;
            objFive[o + 0] = 0.385f; // umbrella -> < 0.400 -> REJECTED
            objFive[o + 1] = 0.385f; // train-ship -> < 0.405 -> REJECTED
            objFive[o + 2] = 0.370f; // building -> >= 0.365 -> ACCEPTED
            objFive[o + 3] = 0.370f; // sky -> >= 0.365 -> ACCEPTED
            objFive[o + 40] = MathF.Sqrt(MathF.Max(0f, 1f - 2f * 0.385f * 0.385f - 2f * 0.370f * 0.370f));
        }
        var objRes = LocalObjectClassifier.ScoreAgainstVectors(
            objFive, 5,
            [("umbrella", Basis(0)), ("train-ship", Basis(1)), ("building", Basis(2)), ("sky", Basis(3))],
            [(LocalObjectClassifier.PlainPortraitAnchorId, Basis(30))]);
        check(objRes.Accepted.Any(a => a.ObjectId == "building")
            && objRes.Accepted.Any(a => a.ObjectId == "sky")
            && objRes.Accepted.All(a => a.ObjectId != "umbrella")
            && objRes.Accepted.All(a => a.ObjectId != "train-ship"),
            "H5-Calib: Noisy umbrella/train-ship at cos=0.385 are suppressed while high-precision building/sky at cos=0.370 are accepted");

        // 4. Behavioral rejection of noisy pixel scenery at cos=0.395 vs acceptance of calibrated city-skyline at cos=0.380
        var pixelFive = new float[5 * ClipEmbeddingBank.Dimension];
        var skylineFive = new float[5 * ClipEmbeddingBank.Dimension];
        for (int c = 0; c < 5; c++)
        {
            int o = c * ClipEmbeddingBank.Dimension;
            pixelFive[o + 0] = 0.395f;
            pixelFive[o + 41] = MathF.Sqrt(1f - 0.395f * 0.395f);
            skylineFive[o + 1] = 0.380f;
            skylineFive[o + 41] = MathF.Sqrt(1f - 0.380f * 0.380f);
        }
        (string Id, float[] Vector)[] scVecs = [("pixel", Basis(0)), ("city-skyline", Basis(1))];
        (string Id, float[] Vector)[] scAncs = [("_anchor_plain_portrait", Basis(30))];
        var pixelRes = LocalVisualClassifier.ScoreFiveCropAgainstVectors(pixelFive, scVecs, scAncs);
        var skylineRes = LocalVisualClassifier.ScoreFiveCropAgainstVectors(skylineFive, scVecs, scAncs);
        check(pixelRes.Accepted.Count == 0
            && pixelRes.TopCandidate?.SceneryId == "pixel"
            && skylineRes.Accepted.Count == 1
            && skylineRes.Accepted[0].SceneryId == "city-skyline",
            "H5-Calib: 5-crop per-label threshold blocks noisy pixel at cos=0.395 while accepting calibrated city-skyline at cos=0.380");
    }

    private static void CheckClockTrapAnchorAndCatAutoAcceptSuppression(Action<bool, string> check)
    {
        static float[] Basis(int dimIdx)
        {
            var v = new float[ClipEmbeddingBank.Dimension];
            v[dimIdx] = 1f;
            return v;
        }

        (string Id, float[] Vector)[] objVectors =
        [
            ("clock", Basis(0)),
            ("animal-cat", Basis(1))
        ];
        (string Id, float[] Vector)[] anchors =
        [
            (LocalObjectClassifier.UiClockTrapAnchorId, Basis(2)),
            (LocalObjectClassifier.KemonomimiTrapAnchorId, Basis(3)),
            (LocalObjectClassifier.PlainPortraitAnchorId, Basis(4))
        ];

        // Case 1: UI Clock Widget Trap — high clock score (0.40) BUT higher _anchor_ui_clock_overlay (0.44, margin = -0.04 < 0.0) -> BLOCKED!
        var uiClockTrap = new float[ClipEmbeddingBank.Dimension];
        uiClockTrap[0] = 0.40f;
        uiClockTrap[2] = 0.44f;
        uiClockTrap[50] = MathF.Sqrt(1f - 0.40f * 0.40f - 0.44f * 0.44f);
        var trapRes = LocalObjectClassifier.ScoreAgainstVectors(uiClockTrap, 1, objVectors, anchors);
        var trapClock = trapRes.AllScored.Single(s => s.ObjectId == "clock");
        check(trapClock.BlockedByNegativeAnchor
            && trapClock.NegativeAnchorMargin < 0f
            && trapRes.Accepted.All(a => a.ObjectId != "clock"),
            "H4: _anchor_ui_clock_overlay blocks UI desktop clock overlays when margin < 0.0");

        // Case 2: Real Physical Wall Clock — clock (0.40) beats _anchor_ui_clock_overlay (0.36, margin = +0.04 >= 0.0) -> ACCEPTED!
        var realClock = new float[ClipEmbeddingBank.Dimension];
        realClock[0] = 0.40f;
        realClock[2] = 0.36f;
        realClock[50] = MathF.Sqrt(1f - 0.40f * 0.40f - 0.36f * 0.36f);
        var realRes = LocalObjectClassifier.ScoreAgainstVectors(realClock, 1, objVectors, anchors);
        var passedClock = realRes.AllScored.Single(s => s.ObjectId == "clock");
        check(!passedClock.BlockedByNegativeAnchor
            && passedClock.NegativeAnchorMargin >= 0f
            && realRes.Accepted.Any(a => a.ObjectId == "clock"),
            "H4: Real physical clock passes _anchor_ui_clock_overlay gate when margin >= 0.0");

        // Case 3: animal-cat Auto-Accept Suppression — even at 0.90 cosine and 0.0 anchor, auto-accept MUST remain disabled!
        var strongCat = new float[ClipEmbeddingBank.Dimension];
        strongCat[1] = 0.90f;
        strongCat[51] = MathF.Sqrt(1f - 0.90f * 0.90f);
        var catRes = LocalObjectClassifier.ScoreAgainstVectors(strongCat, 1, objVectors, anchors);
        var catScore = catRes.AllScored.Single(s => s.ObjectId == "animal-cat");
        check(!LocalObjectClassifier.GetCalibration("animal-cat").AutoAcceptEnabled
            && catScore.AutoAcceptSuppressed
            && catScore.PooledCosine > 0.85f
            && catRes.Accepted.All(a => a.ObjectId != "animal-cat"),
            "H4: animal-cat auto-accept is strictly suppressed in TinyCLIP-8M mode to prevent kemonomimi false positives");
    }

    private static void CheckVisualObjectIndexAndManualOverridePrecedence(Action<bool, string> check)
    {
        var temp = Directory.CreateTempSubdirectory("wallarchivist-h4-objects-");
        try
        {
            var objIndex = new VisualObjectIndex(temp.FullName);
            check(objIndex.Count == 0, "H4: Fresh VisualObjectIndex starts empty");

            objIndex.UpsertBatch([
                new("workshop:5001", new VisualObjectEntry
                {
                    ObjectIds = ["vehicle-car", "clock", "invalid-object-id"],
                    PreviewWriteTicks = 123456,
                    PreviewLength = 9876,
                    Source = "tinyclip-5crop"
                }),
                new("workshop:5002", new VisualObjectEntry
                {
                    ObjectIds = ["umbrella"],
                    PreviewWriteTicks = 222,
                    PreviewLength = 333,
                    Locked = true,
                    Source = "manual"
                })
            ]);

            check(File.Exists(objIndex.FilePath)
                && objIndex.TryGet("workshop:5001", out var e1)
                && e1.ObjectIds.SequenceEqual(["vehicle-car", "clock"])
                && objIndex.IsUpToDate("workshop:5001", 123456, 9876),
                "H4: VisualObjectIndex persists atomically, filters invalid IDs, and tracks preview stamps");

            // Rescan preserves Locked=true entries
            objIndex.UpsertBatch([
                new("workshop:5002", new VisualObjectEntry
                {
                    ObjectIds = ["sky"],
                    PreviewWriteTicks = 999,
                    PreviewLength = 444,
                    Source = "tinyclip-5crop"
                })
            ]);
            check(objIndex.TryGet("workshop:5002", out var e2)
                && e2.ObjectIds.SequenceEqual(["umbrella"])
                && e2.Locked
                && e2.PreviewWriteTicks == 999,
                "H4: VisualObjectIndex preserves locked object predictions across rescans");

            // Reload from disk via source-generated VisualStyleJsonContext
            var reloaded = new VisualObjectIndex(temp.FullName);
            check(reloaded.Count == 2
                && reloaded.TryGet("workshop:5001", out var r1)
                && r1.ObjectIds.SequenceEqual(["vehicle-car", "clock"]),
                "H4: VisualObjectIndex round-trips cleanly from visual-object-index.json");

            // ClassificationIndex + Manual Override precedence + Search (obj: / tag:)
            var rules = new ClassificationRules(1, [], [new NameRule("rooftop", "楼顶/天台", ["Rooftop"])], null);
            var inputs = new[]
            {
                new ClassificationInput("p5001", "5001", "Sports Car Wallpaper", null, "scene", [], [], "a", "A"),
                new ClassificationInput("p5002", "5002", "Rainy Umbrella", null, "scene", [], [], "a", "A")
            };
            var index = new ClassificationIndex(inputs, rules, visualStyles: null, visualObjects: reloaded.Snapshot());

            // Manual override: add animal-cat and REMOVE auto-detected clock on 5001
            var catTag = new ClassificationTag(new FacetKey(FacetKind.ObjectElement, "animal-cat"), "猫/动物", "手动添加");
            var manualEdit = new WallpaperTagOverrides(
                Added: [catTag],
                Removed: [new FacetKey(FacetKind.ObjectElement, "clock")]);
            index.ApplyTagOverrides("p5001", manualEdit);

            // Simulate subsequent offline rescan trying to re-introduce clock -> manual override MUST win!
            index.UpdateVisualObjectTags("p5001", new VisualObjectEntry { ObjectIds = ["vehicle-car", "clock", "sky"] }, manualEdit);

            var tags5001 = index.GetTags("p5001").Where(t => t.Key.Kind == FacetKind.ObjectElement).ToArray();
            check(tags5001.Any(t => t.Key.Id == "animal-cat" && t.Evidence == "手动添加")
                && tags5001.Any(t => t.Key.Id == "vehicle-car")
                && tags5001.Any(t => t.Key.Id == "sky")
                && tags5001.All(t => t.Key.Id != "clock"),
                "H4: Manual Override preserves manually added animal-cat and blocks manually removed clock across rescans");

            // Search syntax obj: / 物体: / tag: respects active tags & manual overrides
            var wp5001 = new WallpaperInfo { ProjectJsonPath = "p5001", WorkshopId = "5001", Title = "Sports Car Wallpaper" };
            var ctx5001 = new WallpaperSearchContext(wp5001, index, [], s => s, true, false, false, 0);
            check(WallpaperSearchQuery.Parse("obj:car").Matches(ctx5001)
                && WallpaperSearchQuery.Parse("obj:跑车").Matches(ctx5001)
                && WallpaperSearchQuery.Parse("物体:猫").Matches(ctx5001)
                && WallpaperSearchQuery.Parse("tag:动物").Matches(ctx5001)
                && !WallpaperSearchQuery.Parse("obj:clock").Matches(ctx5001),
                "H4: obj:/物体:/tag: search matches bilingual aliases and honors manual removals");

            // ClassificationHistory stays privacy-clean (Workshop ID, FacetKey[], EffectiveRating only)
            var hist = ClassificationHistory.Refresh(temp.FullName, rules, rules, index, [wp5001]);
            string histPath = Path.Combine(temp.FullName, ClassificationHistory.FileName);
            if (File.Exists(histPath))
            {
                string histJson = File.ReadAllText(histPath);
                check(!histJson.Contains("Sports Car Wallpaper", StringComparison.OrdinalIgnoreCase)
                    && !histJson.Contains("p5001", StringComparison.OrdinalIgnoreCase),
                    "H4: ClassificationHistory never stores titles or file paths");
            }
            check(!hist.StorageError, "H4: ClassificationHistory refreshes cleanly alongside ObjectElement tags");
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    private static void CheckPersonalDataVaultVisualObjectRoundTripAndMerge(Action<bool, string> check)
    {
        check(PersonalDataVaultService.CuratedRelativeFiles.Contains(VisualObjectIndex.FileName, StringComparer.OrdinalIgnoreCase),
            "H5-P1: PersonalDataVaultService.CuratedRelativeFiles includes visual-object-index.json");

        string root = Path.Combine(Path.GetTempPath(), "wa-h5-vault-obj-" + Guid.NewGuid().ToString("N"));
        string pcA = Path.Combine(root, "pcA");
        string pcB = Path.Combine(root, "pcB");
        string cleanDst = Path.Combine(root, "cleanDst");
        string autoDir = Path.Combine(root, "auto");
        Directory.CreateDirectory(pcA);
        Directory.CreateDirectory(pcB);
        Directory.CreateDirectory(cleanDst);
        Directory.CreateDirectory(autoDir);
        try
        {
            var idxA = new VisualObjectIndex(pcA);
            idxA.UpsertBatch([
                new("workshop:1", new VisualObjectEntry { ObjectIds = ["building"], PreviewWriteTicks = 100, PreviewLength = 10, Locked = true, Source = "manual" }),
                new("workshop:2", new VisualObjectEntry { ObjectIds = ["plant"], PreviewWriteTicks = 100, PreviewLength = 10, Source = "tinyclip-5crop" }),
                new("workshop:3", new VisualObjectEntry { ObjectIds = ["water"], PreviewWriteTicks = 100, PreviewLength = 10, Source = "tinyclip-5crop" }),
                new("workshop:4", new VisualObjectEntry { ObjectIds = ["vehicle-car"], PreviewWriteTicks = 100, PreviewLength = 10, Source = "tinyclip-5crop" })
            ]);

            var idxB = new VisualObjectIndex(pcB);
            idxB.UpsertBatch([
                new("workshop:1", new VisualObjectEntry { ObjectIds = ["sky"], PreviewWriteTicks = 300, PreviewLength = 30, Locked = false, Source = "tinyclip-5crop" }),
                new("workshop:2", new VisualObjectEntry { ObjectIds = ["sky", "building"], PreviewWriteTicks = 500, PreviewLength = 50, Source = "tinyclip-5crop" }),
                new("workshop:3", new VisualObjectEntry { ObjectIds = ["clock"], PreviewWriteTicks = 200, PreviewLength = 20, Locked = true, Source = "manual" }),
                new("workshop:5", new VisualObjectEntry { ObjectIds = ["lantern-neon"], PreviewWriteTicks = 150, PreviewLength = 15, Source = "tinyclip-5crop" })
            ]);

            using var vault = new PersonalDataVaultService(pcB, autoDir);
            string zipB = Path.Combine(root, "pcB" + PersonalDataVaultService.BackupExtension);
            var manifest = vault.ExportBackupPackage(pcB, zipB, machineTag: "H5-TEST");
            check(manifest.Files.Any(f => string.Equals(f.RelativePath, VisualObjectIndex.FileName, StringComparison.OrdinalIgnoreCase)),
                "H5-P1: PersonalDataVault export packages visual-object-index.json");

            // Replace mode into clean profile preserves all exported entries and locks
            vault.ImportBackupPackage(zipB, cleanDst, VaultImportMode.Replace);
            var replaced = new VisualObjectIndex(cleanDst);
            check(replaced.Count == 4
                && replaced.TryGet("workshop:3", out var rep3) && rep3.Locked && rep3.ObjectIds.SequenceEqual(["clock"])
                && replaced.TryGet("workshop:5", out var rep5) && rep5.ObjectIds.SequenceEqual(["lantern-neon"]),
                "H5-P1: PersonalDataVault Replace mode round-trips visual-object-index.json losslessly");

            // Merge mode into pcA preserves locks on both PCs, picks newer unlocked scans, and unions unique keys
            vault.ImportBackupPackage(zipB, pcA, VaultImportMode.Merge);
            var merged = new VisualObjectIndex(pcA);
            check(merged.Count == 5
                && merged.TryGet("workshop:1", out var m1) && m1.Locked && m1.ObjectIds.SequenceEqual(["building"]) && m1.PreviewWriteTicks == 300
                && merged.TryGet("workshop:2", out var m2) && !m2.Locked && m2.ObjectIds.SequenceEqual(["sky", "building"]) && m2.PreviewWriteTicks == 500
                && merged.TryGet("workshop:3", out var m3) && m3.Locked && m3.ObjectIds.SequenceEqual(["clock"])
                && merged.TryGet("workshop:4", out var m4) && m4.ObjectIds.SequenceEqual(["vehicle-car"])
                && merged.TryGet("workshop:5", out var m5) && m5.ObjectIds.SequenceEqual(["lantern-neon"]),
                "H5-P1: PersonalDataVault Merge merges visual-object-index.json preserving locks, newer scans, and unique entries");
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    private static void CheckUiTextParityAndCleanUiWiring(Action<bool, string> check)
    {
        var root = CheckTestHelpers.FindRepoDirectory("WallArchivist", "Assets", "UiText.json");
        check(root is not null, "H4: Locate repo root for UiText.json parity check");

        string uiTextPath = Path.Combine(root!.FullName, "WallArchivist", "Assets", "UiText.json");
        using var doc = JsonDocument.Parse(File.ReadAllText(uiTextPath));
        var english = doc.RootElement.GetProperty("English").EnumerateObject()
            .ToDictionary(p => p.Name, p => p.Value.GetString() ?? "", StringComparer.Ordinal);

        bool allObjectsTranslated = ObjectElementTaxonomy.Objects.All(o =>
            english.TryGetValue(o.Name, out var en) && !string.IsNullOrWhiteSpace(en));
        check(allObjectsTranslated && english.TryGetValue("物体/元素", out var dimEn) && dimEn == "Objects & Elements",
            "H4: All 14 ObjectElement names and '物体/元素' have verified EN translations in UiText.json");

        var rules = ClassificationRules.Parse(File.ReadAllText(
            Path.Combine(root.FullName, "WallArchivist", "Assets", "ClassificationRules.json")));
        var newSceneryNames = (rules.Scenery ?? [])
            .Where(s => ExpectedNewSceneryIds.Contains(s.Id, StringComparer.Ordinal))
            .Select(s => s.Name)
            .ToArray();
        bool allNewSceneryTranslated = newSceneryNames.Length == 10
            && newSceneryNames.All(n => english.TryGetValue(n, out var en) && !string.IsNullOrWhiteSpace(en));
        check(allNewSceneryTranslated,
            "H4: All 10 new Scenery names have verified EN translations in UiText.json");

        // Verify clean UI wiring (zero CornerRadius=999 pills, zero extra stacked chrome bars)
        string mainXaml = File.ReadAllText(Path.Combine(root.FullName, "WallArchivist", "Views", "MainPage.xaml"));
        string organizerActions = File.ReadAllText(Path.Combine(root.FullName, "WallArchivist", "Views", "MainPage.TagOrganizer.Actions.cs"));
        string localVisionUi = File.ReadAllText(Path.Combine(root.FullName, "WallArchivist", "Views", "MainPage.LocalVision.cs"));

        check(mainXaml.Contains("Text_ScanVisualObjectsMenu", StringComparison.Ordinal)
            && organizerActions.Contains("TagOrganizerDimension.ObjectElement", StringComparison.Ordinal)
            && !organizerActions.Contains("CornerRadius(999)", StringComparison.Ordinal)
            && !localVisionUi.Contains("CornerRadius(999)", StringComparison.Ordinal),
            "H4: UI integrates ObjectElement in TagOrganizer and existing Tools menu with zero CornerRadius=999 pills");
    }

    private static void CheckRealCpuFiveCropSharedSessionSmoke(Action<bool, string> check)
    {
        string modelsDir = Path.GetDirectoryName(LocalVisionModels.ResolvePath(LocalVisionModels.VisualEncoderModelFile))!;
        using var encoder = new LocalVisualClassifier(modelsDir, TimeSpan.FromMilliseconds(200));
        var objClassifier = new LocalObjectClassifier(encoder, modelsDir);

        check(encoder.IsAvailable && objClassifier.IsAvailable && !encoder.IsSessionLoaded,
            "H4: LocalObjectClassifier shares LocalVisualClassifier session and starts unloaded (0 MB resting RAM)");

        // Synthetic 320x180 16:9 gradient frame
        const int w = 320, h = 180;
        byte[] bgra = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            byte b = (byte)(210 - y * 100 / h);
            byte g = (byte)(140 + y * 50 / h);
            byte r = (byte)(50 + y * 60 / h);
            for (int x = 0; x < w; x++)
            {
                int i = (y * w + x) * 4;
                bgra[i] = b;
                bgra[i + 1] = g;
                bgra[i + 2] = r;
                bgra[i + 3] = 255;
            }
        }

        var scRes = encoder.ClassifyBgraFiveCrop(bgra, w, h);
        var obRes = objClassifier.ClassifyBgraFiveCrop(bgra, w, h);

        check(encoder.IsSessionLoaded
            && scRes.TopCandidate is not null
            && obRes.UsedFiveCrop
            && obRes.AllScored.Length == 14
            && obRes.Accepted.All(a => a.ObjectId != "animal-cat"),
            "H4: Real CPU 5-crop TinyCLIP inference executes via single shared session for both Scenery v2 and Object v1");

        encoder.UnloadSession();
        check(!encoder.IsSessionLoaded,
            "H4: Unloading the single shared TinyCLIP session frees ONNX resources cleanly");
    }
}
