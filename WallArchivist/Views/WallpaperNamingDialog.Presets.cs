using Microsoft.UI.Xaml.Controls;
using WallArchivist.Classification;
using WallArchivist.Services;

namespace WallArchivist.Views;

internal sealed partial class WallpaperNamingDialog
{
    private WallpaperNamingPresetsStore? _namingPresetsStore;
    private PresetBar? _namingPresetBar;
    private string? _activeNamingPresetId;
    private bool _initializingBatchUi;

    private PresetBar InitializeNamingPresetBar()
    {
        _namingPresetsStore = new WallpaperNamingPresetsStore(LocalDataPaths.ProfileDirectory);
        var doc = _namingPresetsStore.Load();
        _activeNamingPresetId = doc.ActivePresetId;

        var bar = new PresetBar();
        bar.PresetSelected += OnNamingPresetSelected;
        bar.SaveRequested += OnNamingPresetOverwrite;
        bar.SaveAsRequested += OnNamingPresetSaveAs;
        bar.RenameRequested += OnNamingPresetRename;
        bar.OverwriteRequested += OnNamingPresetOverwrite;
        bar.DeleteRequested += OnNamingPresetDelete;
        _namingPresetBar = bar;
        ApplyNamingPresetBarTheme();

        if (doc.LastRule is { } lastRule)
            ApplyBatchRuleToUi(lastRule);

        RefreshNamingPresetBar();
        return bar;
    }

    private void ApplyNamingPresetBarTheme()
    {
        _namingPresetBar?.ApplyTheme(
            _thumbFallbackBrush,
            _borderBrush,
            ThemeService.Brush("TextPrimaryBrush"),
            _secondaryBrush,
            _accentBrush);
    }

    private WallpaperNamingPersistedRule BuildCurrentBatchRule()
    {
        var mode = (WallpaperNamingMode)Math.Clamp(_mode.SelectedIndex, 0, 2);
        var sepChoice = _separator.SelectedItem as SeparatorChoice ?? Separators[0];
        string sep = sepChoice.Value ?? _customSeparator.Text;
        return new WallpaperNamingPersistedRule(
            Mode: mode,
            Kinds: [.. _kinds],
            Separator: sep,
            RequireAllKinds: _requireAll.IsChecked == true,
            Overwrite: _overwrite.IsChecked == true,
            SkipTitleMatches: _batchSkipTitle.IsChecked == true,
            SkipAliasMatches: false).Normalize();
    }

    private void ApplyBatchRuleToUi(WallpaperNamingPersistedRule rule)
    {
        var norm = rule.Normalize();
        _initializingBatchUi = true;
        try
        {
            _mode.SelectedIndex = (int)norm.Mode;
            _kinds.Clear();
            var filtered = FilterSupportedKinds(norm.Kinds ?? [FacetKind.Character]);
            _kinds.AddRange(filtered.Count > 0 ? filtered : [FacetKind.Character]);

            int sepIndex = Array.FindIndex(Separators, s => s.Value is not null && string.Equals(s.Value, norm.Separator, StringComparison.Ordinal));
            if (sepIndex >= 0)
            {
                _separator.SelectedIndex = sepIndex;
                _customSeparator.Text = norm.Separator;
            }
            else
            {
                _separator.SelectedIndex = Separators.Length - 1;
                _customSeparator.Text = norm.Separator;
            }

            _requireAll.IsChecked = norm.RequireAllKinds;
            _batchSkipTitle.IsChecked = norm.SkipTitleMatches;
            _overwrite.IsChecked = norm.Overwrite;
        }
        finally
        {
            _initializingBatchUi = false;
        }

        RefreshTagRows();
    }

    private void RefreshNamingPresetBar()
    {
        if (_namingPresetBar is null || _namingPresetsStore is null) return;
        var doc = _namingPresetsStore.GetSnapshot();
        var items = doc.Presets
            .Select(p => new PresetBarItem(p.Id, p.Name, IsLocked: false))
            .ToArray();

        bool isDirty = false;
        if (!string.IsNullOrWhiteSpace(_activeNamingPresetId))
        {
            var active = doc.Presets.FirstOrDefault(p =>
                string.Equals(p.Id, _activeNamingPresetId, StringComparison.OrdinalIgnoreCase));
            if (active is null)
                _activeNamingPresetId = null;
            else
                isDirty = !active.Rule.EqualsValue(BuildCurrentBatchRule());
        }

        _namingPresetBar.UpdateState(items, _activeNamingPresetId, isDirty);
    }

    private void SaveLastBatchRule()
    {
        _namingPresetsStore?.SaveLastRule(BuildCurrentBatchRule(), _activeNamingPresetId);
    }

    private void OnNamingPresetSelected(PresetBarItem item)
    {
        if (_namingPresetsStore is null) return;
        var preset = _namingPresetsStore.GetSnapshot().Presets
            .FirstOrDefault(p => string.Equals(p.Id, item.Id, StringComparison.OrdinalIgnoreCase));
        if (preset is null) return;

        _activeNamingPresetId = preset.Id;
        ApplyBatchRuleToUi(preset.Rule);
        RefreshBatchPreview();
    }

    private void OnNamingPresetSaveAs(string name)
    {
        if (_namingPresetsStore is null) return;
        try
        {
            var created = _namingPresetsStore.UpsertPreset(name, BuildCurrentBatchRule());
            _activeNamingPresetId = created.Id;
            _error.Visibility = Visibility.Collapsed;
            RefreshNamingPresetBar();
        }
        catch (InvalidOperationException ex)
        {
            _error.Text = ex.Message;
            _error.Visibility = Visibility.Visible;
        }
    }

    private void OnNamingPresetOverwrite(PresetBarItem item)
    {
        if (_namingPresetsStore is null) return;
        var updated = _namingPresetsStore.OverwritePreset(item.Id, BuildCurrentBatchRule());
        if (updated is null) return;
        _activeNamingPresetId = updated.Id;
        _error.Visibility = Visibility.Collapsed;
        RefreshNamingPresetBar();
    }

    private void OnNamingPresetRename(PresetBarItem item, string newName)
    {
        if (_namingPresetsStore is null) return;
        try
        {
            var updated = _namingPresetsStore.RenamePreset(item.Id, newName);
            if (updated is null) return;
            _error.Visibility = Visibility.Collapsed;
            RefreshNamingPresetBar();
        }
        catch (InvalidOperationException ex)
        {
            _error.Text = ex.Message;
            _error.Visibility = Visibility.Visible;
        }
    }

    private void OnNamingPresetDelete(PresetBarItem item)
    {
        if (_namingPresetsStore is null) return;
        _namingPresetsStore.DeletePreset(item.Id);
        if (string.Equals(_activeNamingPresetId, item.Id, StringComparison.OrdinalIgnoreCase))
            _activeNamingPresetId = null;
        RefreshNamingPresetBar();
    }
}
