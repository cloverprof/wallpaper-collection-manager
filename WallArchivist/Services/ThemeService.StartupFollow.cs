using System.IO;

namespace WallArchivist.Services;

public sealed partial class ThemeService
{
    internal StartupFollowKind StartupFollowState { get; private set; } = StartupFollowKind.Disabled;
    internal StartupFollowDecision? StartupFollowDecision { get; private set; }
    internal bool SuppressFollowArtwork { get; private set; }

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

        // Reconcile Layer B cache before validating snapshot paths so any self-healed
        // duplicate stale-override cache files are purged prior to frame-1 hydration.
        if (snapshot is not null)
            cacheStore?.EnsureLoaded();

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
                        StartupFollowDecision = new StartupFollowDecision(
                            StartupFollowKind.PendingSuppressArtwork,
                            StaleOverride: decision.MatchedOverride.Exists ? decision.MatchedOverride : decision.StaleOverride);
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
}
