using WallArchivist.Classification;
using WallArchivist.Services;

namespace WallArchivist.Views;

public sealed partial class WallpaperSetsView
{
    private sealed record KindChoice(FacetKind? Kind)
    {
        public override string ToString() => Kind is { } kind ? MainPage.FacetName(kind) : UiText.Get("不再分层");
    }

    private sealed record SourceLevel(FacetOption Folder, WallpaperInfo[] Wallpapers);

    private readonly List<SourceLevel> _sourcePath = [];
    private readonly List<FacetKind> _importRules = [];
    private WallpaperInfo[] _sourceLibrary = [];
    private bool _updatingImportSource;

    private WallpaperInfo[] SourceScope => _sourcePath.Count == 0 ? _sourceLibrary : _sourcePath[^1].Wallpapers;

    private FacetKey[] SourceKeys() => _sourcePath.Select(level => level.Folder.Key).ToArray();

    private void ChooseImport_Click(object sender, RoutedEventArgs e)
    {
        if (_folderId is null || _model.IsLoading) return;
        _sourcePath.Clear();
        _importRules.Clear();
        _sourceLibrary = _library.Values.ToArray();
        ShowPage(Page.ImportSource);
        ShowSourceLevel(clearSearch: true);
    }

    private void ShowSourceLevel(FacetKind? preferred = null, bool clearSearch = false)
    {
        var used = _sourcePath.Select(level => level.Folder.Key.Kind).ToHashSet();
        var options = Enum.GetValues<FacetKind>().Where(kind => !used.Contains(kind))
            .Select(kind => new KindChoice(kind)).ToArray();
        var defaultKind = _sourcePath.LastOrDefault()?.Folder.Key.Kind == FacetKind.Work
            ? FacetKind.Character : _model.ClassificationFolderGroupings.GetValueOrDefault(_sourcePath.Count, FacetKind.Work);
        _updatingImportSource = true;
        try
        {
            if (clearSearch) SetSourceSearch.Text = "";
            SetSourceKind.ItemsSource = options;
            SetSourceKind.SelectedItem = options.FirstOrDefault(choice => choice.Kind == (preferred ?? defaultKind))
                ?? options.FirstOrDefault();
        }
        finally { _updatingImportSource = false; }

        string sourcePath = string.Join(" › ", _sourcePath.Select(level => level.Folder.Name));
        ImportSourceLocation.Text = _sourcePath.Count == 0
            ? UiText.Get("选择要导入的分类文件夹")
            : UiText.Format($"{sourcePath} · {SourceScope.Length:N0} 张壁纸");
        SetSourceKind.IsEnabled = SetSourceSearch.IsEnabled = options.Length > 0;
        UseSourceFolderButton.IsEnabled = _sourcePath.Count > 0 && SourceScope.Length > 0;
        RefreshImportSources();
    }

    private void SourceKind_SelectionChanged(object sender, SelectionChangedEventArgs e) => RefreshImportSources();

    private void SourceSearch_TextChanged(object sender, TextChangedEventArgs e) => RefreshImportSources();

    private void RefreshImportSources()
    {
        if (_page != Page.ImportSource || _updatingImportSource) return;
        var options = SetSourceKind.SelectedItem is KindChoice { Kind: { } kind }
            ? _model.ClassificationFolderOptions(kind, SetSourceSearch.Text, SourceScope, SourceKeys())
            : [];
        SetSourceList.ItemsSource = options;
        SourceEmpty.Visibility = options.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SourceList_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is not FacetOption folder) return;
        var members = _model.WallpaperSetSourceMembers(SourceScope, folder.Key);
        if (members.Length == 0)
        {
            RefreshImportSources();
            return;
        }
        _sourcePath.Add(new(folder, members));
        _importRules.Clear();
        ShowSourceLevel(clearSearch: true);
    }

    private void UseSourceFolder_Click(object sender, RoutedEventArgs e)
    {
        if (_sourcePath.Count == 0) return;
        ShowPage(Page.ImportRules);
        ImportRulesSummary.Text = UiText.Format($"「{_sourcePath[^1].Folder.Name}」 · {SourceScope.Length:N0} 张壁纸");
        ImportIntoSetButton.Content = UiText.Format($"导入 {SourceScope.Length:N0} 张");
        RefreshRules();
    }

    private void RefreshRules()
    {
        ImportLevelControls.Children.Clear();
        var used = _sourcePath.Select(level => level.Folder.Key.Kind).ToHashSet();
        for (int index = 0; index <= _importRules.Count; index++)
        {
            var choices = Enum.GetValues<FacetKind>().Where(kind => !used.Contains(kind))
                .Select(kind => new KindChoice(kind)).Prepend(new KindChoice(null)).ToArray();
            if (choices.Length == 1) break;
            FacetKind? selected = index < _importRules.Count ? _importRules[index] : null;
            var combo = new ComboBox
            {
                Header = UiText.Format($"第 {index + 1} 层子文件夹"), MinWidth = 0, HorizontalAlignment = HorizontalAlignment.Stretch,
                ItemsSource = choices, SelectedItem = choices.First(choice => choice.Kind == selected)
            };
            int level = index;
            combo.SelectionChanged += (_, _) => RuleChanged(level, combo);
            ImportLevelControls.Children.Add(combo);
            if (selected is { } kind) used.Add(kind);
        }
    }

    private void RuleChanged(int level, ComboBox picker)
    {
        if (picker.SelectedItem is not KindChoice choice) return;
        _importRules.RemoveRange(level, _importRules.Count - level);
        if (choice.Kind is { } kind) _importRules.Add(kind);
        RefreshRules();
        if (level < ImportLevelControls.Children.Count && ImportLevelControls.Children[level] is ComboBox replacement)
            replacement.Focus(FocusState.Programmatic);
    }

    private async void ImportIntoSet_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || _isDisposed || _isUnloaded || App.Current.IsExiting || Visibility != Visibility.Visible
            || _folderId is not { } destination || _sourcePath.Count == 0)
            return;
        var source = _sourcePath[^1];
        _busy = true;
        SetImportButtonsEnabled(false);
        ImportIntoSetButton.Content = UiText.Get("正在导入…");
        SetStatus(null);
        try
        {
            var tree = await _model.BuildWallpaperSetImportAsync(source.Folder.Name, SourceKeys(), _importRules.ToArray(), source.Wallpapers);
            if (_isDisposed || _isUnloaded || App.Current.IsExiting || Visibility != Visibility.Visible)
                return;

            // Flush/apply any disk reload triggered while awaiting (e.g. Vault restore/Undo) BEFORE mutating & saving.
            bool pendingReload = _pendingReloadFromDisk;
            if (pendingReload)
                _pendingReloadFromDisk = false;

            var imported = _store.ImportFolderAfterOptionalReload(destination, tree, pendingReload);
            if (pendingReload)
                _loaded = true;
            if (imported is null)
            {
                _folderId = null;
                ShowPage(Page.Directory, UiText.Get("壁纸集已在后台更新，请重新选择目标后导入。"));
                return;
            }

            _folderId = imported.Id;
            _onSetsChanged?.Invoke();
            ShowPage(Page.Directory, UiText.Format($"已将 {source.Wallpapers.Length:N0} 张壁纸导入「{imported.Name}」。"));
        }
        catch (Exception error) when (IsSetError(error))
        {
            if (!_isDisposed && !_isUnloaded && !App.Current.IsExiting)
                SetStatus(UiText.Format($"无法导入文件夹。{error.Message}"));
        }
        catch (System.Runtime.InteropServices.COMException ex)
        {
            System.Diagnostics.Debug.WriteLine($"ImportIntoSet_Click skipped after unload/close: {ex.Message}");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine($"ImportIntoSet_Click unexpected error: {ex.Message}");
            if (!_isDisposed && !_isUnloaded && !App.Current.IsExiting)
                SetStatus(UiText.Format($"无法导入文件夹。{ex.Message}"));
        }
        finally
        {
            _busy = false;
            if (!_isDisposed && !_isUnloaded && !App.Current.IsExiting)
            {
                SetImportButtonsEnabled(true);
                ImportIntoSetButton.Content = UiText.Format($"导入 {source.Wallpapers.Length:N0} 张");
                if (_pendingReloadFromDisk)
                {
                    _pendingReloadFromDisk = false;
                    ReloadFromDisk();
                }
                else
                {
                    RefreshLibrary();
                }
            }
        }
    }

    private void SetImportButtonsEnabled(bool enabled)
    {
        ImportIntoSetButton.IsEnabled = SetBackButton.IsEnabled = enabled;
        foreach (var level in ImportLevelControls.Children.OfType<ComboBox>()) level.IsEnabled = enabled;
    }
}
