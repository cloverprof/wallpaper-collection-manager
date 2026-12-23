using System.IO;
using System.Runtime.InteropServices;
using Microsoft.UI.Windowing;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using Windows.UI;
using Windows.UI.ViewManagement;

namespace WallArchivist.Services;

public interface IThemeService : IDisposable
{
    void ApplyThemeTo(FrameworkElement root);
    void SetPreference(ThemePreference pref);
    ThemePreference GetPreference();
}

public sealed class ThemeService : IThemeService
{
    private readonly UISettings _ui = new();
    private readonly AccessibilitySettings _accessibility = new();
    private bool _highContrastSubscribed;
    private volatile FrameworkElement? _root;
    private volatile Microsoft.UI.Dispatching.DispatcherQueue? _dispatcher;
    private volatile bool _disposed;
    internal AppearanceSettings Persisted { get; private set; }
    internal AppearanceSettings Current { get; private set; }
    internal static ThemeService Active => (ThemeService)App.Current.Services.GetService(typeof(IThemeService))!;
    internal event EventHandler? ThemeChanged;
    internal event EventHandler? ReadabilityChanged;
    internal bool Animations => !Current.LowMemory && _ui.AnimationsEnabled && !_accessibility.HighContrast;
    internal bool ShowScene => !Current.LowMemory && !_accessibility.HighContrast && Current.Theme.Atlas is not null;
    internal bool IsHighContrast => _accessibility.HighContrast;
    internal ElementTheme Mode { get; private set; }
    internal Color CanvasColor { get; private set; }
    internal Color AccentColor { get; private set; }
    internal WindowFinish Finish { get; private set; }
    internal bool Translucent => Finish != WindowFinish.Solid;
    internal bool RailBackdropActive { get; private set; }
    internal bool RailOverlayOpaque { get; private set; }
    internal bool RailTranslucent => !RailOverlayOpaque && RailTransparencyMath.IsRailTranslucent(Translucent || RailBackdropActive, Finish, Current);
    internal ArtworkReadabilityStats CurrentReadabilityStats { get; private set; } = ArtworkReadabilityStats.DarkCalm;
    internal TextReadabilityDecision BannerTitleReadability { get; private set; } = new(false, false, TextReadabilityMath.DarkShadowColor, 0f, 0f);
    internal TextReadabilityDecision BannerCaptionReadability { get; private set; } = new(false, false, TextReadabilityMath.DarkShadowColor, 0f, 0f);
    internal TextReadabilityDecision RailReadability { get; private set; } = new(false, false, TextReadabilityMath.DarkShadowColor, 0f, 0f);
    internal bool HeaderCollapsedForCaption { get; private set; }

    private readonly record struct ReadabilityCacheKey(
        string AssetKey,
        int FocusX,
        int FocusY,
        int Zoom,
        int RailX,
        int RailY,
        int RailZoom);

    private readonly record struct SampleBuffer(int Width, int Height, byte[] Bgra);

    private const int MaxStatsCacheEntries = 24;
    private const int MaxSampleCacheEntries = 10;
    private const int ReadabilitySampleWidth = 96;
    private readonly object _statsLock = new();
    private readonly Dictionary<ReadabilityCacheKey, ArtworkReadabilityStats> _statsCache = new();
    private readonly Queue<ReadabilityCacheKey> _statsOrder = new();
    private readonly Dictionary<string, SampleBuffer> _sampleCache = new(StringComparer.Ordinal);
    private readonly Queue<string> _sampleOrder = new();
    private readonly Dictionary<string, int> _inflightSampleGenerations = new(StringComparer.Ordinal);
    private int _statsGeneration;
    private SystemBackdrop? _backdrop;
    internal DesktopGlass Glass { get; } = new();
    private bool _hidden;
    private bool _ready;
    private bool _secondaryGlassYield;

    internal bool SecondaryLiveGlassYielded => _secondaryGlassYield;

    /// <summary>
    /// Temporarily yields MainWindow's live wall_glass.dll slot to a foreground secondary window
    /// so the single-threaded rf-glass engine never runs two full-window capture/blur/readback
    /// pipelines simultaneously. MainWindow seamlessly stays on hardware DWM FrostedBackdrop.
    /// </summary>
    internal void SetSecondaryLiveGlassYield(bool yield)
    {
        if (_disposed || _secondaryGlassYield == yield) return;
        _secondaryGlassYield = yield;
        if (_root is not null && _ready)
            Apply(Current);
    }

    internal void StartBackdrop()
    {
        if (_disposed || App.Current.IsExiting) return;
        _ready = true;
        if (Current.Finish != WindowFinish.Solid || (!Current.RailFollowWindowMaterial && Current.RailTranslucent))
            Apply(Current);
    }

    internal bool SetRailOverlayOpaque(bool opaque)
    {
        if (RailOverlayOpaque == opaque) return false;
        RailOverlayOpaque = opaque;
        if (_disposed || _root is null) return true;
        var prevRail = RailReadability;
        RecomputeReadabilityDecisions(_accessibility.HighContrast);
        if (prevRail != RailReadability)
            ReadabilityChanged?.Invoke(this, EventArgs.Empty);
        return true;
    }

    internal void PauseGlass(bool pause)
    {
        if (_hidden == pause) return;
        _hidden = pause;
        if (pause)
        {
            Glass.Stop();
            DetachSystemBackdrop();
        }
        else if (!_disposed && _root is not null && _ready)
        {
            if (Current.Personal && Current.ArtworkId is { } id)
                EnsureFollowedHydrated(id);
            ApplyFinish(_accessibility.HighContrast, Mode == ElementTheme.Light, preserveProcessFreeze: Current.FreezeBehind);
        }
    }

    private void DetachSystemBackdrop()
    {
        if (_backdrop is null) return;
        try
        {
            if (App.Current.MainWindow is { } window)
                window.SystemBackdrop = null;
        }
        catch (Exception ex) when (ex is COMException or ObjectDisposedException or InvalidOperationException)
        {
            System.Diagnostics.Debug.WriteLine($"DetachSystemBackdrop skipped: {ex.Message}");
        }
        _backdrop = null;
    }

    private void GlassChanged()
    {
        Refresh();
    }

    private void ApplyFinish(bool highContrast, bool day, bool preserveProcessFreeze = false)
    {
        if (_disposed || _root is null || !_ready || App.Current.IsExiting) return;
        var window = App.Current.MainWindow;
        var finish = highContrast || Current.LowMemory || !_ui.AdvancedEffectsEnabled ? WindowFinish.Solid : Current.Finish;
        bool railOnlyBackdrop = false;
        try
        {
            if (finish == WindowFinish.Mica && !MicaController.IsSupported()) finish = WindowFinish.Solid;
            bool live = finish == WindowFinish.Glass && Current.RealtimeGlass && !_hidden && !_secondaryGlassYield;
            if (live)
            {
                // Keep acrylic under the window until the first glass frame is presented.
                // In particular, an entirely covered window need not have a frame yet.
                live = Glass.Apply(window, Current, day, preserveProcessFreeze: preserveProcessFreeze) && Glass.Status > 0;
            }
            if (!live && (finish is WindowFinish.Acrylic or WindowFinish.Glass or WindowFinish.Blur) &&
                !DesktopAcrylicController.IsSupported()) finish = WindowFinish.Solid;
            railOnlyBackdrop = finish == WindowFinish.Solid
                && !highContrast && !Current.LowMemory && _ui.AdvancedEffectsEnabled
                && !Current.RailFollowWindowMaterial && Current.RailTranslucent
                && DesktopAcrylicController.IsSupported();
            SystemBackdrop? next = _hidden ? null : finish switch
            {
                WindowFinish.Solid when railOnlyBackdrop => _backdrop as FrostedBackdrop ?? new FrostedBackdrop(),
                WindowFinish.Solid => null,
                WindowFinish.Glass when live => _backdrop as GlassUnderlay ?? new GlassUnderlay(),
                WindowFinish.Mica => _backdrop as MicaBackdrop ?? new MicaBackdrop(),
                _ => _backdrop as FrostedBackdrop ?? new FrostedBackdrop()
            };
            if (next is FrostedBackdrop acrylic) acrylic.Configure(Current, CanvasColor, day);
            // Swap to FrostedBackdrop BEFORE stopping native DComp glass so MainWindow never flashes black.
            if (!ReferenceEquals(_backdrop, next)) window.SystemBackdrop = next;
            _backdrop = next;
            if (!live) Glass.Stop();
            Finish = finish;
            RailBackdropActive = railOnlyBackdrop;
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine(e);
            Glass.Stop(true);
            Finish = WindowFinish.Solid;
            RailBackdropActive = false;
            _backdrop = window.SystemBackdrop = null;
        }
    }

    // Only the selected scene and the editor share an image. A cancelled draft never reaches disk.
    internal ThemeArtwork? Draft { get; set; }
    private ThemeArtwork? _followed;
    private ThemeArtworkRestoreInfo? _suspendedFollowed;
    private int _rehydrateGeneration;
    internal ThemeArtwork? Followed
    {
        get => _followed;
        set
        {
            _followed = value;
            _suspendedFollowed = null;
            Interlocked.Increment(ref _rehydrateGeneration);
        }
    }
    internal string? FollowedWallpaperKey { get; set; }
    internal ThemePalette? DesktopPalette { get; set; }
    internal StartupFollowKind StartupFollowState { get; private set; } = StartupFollowKind.Disabled;
    internal StartupFollowDecision? StartupFollowDecision { get; private set; }
    internal bool SuppressFollowArtwork { get; private set; }
    private string? _loadedId;
    private Microsoft.UI.Xaml.Media.Imaging.BitmapImage? _art;
    internal Microsoft.UI.Xaml.Media.Imaging.BitmapImage Artwork(string id)
    {
        if (Draft?.Id == id) return Draft.Image;
        EnsureFollowedHydrated(id);
        if (_followed?.Id == id) return _followed.Image;
        if (_art is not null && _loadedId == id) return _art;
        _loadedId = id;
        return _art = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage
        {
            AutoPlay = false,
            DecodePixelWidth = (int)ThemeArtwork.MaxDisplayWidth,
            DecodePixelType = Microsoft.UI.Xaml.Media.Imaging.DecodePixelType.Physical,
            CreateOptions = Microsoft.UI.Xaml.Media.Imaging.BitmapCreateOptions.IgnoreImageCache,
            UriSource = new Uri(AppearanceSettings.ArtworkPath(LocalDataPaths.ProfileDirectory, id))
        };
    }

    private void EnsureFollowedHydrated(string id)
    {
        if (_followed is not null || _suspendedFollowed is not { } info || info.Id != id)
            return;

        if (ThemeArtwork.TryRehydrateSync(info) is { } restored)
        {
            _followed = restored;
            _suspendedFollowed = null;
            return;
        }

        if (!string.IsNullOrWhiteSpace(info.VideoSourcePath))
        {
            int gen = Interlocked.Increment(ref _rehydrateGeneration);
            var dispatcher = _dispatcher ?? _root?.DispatcherQueue;
            _ = RehydrateFollowedVideoAsync(info, gen, dispatcher);
        }
    }

    private async Task RehydrateFollowedVideoAsync(
        ThemeArtworkRestoreInfo info,
        int generation,
        Microsoft.UI.Dispatching.DispatcherQueue? dispatcher)
    {
        var restored = await ThemeArtwork.TryRehydrateVideoAsync(info);
        if (restored is null || _disposed || Volatile.Read(ref _rehydrateGeneration) != generation)
            return;
        if (dispatcher is null) return;
        dispatcher.TryEnqueue(() =>
        {
            if (_disposed || _root is null || Volatile.Read(ref _rehydrateGeneration) != generation) return;
            if (_followed is not null || _suspendedFollowed?.Id != info.Id) return;
            _followed = restored;
            _suspendedFollowed = null;
            Apply(Current);
        });
    }

    internal void ReleaseArtworkCache()
    {
        _art = null;
        _loadedId = null;
        if (_followed is { } followed)
        {
            if (followed.CaptureRestoreInfo() is { } restoreInfo)
            {
                followed.ClearRailBytes();
                _suspendedFollowed = restoreInfo;
                _followed = null;
            }
        }
        lock (_statsLock)
        {
            _statsCache.Clear();
            _statsOrder.Clear();
            _sampleCache.Clear();
            _sampleOrder.Clear();
        }
    }

    internal void SetHeaderCollapsed(bool collapsed)
    {
        if (HeaderCollapsedForCaption == collapsed) return;
        HeaderCollapsedForCaption = collapsed;
        if (ShowScene) UpdateCaption();
    }

    internal void PrepareStartupFollow(
        IWallpaperService? wallpaperService,
        WallpaperThemeOverrideStore? overrideStore,
        WallpaperThemeCacheStore? cacheStore)
    {
        if (_disposed) return;
        string profileDir = LocalDataPaths.ProfileDirectory;
        var persisted = Persisted;
        if (!persisted.FollowWallpaper)
        {
            StartupFollowState = StartupFollowKind.Disabled;
            StartupFollowDecision = new StartupFollowDecision(StartupFollowKind.Disabled);
            SuppressFollowArtwork = false;
            return;
        }

        var snapshot = FollowedWallpaperSnapshotStore.Read(profileDir);
        var manualAnchor = ManualThemeAnchor.Read(DesktopThemePaths.AnchorPath(profileDir));
        var currentOverride = DesktopWallpaperResolver.ReadLatestOverrideStamp(
            DesktopThemePaths.ThemesDirectory, DesktopThemePaths.DefaultOverrideImagePath);

        string? configPath = snapshot?.ConfigPath;
        if (string.IsNullOrWhiteSpace(configPath) || !File.Exists(configPath))
        {
            string? exe = wallpaperService?.GetWallpaperEnginePath();
            if (!string.IsNullOrWhiteSpace(exe))
            {
                string? dir = Path.GetDirectoryName(exe);
                if (!string.IsNullOrWhiteSpace(dir))
                    configPath = Path.Combine(dir, "config.json");
            }
        }
        string? currentSelection = WallpaperEnginePlaylists.TryReadDesktopSignatureFast(configPath);
        var manualOverride = !string.IsNullOrWhiteSpace(snapshot?.WallpaperKey)
            ? overrideStore?.Get(snapshot.WallpaperKey)
            : null;

        CachedThemeFallback? TryResolveCached(string key, int? expectedVideoPct)
        {
            if (cacheStore is null) return null;
            if (!cacheStore.TryGetValid(key, source: null, expectedVideoPct, out var entry, out var cachedImgPath))
                return null;
            string? resolvedPath = cachedImgPath ?? entry.SourceFilePath;
            if (string.IsNullOrWhiteSpace(resolvedPath)) return null;
            return new CachedThemeFallback(resolvedPath, entry.Palette, entry.Framing, entry.Aspect, entry.Width, entry.Height);
        }

        var decision = StartupThemeFollowResolver.Resolve(
            persisted,
            manualAnchor,
            snapshot,
            currentOverride,
            currentSelection,
            readStamp: DesktopWallpaperResolver.ReadFileStamp,
            tryResolveCached: TryResolveCached,
            manualOverride: manualOverride);

        StartupFollowState = decision.Kind;
        StartupFollowDecision = decision;

        switch (decision.Kind)
        {
            case StartupFollowKind.UseSnapshot when decision.Palette is { } palette:
                SuppressFollowArtwork = false;
                DesktopPalette = palette;
                FollowedWallpaperKey = decision.WallpaperKey;

                if (persisted.LowMemory || string.IsNullOrWhiteSpace(decision.ImagePath))
                {
                    Followed = null;
                    Current = persisted with
                    {
                        Accent = manualOverride?.Accent,
                        Background = manualOverride?.Background,
                        Mode = manualOverride?.Mode ?? persisted.Mode
                    };
                }
                else
                {
                    var autoFraming = decision.Framing ?? ThemeFraming.Default;
                    string artId = Guid.NewGuid().ToString("N");
                    var restoreInfo = new ThemeArtworkRestoreInfo(
                        artId,
                        palette.TintHex,
                        decision.Aspect,
                        decision.ImagePath,
                        decision.WallpaperKey,
                        palette,
                        autoFraming,
                        decision.SourceWidth,
                        decision.SourceHeight,
                        VideoSourcePath: null,
                        VideoFramePercent: manualOverride?.VideoFramePercent ?? 15);
                    if (ThemeArtwork.TryRehydrateSync(restoreInfo) is { } hydrated)
                    {
                        Followed = hydrated;
                        var next = persisted with
                        {
                            Scene = SceneTheme.CustomId,
                            ArtworkId = hydrated.Id,
                            ArtworkTint = palette.TintHex,
                            ArtworkAccent = palette.AccentHex,
                            ArtworkAspect = decision.Aspect,
                            FocusX = autoFraming.FocusX,
                            FocusY = autoFraming.FocusY,
                            Zoom = autoFraming.Zoom,
                            RailX = autoFraming.RailX,
                            RailY = autoFraming.RailY,
                            RailZoom = autoFraming.RailZoom,
                            Accent = null,
                            Background = null,
                            Mode = persisted.Mode,
                            Shade = persisted.Shade,
                            Pattern = persisted.Pattern,
                            Texture = persisted.Texture
                        };
                        if (manualOverride is not null)
                            next = manualOverride.ApplyTo(next, autoFraming);
                        Current = next.Normalize();
                    }
                    else
                    {
                        StartupFollowState = StartupFollowKind.PendingSuppressArtwork;
                        StartupFollowDecision = new StartupFollowDecision(StartupFollowKind.PendingSuppressArtwork);
                        SuppressFollowArtwork = true;
                        DesktopPalette = null;
                        FollowedWallpaperKey = null;
                        Followed = null;
                    }
                }
                break;

            case StartupFollowKind.PendingSuppressArtwork:
                SuppressFollowArtwork = true;
                DesktopPalette = null;
                FollowedWallpaperKey = null;
                Followed = null;
                break;

            default:
                SuppressFollowArtwork = false;
                break;
        }
    }

    internal void ApplyFollowResolved(
        AppearanceSettings next,
        ThemeArtwork? artwork,
        string? wallpaperKey,
        ThemePalette? palette)
    {
        if (_disposed) return;
        SuppressFollowArtwork = false;
        StartupFollowState = StartupFollowKind.UseSnapshot;
        DesktopPalette = palette;
        Followed = artwork;
        FollowedWallpaperKey = wallpaperKey;
        Apply(next);
    }

    internal void ClearPendingFollowArtwork(bool applyIfChanged)
    {
        if (!SuppressFollowArtwork) return;
        SuppressFollowArtwork = false;
        StartupFollowState = StartupFollowKind.UseManualPersisted;
        if (applyIfChanged && !_disposed && _root is not null)
            Apply(Current);
    }

    internal bool CaptionUseDarkInk() =>
        ShowScene && !SuppressFollowArtwork && (HeaderCollapsedForCaption ? BannerTitleReadability.UseDarkInk : BannerCaptionReadability.UseDarkInk);

    private string? ActiveReadabilityAssetKey(AppearanceSettings prefs) =>
        !ShowScene || SuppressFollowArtwork ? null
        : prefs.Personal ? prefs.ArtworkId
        : prefs.Theme.Atlas is not null ? "scene:" + prefs.Scene
        : null;

    private ReadabilityCacheKey BuildReadabilityKey(AppearanceSettings prefs, string assetKey) =>
        prefs.Personal
            ? new ReadabilityCacheKey(assetKey, prefs.FocusX, prefs.FocusY, prefs.Zoom, prefs.RailX, prefs.RailY, prefs.RailZoom)
            : new ReadabilityCacheKey(assetKey, 50, 50, 100, 50, 50, 100);

    private ArtworkReadabilityStats EstimateStatsFromTint(AppearanceSettings prefs)
    {
        if (!ShowScene || !prefs.Personal)
            return Mode == ElementTheme.Light ? ArtworkReadabilityStats.LightCalm : ArtworkReadabilityStats.DarkCalm;

        double linear = RailTransparencyMath.ArtworkLuma(prefs.ArtworkTint);
        double perceptual = TextReadabilityMath.LinearToPerceptualLuma(linear);
        var est = new RegionVisualStats(perceptual, 0.12);
        return new ArtworkReadabilityStats(est, est, est, est);
    }

    private void UpdateReadabilityState(bool highContrast, bool allowAsyncSample)
    {
        var prefs = Current;
        string? assetKey = ActiveReadabilityAssetKey(prefs);
        bool cacheHit = false;
        ArtworkReadabilityStats stats;

        if (assetKey is null || highContrast || prefs.LowMemory)
        {
            stats = Mode == ElementTheme.Light ? ArtworkReadabilityStats.LightCalm : ArtworkReadabilityStats.DarkCalm;
            cacheHit = true;
        }
        else
        {
            var key = BuildReadabilityKey(prefs, assetKey);
            ThemeArtwork? inlineArtwork = prefs.Personal && prefs.ArtworkId is { } id
                ? (Draft?.Id == id ? Draft : Followed?.Id == id ? Followed : null)
                : null;
            lock (_statsLock)
            {
                if (_statsCache.TryGetValue(key, out stats))
                {
                    cacheHit = true;
                }
                else if (_sampleCache.TryGetValue(assetKey, out var sample))
                {
                    stats = ComputeStatsFromSample(sample, prefs);
                    StoreStatsLocked(key, stats);
                    cacheHit = true;
                }
                else if (inlineArtwork?.ReadabilitySample is { } inlineSample)
                {
                    var sampleBuf = new SampleBuffer(inlineSample.Width, inlineSample.Height, inlineSample.Bgra);
                    StoreSampleLocked(assetKey, sampleBuf);
                    stats = ComputeStatsFromSample(sampleBuf, prefs);
                    StoreStatsLocked(key, stats);
                    cacheHit = true;
                }
                else
                {
                    stats = EstimateStatsFromTint(prefs);
                }
            }
        }

        CurrentReadabilityStats = stats;
        RecomputeReadabilityDecisions(highContrast);

        if (allowAsyncSample && !cacheHit && assetKey is not null && !highContrast && !prefs.LowMemory)
            ScheduleRegionSampling(prefs, assetKey);
    }

    private void RecomputeReadabilityDecisions(bool highContrast)
    {
        var prefs = Current;
        bool light = Mode == ElementTheme.Light;
        bool showScene = ShowScene && !highContrast && !SuppressFollowArtwork;
        double shadeAlpha = showScene && prefs.Personal ? Math.Clamp(prefs.Shade / 100d, 0d, 0.80) : 0d;
        bool bannerLowOpacity = TextReadabilityMath.IsBannerLowOpacityTranslucent(showScene, Translucent, Finish, prefs.Surface);

        if (showScene)
        {
            var titleStats = shadeAlpha > 0
                ? TextReadabilityMath.CompositeOver(CurrentReadabilityStats.BannerTitle, 0d, shadeAlpha)
                : CurrentReadabilityStats.BannerTitle;
            var captionStats = shadeAlpha > 0
                ? TextReadabilityMath.CompositeOver(CurrentReadabilityStats.BannerCaption, 0d, shadeAlpha)
                : CurrentReadabilityStats.BannerCaption;

            BannerTitleReadability = TextReadabilityMath.Evaluate(
                prefs.TextReadability,
                titleStats,
                defaultUseDarkInk: false,
                isLowOpacityTranslucent: bannerLowOpacity,
                highContrast: highContrast,
                lowMemory: prefs.LowMemory,
                darkMode: !light);

            BannerCaptionReadability = TextReadabilityMath.Evaluate(
                prefs.TextReadability,
                captionStats,
                defaultUseDarkInk: false,
                isLowOpacityTranslucent: bannerLowOpacity,
                highContrast: highContrast,
                lowMemory: prefs.LowMemory,
                darkMode: !light);
        }
        else
        {
            var sideStats = new RegionVisualStats(TextReadabilityMath.LinearToPerceptualLuma(Luminance(CanvasColor)), 0.04);
            var bannerDecision = TextReadabilityMath.Evaluate(
                prefs.TextReadability,
                sideStats,
                defaultUseDarkInk: light,
                isLowOpacityTranslucent: bannerLowOpacity,
                highContrast: highContrast,
                lowMemory: prefs.LowMemory,
                preferWhiteOnDarkGlass: !light && Translucent,
                darkMode: !light);
            BannerTitleReadability = bannerDecision;
            BannerCaptionReadability = bannerDecision;
        }

        // Sidebar rail decision: composite rail artwork over glass backing & pane glaze so translucent
        // dark-mode sidebars never misclassify mid-bright art as pure white and flip labels to black ink.
        var rail = RailTransparencyMath.Compute(!RailOverlayOpaque && (Translucent || RailBackdropActive), Finish, prefs);
        double sidePerceptual = TextReadabilityMath.LinearToPerceptualLuma(Luminance(Brush("SideBrush").Color));
        double estMidScrim = RailTransparencyMath.ScrimProfile(light, RailTransparencyMath.ArtworkLuma(prefs.ArtworkTint), rail.IsTranslucent, rail.ScrimScale)[2].Alpha;
        bool hasPersonalRailArt = showScene && prefs.Personal;

        RailReadability = TextReadabilityMath.EvaluateRail(
            prefs.TextReadability,
            hasPersonalRailArt ? CurrentReadabilityStats.Rail : new RegionVisualStats(sidePerceptual, 0.04),
            hasPersonalRailArt,
            rail,
            sidePerceptual,
            estMidScrim,
            darkMode: !light,
            highContrast: highContrast,
            lowMemory: prefs.LowMemory);
    }

    private static ArtworkReadabilityStats ComputeStatsFromSample(SampleBuffer sample, AppearanceSettings prefs)
    {
        if (prefs.Personal)
        {
            return ThemeVisualAnalyzer.AnalyzeReadability(
                sample.Bgra, sample.Width, sample.Height,
                prefs.ArtworkAspect,
                prefs.FocusX, prefs.FocusY, prefs.Zoom,
                prefs.RailX, prefs.RailY, prefs.RailZoom);
        }

        int rows = prefs.Theme.Atlas == "Seasons" ? 4 : 1;
        return ThemeVisualAnalyzer.AnalyzeAtlasRow(sample.Bgra, sample.Width, sample.Height, prefs.Theme.Row, rows);
    }

    private void StoreStatsLocked(ReadabilityCacheKey key, ArtworkReadabilityStats stats)
    {
        if (_statsCache.ContainsKey(key))
        {
            _statsCache[key] = stats;
            return;
        }
        while (_statsOrder.Count >= MaxStatsCacheEntries)
        {
            var oldest = _statsOrder.Dequeue();
            _statsCache.Remove(oldest);
        }
        _statsCache[key] = stats;
        _statsOrder.Enqueue(key);
    }

    private void StoreSampleLocked(string assetKey, SampleBuffer sample)
    {
        if (_sampleCache.ContainsKey(assetKey))
        {
            _sampleCache[assetKey] = sample;
            return;
        }
        while (_sampleOrder.Count >= MaxSampleCacheEntries)
        {
            var oldest = _sampleOrder.Dequeue();
            _sampleCache.Remove(oldest);
        }
        _sampleCache[assetKey] = sample;
        _sampleOrder.Enqueue(assetKey);
    }

    private void ScheduleRegionSampling(AppearanceSettings prefs, string assetKey)
    {
        if (_disposed) return;

        var key = BuildReadabilityKey(prefs, assetKey);
        string? filePath = null;
        byte[]? inlineBytes = null;

        if (prefs.Personal && prefs.ArtworkId is { } id)
        {
            if (Draft?.Id == id)
            {
                if (Draft.Png is { Length: > 0 } draftPng) inlineBytes = draftPng;
                else if ((Draft.EffectiveSourcePath ?? Draft.ResolveCachedImagePath()) is { Length: > 0 } draftPath) filePath = draftPath;
            }
            else if (Followed?.Id == id && (Followed.EffectiveSourcePath ?? Followed.ResolveCachedImagePath()) is { Length: > 0 } followedPath)
            {
                filePath = followedPath;
            }

            if (inlineBytes is null && filePath is null)
                filePath = AppearanceSettings.ArtworkPath(LocalDataPaths.ProfileDirectory, id);
        }
        else if (!prefs.Personal)
        {
            string? atlasName = prefs.Scene switch
            {
                "city" => "Tokyo",
                "camp" => "Moor",
                "prism" => "Prism",
                "gilt" => "Orbit",
                _ => prefs.Theme.Atlas
            };
            if (atlasName is not null)
                filePath = Path.Combine(AppContext.BaseDirectory, "Assets", "Themes", atlasName + ".png");
        }

        if (inlineBytes is null && (filePath is null || !File.Exists(filePath))) return;

        int generation;
        lock (_statsLock)
        {
            if (_sampleCache.ContainsKey(assetKey))
                return;
            generation = Interlocked.Increment(ref _statsGeneration);
            if (_inflightSampleGenerations.ContainsKey(assetKey))
            {
                _inflightSampleGenerations[assetKey] = generation;
                return;
            }
            _inflightSampleGenerations[assetKey] = generation;
        }

        var dispatcher = _dispatcher ?? _root?.DispatcherQueue;
        _ = Task.Run(async () =>
        {
            try
            {
                if (_disposed) return;
                var sample = await DecodeTinySampleAsync(filePath, inlineBytes).ConfigureAwait(false);
                if (sample is null || _disposed) return;

                var computed = ComputeStatsFromSample(sample.Value, prefs);
                int targetGeneration;
                lock (_statsLock)
                {
                    StoreSampleLocked(assetKey, sample.Value);
                    StoreStatsLocked(key, computed);
                    targetGeneration = _inflightSampleGenerations.TryGetValue(assetKey, out int latestGen)
                        ? latestGen
                        : generation;
                }

                if (_disposed || Volatile.Read(ref _statsGeneration) != targetGeneration || dispatcher is null) return;
                dispatcher.TryEnqueue(() =>
                {
                    if (_disposed || _root is null || Volatile.Read(ref _statsGeneration) != targetGeneration) return;
                    var livePrefs = Current;
                    if (ActiveReadabilityAssetKey(livePrefs) != assetKey) return;

                    var liveKey = BuildReadabilityKey(livePrefs, assetKey);
                    var finalStats = liveKey == key ? computed : ComputeStatsFromSample(sample.Value, livePrefs);
                    if (liveKey != key)
                    {
                        lock (_statsLock) StoreStatsLocked(liveKey, finalStats);
                    }
                    if (CurrentReadabilityStats == finalStats) return;

                    var prevTitle = BannerTitleReadability;
                    var prevCaption = BannerCaptionReadability;
                    var prevRail = RailReadability;
                    CurrentReadabilityStats = finalStats;
                    RecomputeReadabilityDecisions(_accessibility.HighContrast);
                    if (prevTitle != BannerTitleReadability || prevCaption != BannerCaptionReadability || prevRail != RailReadability)
                    {
                        UpdateCaption();
                        ReadabilityChanged?.Invoke(this, EventArgs.Empty);
                    }
                });
            }
            finally
            {
                lock (_statsLock) _inflightSampleGenerations.Remove(assetKey);
            }
        });
    }

    private static async Task<SampleBuffer?> DecodeTinySampleAsync(string? filePath, byte[]? inlineBytes)
    {
        try
        {
            IRandomAccessStream stream;
            IDisposable? owner = null;
            if (inlineBytes is not null)
            {
                var ms = new MemoryStream(inlineBytes, writable: false);
                stream = ms.AsRandomAccessStream();
                owner = ms;
            }
            else if (filePath is not null)
            {
                var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                if (fs.Length == 0 || fs.Length > 64 * 1024 * 1024)
                {
                    fs.Dispose();
                    return null;
                }
                stream = fs.AsRandomAccessStream();
                owner = fs;
            }
            else return null;

            using (owner)
            using (stream)
            {
                var decoder = await BitmapDecoder.CreateAsync(stream).AsTask().ConfigureAwait(false);
                var frame = await decoder.GetFrameAsync(0).AsTask().ConfigureAwait(false);
                uint ow = frame.OrientedPixelWidth, oh = frame.OrientedPixelHeight;
                if (ow == 0 || oh == 0) return null;

                double scale = Math.Min(1d, (double)ReadabilitySampleWidth / ow);
                uint sw = Math.Max(4u, (uint)Math.Round(frame.PixelWidth * scale));
                uint sh = Math.Max(4u, (uint)Math.Round(frame.PixelHeight * scale));
                var data = await frame.GetPixelDataAsync(
                    BitmapPixelFormat.Bgra8,
                    BitmapAlphaMode.Straight,
                    new BitmapTransform
                    {
                        ScaledWidth = sw,
                        ScaledHeight = sh,
                        InterpolationMode = BitmapInterpolationMode.Linear
                    },
                    ExifOrientationMode.RespectExifOrientation,
                    ColorManagementMode.ColorManageToSRgb).AsTask().ConfigureAwait(false);
                int outW = frame.OrientedPixelWidth != frame.PixelWidth ? (int)sh : (int)sw;
                int outH = frame.OrientedPixelWidth != frame.PixelWidth ? (int)sw : (int)sh;
                return new SampleBuffer(outW, outH, data.DetachPixelData());
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or COMException or InvalidDataException or NotSupportedException)
        {
            System.Diagnostics.Debug.WriteLine($"Region readability sample skipped: {ex.Message}");
            return null;
        }
    }

    internal void RecordPersisted(AppearanceSettings settings) => Persisted = settings.Normalize();

    internal void SetAutoCheckUpdates(bool enabled)
    {
        string directory = LocalDataPaths.ProfileDirectory;
        var toDisk = AppearanceSettings.Read(directory) with { AutoCheckUpdates = enabled };
        toDisk.Save(directory);
        Persisted = toDisk.Normalize();
        Current = Current with { AutoCheckUpdates = enabled };
    }

    public ThemeService()
    {
        Persisted = Current = AppearanceSettings.Read(LocalDataPaths.ProfileDirectory);
        UiSoundService.Shared.Configure(Current);
        Glass.Changed += GlassChanged;
        _ui.ColorValuesChanged += ColorsChanged;
        _ui.AdvancedEffectsEnabledChanged += EffectsChanged;
        try
        {
            // AccessibilitySettings.HighContrastChanged requires a CoreWindow and throws
            // COMException (0x80070490) in unpackaged WinUI 3; UISettings.ColorValuesChanged
            // already covers High Contrast toggles when unavailable.
            _accessibility.HighContrastChanged += HighContrastChanged;
            _highContrastSubscribed = true;
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException)
        {
            System.Diagnostics.Debug.WriteLine($"HighContrastChanged subscription unavailable: {ex.Message}");
        }
        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041)) _ui.AnimationsEnabledChanged += MotionChanged;
    }

    public void ApplyThemeTo(FrameworkElement root)
    {
        if (_disposed) return;
        _root = root;
        _dispatcher = root.DispatcherQueue;
        Apply(Current);
    }

    public ThemePreference GetPreference() => Current.Mode;
    public void SetPreference(ThemePreference pref) => Apply(Current with { Mode = pref, Background = null });

    private void ColorsChanged(UISettings sender, object args) => Refresh();
    private void EffectsChanged(UISettings sender, object args) => Refresh();
    private void MotionChanged(UISettings sender, object args) => Refresh();
    private void HighContrastChanged(AccessibilitySettings sender, object args) => Refresh();
    private void Refresh()
    {
        if (_disposed || App.Current.IsExiting) return;
        var dispatcher = _dispatcher;
        if (dispatcher is null) return;
        dispatcher.TryEnqueue(() =>
        {
            if (_disposed || _root is null || App.Current.IsExiting) return;
            Apply(Current);
        });
    }

    internal static SolidColorBrush Brush(string key) => (SolidColorBrush)App.Current.Resources[key];
    internal static Color Parse(string hex)
    {
        int rgb = Convert.ToInt32(hex, 16);
        return Color.FromArgb(255, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);
    }

    private static Color Mix(Color a, Color b, double amount)
    {
        byte Blend(byte from, byte to) => (byte)Math.Round(from + (to - from) * amount);
        return Color.FromArgb(255, Blend(a.R, b.R), Blend(a.G, b.G), Blend(a.B, b.B));
    }

    private static double Luminance(Color color)
    {
        static double Channel(double c) => c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
        return 0.2126 * Channel(color.R / 255d) + 0.7152 * Channel(color.G / 255d) + 0.0722 * Channel(color.B / 255d);
    }

    private static Color Readable(Color color, Color background, Color ink, double target)
    {
        double b = Luminance(background);
        for (int i = 0; i <= 20; i++)
        {
            Color sample = Mix(color, ink, i / 20d);
            double s = Luminance(sample);
            if ((Math.Max(s, b) + .05) / (Math.Min(s, b) + .05) >= target) return sample;
        }
        return ink;
    }

    private static Color ToColor(RgbColor rgb) => Color.FromArgb(255, rgb.R, rgb.G, rgb.B);

    internal void Apply(AppearanceSettings settings)
    {
        if (_disposed || App.Current.IsExiting) return;
        Current = settings.Normalize();
        if (SuppressFollowArtwork && !Current.FollowWallpaper)
            SuppressFollowArtwork = false;
        bool suppressArt = SuppressFollowArtwork;
        UiSoundService.Shared.Configure(Current);
        var theme = Current.Theme;
        bool highContrast = _accessibility.HighContrast;
        Color system = _ui.GetColorValue(UIColorType.Background);
        bool day = Current.Mode == ThemePreference.Light ||
            (Current.Mode == ThemePreference.FollowSystem && Luminance(system) > .5);
        if (!Current.Personal || !ShowScene || suppressArt || _loadedId != Current.ArtworkId) _art = null;
        ThemePalette? activePalette = suppressArt ? null
            : Current.LowMemory && Current.FollowWallpaper && DesktopPalette is { } desktop ? desktop
            : Current.Personal && Draft is { Palette: { } draftPalette } && Draft.Id == Current.ArtworkId ? draftPalette
            : Current.Personal && Followed is { Palette: { } followedPalette } && Followed.Id == Current.ArtworkId ? followedPalette
            : Current.Personal && _suspendedFollowed is { Palette: { } suspendedPalette } && _suspendedFollowed.Id == Current.ArtworkId ? suspendedPalette
            : null;
        Color canvas;
        Color accent;
        if (suppressArt)
        {
            var fallback = SceneTheme.Personal;
            canvas = Parse(day ? fallback.Day : fallback.Night);
            accent = Parse(day ? fallback.DayAccent : fallback.NightAccent);
        }
        else if (activePalette is not null)
        {
            var (synthesizedCanvas, synthesizedAccent) = ThemeVisualAnalyzer.SynthesizeColors(activePalette, day);
            canvas = ToColor(synthesizedCanvas);
            accent = ToColor(synthesizedAccent);
        }
        else if (Current.Personal && Current.ArtworkTint is { } hex)
        {
            var (synthesizedCanvas, synthesizedAccent) = ThemeVisualAnalyzer.SynthesizeFromHex(hex, Current.ArtworkAccent, day);
            canvas = ToColor(synthesizedCanvas);
            accent = ToColor(synthesizedAccent);
        }
        else
        {
            canvas = Parse(day ? theme.Day : theme.Night);
            accent = Parse(day ? theme.DayAccent : theme.NightAccent);
        }
        CanvasColor = highContrast ? system : (!suppressArt && Current.Background is { } background) ? Parse(background) : canvas;
        day = Luminance(CanvasColor) > .179;
        Mode = day ? ElementTheme.Light : ElementTheme.Dark;
        if (_root is not null) _root.RequestedTheme = Mode;
        var ink = highContrast ? _ui.GetColorValue(UIColorType.Foreground) : day ? Microsoft.UI.Colors.Black : Microsoft.UI.Colors.White;
        var fg = highContrast ? ink : Readable(Mix(ink, CanvasColor, .07), CanvasColor, ink, 7);
        var muted = highContrast ? ink : Readable(Mix(ink, CanvasColor, .31), CanvasColor, ink, 4.9);
        var surface = highContrast ? CanvasColor : Mix(CanvasColor, day ? Microsoft.UI.Colors.White : Microsoft.UI.Colors.Black, .17);
        if (!highContrast && Luminance(CanvasColor) < .08) surface = Mix(CanvasColor, ink, .067);
        if (!highContrast && Luminance(CanvasColor) > .70) surface = Mix(CanvasColor, Microsoft.UI.Colors.White, .74);
        AccentColor = highContrast ? _ui.UIElementColor(UIElementType.Highlight) : (!suppressArt && Current.Accent is { } custom) ? Parse(custom) : accent;
        var accentInk = highContrast ? _ui.UIElementColor(UIElementType.HighlightText)
            : Luminance(AccentColor) > .179 ? Microsoft.UI.Colors.Black : Microsoft.UI.Colors.White;
        var accentText = Readable(AccentColor, surface, ink, 4.5);
        var line = highContrast ? ink : Color.FromArgb(32, ink.R, ink.G, ink.B);
        var side = highContrast ? CanvasColor : Mix(CanvasColor, surface, .55);
        void Paint(Color color, params string[] keys)
        {
            foreach (var key in keys) Brush(key).Color = color;
        }

        ApplyFinish(highContrast, day);
        Paint(CanvasColor, "BackgroundBrush");
        Paint(surface, "SurfaceBrush", "ContentDialogTopOverlay", "FlyoutPresenterBackground", "MenuFlyoutPresenterBackground", "ToolTipBackground");
        Paint(side, "SideBrush", "ContentDialogBackground");
        if (Translucent)
        {
            byte alpha = (byte)((Finish == WindowFinish.Glass ? 131 : 171) + Current.Surface * .78);
            Paint(Color.FromArgb(alpha, surface.R, surface.G, surface.B), "SurfaceBrush");
        }
        Paint(fg, "TextPrimaryBrush", "WallpaperTitleBrush", "ToolTipForeground");
        Paint(muted, "TextSecondaryBrush");
        Paint(line, "BorderBrush", "ContentDialogBorderBrush");
        Paint(accentText, "PrimaryBrush");
        Paint(Mix(side, accentText, day ? .13 : .17), "SelectionBrush");
        Paint(Luminance(accentText) > .179 ? Microsoft.UI.Colors.Black : Microsoft.UI.Colors.White, "PrimaryActionForegroundBrush");
        Paint(AccentColor, "AccentFillColorDefaultBrush");
        Paint(Mix(AccentColor, accentInk == Microsoft.UI.Colors.Black ? Microsoft.UI.Colors.White : Microsoft.UI.Colors.Black, .10), "AccentFillColorSecondaryBrush");
        Paint(Mix(AccentColor, accentInk == Microsoft.UI.Colors.Black ? Microsoft.UI.Colors.White : Microsoft.UI.Colors.Black, .17), "AccentFillColorTertiaryBrush");
        Paint(accentInk, "TextOnAccentFillColorPrimaryBrush", "TextOnAccentFillColorSecondaryBrush");
        Paint(Readable(Parse(day ? "B12235" : "FF9C93"), surface, ink, 4.5), "ErrorBrush");
        UpdateReadabilityState(highContrast, allowAsyncSample: true);
        UpdateCaption();
        ThemeChanged?.Invoke(this, EventArgs.Empty);
    }

    internal void UpdateCaption()
    {
        if (_disposed || _root is null) return;
        try
        {
            if (!AppWindowTitleBar.IsCustomizationSupported() || App.Current.IsDockMode ||
                App.Current.MainWindow.AppWindow.Presenter is not OverlappedPresenter) return;
            var title = App.Current.MainWindow.AppWindow.TitleBar;
            // Let the same glass and wallpaper reach the native hover and snap buttons.
            bool extended = App.Current.MainWindow.ExtendsContentIntoTitleBar;
            bool darkCaptionInk = extended && CaptionUseDarkInk();
            var bg = extended ? Microsoft.UI.Colors.Transparent : Brush("SideBrush").Color;
            var fg = extended && ShowScene && !SuppressFollowArtwork
                ? (darkCaptionInk
                    ? Color.FromArgb(TextReadabilityMath.DarkInkHeading.A, TextReadabilityMath.DarkInkHeading.R,
                        TextReadabilityMath.DarkInkHeading.G, TextReadabilityMath.DarkInkHeading.B)
                    : Microsoft.UI.Colors.White)
                : Brush("TextPrimaryBrush").Color;
            title.BackgroundColor = title.ButtonBackgroundColor = title.InactiveBackgroundColor = title.ButtonInactiveBackgroundColor = bg;
            title.ForegroundColor = title.ButtonForegroundColor = title.ButtonHoverForegroundColor = title.ButtonPressedForegroundColor = fg;
            title.InactiveForegroundColor = title.ButtonInactiveForegroundColor = Color.FromArgb(196, fg.R, fg.G, fg.B);
            title.ButtonHoverBackgroundColor = darkCaptionInk ? Color.FromArgb(28, 0, 0, 0) : Color.FromArgb(40, fg.R, fg.G, fg.B);
            title.ButtonPressedBackgroundColor = darkCaptionInk ? Color.FromArgb(48, 0, 0, 0) : Color.FromArgb(66, fg.R, fg.G, fg.B);
        }
        catch (Exception ex) when (ex is COMException or ObjectDisposedException or InvalidOperationException)
        {
            System.Diagnostics.Debug.WriteLine($"UpdateCaption skipped: {ex.Message}");
        }
    }

    internal void PrepareShutdown()
    {
        _hidden = true;
        Interlocked.Increment(ref _rehydrateGeneration);
        Interlocked.Increment(ref _statsGeneration);
        Draft = null;
        ReleaseArtworkCache();
        // Detach SystemBackdrop BEFORE stopping wall_glass.dll so GlassUnderlay never loses its native target mid-frame.
        DetachSystemBackdrop();
        Glass.Stop();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Glass.Changed -= GlassChanged;
        PrepareShutdown();
        _ui.ColorValuesChanged -= ColorsChanged;
        _ui.AdvancedEffectsEnabledChanged -= EffectsChanged;
        if (_highContrastSubscribed)
        {
            _highContrastSubscribed = false;
            try { _accessibility.HighContrastChanged -= HighContrastChanged; }
            catch (Exception ex) when (ex is COMException or InvalidOperationException) { }
        }
        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041)) _ui.AnimationsEnabledChanged -= MotionChanged;
        _dispatcher = null;
        _root = null;
        lock (_statsLock) _inflightSampleGenerations.Clear();
    }
}
