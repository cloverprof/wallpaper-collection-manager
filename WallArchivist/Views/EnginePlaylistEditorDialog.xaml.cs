using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using WallArchivist.Services;

namespace WallArchivist.Views;

public sealed class EnginePlaylistRow
{
    internal EnginePlaylistRow(JsonNode? item, string title, string detail, string? previewPath = null)
    {
        Item = item;
        Title = title;
        Detail = detail;
        PreviewPath = previewPath;
    }

    internal JsonNode? Item { get; }
    internal string? PreviewPath { get; }
    public string Title { get; }
    public string Detail { get; }
    public override string ToString() => Title;
}

public sealed partial class EnginePlaylistEditorDialog : ContentDialog
{
    private const int ThumbnailDecodePx = 80;

    private readonly WallpaperEnginePlaylists _store;
    private readonly IImageCacheService? _imageCache;
    private readonly ObservableCollection<EnginePlaylistRow> _items = [];
    private readonly Dictionary<string, WallpaperInfo> _wallpapersByDir = new(StringComparer.OrdinalIgnoreCase);
    private EnginePlaylistSnapshot? _current;
    private CancellationTokenSource? _saveCancellation;
    private string _originalName = "";
    private bool _loading = true;
    private bool _writing;
    private bool _closed;

    internal EnginePlaylistEditorDialog(WallpaperEnginePlaylists store, IEnumerable<WallpaperInfo> library)
    {
        _store = store;
        _imageCache = App.Current.Services.GetService(typeof(IImageCacheService)) as IImageCacheService;
        foreach (var wallpaper in library)
        {
            if (wallpaper.ProjectJsonPath?.Replace('\\', '/') is not { } path) continue;
            int slash = path.LastIndexOf('/');
            if (slash > 0) _wallpapersByDir.TryAdd(path[..slash], wallpaper);
        }

        InitializeComponent();
        StatusText.Foreground = ReviewSetVisuals.ResolveSecondaryMetaBrush();
        PlaylistItems.ItemsSource = _items;
        _items.CollectionChanged += OnItemsCollectionChanged;
        Loaded += OnDialogLoaded;
        Closing += OnDialogClosing;
    }

    internal void FitEntries(double height) => PlaylistItems.Height = Math.Clamp(height - 360, 100, 280);

    private void OnItemsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) => UpdateActions();

    private void OnDialogLoaded(object sender, RoutedEventArgs e)
    {
        _closed = false;
        StatusText.Foreground = ReviewSetVisuals.ResolveSecondaryMetaBrush();
        RefreshPlaylists();
    }

    private void OnDialogClosing(ContentDialog sender, ContentDialogClosingEventArgs args)
    {
        if (_writing)
        {
            args.Cancel = true;
            return;
        }
        _closed = true;
        _saveCancellation?.Cancel();
        ReviewSetVisuals.ClearImagesInTree(PlaylistItems.ItemsPanelRoot);
        _items.Clear();
        PlaylistItems.ItemsSource = null;
        _items.CollectionChanged -= OnItemsCollectionChanged;
        Loaded -= OnDialogLoaded;
        Closing -= OnDialogClosing;
    }

    private void EngineDetail_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is TextBlock detail)
            detail.Foreground = ReviewSetVisuals.ResolveSecondaryMetaBrush();
    }

    private void EngineThumb_Loaded(object sender, RoutedEventArgs e) =>
        RefreshRowThumbnail((Image)sender);

    private void EngineThumb_DataContextChanged(FrameworkElement sender, DataContextChangedEventArgs args) =>
        RefreshRowThumbnail((Image)sender);

    private void EngineThumb_Unloaded(object sender, RoutedEventArgs e) =>
        ReviewSetVisuals.CancelAndClearImage((Image)sender);

    private void RefreshRowThumbnail(Image image)
    {
        var placeholder = (image.Parent as Grid)?.Children.OfType<FontIcon>().FirstOrDefault();
        if (_closed)
        {
            ReviewSetVisuals.CancelAndClearImage(image);
            if (placeholder is not null) placeholder.Visibility = Visibility.Visible;
            return;
        }
        var row = image.DataContext as EnginePlaylistRow;
        ReviewSetVisuals.LoadRowThumbnail(
            image,
            placeholder,
            row?.PreviewPath,
            ThumbnailDecodePx,
            _imageCache,
            () => !_closed && image.IsLoaded && ReferenceEquals(image.DataContext, row));
    }

    private bool HasEdits => _current is { } current &&
        (PlaylistName.Text != _originalName || !current.Items.SequenceEqual(_items.Select(row => row.Item)));

    private void Refresh_Click(object sender, RoutedEventArgs e) => RefreshPlaylists(_current?.Name);

    private void RefreshPlaylists(string? selected = null)
    {
        _loading = true;
        try
        {
            var choices = _store.ReadPlaylists().Select(playlist => new ComboBoxItem
            {
                Content = playlist.CloudManaged ? UiText.Format($"{playlist.Name}（Steam 云同步）") : playlist.Name,
                Tag = playlist
            }).ToArray();
            SavedPlaylists.ItemsSource = choices;
            SavedPlaylists.SelectedItem = choices.FirstOrDefault(item => ((EnginePlaylist)item.Tag).Name == selected)
                ?? choices.FirstOrDefault();
            LoadSelection();
        }
        catch (Exception error) when (IsPlaylistError(error))
        {
            SavedPlaylists.ItemsSource = null;
            LoadDraft(null);
            StatusText.Text = UiText.Format($"无法读取播放列表。{error.Message}");
        }
        finally
        {
            _loading = false;
            UpdateActions();
        }
    }

    private void SavedPlaylists_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        _loading = true;
        try { LoadSelection(); }
        finally
        {
            _loading = false;
            UpdateActions();
        }
    }

    private void LoadSelection()
    {
        if (SavedPlaylists.SelectedItem is not ComboBoxItem { Tag: EnginePlaylist playlist })
        {
            LoadDraft(null);
            StatusText.Text = UiText.Get("暂无已保存的列表。可以从壁纸库的「加入播放列表」新建。");
            return;
        }
        try
        {
            var snapshot = _store.ReadPlaylist(playlist.Name);
            LoadDraft(snapshot);
            StatusText.Text = snapshot.CloudManaged ? UiText.Get("这个列表由 Steam 云同步。可以编辑后另存为本机列表。")
                : UiText.Format($"已读取 {snapshot.Items.Count:N0} 项。");
        }
        catch (Exception error) when (IsPlaylistError(error))
        {
            LoadDraft(null);
            StatusText.Text = UiText.Format($"无法打开「{playlist.Name}」。{error.Message}");
        }
    }

    private void LoadDraft(EnginePlaylistSnapshot? snapshot)
    {
        _current = snapshot;
        _originalName = snapshot is null ? "" : snapshot.CloudManaged ? LocalCopyName(snapshot.Name) : snapshot.Name;
        PlaylistName.Text = _originalName;
        _items.Clear();
        if (snapshot is not null)
            foreach (var item in snapshot.Items) _items.Add(CreateRow(item));
    }

    private string LocalCopyName(string name)
    {
        var names = SavedPlaylists.Items.OfType<ComboBoxItem>().Select(item => ((EnginePlaylist)item.Tag).Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        string baseName = UiText.Format($"{name}（本机）");
        string copy = baseName;
        for (int number = 2; names.Contains(copy); number++) copy = $"{baseName} {number}";
        return copy;
    }

    private EnginePlaylistRow CreateRow(JsonNode? item)
    {
        var path = WallpaperEnginePlaylists.PlaylistItemFile(item)?.Replace('\\', '/');
        if (string.IsNullOrWhiteSpace(path)) return new(item, UiText.Get("未识别的壁纸条目"), UiText.Get("可以移动或移除这条记录"));
        int slash = path.LastIndexOf('/');
        string title = path[(slash + 1)..];
        string directory = slash >= 0 ? path[..slash] : "";
        while (directory.Length > 0)
        {
            if (_wallpapersByDir.TryGetValue(directory, out var wallpaper))
                return new(item, wallpaper.DisplayName, path, wallpaper.PreviewPath);
            int parent = directory.LastIndexOf('/');
            if (parent < 0) break;
            directory = directory[..parent];
        }
        return new(item, title, path);
    }

    private void UpdateActions()
    {
        if (_loading) return;
        bool saving = _saveCancellation is not null;
        bool hasList = _current is not null;
        bool edited = HasEdits;
        bool ready = hasList && !saving;
        bool copy = _current?.CloudManaged == true;
        SavedPlaylists.IsEnabled = !saving && !edited && SavedPlaylists.Items.Count > 0;
        RefreshButton.IsEnabled = !saving;
        RefreshButton.Content = edited ? UiText.Get("放弃更改") : UiText.Get("刷新");
        PlaylistName.IsEnabled = PlaylistItems.IsEnabled = ready;
        int index = PlaylistItems.SelectedIndex;
        MoveEarlier.IsEnabled = ready && index > 0;
        MoveLater.IsEnabled = ready && index >= 0 && index < _items.Count - 1;
        RemoveItem.IsEnabled = ready && index >= 0;
        PrimaryButtonText = copy ? UiText.Get("另存为本机") : UiText.Get("保存");
        IsPrimaryButtonEnabled = ready && (copy || edited) && !string.IsNullOrWhiteSpace(PlaylistName.Text);
        DefaultButton = IsPrimaryButtonEnabled ? ContentDialogButton.Primary : ContentDialogButton.Close;
        CloseButtonText = saving && !_writing ? UiText.Get("取消等待并关闭") : edited ? UiText.Get("放弃并关闭") : UiText.Get("关闭");
    }

    private void PlaylistName_TextChanged(object sender, TextChangedEventArgs e) => UpdateActions();

    private void PlaylistItems_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateActions();

    private void MoveEarlier_Click(object sender, RoutedEventArgs e) => MoveItem(-1);

    private void MoveLater_Click(object sender, RoutedEventArgs e) => MoveItem(1);

    private void MoveItem(int offset)
    {
        int index = PlaylistItems.SelectedIndex;
        int target = index + offset;
        if (index < 0 || target < 0 || target >= _items.Count) return;
        _items.Move(index, target);
        PlaylistItems.SelectedIndex = target;
        PlaylistItems.ScrollIntoView(_items[target]);
    }

    private void RemoveItem_Click(object sender, RoutedEventArgs e)
    {
        int index = PlaylistItems.SelectedIndex;
        if (index < 0) return;
        _items.RemoveAt(index);
        PlaylistItems.SelectedIndex = Math.Min(index, _items.Count - 1);
    }

    private async void Save_Click(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        args.Cancel = true;
        if (_current is not { } original || _saveCancellation is not null) return;
        string name = PlaylistName.Text;
        var items = _items.Select(row => row.Item).ToArray();
        using var cancellation = new CancellationTokenSource();
        _saveCancellation = cancellation;
        UpdateActions();
        try
        {
            if (_store.IsRunning())
            {
                StatusText.Text = UiText.Get("请从系统托盘退出 Wallpaper Engine。退出后会保存。");
                await Task.Run(() => _store.WaitForExitAsync(cancellation.Token), cancellation.Token);
            }
            cancellation.Token.ThrowIfCancellationRequested();
            _writing = true;
            StatusText.Text = UiText.Get("正在保存播放列表…");
            string savedName = await Task.Run(() => _store.Save(original, name, items));
            RefreshPlaylists(savedName);
            StatusText.Text = UiText.Format($"已保存「{savedName}」。重新打开 Wallpaper Engine 后可读取。");
        }
        catch (OperationCanceledException) { }
        catch (Exception error) when (IsPlaylistError(error))
        {
            StatusText.Text = UiText.Format($"保存失败。{error.Message}");
        }
        finally
        {
            _writing = false;
            _saveCancellation = null;
            UpdateActions();
        }
    }

    private static bool IsPlaylistError(Exception error) =>
        error is IOException or UnauthorizedAccessException or InvalidOperationException or InvalidDataException or JsonException
            or TimeoutException or System.ComponentModel.Win32Exception;
}
