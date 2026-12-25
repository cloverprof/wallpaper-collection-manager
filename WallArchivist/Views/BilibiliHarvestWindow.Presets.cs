using System.Globalization;
using System.IO;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WallArchivist.Services;

namespace WallArchivist.Views;

public sealed partial class BilibiliHarvestWindow
{
    private PresetBar? _candidatePresetBar;
    private bool _preferencesLoaded;

    internal void ReloadPresetsFromDisk()
    {
        if (_isClosed) return;
        _preferencesLoaded = true;
        _coordinator.SetCandidatePreferences(_preferenceStore.Load());
        if (!_isScanning && !_isExecuting)
            ApplyRememberedScanOptionsToUi();
        RefreshBilibiliPresetBar();
    }

    private void EnsureCandidatePreferencesLoaded()
    {
        if (_preferencesLoaded) return;
        _preferencesLoaded = true;
        _coordinator.SetCandidatePreferences(_preferenceStore.Load());
    }

    private PresetBar CreateCandidatePresetBar()
    {
        EnsureCandidatePreferencesLoaded();
        var bar = new PresetBar
        {
            MinWidth = 216,
            MaxWidth = 340,
            HorizontalAlignment = HorizontalAlignment.Left
        };
        bar.PresetSelected += OnBilibiliPresetSelected;
        bar.SaveRequested += OnBilibiliPresetSave;
        bar.SaveAsRequested += OnBilibiliPresetSaveAs;
        bar.RenameRequested += OnBilibiliPresetRename;
        bar.OverwriteRequested += OnBilibiliPresetOverwrite;
        bar.DeleteRequested += OnBilibiliPresetDelete;
        _candidatePresetBar = bar;
        ApplyBilibiliPresetBarTheme();
        RefreshBilibiliPresetBar();
        return bar;
    }

    private void ApplyBilibiliPresetBarTheme()
    {
        _candidatePresetBar?.ApplyTheme(
            _panelSubtleBrush,
            _borderHairlineBrush,
            _textPrimaryBrush,
            _textSecondaryBrush,
            _tabAccentLineBrush);
    }

    private void RefreshBilibiliPresetBar()
    {
        if (_candidatePresetBar is null || _isClosed) return;
        if (_activeTab is not (BilibiliTabKey.HighConfidence or BilibiliTabKey.NeedsReview)) return;
        var items = BilibiliCandidatePresetCatalog.ToPresetBarItems(Preferences);
        var (activeId, isDirty) = BilibiliCandidatePresetCatalog.ResolveActiveState(Preferences, CurrentBucket);
        _candidatePresetBar.UpdateState(items, activeId, isDirty);
        _candidatePresetBar.SetEnabled(!_isScanning && !_isExecuting);
    }

    private void OnBilibiliPresetSelected(PresetBarItem item)
    {
        if (_isClosed || _isScanning || _isExecuting) return;
        var next = BilibiliCandidatePresetCatalog.ApplyPresetById(Preferences, item.Id, CurrentBucket);
        CommitPreferences(next);
        _options.ShowToast(UiText.Get("已切换预设"), item.Name);
    }

    private void OnBilibiliPresetSave(PresetBarItem item)
    {
        if (_isClosed || _isScanning || _isExecuting || item.IsLocked) return;
        try
        {
            var next = BilibiliCandidatePresetCatalog.OverwriteUserPreset(Preferences, item.Id, CurrentBucket, DateTimeOffset.UtcNow);
            CommitPreferences(next);
            _options.ShowToast(UiText.Get("预设已保存"), item.Name);
        }
        catch (InvalidOperationException ex)
        {
            _options.ShowToast(UiText.Get("保存预设失败"), ex.Message);
        }
    }

    private void OnBilibiliPresetSaveAs(string name)
    {
        if (_isClosed || _isScanning || _isExecuting) return;
        try
        {
            var next = BilibiliCandidatePresetCatalog.UpsertUserPreset(
                Preferences, name, CurrentBucket, DateTimeOffset.UtcNow, out var created);
            CommitPreferences(next);
            _options.ShowToast(UiText.Get("预设已保存"), created.Name);
        }
        catch (InvalidOperationException ex)
        {
            _options.ShowToast(UiText.Get("保存预设失败"), ex.Message);
        }
    }

    private void OnBilibiliPresetRename(PresetBarItem item, string newName)
    {
        if (_isClosed || _isScanning || _isExecuting || item.IsLocked) return;
        try
        {
            var next = BilibiliCandidatePresetCatalog.RenameUserPreset(Preferences, item.Id, newName, DateTimeOffset.UtcNow);
            SavePreferencesQuietly(next);
            RefreshBilibiliPresetBar();
            _options.ShowToast(UiText.Get("已重命名预设"), newName);
        }
        catch (InvalidOperationException ex)
        {
            _options.ShowToast(UiText.Get("重命名预设失败"), ex.Message);
        }
    }

    private void OnBilibiliPresetOverwrite(PresetBarItem item) => OnBilibiliPresetSave(item);

    private void OnBilibiliPresetDelete(PresetBarItem item)
    {
        if (_isClosed || _isScanning || _isExecuting || item.IsLocked) return;
        var next = BilibiliCandidatePresetCatalog.DeleteUserPreset(Preferences, item.Id);
        SavePreferencesQuietly(next);
        RefreshBilibiliPresetBar();
        _options.ShowToast(UiText.Get("已删除预设"), item.Name);
    }

    private void SavePreferencesQuietly(BilibiliCandidatePreferences next)
    {
        _coordinator.SetCandidatePreferences(next);
        try { _preferenceStore.Save(next); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _options.ShowToast(UiText.Get("候选偏好未保存"), ex.Message);
        }
    }

    private void ApplyRememberedScanOptionsToUi()
    {
        EnsureCandidatePreferencesLoaded();
        if (Preferences.LastScanOptions is not { } saved) return;

        _suppressFilterEvents = true;
        try
        {
            if (MaxScanCombo.ItemsSource is MaxScanPreset[] maxPresets)
            {
                int matchedIdx = Array.FindIndex(maxPresets, p => p.Count == saved.MaxVideosToScan);
                MaxScanCombo.SelectedIndex = matchedIdx;
                MaxScanCombo.Text = saved.MaxVideosToScan <= 0
                    ? UiText.Get("不限")
                    : saved.MaxVideosToScan.ToString(CultureInfo.InvariantCulture);
            }
            CoverOcrCheck.IsChecked = saved.EnableCoverOcr;
        }
        finally
        {
            _suppressFilterEvents = false;
        }
    }

    private bool TryApplyRememberedSourcesToChecklist(out bool includeWatchLater, out HashSet<long> selectedFolderIds)
    {
        EnsureCandidatePreferencesLoaded();
        if (Preferences.LastScanOptions is not { } saved)
        {
            includeWatchLater = true;
            selectedFolderIds = [];
            return false;
        }

        includeWatchLater = saved.IncludeWatchLater;
        selectedFolderIds = new HashSet<long>(saved.FavoriteFolderIds ?? []);
        return true;
    }

    private void PersistRememberedScanOptions() => PersistRememberedScanOptionsCore(ignoreClosed: false);

    private void PersistRememberedScanOptionsCore(bool ignoreClosed)
    {
        if ((!ignoreClosed && _isClosed) || !_preferencesLoaded) return;
        var current = Preferences.LastScanOptions;
        bool includeWatchLater = _watchLaterCheck is not null
            ? _watchLaterCheck.IsChecked == true
            : (current?.IncludeWatchLater ?? true);
        long[] folderIds = _folderCheckBoxes.Count > 0
            ? _folderCheckBoxes
                .Where(cb => cb.IsChecked == true && cb.Tag is BilibiliFavoriteFolder)
                .Select(cb => ((BilibiliFavoriteFolder)cb.Tag).MediaId)
                .ToArray()
            : (current?.FavoriteFolderIds ?? []);

        var nextOptions = new BilibiliRememberedScanOptions(
            IncludeWatchLater: includeWatchLater,
            FavoriteFolderIds: folderIds,
            MaxVideosToScan: ResolveMaxScanCount(),
            EnableCoverOcr: CoverOcrCheck.IsChecked == true).Normalize();

        if (current is not null
            && current.IncludeWatchLater == nextOptions.IncludeWatchLater
            && current.MaxVideosToScan == nextOptions.MaxVideosToScan
            && current.EnableCoverOcr == nextOptions.EnableCoverOcr
            && (current.FavoriteFolderIds ?? []).SequenceEqual(nextOptions.FavoriteFolderIds ?? []))
        {
            return;
        }

        var next = Preferences with { LastScanOptions = nextOptions };
        _coordinator.SetCandidatePreferences(next);
        try { _preferenceStore.Save(next); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Debug.WriteLine($"Bilibili scan options save skipped: {ex.GetType().Name}");
        }
    }
}
