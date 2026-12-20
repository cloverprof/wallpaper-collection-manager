using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using System;
using System.Collections.Generic;
using System.Linq;
using WallArchivist.Services;
using WallArchivist.ViewModels;

namespace WallArchivist.Views
{
    public sealed partial class PlaylistEditorDialog : ContentDialog
    {
        private MainViewModel? _viewModel;
        private IWallpaperService? _wallpaperService;
        private string? _currentPlaylist;
        private string? _pendingDeletePlaylist;
        private DispatcherTimer? _deleteConfirmTimer;
        internal bool OpenEnginePlaylists { get; private set; }

        public PlaylistEditorDialog()
        {
            this.InitializeComponent();
            Loaded += PlaylistEditorDialog_Loaded;
            
            // 添加点击外部关闭的功能
            this.Closing += PlaylistEditorDialog_Closing;
        }

        private void OpenEnginePlaylists_Click(object sender, RoutedEventArgs e)
        {
            OpenEnginePlaylists = true;
            Hide();
        }
        
        // 处理对话框关闭事件
        private void PlaylistEditorDialog_Closing(ContentDialog sender, ContentDialogClosingEventArgs args)
        {
            ResetDeleteConfirmation();
            IntervalComboBox.SelectionChanged -= IntervalComboBox_SelectionChanged;
            PlaylistComboBox.SelectionChanged -= PlaylistComboBox_SelectionChanged;
            if (_viewModel != null)
            {
                _viewModel.PropertyChanged -= ViewModel_PropertyChanged;
            }
        }

        private void PlaylistEditorDialog_Loaded(object sender, RoutedEventArgs e)
        {
            // 获取服务
            _viewModel = App.Current.Services.GetService(typeof(MainViewModel)) as MainViewModel;
            _wallpaperService = App.Current.Services.GetService(typeof(IWallpaperService)) as IWallpaperService;

            // 初始化播放列表选择器
            if (_viewModel != null)
            {
                // 订阅播放状态变化事件
                _viewModel.PropertyChanged += ViewModel_PropertyChanged;
                RefreshPlaylistSelector(_viewModel.CurrentPlayingPlaylist);
                SyncPlaybackSettingsFromViewModel();
            }
            else
            {
                IntervalComboBox.SelectedIndex = 0;
                PlayOrderComboBox.SelectedIndex = 0;
            }

            // 添加事件
            IntervalComboBox.SelectionChanged += IntervalComboBox_SelectionChanged;
            PlaylistComboBox.SelectionChanged += PlaylistComboBox_SelectionChanged;
            PlaylistListView.DragItemsCompleted += (_, _) => SavePlaylistContent();
            
            // 初始化播放状态显示
            UpdatePlaybackStatusDisplay();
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
                PlaylistListView.ItemsSource = new List<WallpaperInfo>();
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
            _deleteConfirmTimer?.Stop();
            _deleteConfirmTimer = null;
            _pendingDeletePlaylist = null;
            DeletePlaylistButton.Content = UiText.Get("删除");
            ToolTipService.SetToolTip(DeletePlaylistButton, null);
        }

        private void PlaylistComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            ResetDeleteConfirmation();
            // 加载选中的播放列表内容
            if (PlaylistComboBox.SelectedItem is string playlistName && _viewModel?.Playlists.Contains(playlistName) == true)
            {
                _currentPlaylist = playlistName;
                LoadPlaylistContent(playlistName);
            }
        }

        private void LoadPlaylistContent(string playlistName)
        {
            // 加载播放列表内容
            if (_viewModel != null && !string.IsNullOrEmpty(playlistName))
            {
                var playlistContent = _viewModel.GetPlaylistContent(playlistName);
                // 先设置为 null，再重新设置，强制 UI 刷新
                PlaylistListView.ItemsSource = null;
                PlaylistListView.ItemsSource = playlistContent;
                bool empty = playlistContent.Count == 0;
                PlaylistEmptyHint.Text = UiText.Get("当前播放列表为空。可在主界面或壁纸集中右键壁纸「加入播放列表」。");
                PlaylistEmptyHint.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
            }
            else
            {
                // 如果 playlistName 为 null 或空，则清空列表
                PlaylistListView.ItemsSource = null;
                PlaylistListView.ItemsSource = new List<WallpaperInfo>();
                PlaylistEmptyHint.Text = UiText.Get("还没有播放列表。点上方「新建」创建，或在主界面多选/右键壁纸加入播放列表。");
                PlaylistEmptyHint.Visibility = Visibility.Visible;
            }
        }

        private void IntervalComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            // 显示或隐藏自定义间隔输入
            if (IntervalComboBox.SelectedItem is ComboBoxItem selectedItem && selectedItem.Tag.ToString() == "custom")
            {
                // 显示自定义间隔输入
                var customIntervalGrid = FindName("CustomIntervalGrid") as Grid;
                if (customIntervalGrid != null)
                {
                    customIntervalGrid.Visibility = Visibility.Visible;
                }
            }
            else
            {
                // 隐藏自定义间隔输入
                var customIntervalGrid = FindName("CustomIntervalGrid") as Grid;
                if (customIntervalGrid != null)
                {
                    customIntervalGrid.Visibility = Visibility.Collapsed;
                }
            }
        }

        private async void NewPlaylistButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                // 弹出新建播放列表对话框
                var dlg = new InputDialog { TitleText = UiText.Get("新建播放列表"), Input = string.Empty };
                dlg.RequireNonEmpty = true;

                // 显示对话框
                var result = await dlg.ShowCenteredAsync();
                if (result)
                {
                    string playlistName = dlg.Input?.Trim() ?? string.Empty;
                    if (!string.IsNullOrWhiteSpace(playlistName) && _viewModel != null)
                    {
                        // 添加新播放列表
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
            // 从播放列表中移除选中的壁纸
            if (sender is Button button && button.Tag is WallpaperInfo wallpaper && _viewModel != null && _currentPlaylist != null)
            {
                _viewModel.RemoveWallpaperFromPlaylist(wallpaper, _currentPlaylist);
                // 重新加载播放列表内容
                LoadPlaylistContent(_currentPlaylist);
            }
        }

        private async void RenamePlaylistButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                // 重命名播放列表
                if (_viewModel != null && PlaylistComboBox.SelectedItem is string selectedPlaylist)
                {
                    // 弹出重命名对话框
                    var dlg = new InputDialog { TitleText = UiText.Get("重命名播放列表"), Input = selectedPlaylist };
                    dlg.RequireNonEmpty = true;

                    bool ok = await dlg.ShowCenteredAsync();
                    if (ok)
                    {
                        string newName = dlg.Input?.Trim() ?? string.Empty;
                        if (!string.IsNullOrWhiteSpace(newName) && newName != selectedPlaylist)
                        {
                            // 调用重命名方法
                            _viewModel.RenamePlaylist(selectedPlaylist, newName);
                            // 强制更新播放列表选择器
                            // 先设为 null 再重新设置，确保UI刷新
                            PlaylistComboBox.ItemsSource = null;
                            PlaylistComboBox.ItemsSource = _viewModel.Playlists;
                            PlaylistComboBox.SelectedItem = newName;
                            _currentPlaylist = newName;
                            // 重新加载播放列表内容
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

            // WinUI 3 不允许在 ContentDialog 内嵌套第二个 ContentDialog，改为内联二次确认防误删
            if (!string.Equals(_pendingDeletePlaylist, selectedPlaylist, StringComparison.Ordinal))
            {
                _pendingDeletePlaylist = selectedPlaylist;
                DeletePlaylistButton.Content = UiText.Get("确认删除");
                string confirmHint = UiText.Format($"确定要删除播放列表 '{selectedPlaylist}' 吗？");
                ToolTipService.SetToolTip(DeletePlaylistButton, confirmHint);
                PlaybackStatusText.Text = confirmHint;
                _deleteConfirmTimer?.Stop();
                _deleteConfirmTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
                _deleteConfirmTimer.Tick += (_, _) =>
                {
                    ResetDeleteConfirmation();
                    UpdatePlaybackStatusDisplay();
                };
                _deleteConfirmTimer.Start();
                return;
            }

            ResetDeleteConfirmation();
            _viewModel.DeletePlaylist(selectedPlaylist);
            RefreshPlaylistSelector();
            UpdatePlaybackStatusDisplay();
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

            // 获取切换间隔
            int interval = 300; // 默认 5 分钟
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

            // 获取播放顺序
            string playOrder = "Sequential";
            if (PlayOrderComboBox.SelectedItem is ComboBoxItem playOrderItem && playOrderItem.Tag?.ToString() is { Length: > 0 } orderTag)
            {
                playOrder = orderTag;
            }

            int targetMonitor = MonitorComboBox.SelectedItem is ComboBoxItem { Tag: int mIdx } ? mIdx : -1;

            // 开始播放
            _viewModel.StartPlaylistPlayback(_currentPlaylist, interval, playOrder, targetMonitor);
            if (_viewModel.IsPlaying)
            {
                var toastWindow = new ToastNotificationWindow(UiText.Get("成功"), UiText.Get("播放列表已开始播放"));
                toastWindow.ShowWithoutActivation();
            }
        }

        private void StopPlaybackButton_Click(object sender, RoutedEventArgs e)
        {
            // 停止播放
            if (_viewModel != null)
            {
                _viewModel.StopPlaylistPlayback();
                // 显示成功消息
                var toastWindow = new ToastNotificationWindow(UiText.Get("成功"), UiText.Get("播放列表已停止播放"));
                toastWindow.ShowWithoutActivation();
            }
        }

        // 保存播放列表内容的方法，在需要时调用
        private void SavePlaylistContent()
        {
            // 保存更改
            if (_viewModel != null && _currentPlaylist != null)
            {
                // 获取当前播放列表内容
                var playlistContent = PlaylistListView.ItemsSource as List<WallpaperInfo>;
                if (playlistContent != null)
                {
                    // 保存播放列表内容
                    _viewModel.SavePlaylistContent(_currentPlaylist, playlistContent);
                }
            }
        }

        // 播放状态变化事件处理
        private void ViewModel_PropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(MainViewModel.IsPlaying) || e.PropertyName == nameof(MainViewModel.CurrentPlayingPlaylist))
            {
                UpdatePlaybackStatusDisplay();
            }
        }

        // 更新播放状态显示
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
                    PlaybackStatusText.Foreground = ThemeService.Brush("TextSecondaryBrush");
                    StopPlaybackButton.IsEnabled = false;
                }
            }
        }
    }
}
