using Microsoft.UI.Xaml.Controls;
using WallArchivist.Classification;
using WallArchivist.Services;
using WallArchivist.ViewModels;

namespace WallArchivist.Views;

public sealed class WallpaperSetItemTemplateSelector : DataTemplateSelector
{
    public DataTemplate? SectionHeaderTemplate { get; set; }
    public DataTemplate? RowTemplate { get; set; }

    protected override DataTemplate? SelectTemplateCore(object item) =>
        item is WallpaperSetRow { IsSectionHeader: true } ? SectionHeaderTemplate : RowTemplate;

    protected override DataTemplate? SelectTemplateCore(object item, DependencyObject container) =>
        SelectTemplateCore(item);
}

public sealed class WallpaperSetContainerStyleSelector : StyleSelector
{
    public Style? SectionHeaderStyle { get; set; }
    public Style? RowStyle { get; set; }

    protected override Style? SelectStyleCore(object item, DependencyObject container) =>
        item is WallpaperSetRow { IsSectionHeader: true } ? SectionHeaderStyle : RowStyle;
}

public sealed class WallpaperSetRow
{
    internal static WallpaperSetRow SectionHeader(string title) => new(title);

    private WallpaperSetRow(string sectionTitle)
    {
        IsSectionHeader = true;
        Title = sectionTitle;
        Detail = "";
        CollagePaths = [];
        ShortcutHint = "";
    }

    internal WallpaperSetRow(
        WallpaperSetFolder folder,
        string detail,
        string[]? collagePaths = null,
        string? shortcutHint = null)
    {
        Folder = folder;
        Title = folder.Name;
        Detail = detail;
        CollagePaths = collagePaths ?? [];
        ShortcutHint = shortcutHint ?? "";
    }

    internal WallpaperSetRow(WallpaperSetItem item, WallpaperInfo? wallpaper, string? detail = null)
    {
        Item = item;
        Wallpaper = wallpaper;
        Title = wallpaper is null ? item.Title : MainViewModel.WallpaperSetTitle(wallpaper);
        Detail = wallpaper is null ? UiText.Get("壁纸暂不可用") : (detail ?? "");
        CollagePaths = [];
        ShortcutHint = "";
    }

    public bool IsSectionHeader { get; }
    internal WallpaperSetFolder? Folder { get; }
    internal WallpaperSetItem? Item { get; }
    internal WallpaperInfo? Wallpaper { get; }
    internal string[] CollagePaths { get; }
    public bool IsSmartSet => Folder?.Kind == WallpaperSetKind.SmartFilter;
    public bool HasSetGlyph => Folder is not null;
    public string SetGlyph => IsSmartSet ? "\uE71C" : "\uE8B7";
    public Visibility SetGlyphVisibility => Folder is not null ? Visibility.Visible : Visibility.Collapsed;
    public string FallbackGlyph => Folder is null ? "\uEB9F" : (IsSmartSet ? "\uE71C" : "\uE8B7");
    public double ThumbnailBoxSize => 40;
    public Visibility FolderCollageVisibility => Folder is not null && CollagePaths.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility SingleThumbnailVisibility => Folder is null ? Visibility.Visible : Visibility.Collapsed;
    public Visibility FallbackIconVisibility => Folder is not null && CollagePaths.Length > 0 ? Visibility.Collapsed : Visibility.Visible;
    public string Title { get; }
    public string Detail { get; }
    public Visibility DetailVisibility => Detail.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    public string ShortcutHint { get; }
    public Visibility ShortcutHintVisibility => ShortcutHint.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    public string MenuName => UiText.Get("管理 ") + Title;
    public override string ToString() => Title;
}

public sealed partial class WallpaperSetsView
{
    private void EnsureStoreLoaded()
    {
        _store.Load();
        try
        {
            _store.MigrateSavedViews(_model.SavedGalleryViews);
        }
        catch (Exception ex) when (IsSetError(ex))
        {
            System.Diagnostics.Debug.WriteLine($"Legacy saved views migration skipped: {ex.Message}");
        }
        _loaded = true;
    }

    internal void OpenManualFolder(Guid folderId)
    {
        if (_busy) return;
        if (!_loaded)
        {
            try
            {
                EnsureStoreLoaded();
                SetStatus(null);
            }
            catch (Exception error) when (IsSetError(error))
            {
                SetStatus(UiText.Format($"无法读取壁纸集。{error.Message}"));
                return;
            }
        }
        if (_store.Find(folderId) is not { Kind: WallpaperSetKind.Manual }) return;
        _folderId = folderId;
        SetDirectorySearch.Text = "";
        ShowPage(Page.Directory);
        RefreshLibrary();
    }

    private WallpaperSetRow[] BuildUnifiedRootRows(string query, bool includeSectionHeaders)
    {
        var ordered = _store.OrderedUnifiedEntries();
        var shortcutSlots = new Dictionary<Guid, string>();
        for (int i = 0; i < ordered.Length && i < 9; i++)
            shortcutSlots[ordered[i].Id] = $"Ctrl+{i + 1}";

        bool MatchesQuery(WallpaperSetFolder entry)
        {
            if (query.Length == 0) return true;
            if (entry.Name.Contains(query, StringComparison.OrdinalIgnoreCase)) return true;
            if (entry.Kind == WallpaperSetKind.SmartFilter && entry.SmartQuery is { } sq)
                return sq.ToSearchQuery().Contains(query, StringComparison.OrdinalIgnoreCase);
            return false;
        }

        WallpaperSetRow ToRow(WallpaperSetFolder entry, bool showShortcut)
        {
            string? hint = showShortcut ? shortcutSlots.GetValueOrDefault(entry.Id) : null;
            if (entry.Kind == WallpaperSetKind.SmartFilter && entry.SmartQuery is { } sq)
            {
                var matches = _model.EvaluateSmartSet(sq, respectCurrentAgeRatings: true);
                var collage = ExtractCollagePaths(matches);
                string detail = FormatSmartSetSubtitle(matches.Length, sq.SortRules);
                return new WallpaperSetRow(entry, detail, collage, hint);
            }

            int visibleCount = _store.WallpapersIn([entry.Id])
                .DistinctBy(item => item.Key, StringComparer.OrdinalIgnoreCase)
                .Count(item => !_library.TryGetValue(item.Key, out var wp) || _model.MatchesContentRating(wp));
            var manualCollage = ResolveFolderCollagePaths(entry.Id);
            return new WallpaperSetRow(entry, UiText.Format($"{visibleCount:N0} 张"), manualCollage, hint);
        }

        var pinned = ordered.Where(f => f.Pinned && MatchesQuery(f)).Select(f => ToRow(f, showShortcut: true)).ToArray();
        var manual = ordered.Where(f => !f.Pinned && f.Kind == WallpaperSetKind.Manual && MatchesQuery(f))
            .Select(f => ToRow(f, showShortcut: false)).ToArray();
        var smart = ordered.Where(f => !f.Pinned && f.Kind == WallpaperSetKind.SmartFilter && MatchesQuery(f))
            .Select(f => ToRow(f, showShortcut: false)).ToArray();

        var rows = new List<WallpaperSetRow>(pinned.Length + manual.Length + smart.Length + 3);
        if (pinned.Length > 0)
        {
            if (includeSectionHeaders) rows.Add(WallpaperSetRow.SectionHeader(UiText.Get("置顶")));
            rows.AddRange(pinned);
        }
        if (manual.Length > 0)
        {
            if (includeSectionHeaders) rows.Add(WallpaperSetRow.SectionHeader(UiText.Get("手动集")));
            rows.AddRange(manual);
        }
        if (smart.Length > 0)
        {
            if (includeSectionHeaders) rows.Add(WallpaperSetRow.SectionHeader(UiText.Get("智能集")));
            rows.AddRange(smart);
        }
        return rows.ToArray();
    }

    private static string FormatSmartSetSubtitle(int count, GallerySortRule[]? sortRules)
    {
        if (sortRules is { Length: > 0 })
        {
            string sortName = MainPage.ShortSortFieldName(sortRules[0].Field);
            return UiText.Format($"智能 · {count:N0} 张 · 按{sortName}");
        }
        if (sortRules is [])
            return UiText.Format($"智能 · {count:N0} 张 · 默认顺序");
        return UiText.Format($"智能 · {count:N0} 张");
    }

    private static string[] ExtractCollagePaths(IEnumerable<WallpaperInfo> wallpapers)
    {
        var paths = new List<string>(4);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var wallpaper in wallpapers)
        {
            if (string.IsNullOrWhiteSpace(wallpaper.PreviewPath)) continue;
            if (!seen.Add(wallpaper.PreviewPath)) continue;
            paths.Add(wallpaper.PreviewPath);
            if (paths.Count == 4) break;
        }
        return [.. paths];
    }

    private WallpaperInfo[] EvaluatePlayableForFolderOrSmart(WallpaperSetFolder folder)
    {
        if (folder.Kind == WallpaperSetKind.SmartFilter && folder.SmartQuery is { } sq)
            return _model.EvaluateSmartSet(sq, respectCurrentAgeRatings: true);
        return ResolvePlayableWallpapersForScope(folder.Id, null);
    }

    private void FreezeSmartSet(WallpaperSetFolder smartSet)
    {
        if (smartSet.Kind != WallpaperSetKind.SmartFilter || smartSet.SmartQuery is not { } sq) return;
        var items = _model.EvaluateSmartSet(sq, respectCurrentAgeRatings: true)
            .Select(MainViewModel.ToWallpaperSetItem)
            .Where(item => !string.IsNullOrWhiteSpace(item.Key))
            .ToArray();
        string copyName = UiText.Format($"{smartSet.Name}（手动）");
        ChangeDirectory(() =>
        {
            var frozen = _store.FreezeSmartSetToManual(smartSet.Id, copyName, items);
            _onSetsChanged?.Invoke();
            SetStatus(UiText.Format($"已复制为手动集「{frozen.Name}」。"));
        });
    }

    private void TogglePinSet(WallpaperSetFolder folder)
    {
        if (folder.ParentId is not null) return;
        ChangeDirectory(() =>
        {
            _store.TogglePin(folder.Id);
            _onSetsChanged?.Invoke();
        });
    }

    private void PopulateSmartSetMenuItems(MenuFlyout menu, WallpaperSetFolder folder)
    {
        var rename = new MenuFlyoutItem { Text = UiText.Get("重命名"), Icon = new FontIcon { Glyph = "\uE8AC" } };
        rename.Click += async (_, _) =>
        {
            try
            {
                var name = await AskNameAsync(UiText.Get("重命名"), null, folder);
                if (name is not null)
                    ChangeDirectory(() =>
                    {
                        _store.RenameFolder(folder.Id, name);
                        _onSetsChanged?.Invoke();
                    });
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                System.Diagnostics.Debug.WriteLine($"Rename smart set failed: {ex.Message}");
            }
        };
        menu.Items.Add(rename);

        var pin = new MenuFlyoutItem
        {
            Text = folder.Pinned ? UiText.Get("取消置顶") : UiText.Get("置顶"),
            Icon = new FontIcon { Glyph = folder.Pinned ? "\uE77A" : "\uE718" }
        };
        pin.Click += (_, _) => TogglePinSet(folder);
        menu.Items.Add(pin);

        var freeze = new MenuFlyoutItem
        {
            Text = UiText.Get("复制为手动集"),
            Icon = new FontIcon { Glyph = "\uE8C8" }
        };
        freeze.Click += (_, _) => FreezeSmartSet(folder);
        menu.Items.Add(freeze);

        menu.Items.Add(new MenuFlyoutSeparator());

        var remove = new MenuFlyoutItem { Text = UiText.Get("删除"), Icon = new SymbolIcon(Symbol.Delete) };
        remove.Click += async (_, _) =>
        {
            try { await RemoveFolderAsync(folder); }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                System.Diagnostics.Debug.WriteLine($"Remove smart set failed: {ex.Message}");
            }
        };
        menu.Items.Add(remove);
    }

    private void SectionHeaderText_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is TextBlock tb)
            tb.Foreground = ReviewSetVisuals.ResolveSecondaryMetaBrush();
    }
}
