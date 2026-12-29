using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using WallArchivist.Classification;

namespace WallArchivist.Services;

internal static class DesktopThemePaths
{
    internal const string AnchorFileName = "desktop-theme.anchor";

    internal static string ThemesDirectory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "Microsoft", "Windows", "Themes");

    internal static string DefaultOverrideImagePath { get; } =
        Path.Combine(ThemesDirectory, "WallpaperEngineOverride.jpg");

    internal static string AnchorPath(string profileDirectory) =>
        Path.Combine(profileDirectory, AnchorFileName);
}

internal readonly record struct ManualThemeAnchor(long OverrideTicks, string? SelectionSignature)
{
    internal bool HasAnchor => OverrideTicks > 0 || !string.IsNullOrEmpty(SelectionSignature);

    internal static ManualThemeAnchor Read(string anchorPath)
    {
        try
        {
            if (!File.Exists(anchorPath)) return default;
            var info = new FileInfo(anchorPath);
            if (!info.Exists || info.Length == 0 || info.Length > 64 * 1024) return default;
            string text = File.ReadAllText(anchorPath);
            return Parse(text);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return default;
        }
    }

    internal static ManualThemeAnchor Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return default;
        int newline = text.IndexOf('\n');
        if (newline < 0)
        {
            return long.TryParse(text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long ticks)
                ? new ManualThemeAnchor(ticks, null)
                : default;
        }
        string first = text[..newline].Trim();
        string rest = text[(newline + 1)..].Trim();
        long parsed = long.TryParse(first, NumberStyles.Integer, CultureInfo.InvariantCulture, out long t) ? t : 0;
        return new ManualThemeAnchor(parsed, string.IsNullOrEmpty(rest) ? null : rest);
    }

    internal string Format() => string.IsNullOrEmpty(SelectionSignature)
        ? OverrideTicks.ToString(CultureInfo.InvariantCulture)
        : $"{OverrideTicks.ToString(CultureInfo.InvariantCulture)}\n{SelectionSignature}";
}

internal sealed record FollowedWallpaperSnapshot
{
    internal const string FileName = "followed-theme.json";
    internal const int CurrentVersion = 1;

    public int Version { get; set; } = CurrentVersion;

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? WallpaperKey { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ConfigPath { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SelectionSignature { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? OverridePath { get; set; }

    public long OverrideWriteTicks { get; set; }
    public long OverrideLength { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ImagePath { get; set; }

    public long ImageWriteTicks { get; set; }
    public long ImageLength { get; set; }
    public bool ImageIsOverride { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsProvisionalPreview { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? WallpaperType { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? VideoFramePercent { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PaletteTintHex { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PaletteAccentHex { get; set; }

    public bool PaletteIsNeutral { get; set; }
    public int FocusX { get; set; } = 50;
    public int FocusY { get; set; } = 50;
    public int Zoom { get; set; } = 100;
    public int RailX { get; set; } = 50;
    public int RailY { get; set; } = 50;
    public int RailZoom { get; set; } = 100;
    public double Aspect { get; set; } = 16d / 9;
    public int SourceWidth { get; set; }
    public int SourceHeight { get; set; }
    public DateTimeOffset UpdatedUtc { get; set; } = DateTimeOffset.UtcNow;

    internal ThemePalette? ToPalette()
    {
        if (AppearanceSettings.Hex(PaletteTintHex) is not { } tint) return null;
        return new ThemePalette(tint, AppearanceSettings.Hex(PaletteAccentHex), PaletteIsNeutral);
    }

    internal ThemeFraming ToFraming() => new(
        Math.Clamp(FocusX, 0, 100),
        Math.Clamp(FocusY, 0, 100),
        Math.Clamp(Zoom, 100, 250),
        Math.Clamp(RailX, 0, 100),
        Math.Clamp(RailY, 0, 100),
        Math.Clamp(RailZoom, 100, 250));

    internal double NormalizedAspect =>
        double.IsFinite(Aspect) && Aspect > 0.01 && Aspect < 100 ? Aspect : 16d / 9;
}

internal enum StartupFollowKind
{
    Disabled,
    UseManualPersisted,
    UseSnapshot,
    PendingSuppressArtwork
}

internal sealed record CachedThemeFallback(
    string? ImagePath,
    ThemePalette Palette,
    ThemeFraming Framing,
    double Aspect,
    int Width,
    int Height);

internal sealed record StartupFollowDecision(
    StartupFollowKind Kind,
    string? WallpaperKey = null,
    string? ImagePath = null,
    ThemePalette? Palette = null,
    ThemeFraming? Framing = null,
    double Aspect = 16d / 9,
    int SourceWidth = 0,
    int SourceHeight = 0,
    string? SelectionSignature = null,
    DesktopFileStamp MatchedOverride = default,
    DesktopFileStamp StaleOverride = default,
    bool NeedsOverrideUpgrade = false)
{
    internal bool SuppressArtwork => Kind == StartupFollowKind.PendingSuppressArtwork;
}

internal static class FollowedWallpaperSnapshotStore
{
    private const int MaxBytes = 256 * 1024;
    private static readonly object Gate = new();

    internal static string PathIn(string profileDirectory) =>
        Path.Combine(profileDirectory, FollowedWallpaperSnapshot.FileName);

    internal static FollowedWallpaperSnapshot? Read(string profileDirectory)
    {
        string path = PathIn(profileDirectory);
        try
        {
            if (!File.Exists(path)) return null;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length == 0 || stream.Length > MaxBytes) return null;
            var snapshot = JsonSerializer.Deserialize(stream, AppStoresJsonContext.WebIndented.FollowedWallpaperSnapshot);
            if (snapshot is null || snapshot.Version != FollowedWallpaperSnapshot.CurrentVersion)
                return null;
            return snapshot;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException or NotSupportedException)
        {
            System.Diagnostics.Debug.WriteLine($"FollowedWallpaperSnapshot read skipped: {ex.Message}");
            return null;
        }
    }

    internal static void Save(string profileDirectory, FollowedWallpaperSnapshot snapshot)
    {
        try
        {
            lock (Gate)
            {
                string json = JsonSerializer.Serialize(snapshot, AppStoresJsonContext.WebIndented.FollowedWallpaperSnapshot);
                ClassificationStore.WriteAtomic(PathIn(profileDirectory), json);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Debug.WriteLine($"FollowedWallpaperSnapshot save skipped: {ex.Message}");
        }
    }

    /// <summary>
    /// Upgrades an existing snapshot's image path once a background Layer B cache JPEG finishes writing,
    /// without touching the snapshot if the user has already switched to a different wallpaper.
    /// </summary>
    internal static void UpdateCachedImagePath(
        string profileDirectory,
        string wallpaperKey,
        string cachedImagePath,
        int width,
        int height,
        double aspect)
    {
        try
        {
            var stamp = DesktopWallpaperResolver.ReadFileStamp(cachedImagePath);
            if (!stamp.Exists) return;

            lock (Gate)
            {
                var existing = Read(profileDirectory);
                if (existing is null || !string.Equals(existing.WallpaperKey, wallpaperKey, StringComparison.OrdinalIgnoreCase))
                    return;

                var updated = existing with
                {
                    ImagePath = cachedImagePath,
                    ImageWriteTicks = stamp.WriteTicks,
                    ImageLength = stamp.Length,
                    ImageIsOverride = false,
                    IsProvisionalPreview = false,
                    SourceWidth = width > 0 ? width : existing.SourceWidth,
                    SourceHeight = height > 0 ? height : existing.SourceHeight,
                    Aspect = double.IsFinite(aspect) && aspect > 0.01 ? aspect : existing.Aspect,
                    UpdatedUtc = DateTimeOffset.UtcNow
                };
                string json = JsonSerializer.Serialize(updated, AppStoresJsonContext.WebIndented.FollowedWallpaperSnapshot);
                ClassificationStore.WriteAtomic(PathIn(profileDirectory), json);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Debug.WriteLine($"FollowedWallpaperSnapshot cache path update skipped: {ex.Message}");
        }
    }

    internal static void Delete(string profileDirectory)
    {
        try
        {
            lock (Gate)
            {
                string path = PathIn(profileDirectory);
                if (File.Exists(path)) File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Debug.WriteLine($"FollowedWallpaperSnapshot delete skipped: {ex.Message}");
        }
    }
}

/// <summary>
/// Pure, WinUI-free cold-start theme resolution state machine.
/// Guarantees that when FollowWallpaper is enabled, cold start NEVER flashes an unrelated
/// preset atlas or stale appearance.json image before the active desktop wallpaper is known.
/// </summary>
internal static class StartupThemeFollowResolver
{
    internal static StartupFollowDecision Resolve(
        AppearanceSettings persisted,
        ManualThemeAnchor manualAnchor,
        FollowedWallpaperSnapshot? snapshot,
        DesktopFileStamp currentOverride,
        string? currentSelectionSignature,
        Func<string, DesktopFileStamp>? readStamp = null,
        Func<string, int?, CachedThemeFallback?>? tryResolveCached = null,
        WallpaperThemeOverride? manualOverride = null)
    {
        var prefs = persisted.Normalize();
        if (!prefs.FollowWallpaper)
            return new StartupFollowDecision(StartupFollowKind.Disabled);

        readStamp ??= DesktopWallpaperResolver.ReadFileStamp;

        // Preserve any known prior override stamp so cold-start live follow never mistakes
        // an untouched WallpaperEngineOverride.jpg from a previous wallpaper for a fresh frame.
        DesktopFileStamp knownStaleOverride = default;
        if (snapshot is not null && snapshot.OverrideWriteTicks > 0 && snapshot.OverrideLength > 0)
        {
            knownStaleOverride = new DesktopFileStamp(
                snapshot.OverridePath ?? DesktopThemePaths.DefaultOverrideImagePath,
                snapshot.OverrideWriteTicks,
                snapshot.OverrideLength);
        }
        else if (manualAnchor.HasAnchor && manualAnchor.OverrideTicks > 0
            && currentOverride.Exists && currentOverride.WriteTicks == manualAnchor.OverrideTicks)
        {
            knownStaleOverride = currentOverride;
        }

        // 1. Honor an explicit manual theme ONLY when no newer follow snapshot exists AND
        //    the desktop wallpaper state has not moved since the manual choice was saved.
        if (snapshot is null && manualAnchor.HasAnchor && DoesManualAnchorMatch(manualAnchor, currentOverride, currentSelectionSignature))
            return new StartupFollowDecision(StartupFollowKind.UseManualPersisted);

        // 2. Try instant cold-start hit against the last followed wallpaper snapshot.
        if (snapshot is not null && DoesSnapshotMatchDesktop(snapshot, currentOverride, currentSelectionSignature))
        {
            // Provisional preview snapshots (low-res preview.gif/jpg waiting for HD artwork):
            // - If WE wrote a brand-new override while closed, upgrade immediately via live follow.
            // - For scene wallpapers, upgrade immediately via scene.pkg extraction without reusing stale override.
            // - Otherwise preserve the provisional preview across restart (never revert to an old wallpaper)
            //   while keeping NeedsOverrideUpgrade=true so a future fresh override upgrades seamlessly.
            if (snapshot.IsProvisionalPreview)
            {
                bool overrideMoved = currentOverride.Exists
                    && (currentOverride.WriteTicks != snapshot.OverrideWriteTicks || currentOverride.Length != snapshot.OverrideLength);
                if (overrideMoved)
                {
                    return new StartupFollowDecision(
                        StartupFollowKind.PendingSuppressArtwork,
                        StaleOverride: knownStaleOverride);
                }

                if (string.Equals(snapshot.WallpaperType, "scene", StringComparison.OrdinalIgnoreCase))
                {
                    return new StartupFollowDecision(
                        StartupFollowKind.PendingSuppressArtwork,
                        StaleOverride: currentOverride.Exists ? currentOverride : knownStaleOverride);
                }
            }

            var palette = snapshot.ToPalette();
            if (palette is not null)
            {
                // Low-memory mode never displays banner/rail artwork; apply palette immediately.
                if (prefs.LowMemory)
                {
                    return new StartupFollowDecision(
                        StartupFollowKind.UseSnapshot,
                        WallpaperKey: snapshot.WallpaperKey,
                        ImagePath: null,
                        Palette: palette,
                        Framing: snapshot.ToFraming(),
                        Aspect: snapshot.NormalizedAspect,
                        SourceWidth: snapshot.SourceWidth,
                        SourceHeight: snapshot.SourceHeight,
                        SelectionSignature: snapshot.SelectionSignature,
                        MatchedOverride: currentOverride,
                        NeedsOverrideUpgrade: snapshot.IsProvisionalPreview);
                }

                // If the user changed the pinned video frame percentage since the snapshot was saved,
                // force an async refresh without flashing the wrong frame.
                bool isVideo = string.Equals(snapshot.WallpaperType, "video", StringComparison.OrdinalIgnoreCase);
                int expectedVideoPct = manualOverride?.VideoFramePercent ?? 15;
                if (isVideo && snapshot.VideoFramePercent.HasValue && snapshot.VideoFramePercent.Value != expectedVideoPct)
                    return new StartupFollowDecision(StartupFollowKind.PendingSuppressArtwork, StaleOverride: knownStaleOverride);

                string? resolvedImagePath = ValidateSnapshotImagePath(snapshot, readStamp);
                ThemePalette resolvedPalette = palette;
                ThemeFraming resolvedFraming = snapshot.ToFraming();
                double resolvedAspect = snapshot.NormalizedAspect;
                int resolvedWidth = snapshot.SourceWidth;
                int resolvedHeight = snapshot.SourceHeight;

                if (resolvedImagePath is null && !string.IsNullOrWhiteSpace(snapshot.WallpaperKey) && tryResolveCached is not null)
                {
                    var cached = tryResolveCached(snapshot.WallpaperKey, isVideo ? expectedVideoPct : null);
                    if (cached is { ImagePath: { Length: > 0 } cachedPath } && IsRootedExisting(cachedPath, readStamp))
                    {
                        resolvedImagePath = cachedPath;
                        resolvedPalette = cached.Palette;
                        resolvedFraming = cached.Framing;
                        resolvedAspect = double.IsFinite(cached.Aspect) && cached.Aspect > 0.01 ? cached.Aspect : resolvedAspect;
                        resolvedWidth = cached.Width > 0 ? cached.Width : resolvedWidth;
                        resolvedHeight = cached.Height > 0 ? cached.Height : resolvedHeight;
                    }
                }

                if (resolvedImagePath is not null)
                {
                    return new StartupFollowDecision(
                        StartupFollowKind.UseSnapshot,
                        WallpaperKey: snapshot.WallpaperKey,
                        ImagePath: resolvedImagePath,
                        Palette: resolvedPalette,
                        Framing: resolvedFraming,
                        Aspect: resolvedAspect,
                        SourceWidth: resolvedWidth,
                        SourceHeight: resolvedHeight,
                        SelectionSignature: snapshot.SelectionSignature,
                        MatchedOverride: currentOverride,
                        NeedsOverrideUpgrade: snapshot.IsProvisionalPreview);
                }
            }
        }

        // 3. Desktop wallpaper changed while closed, snapshot missing/invalid, or unanchored first launch:
        //    suppress stale appearance.json banner & rail artwork until live follow resolves.
        return new StartupFollowDecision(StartupFollowKind.PendingSuppressArtwork, StaleOverride: knownStaleOverride);
    }

    internal static bool DoesManualAnchorMatch(
        ManualThemeAnchor anchor,
        DesktopFileStamp currentOverride,
        string? currentSelectionSignature)
    {
        if (!anchor.HasAnchor) return false;

        if (!string.IsNullOrEmpty(anchor.SelectionSignature))
        {
            if (currentSelectionSignature is not null)
            {
                bool sameSelection = string.Equals(anchor.SelectionSignature, currentSelectionSignature, StringComparison.OrdinalIgnoreCase);
                if (!sameSelection) return false;
                // Selection matches; also ensure override wasn't replaced with a newer wallpaper frame.
                return anchor.OverrideTicks == 0 || !currentOverride.Exists || anchor.OverrideTicks == currentOverride.WriteTicks;
            }
            // Could not read WE config.json selection; only treat as matched if override stamp matches.
            return anchor.OverrideTicks > 0 && currentOverride.Exists && anchor.OverrideTicks == currentOverride.WriteTicks;
        }

        // Legacy v0.7.0 anchor (ticks only).
        return anchor.OverrideTicks > 0 && currentOverride.Exists && anchor.OverrideTicks == currentOverride.WriteTicks;
    }

    internal static bool DoesSnapshotMatchDesktop(
        FollowedWallpaperSnapshot snapshot,
        DesktopFileStamp currentOverride,
        string? currentSelectionSignature)
    {
        bool overrideMatches = snapshot.OverrideWriteTicks == currentOverride.WriteTicks
            && snapshot.OverrideLength == currentOverride.Length;

        if (currentSelectionSignature is not null)
        {
            bool selectionMatches = !string.IsNullOrEmpty(snapshot.SelectionSignature)
                && string.Equals(snapshot.SelectionSignature, currentSelectionSignature, StringComparison.OrdinalIgnoreCase);
            if (!selectionMatches) return false;
            return !snapshot.ImageIsOverride || overrideMatches;
        }

        // Fallback when WE config.json cannot be read synchronously: trust override stamp match only.
        return currentOverride.Exists && snapshot.OverrideWriteTicks > 0 && overrideMatches;
    }

    private static string? ValidateSnapshotImagePath(FollowedWallpaperSnapshot snapshot, Func<string, DesktopFileStamp> readStamp)
    {
        string? path = snapshot.ImagePath;
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathRooted(path)) return null;
        var stamp = readStamp(path);
        if (!stamp.Exists) return null;
        if (snapshot.ImageWriteTicks != 0 && stamp.WriteTicks != snapshot.ImageWriteTicks) return null;
        if (snapshot.ImageLength != 0 && stamp.Length != snapshot.ImageLength) return null;
        return path;
    }

    private static bool IsRootedExisting(string path, Func<string, DesktopFileStamp> readStamp) =>
        Path.IsPathRooted(path) && readStamp(path).Exists;
}

/// <summary>
/// Pure decision policy determining when Wallpaper Engine's WallpaperEngineOverride.jpg is genuinely
/// fresh for the active wallpaper versus stale from an earlier wallpaper.
/// </summary>
internal static class DesktopFollowSourcePolicy
{
    internal static readonly long StaleOverrideToleranceTicks = TimeSpan.FromSeconds(15).Ticks;

    internal static bool IsKnownStaleOverride(DesktopFileStamp candidate, DesktopFileStamp knownStale) =>
        candidate.Exists && knownStale.Exists
        && candidate.WriteTicks == knownStale.WriteTicks
        && candidate.Length == knownStale.Length;

    internal static bool IsOverrideOlderThanConfig(DesktopFileStamp latestOverride, DesktopFileStamp configStamp) =>
        latestOverride.Exists && configStamp.Exists
        && latestOverride.WriteTicks + StaleOverrideToleranceTicks < configStamp.WriteTicks;

    internal static bool ShouldUseOverrideImage(
        string resolvedType,
        bool hasDirectImage,
        bool hasVideo,
        bool hasScenePackage,
        bool selectionChanged,
        bool hintedSwitch,
        bool overrideChanged,
        bool forceDesktop,
        DesktopFileStamp latestOverride,
        DesktopFileStamp configStamp,
        DesktopFileStamp knownStaleOverride)
    {
        if (!latestOverride.Exists) return false;
        if (resolvedType == "image" && hasDirectImage) return false;
        if (resolvedType == "video" && hasVideo) return false;
        if (IsKnownStaleOverride(latestOverride, knownStaleOverride)) return false;
        // Reject an override JPEG that predates config.json whenever crisp artwork can be extracted
        // from scene.pkg (covers both cold start without a snapshot and >=2 switches while closed).
        if (hasScenePackage && IsOverrideOlderThanConfig(latestOverride, configStamp)) return false;
        if ((selectionChanged || hintedSwitch) && !overrideChanged) return false;
        if (overrideChanged) return true;
        return forceDesktop;
    }
}
