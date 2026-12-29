using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WallArchivist.Services;

namespace WallArchivist.Views;

public sealed partial class WorkshopBrowserWindow
{
    private PresetBar? _presetBar;
    private string? _activeWorkshopPresetId;

    private Border BuildPresetBarSection()
    {
        var bar = new PresetBar();
        bar.PresetSelected += OnWorkshopPresetSelected;
        bar.SaveRequested += OnWorkshopPresetSave;
        bar.SaveAsRequested += OnWorkshopPresetSaveAs;
        bar.RenameRequested += OnWorkshopPresetRename;
        bar.OverwriteRequested += OnWorkshopPresetOverwrite;
        bar.DeleteRequested += OnWorkshopPresetDelete;
        _presetBar = bar;
        ApplyWorkshopPresetBarTheme();
        RefreshWorkshopPresetBar();

        return new Border
        {
            BorderThickness = new Thickness(0, 0, 0, 1),
            BorderBrush = _borderHairlineBrush,
            Padding = new Thickness(2, 2, 4, 10),
            Child = bar
        };
    }

    private void ApplyWorkshopPresetBarTheme()
    {
        _presetBar?.ApplyTheme(
            _panelSubtleBrush,
            _borderHairlineBrush,
            _textPrimaryBrush,
            _textSecondaryBrush,
            _accentBrush);
    }

    private void RestoreLastBrowseStateIfAny()
    {
        if (_presetsStore is null) return;
        var doc = _presetsStore.GetSnapshot();
        _activeWorkshopPresetId = doc.ActivePresetId;
        if (doc.LastBrowseState is not { } last) return;

        // Hard safety invariants:
        // - Never restore SearchText (search box starts empty or InitialSearchText).
        // - Never restore RatingFilter (always inherits main library rating filter).
        // - Never store/restore Steam API Key.
        _suppressUiEvents = true;
        try
        {
            _currentSort = Enum.IsDefined(last.Sort) ? last.Sort : WorkshopBrowseSort.TrendingWeek;
            if (SortCombo.ItemsSource is SortOption[] sortOpts)
            {
                int idx = Array.FindIndex(sortOpts, o => o.Sort == _currentSort);
                if (idx >= 0) SortCombo.SelectedIndex = idx;
            }

            _includedTags.Clear();
            foreach (string tag in last.RequiredTags ?? [])
                if (!string.IsNullOrWhiteSpace(tag)) _includedTags.Add(tag.Trim());

            _excludedTags.Clear();
            foreach (string tag in last.ExcludedTags ?? [])
                if (!string.IsNullOrWhiteSpace(tag) && !_includedTags.Contains(tag.Trim()))
                    _excludedTags.Add(tag.Trim());

            _hideLocallyInstalled = last.HideLocallyInstalled;
            if (_hideInstalledRailTile is not null) _hideInstalledRailTile.IsOn = _hideLocallyInstalled;

            _creatorViewMode = Enum.IsDefined(last.CreatorView) ? last.CreatorView : WorkshopCreatorViewMode.Folders;
            _scopedCreators.Clear();
            if (last.AuthorSteamIds is { Length: > 0 })
            {
                for (int i = 0; i < last.AuthorSteamIds.Length && _scopedCreators.Count < WorkshopCreatorInputParser.MaxCreatorScope; i++)
                {
                    ulong id = last.AuthorSteamIds[i];
                    if (id != 0)
                        _scopedCreators.Add(new WorkshopCreatorRef(id, ResolveBestCreatorName(id, null)));
                }
                SyncBrowseModeFromCreatorScope();
            }
        }
        finally
        {
            _suppressUiEvents = false;
        }
    }

    private void SaveLastBrowseStateOnClose()
    {
        if (_presetsStore is null) return;
        try
        {
            _presetsStore.SaveLastBrowseState(
                _currentSort,
                _includedTags,
                _excludedTags,
                _hideLocallyInstalled,
                _activeWorkshopPresetId,
                _scopedCreators.Select(static c => c.SteamId64).ToArray(),
                _creatorViewMode);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine($"WorkshopBrowserWindow last state save skipped: {ex.GetType().Name}");
        }
    }

    private void RefreshWorkshopPresetBar()
    {
        if (_presetBar is null || _isClosed) return;
        var items = _savedPresets
            .Select(p => new PresetBarItem(p.Id, p.Name, IsLocked: false))
            .ToArray();

        bool isDirty = false;
        if (!string.IsNullOrWhiteSpace(_activeWorkshopPresetId))
        {
            var active = _savedPresets.FirstOrDefault(p =>
                string.Equals(p.Id, _activeWorkshopPresetId, StringComparison.OrdinalIgnoreCase));
            if (active is null)
            {
                _activeWorkshopPresetId = null;
            }
            else
            {
                var currentPersisted = WorkshopPersistedSearchQuery.FromSearchQuery(
                    BuildCurrentQuery(page: 1), allowRememberQuestionable: false, _creatorViewMode);
                var presetPersisted = WorkshopPersistedSearchQuery.FromSearchQuery(
                    active.Query, allowRememberQuestionable: false, active.CreatorView);
                isDirty = !currentPersisted.EqualsValue(presetPersisted);
            }
        }

        _presetBar.UpdateState(items, _activeWorkshopPresetId, isDirty);
    }

    private void OnWorkshopPresetSelected(PresetBarItem item)
    {
        if (_isClosed) return;
        var preset = _savedPresets.FirstOrDefault(p =>
            string.Equals(p.Id, item.Id, StringComparison.OrdinalIgnoreCase));
        if (preset is null) return;

        _activeWorkshopPresetId = preset.Id;
        ApplyQueryStateToUi(
            preset.Query with { RatingFilter = preset.Query.RatingFilter & ~WallpaperRatingFilter.Mature },
            preserveStricterRating: false,
            restoredViewMode: preset.CreatorView);
        RefreshWorkshopPresetBar();
        _ = ExecuteBrowseAsync(BuildCurrentQuery(page: 1), pushHistory: true);
    }

    private void OnWorkshopPresetSave(PresetBarItem item) => OnWorkshopPresetOverwrite(item);

    private void OnWorkshopPresetSaveAs(string name)
    {
        if (_isClosed) return;
        // Hard safety invariant: never persist R-18 (Mature) or any UserApiKey into saved presets.
        var safeQuery = WorkshopFilterPresetsStore.SanitizeQueryForPersistence(
            BuildCurrentQuery(page: 1), allowRememberQuestionable: false);

        if (_presetsStore is not null)
        {
            var created = _presetsStore.UpsertPreset(name, safeQuery, creatorView: _creatorViewMode);
            _activeWorkshopPresetId = created.Id;
            SyncPresetsFromStore();
            RefreshWorkshopPresetBar();
            _options.ShowToast?.Invoke(UiText.Get("已保存筛选预设"), created.Name);
            return;
        }

        string id = Guid.NewGuid().ToString("N")[..8];
        _savedPresets.Insert(0, new WorkshopBrowserPresetEntry(id, name, safeQuery, _creatorViewMode));
        if (_savedPresets.Count > WorkshopFilterPresetsStore.MaxPresets)
            _savedPresets.RemoveRange(WorkshopFilterPresetsStore.MaxPresets, _savedPresets.Count - WorkshopFilterPresetsStore.MaxPresets);
        _activeWorkshopPresetId = id;
        _options.SavePresets?.Invoke(_savedPresets);
        RefreshWorkshopPresetBar();
    }

    private void OnWorkshopPresetRename(PresetBarItem item, string newName)
    {
        if (_isClosed) return;
        try
        {
            if (_presetsStore is not null)
            {
                var updated = _presetsStore.RenamePreset(item.Id, newName);
                if (updated is null) return;
                SyncPresetsFromStore();
                RefreshWorkshopPresetBar();
                _options.ShowToast?.Invoke(UiText.Get("已重命名预设"), updated.Name);
                return;
            }

            int idx = _savedPresets.FindIndex(p => string.Equals(p.Id, item.Id, StringComparison.OrdinalIgnoreCase));
            if (idx < 0) return;
            _savedPresets[idx] = _savedPresets[idx] with { Name = newName };
            _options.SavePresets?.Invoke(_savedPresets);
            RefreshWorkshopPresetBar();
        }
        catch (InvalidOperationException ex)
        {
            _options.ShowToast?.Invoke(UiText.Get("重命名预设失败"), ex.Message);
        }
    }

    private void OnWorkshopPresetOverwrite(PresetBarItem item)
    {
        if (_isClosed) return;
        var safeQuery = WorkshopFilterPresetsStore.SanitizeQueryForPersistence(
            BuildCurrentQuery(page: 1), allowRememberQuestionable: false);

        if (_presetsStore is not null)
        {
            var updated = _presetsStore.OverwritePreset(item.Id, safeQuery, creatorView: _creatorViewMode);
            if (updated is null) return;
            _activeWorkshopPresetId = updated.Id;
            SyncPresetsFromStore();
            RefreshWorkshopPresetBar();
            _options.ShowToast?.Invoke(UiText.Get("已更新预设"), updated.Name);
            return;
        }

        int idx = _savedPresets.FindIndex(p => string.Equals(p.Id, item.Id, StringComparison.OrdinalIgnoreCase));
        if (idx < 0) return;
        _savedPresets[idx] = _savedPresets[idx] with { Query = safeQuery, CreatorView = _creatorViewMode };
        _activeWorkshopPresetId = item.Id;
        _options.SavePresets?.Invoke(_savedPresets);
        RefreshWorkshopPresetBar();
    }

    private void OnWorkshopPresetDelete(PresetBarItem item)
    {
        if (_isClosed) return;
        if (_presetsStore is not null)
            _presetsStore.DeletePreset(item.Id);

        _savedPresets.RemoveAll(p => string.Equals(p.Id, item.Id, StringComparison.OrdinalIgnoreCase));
        if (string.Equals(_activeWorkshopPresetId, item.Id, StringComparison.OrdinalIgnoreCase))
            _activeWorkshopPresetId = null;
        if (_presetsStore is null)
            _options.SavePresets?.Invoke(_savedPresets);

        RefreshWorkshopPresetBar();
        _options.ShowToast?.Invoke(UiText.Get("已删除预设"), item.Name);
    }
}
