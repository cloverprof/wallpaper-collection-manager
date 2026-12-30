using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using WallArchivist.Services;
using WallArchivist.ViewModels;
using Windows.System;
using Windows.UI.Core;

namespace WallArchivist.Views
{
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

    public sealed class PlaylistWallpaperRow
    {
        internal PlaylistWallpaperRow(WallpaperInfo wallpaper, string meta)
        {
            Wallpaper = wallpaper;
            Title = wallpaper.DisplayName;
            Meta = meta;
        }

        internal WallpaperInfo Wallpaper { get; }
        public string Title { get; }
        public string Meta { get; }
        public Visibility MetaVisibility => Meta.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        public override string ToString() => Title;
    }

    public sealed partial class PlaylistEditorDialog : ContentDialog
    {
        private const int ThumbnailDecodePx = 80;

        // Tab 1 (WallArchivist timed playlists)
        private readonly ObservableCollection<PlaylistWallpaperRow> _rows = [];
        private MainViewModel? _viewModel;
        private IImageCacheService? _imageCache;
        private string? _currentPlaylist;
        private string? _pendingDeletePlaylist;
        private DispatcherTimer? _deleteConfirmTimer;
        private readonly List<(string Description, Action Undo, bool IsWeTab)> _undoStack = [];
        private readonly DialogGlassChrome _glassChrome = new();
        private readonly SolidColorBrush _undoBannerBgBrush = new();
        private readonly SolidColorBrush _undoBannerBorderBrush = new();
        private readonly SolidColorBrush _secondaryMetaBrush = new();
        private bool _themeSubscribed;
        private bool _closed;

        // Tab 2 (Wallpaper Engine native playlists — merged directly into this dialog)
        private readonly ObservableCollection<EnginePlaylistRow> _weItems = [];
        private readonly Dictionary<string, WallpaperInfo> _weWallpapersByDir = new(StringComparer.OrdinalIgnoreCase);
        private WallpaperEnginePlaylists? _weStore;
        private EnginePlaylistSnapshot? _weCurrent;
        private CancellationTokenSource? _weSaveCancellation;
        private string _weOriginalName = "";
        private bool _weLoadedOnce;
        private bool _weLoading = true;
        private bool _weWriting;

        public PlaylistEditorDialog()
        {
            this.InitializeComponent();
            WaTabItem.Text = UiText.Get("WallArchivist 定时播单");
            WeTabItem.Text = UiText.Get("Wallpaper Engine 原生播单");
            PlaylistListView.ItemsSource = _rows;
            WePlaylistItems.ItemsSource = _weItems;
            _weItems.CollectionChanged += OnWeItemsCollectionChanged;
            Loaded += PlaylistEditorDialog_Loaded;
            Closing += PlaylistEditorDialog_Closing;
        }

        internal void ConfigureEnginePlaylists(WallpaperEnginePlaylists store, IEnumerable<WallpaperInfo> library)
        {
            _weStore = store;
            _weWallpapersByDir.Clear();
            foreach (var wallpaper in library)
            {
                if (wallpaper.ProjectJsonPath?.Replace('\\', '/') is not { } path) continue;
                int slash = path.LastIndexOf('/');
                if (slash > 0) _weWallpapersByDir.TryAdd(path[..slash], wallpaper);
            }
        }

        private void ModeSelectorBar_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
        {
            bool showWe = ReferenceEquals(sender.SelectedItem, WeTabItem);
            WaTabPanel.Visibility = showWe ? Visibility.Collapsed : Visibility.Visible;
            WeTabPanel.Visibility = showWe ? Visibility.Visible : Visibility.Collapsed;
            if (showWe && !_weLoadedOnce)
            {
                _weLoadedOnce = true;
                EnsureWeStore();
                RefreshWePlaylists();
            }
            UpdateWeActions();
        }

        private void EnsureWeStore()
        {
            if (_weStore is not null) return;
            var wpSvc = App.Current.Services.GetService(typeof(IWallpaperService)) as IWallpaperService;
            _weStore = new WallpaperEnginePlaylists(wpSvc?.GetWallpaperEnginePath());
            if (_viewModel is not null && _weWallpapersByDir.Count == 0)
            {
                foreach (var wallpaper in _viewModel.WallpaperSetLibrary)
                {
                    if (wallpaper.ProjectJsonPath?.Replace('\\', '/') is not { } path) continue;
                    int slash = path.LastIndexOf('/');
                    if (slash > 0) _weWallpapersByDir.TryAdd(path[..slash], wallpaper);
                }
            }
        }

        private void PlaylistRow_PointerEntered(object sender, PointerRoutedEventArgs e)
        {
            if (sender is Grid grid && grid.FindName("RemoveRowButton") is Button btn)
                btn.Opacity = 1.0;
        }

        private void PlaylistRow_PointerExited(object sender, PointerRoutedEventArgs e)
        {
            if (sender is Grid grid && grid.FindName("RemoveRowButton") is Button btn)
                btn.Opacity = 0.55;
        }

        private void PlaylistEditorDialog_Closing(ContentDialog sender, ContentDialogClosingEventArgs args)
        {
            if (_weWriting)
            {
                args.Cancel = true;
                return;
            }
            _closed = true;
            if (_themeSubscribed)
            {
                _themeSubscribed = false;
                ThemeService.Active.ThemeChanged -= OnThemeChanged;
            }
            _glassChrome.Clear();
            _weSaveCancellation?.Cancel();
            ResetDeleteConfirmation();
            _undoStack.Clear();
            PreviewKeyDown -= PlaylistEditorDialog_PreviewKeyDown;
            ReviewSetVisuals.ClearImagesInTree(PlaylistListView.ItemsPanelRoot);
            ReviewSetVisuals.ClearImagesInTree(WePlaylistItems.ItemsPanelRoot);
            _rows.Clear();
            _weItems.Clear();
            PlaylistListView.ItemsSource = null;
            WePlaylistItems.ItemsSource = null;
            _weItems.CollectionChanged -= OnWeItemsCollectionChanged;
            PlaylistListView.DragItemsCompleted -= PlaylistListView_DragItemsCompleted;
            IntervalComboBox.SelectionChanged -= IntervalComboBox_SelectionChanged;
            PlaylistComboBox.SelectionChanged -= PlaylistComboBox_SelectionChanged;
            Loaded -= PlaylistEditorDialog_Loaded;
            Closing -= PlaylistEditorDialog_Closing;
            if (_viewModel != null)
            {
                _viewModel.PropertyChanged -= ViewModel_PropertyChanged;
            }
        }

        private void PlaylistEditorDialog_Loaded(object sender, RoutedEventArgs e)
        {
            _closed = false;
            _viewModel = App.Current.Services.GetService(typeof(MainViewModel)) as MainViewModel;
            _imageCache = App.Current.Services.GetService(typeof(IImageCacheService)) as IImageCacheService;
            UndoBanner.Background = _undoBannerBgBrush;
            UndoBanner.BorderBrush = _undoBannerBorderBrush;
            ApplyGlassTheme();
            if (!_themeSubscribed)
            {
                _themeSubscribed = true;
                ThemeService.Active.ThemeChanged += OnThemeChanged;
            }

            if (_viewModel != null)
            {
                _viewModel.PropertyChanged += ViewModel_PropertyChanged;
                RefreshPlaylistSelector(_viewModel.CurrentPlayingPlaylist);
                SyncPlaybackSettingsFromViewModel();
            }
            else
            {
                IntervalComboBox.SelectedIndex = 0;
                PlayOrderComboBox.SelectedIndex = 0;
            }

            IntervalComboBox.SelectionChanged += IntervalComboBox_SelectionChanged;
            PlaylistComboBox.SelectionChanged += PlaylistComboBox_SelectionChanged;
            PlaylistListView.DragItemsCompleted += PlaylistListView_DragItemsCompleted;
            PreviewKeyDown += PlaylistEditorDialog_PreviewKeyDown;

            UpdatePlaybackStatusDisplay();
            UpdateUndoBanner();
        }

        private void OnThemeChanged(object? sender, EventArgs e)
        {
            if (_closed) return;
            if (DispatcherQueue is { HasThreadAccess: false } queue)
            {
                queue.TryEnqueue(() => OnThemeChanged(sender, e));
                return;
            }
            ApplyGlassTheme();
            UpdatePlaybackStatusDisplay();
        }

        private void ApplyGlassTheme()
        {
            if (_closed) return;
            var palette = _glassChrome.ApplyToContentDialog(
                this,
                DialogRootGrid,
                [PlaybackStatusText, WeStatusText, UndoBannerText],
                topScrimTarget: TopScrim);
            WindowMaterialHelper.SetBrushColor(_undoBannerBgBrush, palette.PanelSubtle);
            WindowMaterialHelper.SetBrushColor(_undoBannerBorderBrush, palette.BorderHairline);
            WindowMaterialHelper.SetBrushColor(
                _secondaryMetaBrush,
                ThemeService.Active.IsHighContrast ? palette.TextPrimary : palette.TextSecondary);
            PlaylistEmptyHint.Foreground = _secondaryMetaBrush;
            WeStatusText.Foreground = _secondaryMetaBrush;
        }

        private void PlaylistEditorDialog_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
        {
            if (_closed || _undoStack.Count == 0 || e.Key != VirtualKey.Z) return;
            bool ctrl = (InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control) & CoreVirtualKeyStates.Down) != 0;
            if (!ctrl) return;
            if (XamlRoot is { } xamlRoot && FocusManager.GetFocusedElement(xamlRoot) is TextBox or PasswordBox or RichEditBox)
                return;
            e.Handled = true;
            PerformDialogUndo();
        }

        private void PushUndo(string description, Action undo, bool isWeTab)
        {
            _undoStack.Add((description, undo, isWeTab));
            while (_undoStack.Count > 20)
                _undoStack.RemoveAt(0);
            UpdateUndoBanner();
        }

        private void UndoBannerButton_Click(object sender, RoutedEventArgs e) => PerformDialogUndo();

        private void PerformDialogUndo()
        {
            if (_closed || _undoStack.Count == 0) return;
            var entry = _undoStack[^1];
            _undoStack.RemoveAt(_undoStack.Count - 1);
            UiSoundService.Shared.Play(UiSoundCue.SoftBack);
            try
            {
                entry.Undo();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                System.Diagnostics.Debug.WriteLine($"PlaylistEditorDialog undo failed: {ex.Message}");
            }
            UpdateUndoBanner();
        }

        private void UpdateUndoBanner()
        {
            if (_undoStack.Count == 0)
            {
                UndoBanner.Visibility = Visibility.Collapsed;
                UndoBannerText.Text = "";
                return;
            }
            UndoBannerText.Text = _undoStack[^1].Description;
            UndoBanner.Visibility = Visibility.Visible;
        }

        private void PlaylistListView_DragItemsCompleted(ListViewBase sender, DragItemsCompletedEventArgs args) =>
            SavePlaylistContent();

        private void PlaylistMeta_Loaded(object sender, RoutedEventArgs e)
        {
            if (sender is TextBlock meta)
                meta.Foreground = _secondaryMetaBrush;
        }

        private void PlaylistThumb_Loaded(object sender, RoutedEventArgs e) =>
            RefreshRowThumbnail((Image)sender);

        private void PlaylistThumb_DataContextChanged(FrameworkElement sender, DataContextChangedEventArgs args) =>
            RefreshRowThumbnail((Image)sender);

        private void PlaylistThumb_Unloaded(object sender, RoutedEventArgs e) =>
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
            var row = image.DataContext as PlaylistWallpaperRow;
            string? path = row?.Wallpaper.PreviewPath;
            ReviewSetVisuals.LoadRowThumbnail(
                image,
                placeholder,
                path,
                ThumbnailDecodePx,
                _imageCache,
                () => !_closed && image.IsLoaded && ReferenceEquals(image.DataContext, row));
        }

        private void RefreshPlaylistSelector(string? preferredName = null)
        {
            if (_viewModel is null) return;
            ResetDeleteConfirmation();
            if (_viewModel.Playlists != null && _viewModel.Playlists.Count > 0)
            {
                PlaylistComboBox.ItemsSource = null;
                PlaylistComboBox.ItemsSource = _viewModel.Playlists;
                string selected = preferredName is not null && _viewModel.Playlists.Contains(preferredName)
                    ? preferredName : _viewModel.Playlists[0];
                PlaylistComboBox.SelectedItem = selected;
                PlaylistComboBox.IsEnabled = true;
                _currentPlaylist = selected;
                LoadPlaylistContent(selected);
                RenamePlaylistButton.IsEnabled = true;
                DeletePlaylistButton.IsEnabled = true;
                StartPlaybackButton.IsEnabled = true;
            }
            else
            {
                PlaylistComboBox.ItemsSource = new List<string> { UiText.Get("暂无播放列表") };
                PlaylistComboBox.SelectedIndex = 0;
                PlaylistComboBox.IsEnabled = false;
                _currentPlaylist = null;
                _rows.Clear();
                PlaylistEmptyHint.Text = UiText.Get("还没有播放列表。点上方「新建」创建，或在主界面多选/右键壁纸加入播放列表。");
                PlaylistEmptyHint.Visibility = Visibility.Visible;
                RenamePlaylistButton.IsEnabled = false;
                DeletePlaylistButton.IsEnabled = false;
                StartPlaybackButton.IsEnabled = false;
            }
        }

        private void SyncPlaybackSettingsFromViewModel()
        {
            if (_viewModel is null) return;
            int interval = Math.Max(5, _viewModel.PlayInterval);
            int matchedIndex = -1;
            int customIndex = -1;
            for (int i = 0; i < IntervalComboBox.Items.Count; i++)
            {
                if (IntervalComboBox.Items[i] is ComboBoxItem item)
                {
                    string? tag = item.Tag?.ToString();
                    if (tag == "custom") customIndex = i;
                    else if (int.TryParse(tag, out int preset) && preset == interval) matchedIndex = i;
                }
            }
            if (matchedIndex >= 0)
            {
                IntervalComboBox.SelectedIndex = matchedIndex;
                CustomIntervalGrid.Visibility = Visibility.Collapsed;
            }
            else if (customIndex >= 0)
            {
                IntervalComboBox.SelectedIndex = customIndex;
                CustomIntervalTextBox.Text = interval.ToString();
                CustomIntervalGrid.Visibility = Visibility.Visible;
            }
            else
            {
                IntervalComboBox.SelectedIndex = 0;
            }

            PlayOrderComboBox.SelectedIndex = string.Equals(_viewModel.PlayOrder, "Random", StringComparison.OrdinalIgnoreCase) ? 1 : 0;

            _viewModel.LoadMonitors();
            MonitorComboBox.Items.Clear();
            MonitorComboBox.Items.Add(new ComboBoxItem { Content = UiText.Get("所有显示器"), Tag = -1 });
            int selectedMonitorItemIndex = 0;
            foreach (var monitor in _viewModel.Monitors)
            {
                string label = string.IsNullOrWhiteSpace(monitor.Name)
                    ? UiText.Format($"显示器 {monitor.Index + 1}")
                    : UiText.Format($"显示器 {monitor.Index + 1} · {monitor.Name}");
                MonitorComboBox.Items.Add(new ComboBoxItem { Content = label, Tag = monitor.Index });
                if (monitor.Index == _viewModel.SelectedMonitorIndex)
                    selectedMonitorItemIndex = MonitorComboBox.Items.Count - 1;
            }
            MonitorComboBox.SelectedIndex = selectedMonitorItemIndex;
        }

        private void ResetDeleteConfirmation()
        {
            if (_deleteConfirmTimer is not null)
            {
                _deleteConfirmTimer.Stop();
                _deleteConfirmTimer.Tick -= OnDeleteConfirmTimerTick;
                _deleteConfirmTimer = null;
            }
            _pendingDeletePlaylist = null;
            DeletePlaylistButton.Content = UiText.Get("删除");
            ToolTipService.SetToolTip(DeletePlaylistButton, null);
        }

        private void OnDeleteConfirmTimerTick(object? sender, object e)
        {
            if (_closed) return;
            ResetDeleteConfirmation();
            UpdatePlaybackStatusDisplay();
        }

        private void PlaylistComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            ResetDeleteConfirmation();
            if (PlaylistComboBox.SelectedItem is string playlistName && _viewModel?.Playlists.Contains(playlistName) == true)
            {
                _currentPlaylist = playlistName;
                LoadPlaylistContent(playlistName);
            }
        }

        private void LoadPlaylistContent(string playlistName)
        {
            _rows.Clear();
            if (_viewModel != null && !string.IsNullOrEmpty(playlistName))
            {
                var playlistContent = _viewModel.GetPlaylistContent(playlistName);
                foreach (var wallpaper in playlistContent)
                    _rows.Add(new PlaylistWallpaperRow(wallpaper, ReviewSetVisuals.FormatWallpaperMeta(wallpaper)));
                bool empty = _rows.Count == 0;
                PlaylistEmptyHint.Text = UiText.Get("当前播放列表为空。可在主界面或壁纸集中右键壁纸「加入播放列表」。");
                PlaylistEmptyHint.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
            }
            else
            {
                PlaylistEmptyHint.Text = UiText.Get("还没有播放列表。点上方「新建」创建，或在主界面多选/右键壁纸加入播放列表。");
                PlaylistEmptyHint.Visibility = Visibility.Visible;
            }
        }

        private void IntervalComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (IntervalComboBox.SelectedItem is ComboBoxItem selectedItem && selectedItem.Tag?.ToString() == "custom")
                CustomIntervalGrid.Visibility = Visibility.Visible;
            else
                CustomIntervalGrid.Visibility = Visibility.Collapsed;
        }

        private async void NewPlaylistButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var dlg = new InputDialog { TitleText = UiText.Get("新建播放列表"), Input = string.Empty };
                dlg.RequireNonEmpty = true;

                var result = await dlg.ShowCenteredAsync();
                if (_closed) return;
                if (result)
                {
                    string playlistName = dlg.Input?.Trim() ?? string.Empty;
                    if (!string.IsNullOrWhiteSpace(playlistName) && _viewModel != null)
                    {
                        _viewModel.AddPlaylist(playlistName);
                        RefreshPlaylistSelector(playlistName);
                    }
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                System.Diagnostics.Debug.WriteLine($"NewPlaylistButton_Click failed: {ex.Message}");
            }
        }

        private void RemoveFromPlaylistButton_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button button && button.Tag is WallpaperInfo wallpaper && _viewModel != null && _currentPlaylist != null)
            {
                string playlistName = _currentPlaylist;
                var previousItems = _viewModel.GetPlaylistContent(playlistName).ToList();
                _viewModel.RemoveWallpaperFromPlaylist(wallpaper, playlistName);
                LoadPlaylistContent(playlistName);
                PushUndo(UiText.Format($"已移出「{wallpaper.DisplayName}」"), () =>
                {
                    if (_viewModel is null) return;
                    if (!_viewModel.Playlists.Contains(playlistName))
                        _viewModel.AddPlaylist(playlistName);
                    _viewModel.SavePlaylistContent(playlistName, previousItems);
                    ModeSelectorBar.SelectedItem = WaTabItem;
                    RefreshPlaylistSelector(playlistName);
                }, isWeTab: false);
            }
        }

        private async void RenamePlaylistButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (_viewModel != null && PlaylistComboBox.SelectedItem is string selectedPlaylist)
                {
                    var dlg = new InputDialog { TitleText = UiText.Get("重命名播放列表"), Input = selectedPlaylist };
                    dlg.RequireNonEmpty = true;

                    bool ok = await dlg.ShowCenteredAsync();
                    if (_closed) return;
                    if (ok)
                    {
                        string newName = dlg.Input?.Trim() ?? string.Empty;
                        if (!string.IsNullOrWhiteSpace(newName) && newName != selectedPlaylist)
                        {
                            _viewModel.RenamePlaylist(selectedPlaylist, newName);
                            PlaylistComboBox.ItemsSource = null;
                            PlaylistComboBox.ItemsSource = _viewModel.Playlists;
                            PlaylistComboBox.SelectedItem = newName;
                            _currentPlaylist = newName;
                            LoadPlaylistContent(_currentPlaylist);
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                System.Diagnostics.Debug.WriteLine($"RenamePlaylistButton_Click failed: {ex.Message}");
            }
        }

        private void DeletePlaylistButton_Click(object sender, RoutedEventArgs e)
        {
            if (_viewModel is null || _currentPlaylist is not { Length: > 0 } selectedPlaylist
                || !_viewModel.Playlists.Contains(selectedPlaylist))
                return;

            if (!string.Equals(_pendingDeletePlaylist, selectedPlaylist, StringComparison.Ordinal))
            {
                _pendingDeletePlaylist = selectedPlaylist;
                DeletePlaylistButton.Content = UiText.Get("确认删除");
                string confirmHint = UiText.Format($"确定要删除播放列表 '{selectedPlaylist}' 吗？");
                ToolTipService.SetToolTip(DeletePlaylistButton, confirmHint);
                PlaybackStatusText.Text = confirmHint;
                if (_deleteConfirmTimer is null)
                {
                    _deleteConfirmTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
                    _deleteConfirmTimer.Tick += OnDeleteConfirmTimerTick;
                }
                _deleteConfirmTimer.Stop();
                _deleteConfirmTimer.Start();
                return;
            }

            ResetDeleteConfirmation();
            var previousItems = _viewModel.GetPlaylistContent(selectedPlaylist).ToList();
            _viewModel.DeletePlaylist(selectedPlaylist);
            RefreshPlaylistSelector();
            UpdatePlaybackStatusDisplay();
            PushUndo(UiText.Format($"已删除播放列表「{selectedPlaylist}」"), () =>
            {
                if (_viewModel is null) return;
                if (!_viewModel.Playlists.Contains(selectedPlaylist))
                    _viewModel.AddPlaylist(selectedPlaylist);
                _viewModel.SavePlaylistContent(selectedPlaylist, previousItems);
                ModeSelectorBar.SelectedItem = WaTabItem;
                RefreshPlaylistSelector(selectedPlaylist);
                UpdatePlaybackStatusDisplay();
            }, isWeTab: false);
        }

        private void StartPlaybackButton_Click(object sender, RoutedEventArgs e)
        {
            if (_viewModel is null || _currentPlaylist is null) return;
            if (_viewModel.GetPlaylistContent(_currentPlaylist).Count == 0)
            {
                var emptyToast = new ToastNotificationWindow(UiText.Get("提示"), UiText.Get("当前播放列表为空，请先添加壁纸。"));
                emptyToast.ShowWithoutActivation();
                return;
            }

            int interval = 300;
            if (IntervalComboBox.SelectedItem is ComboBoxItem selectedItem)
            {
                string tag = selectedItem.Tag?.ToString() ?? "300";
                if (tag == "custom")
                {
                    if (!int.TryParse(CustomIntervalTextBox.Text?.Trim(), out int customInterval) || customInterval < 5)
                    {
                        var warnToast = new ToastNotificationWindow(UiText.Get("提示"), UiText.Get("切换间隔至少为 5 秒。"));
                        warnToast.ShowWithoutActivation();
                        return;
                    }
                    interval = customInterval;
                }
                else if (int.TryParse(tag, out int presetInterval) && presetInterval >= 5)
                {
                    interval = presetInterval;
                }
            }

            string playOrder = "Sequential";
            if (PlayOrderComboBox.SelectedItem is ComboBoxItem playOrderItem && playOrderItem.Tag?.ToString() is { Length: > 0 } orderTag)
                playOrder = orderTag;

            int targetMonitor = MonitorComboBox.SelectedItem is ComboBoxItem { Tag: int mIdx } ? mIdx : -1;

            _viewModel.StartPlaylistPlayback(_currentPlaylist, interval, playOrder, targetMonitor);
            if (_viewModel.IsPlaying)
            {
                var toastWindow = new ToastNotificationWindow(UiText.Get("成功"), UiText.Get("播放列表已开始播放"));
                toastWindow.ShowWithoutActivation();
            }
        }

        private void StopPlaybackButton_Click(object sender, RoutedEventArgs e)
        {
            if (_viewModel != null)
            {
                _viewModel.StopPlaylistPlayback();
                var toastWindow = new ToastNotificationWindow(UiText.Get("成功"), UiText.Get("播放列表已停止播放"));
                toastWindow.ShowWithoutActivation();
            }
        }

        private void SavePlaylistContent()
        {
            if (_viewModel != null && _currentPlaylist != null)
                _viewModel.SavePlaylistContent(_currentPlaylist, _rows.Select(row => row.Wallpaper).ToList());
        }

        private void ViewModel_PropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(MainViewModel.IsPlaying) || e.PropertyName == nameof(MainViewModel.CurrentPlayingPlaylist))
                UpdatePlaybackStatusDisplay();
        }

        private void UpdatePlaybackStatusDisplay()
        {
            if (_viewModel != null && PlaybackStatusText != null)
            {
                if (_viewModel.IsPlaying && !string.IsNullOrEmpty(_viewModel.CurrentPlayingPlaylist))
                {
                    string monitorPart = _viewModel.SelectedMonitorIndex >= 0
                        ? UiText.Format($" · 显示器 {_viewModel.SelectedMonitorIndex + 1}")
                        : "";
                    PlaybackStatusText.Text = UiText.Format($"正在播放: {_viewModel.CurrentPlayingPlaylist} (间隔: {_viewModel.PlayInterval}秒)") + monitorPart;
                    PlaybackStatusText.Foreground = ThemeService.Brush("PrimaryBrush");
                    StopPlaybackButton.IsEnabled = true;
                }
                else
                {
                    PlaybackStatusText.Text = UiText.Get("未播放");
                    PlaybackStatusText.Foreground = _secondaryMetaBrush;
                    StopPlaybackButton.IsEnabled = false;
                }
            }
        }

        // =========================================================================
        // Embedded Wallpaper Engine Native Playlist Editor (Tab 2)
        // =========================================================================

        private bool WeHasEdits => _weCurrent is { } current &&
            (WePlaylistName.Text != _weOriginalName || !current.Items.SequenceEqual(_weItems.Select(row => row.Item)));

        private void OnWeItemsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) => UpdateWeActions();

        private void WeThumb_Loaded(object sender, RoutedEventArgs e) => RefreshWeRowThumbnail((Image)sender);

        private void WeThumb_DataContextChanged(FrameworkElement sender, DataContextChangedEventArgs args) => RefreshWeRowThumbnail((Image)sender);

        private void WeThumb_Unloaded(object sender, RoutedEventArgs e) => ReviewSetVisuals.CancelAndClearImage((Image)sender);

        private void RefreshWeRowThumbnail(Image image)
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

        private void WeRefresh_Click(object sender, RoutedEventArgs e) => RefreshWePlaylists(_weCurrent?.Name);

        private void RefreshWePlaylists(string? selected = null)
        {
            EnsureWeStore();
            if (_weStore is null) return;
            _weLoading = true;
            try
            {
                var choices = _weStore.ReadPlaylists().Select(playlist => new ComboBoxItem
                {
                    Content = playlist.CloudManaged ? UiText.Format($"{playlist.Name}（Steam 云同步）") : playlist.Name,
                    Tag = playlist
                }).ToArray();
                WeSavedPlaylists.ItemsSource = choices;
                WeSavedPlaylists.SelectedItem = choices.FirstOrDefault(item => ((EnginePlaylist)item.Tag).Name == selected)
                    ?? choices.FirstOrDefault();
                LoadWeSelection();
            }
            catch (Exception error) when (IsWePlaylistError(error))
            {
                WeSavedPlaylists.ItemsSource = null;
                LoadWeDraft(null);
                WeStatusText.Text = UiText.Format($"无法读取播放列表。{error.Message}");
            }
            finally
            {
                _weLoading = false;
                UpdateWeActions();
            }
        }

        private void WeSavedPlaylists_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_weLoading) return;
            _weLoading = true;
            try { LoadWeSelection(); }
            finally
            {
                _weLoading = false;
                UpdateWeActions();
            }
        }

        private void LoadWeSelection()
        {
            if (_weStore is null || WeSavedPlaylists.SelectedItem is not ComboBoxItem { Tag: EnginePlaylist playlist })
            {
                LoadWeDraft(null);
                WeStatusText.Text = UiText.Get("暂无已保存的列表。可以从壁纸库的「加入播放列表」新建。");
                return;
            }
            try
            {
                var snapshot = _weStore.ReadPlaylist(playlist.Name);
                LoadWeDraft(snapshot);
                WeStatusText.Text = snapshot.CloudManaged
                    ? UiText.Get("这个列表由 Steam 云同步。可以编辑后另存为本机列表。")
                    : UiText.Format($"已读取 {snapshot.Items.Count:N0} 项。");
            }
            catch (Exception error) when (IsWePlaylistError(error))
            {
                LoadWeDraft(null);
                WeStatusText.Text = UiText.Format($"无法打开「{playlist.Name}」。{error.Message}");
            }
        }

        private void LoadWeDraft(EnginePlaylistSnapshot? snapshot)
        {
            _undoStack.RemoveAll(entry => entry.IsWeTab);
            UpdateUndoBanner();
            _weCurrent = snapshot;
            _weOriginalName = snapshot is null ? "" : snapshot.CloudManaged ? LocalWeCopyName(snapshot.Name) : snapshot.Name;
            WePlaylistName.Text = _weOriginalName;
            _weItems.Clear();
            if (snapshot is not null)
                foreach (var item in snapshot.Items) _weItems.Add(CreateWeRow(item));
        }

        private string LocalWeCopyName(string name)
        {
            var names = WeSavedPlaylists.Items.OfType<ComboBoxItem>().Select(item => ((EnginePlaylist)item.Tag).Name)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            string baseName = UiText.Format($"{name}（本机）");
            string copy = baseName;
            for (int number = 2; names.Contains(copy); number++) copy = $"{baseName} {number}";
            return copy;
        }

        private EnginePlaylistRow CreateWeRow(JsonNode? item)
        {
            var path = WallpaperEnginePlaylists.PlaylistItemFile(item)?.Replace('\\', '/');
            if (string.IsNullOrWhiteSpace(path))
                return new(item, UiText.Get("未识别的壁纸条目"), UiText.Get("可以移动或移除这条记录"));
            int slash = path.LastIndexOf('/');
            string title = path[(slash + 1)..];
            string directory = slash >= 0 ? path[..slash] : "";
            while (directory.Length > 0)
            {
                if (_weWallpapersByDir.TryGetValue(directory, out var wallpaper))
                    return new(item, wallpaper.DisplayName, path, wallpaper.PreviewPath);
                int parent = directory.LastIndexOf('/');
                if (parent < 0) break;
                directory = directory[..parent];
            }
            return new(item, title, path);
        }

        private void UpdateWeActions()
        {
            bool onWeTab = ReferenceEquals(ModeSelectorBar.SelectedItem, WeTabItem);
            if (!onWeTab)
            {
                CloseButtonText = UiText.Get("关闭");
                return;
            }
            if (_weLoading) return;
            bool saving = _weSaveCancellation is not null;
            bool hasList = _weCurrent is not null;
            bool edited = WeHasEdits;
            bool ready = hasList && !saving;
            bool copy = _weCurrent?.CloudManaged == true;
            WeSavedPlaylists.IsEnabled = !saving && !edited && WeSavedPlaylists.Items.Count > 0;
            WeRefreshButton.IsEnabled = !saving;
            WeRefreshButton.Content = edited ? UiText.Get("放弃更改") : UiText.Get("刷新");
            WePlaylistName.IsEnabled = WePlaylistItems.IsEnabled = ready;
            int index = WePlaylistItems.SelectedIndex;
            WeMoveEarlier.IsEnabled = ready && index > 0;
            WeMoveLater.IsEnabled = ready && index >= 0 && index < _weItems.Count - 1;
            WeSaveButton.Content = copy ? UiText.Get("另存为本机") : UiText.Get("保存");
            WeSaveButton.IsEnabled = ready && (copy || edited) && !string.IsNullOrWhiteSpace(WePlaylistName.Text);
            CloseButtonText = saving && !_weWriting ? UiText.Get("取消等待并关闭") : edited ? UiText.Get("放弃并关闭") : UiText.Get("关闭");
        }

        private void WePlaylistName_TextChanged(object sender, TextChangedEventArgs e) => UpdateWeActions();

        private void WePlaylistItems_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateWeActions();

        private void WeMoveEarlier_Click(object sender, RoutedEventArgs e) => MoveWeItem(-1);

        private void WeMoveLater_Click(object sender, RoutedEventArgs e) => MoveWeItem(1);

        private void MoveWeItem(int offset)
        {
            int index = WePlaylistItems.SelectedIndex;
            int target = index + offset;
            if (index < 0 || target < 0 || target >= _weItems.Count) return;
            _weItems.Move(index, target);
            WePlaylistItems.SelectedIndex = target;
            WePlaylistItems.ScrollIntoView(_weItems[target]);
        }

        private void WeRemoveRowButton_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button { Tag: EnginePlaylistRow row })
            {
                int removedIndex = _weItems.IndexOf(row);
                if (removedIndex < 0) return;
                var targetSnapshot = _weCurrent;
                _weItems.RemoveAt(removedIndex);
                PushUndo(UiText.Format($"已移出「{row.Title}」"), () =>
                {
                    if (!ReferenceEquals(_weCurrent, targetSnapshot)) return;
                    ModeSelectorBar.SelectedItem = WeTabItem;
                    int insertAt = Math.Clamp(removedIndex, 0, _weItems.Count);
                    _weItems.Insert(insertAt, row);
                    WePlaylistItems.SelectedIndex = insertAt;
                    UpdateWeActions();
                }, isWeTab: true);
            }
        }

        private async void WeSaveButton_Click(object sender, RoutedEventArgs e)
        {
            if (_weStore is null || _weCurrent is not { } original || _weSaveCancellation is not null) return;
            string name = WePlaylistName.Text;
            var items = _weItems.Select(row => row.Item).ToArray();
            using var cancellation = new CancellationTokenSource();
            _weSaveCancellation = cancellation;
            UpdateWeActions();
            try
            {
                if (_weStore.IsRunning())
                {
                    WeStatusText.Text = UiText.Get("请从系统托盘退出 Wallpaper Engine。退出后会保存。");
                    await Task.Run(() => _weStore.WaitForExitAsync(cancellation.Token), cancellation.Token);
                }
                if (_closed) return;
                cancellation.Token.ThrowIfCancellationRequested();
                _weWriting = true;
                WeStatusText.Text = UiText.Get("正在保存播放列表…");
                string savedName = await Task.Run(() => _weStore.Save(original, name, items));
                if (_closed) return;
                RefreshWePlaylists(savedName);
                WeStatusText.Text = UiText.Format($"已保存「{savedName}」。重新打开 Wallpaper Engine 后可读取。");
            }
            catch (OperationCanceledException) { }
            catch (Exception error) when (IsWePlaylistError(error))
            {
                if (!_closed)
                    WeStatusText.Text = UiText.Format($"保存失败。{error.Message}");
            }
            finally
            {
                _weWriting = false;
                _weSaveCancellation = null;
                if (!_closed)
                    UpdateWeActions();
            }
        }

        private static bool IsWePlaylistError(Exception error) =>
            error is IOException or UnauthorizedAccessException or InvalidOperationException or InvalidDataException or JsonException
                or TimeoutException or System.ComponentModel.Win32Exception;
    }
}
