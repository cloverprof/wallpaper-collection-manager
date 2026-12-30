using WallArchivist.Services;

namespace WallArchivist.ViewModels;

public partial class MainViewModel
{
    internal async Task<string> RestoreLibraryBackupAsync(LibraryBackup backup)
    {
        var store = new LibraryBackupStore(LocalDataPaths.ProfileDirectory);
        string rulesJson = PersonalClassificationRulesJson;
        var librarySnapshot = _wallpapers.ToArray();
        string rollback = await Task.Run(() => store.Restore(backup, rulesJson, librarySnapshot));
        UndoManager.Clear();
        StopPlaylistPlayback(save: false);
        _playlists = [];
        _playlistContents = [];
        LoadPlaylists();
        LoadPlaylistContents();
        LoadPlaybackConfig();
        LoadGroups();
        LoadCategories();
        _directorySettings = _classificationStore.ReadDirectorySettings();
        _pinnedItems.Reload();
        ResetWallpaperSetsStore();
        _themeOverrideStore.Reload();
        ThemeService.Active.PresetStore.Reload();
        RefreshThemeAfterRestore();
        await LoadWallpapersAsync();
        return rollback;
    }

    internal async Task ReloadAfterVaultImportAsync()
    {
        UndoManager.Clear();
        StopPlaylistPlayback(save: false);
        _playlists = [];
        _playlistContents = [];
        LoadPlaylists();
        LoadPlaylistContents();
        LoadPlaybackConfig();
        LoadGroups();
        LoadCategories();
        _directorySettings = _classificationStore.ReadDirectorySettings();
        _pinnedItems.Reload();
        ResetWallpaperSetsStore();
        _themeOverrideStore.Reload();
        _visualStyleIndex.Reload();
        _visualObjectIndex.Reload();
        ThemeService.Active.PresetStore.Reload();
        WorkshopFilterPresetsStore.NotifyExternalFileChanged(
            System.IO.Path.Combine(LocalDataPaths.ProfileDirectory, WorkshopFilterPresetsStore.FileName));
        _usageTracker?.Reload();

        var services = App.Current.Services;
        var fxStore = services.GetService(typeof(WallpaperFxStore)) as WallpaperFxStore;
        var fxCoordinator = services.GetService(typeof(WallpaperFxCoordinator)) as WallpaperFxCoordinator;
        if (fxCoordinator is not null)
        {
            fxCoordinator.ReloadStoreAndRefresh();
        }
        else
        {
            fxStore?.ReloadFromDisk();
        }

        (services.GetService(typeof(WallpaperConfigStore)) as WallpaperConfigStore)?.ReloadFromDisk();
        (services.GetService(typeof(SessionStateStore)) as SessionStateStore)?.Load();

        RefreshThemeAfterRestore();
        await LoadWallpapersAsync();
    }

    private static void RefreshThemeAfterRestore()
    {
        var theme = ThemeService.Active;
        var diskAppearance = AppearanceSettings.Read(LocalDataPaths.ProfileDirectory);
        if (diskAppearance.ActivePresetId is { } presetId && theme.PresetStore.Get(presetId) is null)
        {
            diskAppearance = diskAppearance with { ActivePresetId = null };
            diskAppearance.Save(LocalDataPaths.ProfileDirectory);
        }
        theme.Draft = null;
        theme.Followed = null;
        theme.FollowedWallpaperKey = null;
        theme.DesktopPalette = null;
        theme.ReleaseArtworkCache();
        theme.RecordPersisted(diskAppearance);
        theme.Apply(diskAppearance);
    }

    private void ReattachPlaylistWallpapers()
    {
        if (_playlistContents.Count == 0) return;
        var paths = _wallpapers.Where(wallpaper => wallpaper.ProjectJsonPath is not null)
            .DistinctBy(wallpaper => wallpaper.ProjectJsonPath, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(wallpaper => wallpaper.ProjectJsonPath!, StringComparer.OrdinalIgnoreCase);
        var references = _wallpapers.GroupBy(WorkshopWallpaperReference.ForWallpaper, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);
        foreach (var playlist in _playlistContents.Values)
            for (int i = 0; i < playlist.Count; i++)
            {
                if (playlist[i] is not { } item) continue;
                if (item.ProjectJsonPath is { } path && paths.TryGetValue(path, out var installed))
                    playlist[i] = installed;
                else if (references.TryGetValue(WorkshopWallpaperReference.ForWallpaper(item), out installed))
                    playlist[i] = installed;
            }
    }
}
