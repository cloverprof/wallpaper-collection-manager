using System.IO;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using WallArchivist.Services;
using Windows.UI;

namespace WallArchivist.Views;

public sealed partial class MainPage
{
    private void ShowThemePresetsQuickFlyout(Button anchor)
    {
        var themes = ThemeService.Active;
        themes.ClearPendingFollowArtwork(applyIfChanged: true);
        var presetStore = themes.PresetStore;
        var current = themes.Current;
        var activePresetId = current.ActivePresetId;
        bool isLight = themes.Mode == ElementTheme.Light;

        var flyout = UiFlyouts.Decorate(new Flyout { Placement = FlyoutPlacementMode.BottomEdgeAlignedRight });
        var root = new StackPanel { Spacing = 4, MinWidth = 248, MaxWidth = 300 };
        var list = new StackPanel { Spacing = 2 };
        var scroller = new ScrollViewer
        {
            Content = list,
            MaxHeight = Math.Clamp(ActualHeight - 160, 180, 420),
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        };

        Button BuildRow(string name, string subtitle, string accentHex, bool selected, Action onClick)
        {
            var grid = new Grid { ColumnSpacing = 9, VerticalAlignment = VerticalAlignment.Center };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var dot = new Border
            {
                Width = 8,
                Height = 8,
                CornerRadius = new CornerRadius(4),
                Background = new SolidColorBrush(ThemeService.Parse(accentHex)),
                VerticalAlignment = VerticalAlignment.Center
            };

            var labels = new StackPanel { Spacing = 0 };
            labels.Children.Add(new TextBlock
            {
                Text = name,
                FontSize = 13,
                FontWeight = selected ? FontWeights.SemiBold : FontWeights.Normal,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxLines = 1
            });
            labels.Children.Add(new TextBlock
            {
                Text = subtitle,
                FontSize = 12,
                Foreground = ThemeService.Brush("TextSecondaryBrush"),
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxLines = 1
            });
            Grid.SetColumn(labels, 1);

            grid.Children.Add(dot);
            grid.Children.Add(labels);
            if (selected)
            {
                var check = new FontIcon
                {
                    Glyph = "\uE73E",
                    FontSize = 12,
                    Foreground = ThemeService.Brush("PrimaryBrush"),
                    VerticalAlignment = VerticalAlignment.Center
                };
                Grid.SetColumn(check, 2);
                grid.Children.Add(check);
            }

            var btn = new Button
            {
                Content = grid,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Background = selected ? ThemeService.Brush("SelectionBrush") : new SolidColorBrush(Microsoft.UI.Colors.Transparent),
                BorderThickness = new Thickness(0),
                Padding = new Thickness(10, 7, 10, 7),
                CornerRadius = new CornerRadius(6)
            };
            AutomationProperties.SetName(btn, name);
            btn.Click += (_, _) =>
            {
                UiSoundService.Shared.Play(UiSoundCue.Tap);
                flyout.Hide();
                onClick();
            };
            return btn;
        }

        string modeLabel = ThemePresetSettings.FormatModeLabel(current.Mode);
        string finishLabel = ThemePresetSettings.FormatFinishLabel(current.Finish);
        string builtInSubtitle = $"{modeLabel} · {finishLabel} · {UiText.Get("内置")}";
        foreach (var scene in SceneTheme.All)
        {
            bool selected = activePresetId is null && !current.Personal && current.Scene == scene.Id;
            string accentHex = isLight ? scene.DayAccent : scene.NightAccent;
            var capturedScene = scene;
            list.Children.Add(BuildRow(scene.Name, builtInSubtitle, accentHex, selected, () =>
            {
                var original = themes.Current;
                themes.ApplyAndPersistBuiltIn(capturedScene);
                ResumeWallpaperFollow(saved: true, original, themeEdited: true);
            }));
        }

        var userPresets = presetStore.List();
        if (userPresets.Count > 0)
        {
            list.Children.Add(new Border
            {
                Height = 1,
                Margin = new Thickness(6, 4, 6, 4),
                Background = ThemeService.Brush("BorderBrush")
            });
            list.Children.Add(new TextBlock
            {
                Text = UiText.Get("我的预设"),
                FontSize = 12,
                Foreground = ThemeService.Brush("TextSecondaryBrush"),
                Margin = new Thickness(10, 0, 10, 2)
            });

            foreach (var preset in userPresets)
            {
                bool selected = activePresetId == preset.Id;
                string sub = preset.Settings.BuildSubtitle();
                string accentHex = preset.Settings.EffectiveAccentHex(isLight);
                var capturedPreset = preset;
                list.Children.Add(BuildRow(preset.Name, sub, accentHex, selected, () =>
                {
                    var original = themes.Current;
                    themes.ApplyAndPersistPreset(capturedPreset);
                    ResumeWallpaperFollow(saved: true, original, themeEdited: true);
                }));
            }
        }

        root.Children.Add(scroller);
        root.Children.Add(new Border
        {
            Height = 1,
            Margin = new Thickness(2, 2, 2, 2),
            Background = ThemeService.Brush("BorderBrush")
        });

        var editBtn = new Button
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Left,
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            BorderThickness = new Thickness(0),
            Padding = new Thickness(10, 7, 10, 7),
            CornerRadius = new CornerRadius(6),
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 8,
                Children =
                {
                    new FontIcon { Glyph = "\uE70F", FontSize = 13 },
                    new TextBlock { Text = UiText.Get("编辑主题…"), FontSize = 13 }
                }
            }
        };
        editBtn.Click += async (_, _) =>
        {
            flyout.Hide();
            try { await EditAppearanceAsync(); }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                System.Diagnostics.Debug.WriteLine($"EditAppearanceAsync from quick flyout failed: {ex.Message}");
            }
        };
        root.Children.Add(editBtn);

        flyout.Content = root;
        flyout.ShowAt(anchor);
    }

    private sealed partial class AppearanceEditor
    {
        private const double PresetCardWidth = 120;
        private const double PresetCardHeight = 68;

        private readonly StackPanel _presetHost = new() { Spacing = 5 };
        private readonly StackPanel _presetStrip = new() { Orientation = Orientation.Horizontal, Spacing = 8, Padding = new Thickness(0, 0, 2, 4) };
        private readonly ScrollViewer _presetScroll = new()
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        private readonly StackPanel _presetDirtyBar = new()
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            Visibility = Visibility.Collapsed,
            VerticalAlignment = VerticalAlignment.Center
        };
        private readonly TextBlock _presetError = new()
        {
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Visibility = Visibility.Collapsed
        };
        private readonly List<SceneBackdrop> _presetScenePreviews = [];
        private readonly List<Image> _presetBitmapImages = [];
        private readonly Dictionary<string, BitmapImage> _presetAtlasCache = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, BitmapImage> _presetArtCache = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<(string Key, Border Frame, TextBlock Title, TextBlock Subtitle, Border Dot)> _presetCardVisuals = [];
        private HyperlinkButton? _dirtySaveAsLink;
        private string _renderedPresetSignature = "";

        internal Action<Guid>? OnPresetDeleted { get; set; }

        private void BuildPresetStrip()
        {
            _presetScroll.Content = _presetStrip;
            _presetHost.Children.Add(new TextBlock
            {
                Text = UiText.Get("主题预设"),
                FontSize = 12,
                Foreground = ThemeService.Brush("TextSecondaryBrush")
            });
            _presetHost.Children.Add(_presetScroll);

            var modifiedLabel = new TextBlock
            {
                Text = UiText.Get("已修改 ·"),
                FontSize = 12,
                Foreground = ThemeService.Brush("TextSecondaryBrush"),
                VerticalAlignment = VerticalAlignment.Center
            };
            var updateLink = new HyperlinkButton
            {
                Content = UiText.Get("更新预设"),
                FontSize = 12,
                Padding = new Thickness(2, 0, 2, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            updateLink.Click += async (_, _) =>
            {
                if (Current.ActivePresetId is not { } activeId) return;
                await OverwritePresetAsync(activeId);
            };
            var saveAsLink = new HyperlinkButton
            {
                Content = UiText.Get("另存为"),
                FontSize = 12,
                Padding = new Thickness(2, 0, 2, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            _dirtySaveAsLink = saveAsLink;
            saveAsLink.Click += (_, _) =>
                ShowPresetNameFlyout(saveAsLink, UiText.Get("保存主题预设"), SuggestPresetName(),
                    name => CreatePresetFromCurrentAsync(name));

            _presetDirtyBar.Children.Add(modifiedLabel);
            _presetDirtyBar.Children.Add(updateLink);
            _presetDirtyBar.Children.Add(saveAsLink);
            _presetHost.Children.Add(_presetDirtyBar);

            _presetError.Foreground = ThemeService.Brush("ErrorBrush");
            _presetHost.Children.Add(_presetError);

            column.Children.Add(_presetHost);
            RebuildPresetCards(force: true);
        }

        private void ReleasePresetPreviews()
        {
            foreach (var preview in _presetScenePreviews) preview.ClearResources();
            _presetScenePreviews.Clear();
            foreach (var image in _presetBitmapImages) image.Source = null;
            _presetBitmapImages.Clear();
            _presetAtlasCache.Clear();
            _presetArtCache.Clear();
            _presetCardVisuals.Clear();
            _presetStrip.Children.Clear();
            _renderedPresetSignature = "";
        }

        private string ComputePresetSignature(IReadOnlyList<ThemePreset> presets)
        {
            var sb = new System.Text.StringBuilder(256);
            sb.Append((int)Current.Mode).Append('|').Append((int)Current.Finish).Append(';');
            foreach (var p in presets)
            {
                sb.Append(p.Id).Append(':').Append(p.Name).Append(':')
                  .Append(p.UpdatedUtc.Ticks).Append(':').Append(p.Settings.ArtworkId ?? "").Append(';');
            }
            return sb.ToString();
        }

        private void RebuildPresetCards(bool force)
        {
            var presets = themes.PresetStore.List();
            string signature = ComputePresetSignature(presets);
            if (!force && signature == _renderedPresetSignature) return;

            foreach (var preview in _presetScenePreviews) preview.ClearResources();
            _presetScenePreviews.Clear();
            foreach (var image in _presetBitmapImages) image.Source = null;
            _presetBitmapImages.Clear();
            _presetCardVisuals.Clear();
            _presetStrip.Children.Clear();
            _renderedPresetSignature = signature;

            bool isLight = themes.Mode == ElementTheme.Light;
            string builtInSubtitle = $"{ThemePresetSettings.FormatModeLabel(Current.Mode)} · {ThemePresetSettings.FormatFinishLabel(Current.Finish)}";

            foreach (var scene in SceneTheme.All)
            {
                var capturedScene = scene;
                var preview = BuildBuiltInCardPreview(capturedScene);
                string accentHex = isLight ? capturedScene.DayAccent : capturedScene.NightAccent;
                var menu = BuildBuiltInCardMenu(capturedScene);
                _presetStrip.Children.Add(BuildPresetCard(
                    key: "scene:" + capturedScene.Id,
                    name: capturedScene.Name,
                    subtitle: builtInSubtitle,
                    accentHex: accentHex,
                    preview: preview,
                    locked: true,
                    menu: menu,
                    onClick: () =>
                    {
                        UiSoundService.Shared.Play(UiSoundCue.Tap);
                        _presetError.Visibility = Visibility.Collapsed;
                        Preview(ThemeService.BuildBuiltInSceneSettings(Current, capturedScene));
                    }));
            }

            foreach (var preset in presets)
            {
                var capturedPreset = preset;
                var preview = BuildUserCardPreview(capturedPreset);
                string accentHex = capturedPreset.Settings.EffectiveAccentHex(isLight);
                string subtitle = capturedPreset.Settings.BuildSubtitle();
                var cardHolder = new Grid();
                var menu = BuildUserCardMenu(capturedPreset, cardHolder);
                var card = BuildPresetCard(
                    key: "preset:" + capturedPreset.Id,
                    name: capturedPreset.Name,
                    subtitle: subtitle,
                    accentHex: accentHex,
                    preview: preview,
                    locked: false,
                    menu: menu,
                    onClick: () => ApplyPresetPreview(capturedPreset));
                cardHolder.Children.Add(card);
                _presetStrip.Children.Add(cardHolder);
            }

            _presetStrip.Children.Add(BuildAddPresetCard());
            UpdatePresetSelectionVisuals(presets);
        }

        private FrameworkElement BuildBuiltInCardPreview(SceneTheme scene)
        {
            var host = new Grid
            {
                Width = PresetCardWidth,
                Height = PresetCardHeight,
                CornerRadius = new CornerRadius(6),
                Background = new SolidColorBrush(ThemeService.Parse(scene.Night))
            };
            if (scene.Atlas is { } atlas)
            {
                if (!_presetAtlasCache.TryGetValue(atlas, out var sheet))
                    _presetAtlasCache[atlas] = sheet = SceneBackdrop.Load(atlas, 320);
                var preview = new SceneBackdrop(true);
                preview.Show(scene, thumbnail: sheet);
                _presetScenePreviews.Add(preview);
                host.Children.Add(preview);
            }
            else
            {
                host.Children.Add(new Border
                {
                    Background = new SolidColorBrush(Microsoft.UI.Colors.White),
                    HorizontalAlignment = HorizontalAlignment.Right,
                    Width = PresetCardWidth / 2
                });
            }
            return host;
        }

        private FrameworkElement BuildUserCardPreview(ThemePreset preset)
        {
            var s = preset.Settings;
            if (!s.Personal || s.ArtworkId is not { } artId)
                return BuildBuiltInCardPreview(SceneTheme.Find(s.Scene));

            string? path = null;
            try { path = AppearanceSettings.ArtworkPath(LocalDataPaths.ProfileDirectory, artId); }
            catch (ArgumentException) { }
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                return BuildBuiltInCardPreview(SceneTheme.Find(SceneTheme.DefaultId));

            if (!_presetArtCache.TryGetValue(artId, out var bitmap))
            {
                bitmap = new BitmapImage
                {
                    AutoPlay = false,
                    DecodePixelWidth = 240,
                    DecodePixelType = DecodePixelType.Physical,
                    CreateOptions = BitmapCreateOptions.IgnoreImageCache,
                    UriSource = new Uri(path)
                };
                _presetArtCache[artId] = bitmap;
            }

            double aspect = double.IsFinite(s.ArtworkAspect) && s.ArtworkAspect > 0.01 ? s.ArtworkAspect : 16d / 9;
            double zoom = Math.Clamp(s.Zoom, 100, 250) / 100d;
            double imgW = Math.Max(PresetCardWidth, PresetCardHeight * aspect) * zoom;
            double imgH = imgW / aspect;
            var image = new Image
            {
                Source = bitmap,
                Width = imgW,
                Height = imgH,
                Stretch = Stretch.UniformToFill
            };
            Canvas.SetLeft(image, (PresetCardWidth - imgW) * s.FocusX / 100d);
            Canvas.SetTop(image, (PresetCardHeight - imgH) * s.FocusY / 100d);
            _presetBitmapImages.Add(image);

            var canvas = new Canvas
            {
                Width = PresetCardWidth,
                Height = PresetCardHeight,
                Clip = new RectangleGeometry { Rect = new Windows.Foundation.Rect(0, 0, PresetCardWidth, PresetCardHeight) }
            };
            canvas.Children.Add(image);
            return new Border
            {
                Width = PresetCardWidth,
                Height = PresetCardHeight,
                CornerRadius = new CornerRadius(6),
                Background = new SolidColorBrush(ThemeService.Parse(s.ArtworkTint ?? "141A24")),
                Child = canvas
            };
        }

        private StackPanel BuildPresetCard(
            string key,
            string name,
            string subtitle,
            string accentHex,
            FrameworkElement preview,
            bool locked,
            MenuFlyout menu,
            Action onClick)
        {
            var container = new StackPanel { Width = PresetCardWidth + 4, Spacing = 4 };
            var frame = new Border
            {
                Width = PresetCardWidth + 4,
                Height = PresetCardHeight + 4,
                Padding = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                BorderThickness = new Thickness(2),
                BorderBrush = ThemeService.Brush("BorderBrush")
            };

            var overlay = new Grid { Width = PresetCardWidth, Height = PresetCardHeight };
            var tapButton = new Button
            {
                Width = PresetCardWidth,
                Height = PresetCardHeight,
                Padding = new Thickness(0),
                BorderThickness = new Thickness(0),
                CornerRadius = new CornerRadius(6),
                Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
                Content = preview
            };
            AutomationProperties.SetName(tapButton, name);
            tapButton.Click += (_, _) => onClick();
            overlay.Children.Add(tapButton);

            if (locked)
            {
                overlay.Children.Add(new Border
                {
                    HorizontalAlignment = HorizontalAlignment.Left,
                    VerticalAlignment = VerticalAlignment.Top,
                    Margin = new Thickness(5, 5, 0, 0),
                    Padding = new Thickness(4, 2, 4, 2),
                    CornerRadius = new CornerRadius(4),
                    Background = new SolidColorBrush(Color.FromArgb(148, 8, 12, 20)),
                    IsHitTestVisible = false,
                    Child = new FontIcon
                    {
                        Glyph = "\uE72E",
                        FontSize = 9,
                        Foreground = new SolidColorBrush(Color.FromArgb(220, 255, 255, 255))
                    }
                });
            }

            var moreButton = new Button
            {
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 4, 4, 0),
                Width = 22,
                Height = 20,
                Padding = new Thickness(0),
                BorderThickness = new Thickness(0),
                CornerRadius = new CornerRadius(5),
                Background = new SolidColorBrush(Color.FromArgb(165, 8, 12, 20)),
                Foreground = new SolidColorBrush(Microsoft.UI.Colors.White),
                Content = new FontIcon { Glyph = "\uE712", FontSize = 11 },
                Flyout = menu
            };
            AutomationProperties.SetName(moreButton, name + " · " + UiText.Get("更多选项"));
            ToolTipService.SetToolTip(moreButton, UiText.Get("更多选项"));
            overlay.Children.Add(moreButton);

            frame.Child = overlay;
            container.Children.Add(frame);

            var title = new TextBlock
            {
                Text = name,
                FontSize = 12,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxLines = 1,
                Margin = new Thickness(2, 0, 2, 0)
            };
            container.Children.Add(title);

            var subRow = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 5,
                Margin = new Thickness(2, -1, 2, 0)
            };
            var dot = new Border
            {
                Width = 8,
                Height = 8,
                CornerRadius = new CornerRadius(4),
                VerticalAlignment = VerticalAlignment.Center,
                Background = new SolidColorBrush(ThemeService.Parse(accentHex))
            };
            var subText = new TextBlock
            {
                Text = subtitle,
                FontSize = 12,
                Foreground = ThemeService.Brush("TextSecondaryBrush"),
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxLines = 1,
                VerticalAlignment = VerticalAlignment.Center,
                MaxWidth = PresetCardWidth - 13
            };
            subRow.Children.Add(dot);
            subRow.Children.Add(subText);
            container.Children.Add(subRow);

            _presetCardVisuals.Add((key, frame, title, subText, dot));
            return container;
        }

        private StackPanel BuildAddPresetCard()
        {
            var container = new StackPanel { Width = PresetCardWidth + 4, Spacing = 4 };
            bool isLight = themes.Mode == ElementTheme.Light;
            var btn = new Button
            {
                Width = PresetCardWidth + 4,
                Height = PresetCardHeight + 4,
                Padding = new Thickness(0),
                CornerRadius = new CornerRadius(8),
                BorderThickness = new Thickness(1),
                BorderBrush = ThemeService.Brush("BorderBrush"),
                Background = new SolidColorBrush(isLight
                    ? Color.FromArgb(14, 0, 0, 0)
                    : Color.FromArgb(20, 255, 255, 255)),
                Content = new FontIcon { Glyph = "\uE710", FontSize = 18 }
            };
            AutomationProperties.SetName(btn, UiText.Get("保存当前设置"));
            btn.Click += (_, _) =>
                ShowPresetNameFlyout(btn, UiText.Get("保存主题预设"), SuggestPresetName(),
                    name => CreatePresetFromCurrentAsync(name));
            container.Children.Add(btn);

            container.Children.Add(new TextBlock
            {
                Text = UiText.Get("保存当前设置"),
                FontSize = 12,
                Foreground = ThemeService.Brush("TextSecondaryBrush"),
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxLines = 1,
                TextAlignment = TextAlignment.Center,
                Margin = new Thickness(2, 0, 2, 0)
            });
            return container;
        }

        private MenuFlyout BuildBuiltInCardMenu(SceneTheme scene)
        {
            var menu = UiFlyouts.CreateMenu();
            var saveAs = new MenuFlyoutItem { Text = UiText.Get("另存为…"), Icon = new FontIcon { Glyph = "\uE74E" } };
            saveAs.Click += (_, _) =>
            {
                var anchor = _dirtySaveAsLink is { Visibility: Visibility.Visible } ? (FrameworkElement)_dirtySaveAsLink : _presetScroll;
                ShowPresetNameFlyout(anchor, UiText.Get("保存主题预设"), scene.Name,
                    name =>
                    {
                        var basis = ThemeService.BuildBuiltInSceneSettings(Current, scene);
                        return CreatePresetAsync(name, basis, artwork: null, sourceWallpaperKey: null);
                    });
            };
            menu.Items.Add(saveAs);
            return menu;
        }

        private MenuFlyout BuildUserCardMenu(ThemePreset preset, FrameworkElement anchor)
        {
            var menu = UiFlyouts.CreateMenu();
            var rename = new MenuFlyoutItem { Text = UiText.Get("重命名…"), Icon = new FontIcon { Glyph = "\uE8AC" } };
            rename.Click += (_, _) =>
                ShowPresetNameFlyout(anchor, UiText.Get("重命名"), preset.Name, name =>
                {
                    try
                    {
                        _presetError.Visibility = Visibility.Collapsed;
                        themes.PresetStore.Rename(preset.Id, name);
                        RebuildPresetCards(force: true);
                    }
                    catch (Exception ex) when (ex is not OutOfMemoryException)
                    {
                        ShowPresetError(ex.Message);
                    }
                    return Task.CompletedTask;
                });

            var overwrite = new MenuFlyoutItem { Text = UiText.Get("用当前设置覆盖"), Icon = new FontIcon { Glyph = "\uE74E" } };
            overwrite.Click += async (_, _) => await OverwritePresetAsync(preset.Id);

            var duplicate = new MenuFlyoutItem { Text = UiText.Get("复制"), Icon = new FontIcon { Glyph = "\uE8C8" } };
            duplicate.Click += (_, _) =>
            {
                try
                {
                    var copy = themes.PresetStore.Duplicate(preset.Id);
                    if (copy is not null)
                    {
                        UiSoundService.Shared.Play(UiSoundCue.Confirm);
                        RebuildPresetCards(force: true);
                    }
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    ShowPresetError(ex.Message);
                }
            };

            var delete = new MenuFlyoutItem { Text = UiText.Get("删除"), Icon = new FontIcon { Glyph = "\uE74D" } };
            delete.Click += (_, _) => ShowDeletePresetFlyout(anchor, preset);

            menu.Items.Add(rename);
            menu.Items.Add(overwrite);
            menu.Items.Add(duplicate);
            menu.Items.Add(new MenuFlyoutSeparator());
            menu.Items.Add(delete);
            return menu;
        }

        private void ApplyPresetPreview(ThemePreset preset)
        {
            UiSoundService.Shared.Play(UiSoundCue.Tap);
            _presetError.Visibility = Visibility.Collapsed;
            themes.Draft = null;
            _chosen = null;
            ExistingOverride = null;
            ResetOverrideRequested = false;
            VideoFrameChanged = false;
            ColorsResetClicked = false;
            var next = ThemeService.BuildPresetSettings(Current, preset);
            OverrideBaseline = next;
            Preview(next);
        }

        private void SyncPresetStrip()
        {
            var presets = themes.PresetStore.List();
            RebuildPresetCards(force: false);
            UpdatePresetSelectionVisuals(presets);
        }

        private void UpdatePresetSelectionVisuals(IReadOnlyList<ThemePreset> presets)
        {
            var activeId = Current.ActivePresetId;
            string selectedKey = activeId is { } id && presets.Any(p => p.Id == id)
                ? "preset:" + id
                : (!Current.Personal ? "scene:" + Current.Scene : "");

            foreach (var (key, frame, title, _, _) in _presetCardVisuals)
            {
                bool selected = key == selectedKey;
                frame.BorderBrush = ThemeService.Brush(selected ? "PrimaryBrush" : "BorderBrush");
                title.FontWeight = selected ? FontWeights.SemiBold : FontWeights.Normal;
                AutomationProperties.SetItemStatus(frame, selected ? UiText.Get("已选择") : "");
            }

            bool dirty = activeId is { } pid
                && presets.FirstOrDefault(p => p.Id == pid) is { } activePreset
                && !activePreset.Settings.Matches(Current);
            _presetDirtyBar.Visibility = dirty ? Visibility.Visible : Visibility.Collapsed;
        }

        private string SuggestPresetName()
        {
            if (Current.ActivePresetId is { } id && themes.PresetStore.Get(id) is { } currentPreset)
                return UiText.Format($"{currentPreset.Name} 副本");
            if (!Current.Personal)
                return Current.Theme.Name;
            if (_chosen is not null && !string.IsNullOrWhiteSpace(_chosen.DisplayName))
                return _chosen.DisplayName;
            return UiText.Get("未命名预设");
        }

        private async Task CreatePresetFromCurrentAsync(string name)
        {
            var activePic = themes.Draft ?? themes.Followed;
            var sourcePic = Current.Personal && activePic is not null && Current.ArtworkId == activePic.Id ? activePic : null;
            await CreatePresetAsync(name, Current, sourcePic, ActiveWallpaperKey);
        }

        private async Task CreatePresetAsync(string name, AppearanceSettings basis, ThemeArtwork? artwork, string? sourceWallpaperKey)
        {
            try
            {
                _presetError.Visibility = Visibility.Collapsed;
                byte[]? pngBytes = artwork is not null ? await artwork.ResolvePngBytesAsync() : null;
                var created = themes.PresetStore.Create(name, basis, sourceWallpaperKey, pngBytes);
                UiSoundService.Shared.Play(UiSoundCue.Confirm);
                Preview(Current with { ActivePresetId = created.Id });
                RebuildPresetCards(force: true);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                ShowPresetError(ex.Message);
            }
        }

        private async Task OverwritePresetAsync(Guid id)
        {
            try
            {
                _presetError.Visibility = Visibility.Collapsed;
                var activePic = themes.Draft ?? themes.Followed;
                var sourcePic = Current.Personal && activePic is not null && Current.ArtworkId == activePic.Id ? activePic : null;
                byte[]? pngBytes = sourcePic is not null ? await sourcePic.ResolvePngBytesAsync() : null;
                var updated = themes.PresetStore.UpdateFromAppearance(id, Current, ActiveWallpaperKey, pngBytes);
                if (updated is not null)
                {
                    UiSoundService.Shared.Play(UiSoundCue.Confirm);
                    Preview(Current with { ActivePresetId = updated.Id });
                    RebuildPresetCards(force: true);
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                ShowPresetError(ex.Message);
            }
        }

        private void ShowPresetNameFlyout(FrameworkElement anchor, string title, string initialName, Func<string, Task> onConfirm)
        {
            var flyout = UiFlyouts.Decorate(new Flyout { Placement = FlyoutPlacementMode.Bottom });
            var box = new TextBox
            {
                Header = title,
                PlaceholderText = UiText.Get("预设名称"),
                Text = initialName,
                MaxLength = ThemePresetStore.MaxNameLength,
                Width = 228
            };
            var ok = new Button
            {
                Content = UiText.Get("保存"),
                Style = (Style)Application.Current.Resources["GlassPrimaryButtonStyle"],
                HorizontalAlignment = HorizontalAlignment.Right
            };
            var cancel = new Button
            {
                Content = UiText.Get("取消"),
                Style = (Style)Application.Current.Resources["GlassCompactButtonStyle"]
            };
            bool submitted = false;
            async Task SubmitAsync()
            {
                if (submitted) return;
                string name = box.Text.Trim();
                if (name.Length == 0) return;
                submitted = true;
                flyout.Hide();
                await onConfirm(name);
            }
            ok.Click += async (_, _) => await SubmitAsync();
            cancel.Click += (_, _) => flyout.Hide();
            box.KeyDown += async (_, args) =>
            {
                if (args.Key == Windows.System.VirtualKey.Enter)
                {
                    args.Handled = true;
                    await SubmitAsync();
                }
            };
            var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
            actions.Children.Add(cancel);
            actions.Children.Add(ok);
            flyout.Content = new StackPanel { Spacing = 10, Children = { box, actions } };
            flyout.Opened += (_, _) =>
            {
                box.Focus(FocusState.Programmatic);
                box.SelectAll();
            };
            flyout.ShowAt(anchor);
        }

        private void ShowDeletePresetFlyout(FrameworkElement anchor, ThemePreset preset)
        {
            var flyout = UiFlyouts.Decorate(new Flyout { Placement = FlyoutPlacementMode.Bottom });
            var msg = new TextBlock
            {
                Text = UiText.Format($"确认删除预设「{preset.Name}」？"),
                TextWrapping = TextWrapping.Wrap,
                MaxWidth = 240
            };
            var confirm = new Button { Content = UiText.Get("删除") };
            var cancel = new Button { Content = UiText.Get("取消") };
            confirm.Click += (_, _) =>
            {
                flyout.Hide();
                bool deleted = themes.PresetStore.Delete(preset.Id, themes.Persisted.ArtworkId);
                if (!deleted) return;
                if (themes.Persisted.ActivePresetId == preset.Id)
                {
                    var cleared = themes.Persisted with { ActivePresetId = null };
                    try { cleared.Save(LocalDataPaths.ProfileDirectory); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        System.Diagnostics.Debug.WriteLine($"Clearing deleted ActivePresetId skipped: {ex.Message}");
                    }
                    themes.RecordPersisted(cleared);
                }
                OnPresetDeleted?.Invoke(preset.Id);
                if (Current.ActivePresetId == preset.Id)
                    Preview(Current with { ActivePresetId = null });
                UiSoundService.Shared.Play(UiSoundCue.SoftBack);
                RebuildPresetCards(force: true);
            };
            cancel.Click += (_, _) => flyout.Hide();
            var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
            actions.Children.Add(cancel);
            actions.Children.Add(confirm);
            flyout.Content = new StackPanel { Spacing = 10, Children = { msg, actions } };
            flyout.ShowAt(anchor);
        }

        private void ShowPresetError(string message)
        {
            _presetError.Text = UiText.Format($"保存预设失败：{message}");
            _presetError.Visibility = Visibility.Visible;
        }
    }
}
