namespace WallArchivist.Services;

public sealed partial class ThemeService
{
    private ThemePresetStore? _presetStore;

    internal ThemePresetStore PresetStore => _presetStore ??= new ThemePresetStore(LocalDataPaths.ProfileDirectory);

    internal static AppearanceSettings BuildBuiltInSceneSettings(AppearanceSettings basis, SceneTheme scene) =>
        (basis with { Scene = scene.Id, ArtworkId = null, ArtworkTint = null, ArtworkAccent = null, Accent = null, Background = null, ActivePresetId = null }).Normalize();

    internal static AppearanceSettings BuildPresetSettings(AppearanceSettings basis, ThemePreset preset) =>
        (preset.Settings.ApplyTo(basis) with { ActivePresetId = preset.Id }).Normalize();

    internal ThemePreset? ActivePreset =>
        Current.ActivePresetId is { } id ? PresetStore.Get(id) : null;

    internal bool IsActivePresetModified() =>
        ActivePreset is { } preset && !preset.Settings.Matches(Current);

    internal AppearanceSettings ApplyAndPersistPreset(ThemePreset preset)
    {
        var next = BuildPresetSettings(Current, preset);
        string directory = LocalDataPaths.ProfileDirectory;
        if (next.Personal && next.ArtworkId is { } artId)
            ThemePresetStore.EnsurePresetArtworkFile(directory, artId);
        next.Save(directory);
        RecordPersisted(next);
        Draft = null;
        Followed = null;
        FollowedWallpaperKey = null;
        if (!next.FollowWallpaper || !next.LowMemory) DesktopPalette = null;
        Apply(next);
        return next;
    }

    internal AppearanceSettings ApplyAndPersistBuiltIn(SceneTheme scene)
    {
        var next = BuildBuiltInSceneSettings(Current, scene);
        next.Save(LocalDataPaths.ProfileDirectory);
        RecordPersisted(next);
        Draft = null;
        Followed = null;
        FollowedWallpaperKey = null;
        if (!next.FollowWallpaper || !next.LowMemory) DesktopPalette = null;
        Apply(next);
        return next;
    }
}
