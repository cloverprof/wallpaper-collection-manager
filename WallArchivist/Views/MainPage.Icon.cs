using System.IO;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using WallArchivist.Services;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace WallArchivist.Views;

public sealed partial class MainPage
{
    private async void EditIcon_Click(object sender, RoutedEventArgs e)
    {
        try { await EditAppearanceAsync(showIcon: true); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine($"EditIcon_Click error: {ex.Message}");
        }
    }

    private sealed partial class AppearanceEditor
    {
        private readonly StackPanel _iconPage = new() { Spacing = 12, Margin = new Thickness(0, 0, 12, 0) };
        private readonly StackPanel _iconTools = new() { Spacing = 8 };
        private readonly List<(Image Image, double Side)> _iconImages = [];
        private StudioScrubberBar? _iconZoom;
        private readonly TextBlock _iconMessage = new() { FontSize = 12, LineHeight = 17, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
        private AppIconArtwork? _image;
        private IconCrop? _crop;
        internal bool Busy => _busy;
        internal bool IconChanged { get; private set; }

        internal void SetSaving(bool value)
        {
            _busy = value;
            dialog.IsPrimaryButtonEnabled = !value;
            if (dialog.Content is FrameworkElement content) content.IsHitTestVisible = !value;
        }

        internal async Task<IconCrop?> StageIconAsync(string directory)
        {
            if (_crop is null || _image is null) return null;
            var crop = _crop with { Id = Guid.NewGuid().ToString("N") };
            await _image.StageAsync(directory, crop);
            return crop;
        }

        private Canvas IconCanvas(double side)
        {
            var canvas = new Canvas { Width = side, Height = side, Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
                Clip = new RectangleGeometry { Rect = new(0, 0, side, side) } };
            var image = new Image { Stretch = Stretch.Uniform, IsHitTestVisible = false };
            _iconImages.Add((image, side));
            canvas.Children.Add(image);
            return canvas;
        }

        private void FrameIcon(IconCrop? crop, bool changed = true)
        {
            _crop = crop?.Clamp();
            if (changed) IconChanged = true;
            double zoom = _crop?.Zoom ?? 100;
            if (_iconZoom is not null) _iconZoom.Value = zoom;
            _iconTools.Visibility = _crop is null ? Visibility.Collapsed : Visibility.Visible;
            foreach (var (image, side) in _iconImages)
            {
                image.Width = image.Height = side * zoom / 100;
                Canvas.SetLeft(image, (side - image.Width) / 2 + side * (_crop?.X ?? 0) / 1000);
                Canvas.SetTop(image, (side - image.Height) / 2 + side * (_crop?.Y ?? 0) / 1000);
            }
        }

        private void ShowIcon(ImageSource icon, IconCrop? crop, bool changed)
        {
            foreach (var (image, _) in _iconImages) image.Source = icon;
            _iconMessage.Visibility = Visibility.Collapsed;
            FrameIcon(crop, changed);
        }

        private async void OpenIconPage()
        {
            try
            {
                if (_iconPage.Children.Count > 0) return;
                var pick = new Button { Content = UiText.Get("导入图标…"), HorizontalAlignment = HorizontalAlignment.Stretch };
                var restore = new Button { Content = UiText.Get("恢复默认图标"), HorizontalAlignment = HorizontalAlignment.Stretch };
                _iconPage.Children.Add(Row(pick, restore));
                pick.Click += async (_, _) =>
                {
                    try { await ImportIconAsync(null); }
                    catch (Exception ex) when (ex is not OutOfMemoryException)
                    {
                        System.Diagnostics.Debug.WriteLine($"ImportIconAsync click failed: {ex.Message}");
                    }
                };
            restore.Click += (_, _) =>
            {
                _image = null;
                ShowIcon(new BitmapImage(new Uri(App.DefaultIcon(".png"))), null, true);
            };
            _iconMessage.Foreground = ThemeService.Brush("ErrorBrush");
            _iconPage.Children.Add(_iconMessage);

            double side = narrow ? 142 : 184;
            var frame = IconCanvas(side);
            var sample = new Grid { Width = side, Height = side };
            sample.Children.Add(frame);
            var stage = new Border { Height = side + 26, Background = ThemeService.Brush("BackgroundBrush"),
                CornerRadius = new CornerRadius(8), Child = sample };
            sample.Children.Add(new Border { IsHitTestVisible = false, BorderThickness = new Thickness(1),
                BorderBrush = ThemeService.Brush("BorderBrush") });
            _iconPage.Children.Add(stage);
            uint? held = null;
            Windows.Foundation.Point origin = default;
            IconCrop? initial = null;
            frame.PointerPressed += (_, e) =>
            {
                var point = e.GetCurrentPoint(frame);
                if (held.HasValue || _crop is null || !point.Properties.IsLeftButtonPressed || !frame.CapturePointer(e.Pointer)) return;
                held = e.Pointer.PointerId;
                origin = point.Position;
                initial = _crop;
                e.Handled = true;
            };
            frame.PointerMoved += (_, e) =>
            {
                if (held != e.Pointer.PointerId || initial is null) return;
                var point = e.GetCurrentPoint(frame).Position;
                FrameIcon(initial with { X = initial.X + (int)Math.Round((point.X - origin.X) * 1000 / side),
                    Y = initial.Y + (int)Math.Round((point.Y - origin.Y) * 1000 / side) });
                e.Handled = true;
            };
            frame.PointerReleased += (_, e) => { if (held == e.Pointer.PointerId) frame.ReleasePointerCapture(e.Pointer); };
            frame.PointerCaptureLost += (_, _) => held = null;
            frame.PointerWheelChanged += (_, e) =>
            {
                if (_crop is null) return;
                FrameIcon(_crop with { Zoom = Math.Clamp(_crop.Zoom + 10 * Math.Sign(e.GetCurrentPoint(frame).Properties.MouseWheelDelta), 100, 400) });
                e.Handled = true;
            };
            _iconZoom = new StudioScrubberBar(
                UiText.Get("图标缩放"),
                100, 400, 1, 100,
                v => $"{(int)Math.Round(v)}%",
                StudioRamp.Fill,
                brushes: _glassBrushes);
            _iconZoom.Edited += (v, _) =>
            {
                if (_crop is not null) FrameIcon(_crop with { Zoom = (int)Math.Round(v) });
            };
            var reset = new Button { Content = UiText.Get("重置取景"), Height = 32, MinHeight = 32 };
            reset.Click += (_, _) => { if (_crop is not null) FrameIcon(new IconCrop(_crop.Id)); };
            _iconTools.Children.Add(Row(_iconZoom, reset));
            _iconTools.Children.Add(new TextBlock { Text = UiText.Get("滚轮缩放，拖动图标取景。透明留白会自动裁掉。"),
                TextWrapping = TextWrapping.Wrap, FontSize = 12, Foreground = ThemeService.Brush("TextSecondaryBrush") });
            _iconPage.Children.Add(_iconTools);
            var samples = new Grid { ColumnSpacing = 8 };
            for (int i = 0; i < 2; i++)
            {
                var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center,
                    Spacing = narrow ? 6 : 15 };
                foreach (int s in new[] { narrow ? 32 : 42, 24, 16 }) row.Children.Add(IconCanvas(s));
                var pane = new Border { Background = new SolidColorBrush(ThemeService.Parse(i == 0 ? "182733" : "F0F2F6")),
                    Height = narrow ? 54 : 72, CornerRadius = new CornerRadius(7), Child = row };
                samples.ColumnDefinitions.Add(new ColumnDefinition());
                Grid.SetColumn(pane, i);
                samples.Children.Add(pane);
            }
            _iconPage.Children.Add(samples);
            _iconPage.Children.Add(new TextBlock { Text = UiText.Get("支持 PNG、JPG、WebP 和 ICO。保存后更新左上角、运行中的任务栏和系统托盘。"),
                TextWrapping = TextWrapping.Wrap, FontSize = 12, Foreground = ThemeService.Brush("TextSecondaryBrush") });
                ShowIcon(new BitmapImage(new Uri(App.BrandImagePath)), null, false);
                if (Current.Icon is { } current) await ImportIconAsync(current);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                System.Diagnostics.Debug.WriteLine($"OpenIconPage failed: {ex.Message}");
            }
        }

        private async Task ImportIconAsync(IconCrop? saved)
        {
            if (_busy) return;
            _busy = true;
            _iconPage.IsHitTestVisible = false;
            dialog.IsPrimaryButtonEnabled = false;
            try
            {
                string? path = saved?.PathIn(LocalDataPaths.ProfileDirectory, ".source.png");
                if (path is null)
                {
                    var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.PicturesLibrary };
                    foreach (string extension in new[] { ".png", ".jpg", ".jpeg", ".ico", ".webp", ".bmp", ".gif" })
                        picker.FileTypeFilter.Add(extension);
                    InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(App.Current.MainWindow));
                    if (await picker.PickSingleFileAsync() is not { } file) return;
                    path = file.Path;
                }
                _image = await AppIconArtwork.LoadAsync(path, saved is not null);
                ShowIcon(_image.Image, saved ?? new IconCrop(Guid.NewGuid().ToString("N")), saved is null);
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                System.Diagnostics.Debug.WriteLine(e);
                _iconMessage.Text = UiText.Get("无法读取图标，请换一张可见的图片或 ICO 文件。");
                _iconMessage.Visibility = Visibility.Visible;
            }
            finally { _busy = false; _iconPage.IsHitTestVisible = true; dialog.IsPrimaryButtonEnabled = true; }
        }
    }
}
