using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json.Nodes;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using WallArchivist.Controls;
using WallArchivist.Services;
using Windows.UI;

namespace WallArchivist.Views;

internal sealed partial class WallpaperConfigPanel
{
    // Theme-aware instance-owned brushes for Studio V2 surfaces
    private readonly SolidColorBrush _studioCardBgBrush = new();
    private readonly SolidColorBrush _studioCardBorderBrush = new();
    private readonly SolidColorBrush _studioChipBgBrush = new();
    private readonly SolidColorBrush _studioTagBgBrush = new();
    private readonly SolidColorBrush _studioMutedFgBrush = new();
    private readonly SolidColorBrush _studioAccentTintBrush = new();
    private readonly SolidColorBrush _studioAccentBorderBrush = new();
    private readonly SolidColorBrush _studioSegmentTrackBgBrush = new();
    private readonly SolidColorBrush _studioSegmentBorderBrush = new();
    private readonly SolidColorBrush _studioSegmentActiveBgBrush = new();
    private readonly SolidColorBrush _studioPresetBgBrush = new();
    private readonly SolidColorBrush _studioGhostHoverBrush = new();
    private readonly SolidColorBrush _studioGhostPressedBrush = new();
    private readonly SolidColorBrush _studioHairlineBrush = new();

    private void ApplyStudioV2ThemeBrushes()
    {
        PaintSurface(applyPanelBackground: _isFloatingMode);
        var theme = ThemeService.Active;
        bool light = theme.Mode == ElementTheme.Light;
        var accent = ResolveAccentColor(theme);

        AlertInfoBrush.Color = Color.FromArgb(light ? (byte)34 : (byte)42, accent.R, accent.G, accent.B);
        _thumbImage.Stretch = Stretch.Uniform;

        if (theme.IsHighContrast)
        {
            var hcBg = ThemeService.Brush("BackgroundBrush").Color;
            var hcFg = ThemeService.Brush("TextPrimaryBrush").Color;
            var hcAccent = ThemeService.Brush("PrimaryBrush").Color;
            FooterBorderBrush.Color = hcFg;
            DividerBrush.Color = hcFg;
            SwatchBorderBrush.Color = hcFg;

            _studioCardBgBrush.Color = hcBg;
            _studioCardBorderBrush.Color = hcFg;
            _studioChipBgBrush.Color = hcBg;
            _studioTagBgBrush.Color = hcBg;
            _studioMutedFgBrush.Color = hcFg;
            _studioAccentTintBrush.Color = Color.FromArgb(72, hcAccent.R, hcAccent.G, hcAccent.B);
            _studioAccentBorderBrush.Color = hcAccent;

            _studioSegmentTrackBgBrush.Color = hcBg;
            _studioSegmentBorderBrush.Color = hcFg;
            _studioSegmentActiveBgBrush.Color = Color.FromArgb(72, hcAccent.R, hcAccent.G, hcAccent.B);
            _studioPresetBgBrush.Color = hcBg;
            _studioGhostHoverBrush.Color = Color.FromArgb(48, hcAccent.R, hcAccent.G, hcAccent.B);
            _studioGhostPressedBrush.Color = Color.FromArgb(80, hcAccent.R, hcAccent.G, hcAccent.B);
            _studioHairlineBrush.Color = hcFg;
        }
        else
        {
            FooterBorderBrush.Color = light ? Color.FromArgb(36, 15, 23, 42) : Color.FromArgb(34, 255, 255, 255);
            DividerBrush.Color = light ? Color.FromArgb(36, 15, 23, 42) : Color.FromArgb(36, 255, 255, 255);
            SwatchBorderBrush.Color = light ? Color.FromArgb(90, 15, 23, 42) : Color.FromArgb(120, 255, 255, 255);

            _studioCardBgBrush.Color = _glassBrushes.Card.Color;
            _studioCardBorderBrush.Color = _glassBrushes.Border.Color;
            _studioChipBgBrush.Color = _glassBrushes.Card.Color;
            _studioTagBgBrush.Color = _glassBrushes.Card.Color;
            _studioMutedFgBrush.Color = _glassBrushes.TextSecondary.Color;
            _studioAccentTintBrush.Color = _glassBrushes.CardOn.Color;
            _studioAccentBorderBrush.Color = _glassBrushes.BorderHover.Color;

            _studioSegmentTrackBgBrush.Color = _glassBrushes.Card.Color;
            _studioSegmentBorderBrush.Color = _glassBrushes.Border.Color;
            _studioSegmentActiveBgBrush.Color = _glassBrushes.CardOn.Color;
            _studioPresetBgBrush.Color = _glassBrushes.Card.Color;
            _studioGhostHoverBrush.Color = _glassBrushes.CardHover.Color;
            _studioGhostPressedBrush.Color = _glassBrushes.CardPressed.Color;
            _studioHairlineBrush.Color = WindowMaterialHelper.ToWinUiColor(_panelPalette.BorderHairline);
        }

        SyncWorkspaceTabTheme();
        _framingCanvas?.ApplyThemeBrushes();
        _tourChrome?.UpdateTheme(ThemeService.Brush("TextPrimaryBrush").Color, ThemeService.Brush("PrimaryBrush"));
    }

    private void ResetStudioV2References()
    {
        _fxTourTarget = _recipeShelf = null;
        ResetFramingStudioReferences();
        ResetColorLutReferences();
        ResetRecipeReferences();
        ResetGpuFxReferences();
    }

    private void PrepareStudioV2StateForLoadedWallpaper(WallpaperInfo wallpaper, WallpaperConfigDocument doc, int effectiveMonitor)
    {
        _activeMonitorGeom = WallpaperFramingMath.GetMonitorGeometry(effectiveMonitor);
        _activeAspectInfo = WallpaperAspectClassifier.Shared.Classify(wallpaper);
        _activeWallpaperAspect = _activeAspectInfo.AspectRatio > 0.05
            ? _activeAspectInfo.AspectRatio
            : _activeMonitorGeom.AspectRatio;

        string? previewPath = wallpaper.PreviewPath ?? doc.PreviewPath;
        if (!string.Equals(_cachedFaceImagePath, previewPath, StringComparison.OrdinalIgnoreCase))
        {
            _cachedFace = null;
            _cachedFaceImagePath = previewPath;
        }

        _baseBrightness = ReadIntValue(_values, "wec_brs", 50);
        _baseContrast = ReadIntValue(_values, "wec_con", 50);
        _shadowMood = 0.0;
        _activeLutId = ReadStringValue(_values, "wcc_v", "");
        _fxProfile = _fxCoordinator?.GetSavedProfile(doc.WallpaperFileKey) ?? WallpaperFxProfile.CreateDefault();
    }

    private void NotifyStudioV2PropertyEdited(string key, JsonNode? newValue)
    {
        if (key.StartsWith("alignment", StringComparison.OrdinalIgnoreCase))
        {
            SyncFramingStudioFromValues();
            return;
        }

        if (string.Equals(key, "wcc_v", StringComparison.OrdinalIgnoreCase))
        {
            _activeLutId = ReadStringValue(_values, "wcc_v", "");
            UpdateActiveLutCard();
            PopulateLutList();
            return;
        }

        if (!_suppressShadowMoodSync && string.Equals(key, "wec_brs", StringComparison.OrdinalIgnoreCase))
        {
            _baseBrightness = ReadIntValue(_values, "wec_brs", 50);
            ResetShadowMoodSliderQuietly();
        }
        else if (!_suppressShadowMoodSync && string.Equals(key, "wec_con", StringComparison.OrdinalIgnoreCase))
        {
            _baseContrast = ReadIntValue(_values, "wec_con", 50);
            ResetShadowMoodSliderQuietly();
        }
    }

    private void SyncStudioV2AfterFullRefresh()
    {
        _baseBrightness = ReadIntValue(_values, "wec_brs", 50);
        _baseContrast = ReadIntValue(_values, "wec_con", 50);
        _activeLutId = ReadStringValue(_values, "wcc_v", "");
        ResetShadowMoodSliderQuietly();
        SyncFramingStudioFromValues();
        UpdateActiveLutCard();
        PopulateLutList();
        RefreshRecipeChips();
        SyncFxStudioControlsFromProfile();
    }

    // =========================================================================
    // SHARED STUDIO V2 CONTROL BUILDERS
    // =========================================================================

    private static Button CreateStudioCompactButton(string content)
    {
        var btn = new Button
        {
            Content = content,
            Height = 32,
            Padding = new Thickness(12, 0, 12, 0),
            VerticalContentAlignment = VerticalAlignment.Center,
            FontSize = 12
        };
        if (TryGetAppStyle("GlassCompactButtonStyle") is { } compactStyle)
            btn.Style = compactStyle;
        return btn;
    }

    private FrameworkElement BuildFxPresetGrid()
    {
        var presetSection = new StackPanel { Spacing = 5 };
        ToolTipService.SetToolTip(presetSection, UiText.Get("精选氛围预设（一键同步配色与特效）"));
        var presetGrid = new Grid { ColumnSpacing = 5, RowSpacing = 5 };
        presetGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        presetGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        _fxPresetButtons.Clear();
        _fxPresetDots.Clear();
        int presetCount = WallpaperFxPresets.All.Count;
        int rowCount = (presetCount + 1) / 2;
        for (int r = 0; r < rowCount; r++)
            presetGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        for (int i = 0; i < presetCount; i++)
        {
            var preset = WallpaperFxPresets.All[i];
            var card = new Grid { ColumnSpacing = 8 };
            card.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            card.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            card.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            card.Children.Add(new Border
            {
                Width = 4, Height = 24, CornerRadius = new CornerRadius(2),
                Background = MoodSwatch(preset.AccentHex),
                VerticalAlignment = VerticalAlignment.Center
            });
            var label = new TextBlock
            {
                Text = preset.GetDisplayName(), FontSize = 13,
                FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap,
                VerticalAlignment = VerticalAlignment.Center
            };
            SetColumn(label, 1);
            card.Children.Add(label);

            var activeDot = new Border
            {
                Width = 6,
                Height = 6,
                CornerRadius = new CornerRadius(3),
                Background = ThemeService.Brush("PrimaryBrush"),
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 2, 0, 0),
                Visibility = Visibility.Collapsed
            };
            SetColumn(activeDot, 2);
            card.Children.Add(activeDot);

            var btn = new Button
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                MinHeight = 36,
                Padding = new Thickness(8, 6, 8, 6),
                CornerRadius = new CornerRadius(8),
                BorderThickness = new Thickness(1),
                Background = _studioPresetBgBrush,
                BorderBrush = _studioCardBorderBrush,
                Content = card
            };
            ToolTipService.SetToolTip(btn, preset.GetDescription());
            var captured = preset;
            btn.Click += async (_, _) => await SafeRunAsync(() => ApplyBuiltInFxPresetAsync(captured));

            SetRow(btn, i / 2);
            SetColumn(btn, i % 2);
            if (presetCount % 2 == 1 && i == presetCount - 1)
                SetColumnSpan(btn, 2);
            presetGrid.Children.Add(btn);
            _fxPresetButtons[preset.Id] = btn;
            _fxPresetDots[preset.Id] = activeDot;
        }
        presetSection.Children.Add(presetGrid);
        return presetSection;
    }

    private (Expander Expander, TextBlock HeaderText) CreateFxGroupExpander(string title, FrameworkElement content, bool isExpanded)
    {
        var headerText = new TextBlock
        {
            Text = title,
            FontSize = 14, TextWrapping = TextWrapping.Wrap,
            FontWeight = FontWeights.SemiBold
        };
        Typography.SetNumeralAlignment(headerText, FontNumeralAlignment.Tabular);
        var exp = new Expander
        {
            Header = headerText,
            IsExpanded = isExpanded,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(2, 8, 2, 4),
            CornerRadius = new CornerRadius(6),
            Background = TransparentBrush,
            BorderBrush = TransparentBrush,
            BorderThickness = new Thickness(0),
            Content = content
        };
        exp.Resources["ExpanderHeaderBackground"] = TransparentBrush;
        exp.Resources["ExpanderHeaderBackgroundPointerOver"] = _studioGhostHoverBrush;
        exp.Resources["ExpanderHeaderBackgroundPressed"] = _studioGhostPressedBrush;
        exp.Resources["ExpanderHeaderBorderBrush"] = _studioHairlineBrush;
        exp.Resources["ExpanderHeaderBorderBrushPointerOver"] = _studioHairlineBrush;
        exp.Resources["ExpanderHeaderBorderBrushPressed"] = _studioHairlineBrush;
        exp.Resources["ExpanderHeaderBorderThickness"] = new Thickness(0, 0, 0, 1);
        exp.Resources["ExpanderContentBackground"] = TransparentBrush;
        exp.Resources["ExpanderContentBorderBrush"] = TransparentBrush;
        exp.Resources["ExpanderContentBorderThickness"] = new Thickness(0);
        exp.Resources["ExpanderMinHeight"] = 34.0;
        exp.Resources["ExpanderHeaderPadding"] = new Thickness(4, 4, 4, 4);
        return (exp, headerText);
    }

    private StackPanel CreateFxSubGroupContainer() => new()
    {
        Spacing = 6,
        Margin = new Thickness(8, 0, 0, 2),
        Padding = new Thickness(8, 6, 0, 2),
        BorderThickness = new Thickness(2, 0, 0, 0),
        BorderBrush = _studioAccentBorderBrush,
        Visibility = Visibility.Collapsed
    };

    private FrameworkElement CreateFxSliderControl(
        string label,
        string hint,
        double min,
        double max,
        double step,
        double defaultValue,
        Func<WallpaperFxProfile, double> getter,
        Action<WallpaperFxProfile, double> setter,
        Func<double, string> formatter, StudioRamp ramp = StudioRamp.Fill)
    {
        var slider = MakeScrubber(label, min, max, step, defaultValue, formatter, ramp, hint, fx: true);
        slider.Edited += (x, reset) =>
        {
            if (_suppressFxEvents) return;
            double value = Math.Round(x, 2);
            setter(_fxProfile, value);
            OnFxProfileEdited(immediate: reset, autoEnable: !reset);
        };
        _fxRefreshers.Add(profile => slider.Value = getter(profile));
        return slider;
    }

    private NumericScrubPill CreateFxNumericPill(
        string label,
        string hint,
        double min,
        double max,
        double step,
        double defaultValue,
        Func<WallpaperFxProfile, double> getter,
        Action<WallpaperFxProfile, double> setter,
        Func<double, string> formatter,
        Func<double, bool, double>? postSnapTransform = null)
    {
        var pill = new NumericScrubPill(label, min, max, step, defaultValue, formatter, _glassBrushes, hint, postSnapTransform);
        WireScrubSource(pill, fx: true);
        pill.Edited += (x, isCommit) =>
        {
            if (_suppressFxEvents) return;
            double value = Math.Round(x, 2);
            setter(_fxProfile, value);
            OnFxProfileEdited(immediate: isCommit, autoEnable: !isCommit);
        };
        _fxRefreshers.Add(profile => pill.Value = getter(profile));
        return pill;
    }

    private static Grid CreateFxPillRow(params NumericScrubPill[] pills)
    {
        var row = new Grid { ColumnSpacing = 8 };
        for (int i = 0; i < pills.Length; i++)
        {
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            SetColumn(pills[i], i);
            row.Children.Add(pills[i]);
        }
        return row;
    }

    private FrameworkElement CreateFxBoolControl(
        string label,
        string hint,
        Func<WallpaperFxProfile, bool> getter,
        Action<WallpaperFxProfile, bool> setter)
    {
        var tile = new ToggleTileCard(label, defaultValue: false, initialValue: getter(_fxProfile), _glassBrushes);
        ToolTipService.SetToolTip(tile, hint);
        tile.Toggled += isOn =>
        {
            if (_suppressFxEvents) return;
            setter(_fxProfile, isOn);
            OnFxProfileEdited(immediate: true, autoEnable: true);
        };
        _fxRefreshers.Add(p => tile.IsOn = getter(p));
        return tile;
    }

    private FrameworkElement CreateFxScanlineOrientationControl(string label, string hint)
    {
        var root = new StackPanel { Spacing = 4 };
        ToolTipService.SetToolTip(root, hint);

        root.Children.Add(new TextBlock
        {
            Text = label,
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Foreground = _glassBrushes.TextSecondary
        });

        ScanlineOrientation[] modes = [ScanlineOrientation.Horizontal, ScanlineOrientation.Vertical, ScanlineOrientation.Grid];
        SegmentedOption[] options =
        [
            new(UiText.Get("横向")),
            new(UiText.Get("竖向")),
            new(UiText.Get("网格"))
        ];

        int initial = Array.IndexOf(modes, _fxProfile.ScanlineOrientation);
        var strip = new SegmentedIconStrip(options, initial >= 0 ? initial : 0, _glassBrushes, label);
        strip.SelectionChanged += idx =>
        {
            if (_suppressFxEvents || idx < 0 || idx >= modes.Length) return;
            _fxProfile.ScanlineOrientation = modes[idx];
            OnFxProfileEdited(immediate: true, autoEnable: true);
        };
        root.Children.Add(strip);
        _fxRefreshers.Add(p =>
        {
            int idx = Array.IndexOf(modes, p.ScanlineOrientation);
            strip.SelectedIndex = idx >= 0 ? idx : 0;
        });
        return root;
    }

    private FrameworkElement CreateFxFogPlacementControl(string label, string hint)
    {
        var root = new StackPanel { Spacing = 4 };
        ToolTipService.SetToolTip(root, hint);

        root.Children.Add(new TextBlock
        {
            Text = label,
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Foreground = _glassBrushes.TextSecondary
        });

        FogPlacement[] modes = [FogPlacement.Bottom, FogPlacement.Top, FogPlacement.Edges, FogPlacement.Full];
        SegmentedOption[] options =
        [
            new(UiText.Get("底部"), ToolTip: UiText.Get("底部（衬托任务栏）")),
            new(UiText.Get("顶部"), ToolTip: UiText.Get("顶部（空气感天光）")),
            new(UiText.Get("四周"), ToolTip: UiText.Get("四周边缘柔焦")),
            new(UiText.Get("全屏"), ToolTip: UiText.Get("全屏均匀漫射"))
        ];

        int initial = Array.IndexOf(modes, _fxProfile.StaticFogPlacement);
        var strip = new SegmentedIconStrip(options, initial >= 0 ? initial : 0, _glassBrushes, label);
        strip.SelectionChanged += idx =>
        {
            if (_suppressFxEvents || idx < 0 || idx >= modes.Length) return;
            _fxProfile.StaticFogPlacement = modes[idx];
            OnFxProfileEdited(immediate: true, autoEnable: true);
        };
        root.Children.Add(strip);
        _fxRefreshers.Add(p =>
        {
            int idx = Array.IndexOf(modes, p.StaticFogPlacement);
            strip.SelectedIndex = idx >= 0 ? idx : 0;
        });
        return root;
    }

    private FrameworkElement CreateFxColorControl(
        string label,
        string hint,
        string defaultHex,
        Func<WallpaperFxProfile, string> getter,
        Action<WallpaperFxProfile, string> setter,
        IReadOnlyList<string> quickSwatches)
    {
        var root = new StackPanel { Spacing = 3 };
        ToolTipService.SetToolTip(root, hint);

        var row = new Grid { ColumnSpacing = 8 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        row.Children.Add(new TextBlock
        {
            Text = label, TextWrapping = TextWrapping.Wrap,
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        });

        Color currentColor = ParseHexColor(getter(_fxProfile));
        var swatchBrush = new SolidColorBrush(currentColor);
        var swatchRect = new Border
        {
            Width = 22,
            Height = 16,
            CornerRadius = new CornerRadius(4),
            BorderThickness = new Thickness(1),
            BorderBrush = SwatchBorderBrush,
            Background = swatchBrush
        };
        var hexLabel = new TextBlock
        {
            Text = WallpaperColorMath.ToHex(currentColor.R, currentColor.G, currentColor.B),
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center
        };
        Typography.SetNumeralAlignment(hexLabel, FontNumeralAlignment.Tabular);
        var swatchContent = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        swatchContent.Children.Add(swatchRect);
        swatchContent.Children.Add(hexLabel);

        ColorPicker? lazyPicker = null;
        var flyout = UiFlyouts.Decorate(new Flyout());
        void ApplyPickedColor(Color c, bool immediate)
        {
            currentColor = c;
            string hex = WallpaperColorMath.ToHex(c.R, c.G, c.B);
            swatchBrush.Color = c;
            hexLabel.Text = hex;
            setter(_fxProfile, hex);
            OnFxProfileEdited(immediate: immediate, autoEnable: true);
        }

        flyout.Opening += (_, _) =>
        {
            if (lazyPicker is null)
            {
                var flyoutStack = new StackPanel { Spacing = 8 };
                var quickRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
                foreach (string swHex in quickSwatches)
                {
                    Color swColor = ParseHexColor(swHex);
                    var swBtn = new Button
                    {
                        Width = 26,
                        Height = 26,
                        Padding = new Thickness(0),
                        CornerRadius = new CornerRadius(13),
                        BorderThickness = new Thickness(1),
                        BorderBrush = SwatchBorderBrush,
                        Background = new SolidColorBrush(swColor)
                    };
                    ToolTipService.SetToolTip(swBtn, swHex);
                    swBtn.Click += (_, _) =>
                    {
                        _suppressFxEvents = true;
                        try { if (lazyPicker is not null) lazyPicker.Color = swColor; }
                        finally { _suppressFxEvents = false; }
                        ApplyPickedColor(swColor, immediate: true);
                    };
                    quickRow.Children.Add(swBtn);
                }
                flyoutStack.Children.Add(quickRow);

                lazyPicker = new ColorPicker
                {
                    Color = currentColor,
                    IsAlphaEnabled = false,
                    IsColorSpectrumVisible = true,
                    IsColorSliderVisible = true,
                    IsColorChannelTextInputVisible = false,
                    IsHexInputVisible = true,
                    IsMoreButtonVisible = false
                };
                lazyPicker.ColorChanged += (_, e) =>
                {
                    if (_suppressFxEvents) return;
                    ApplyPickedColor(e.NewColor, immediate: false);
                };
                flyoutStack.Children.Add(lazyPicker);
                flyout.Content = flyoutStack;
            }
            else
            {
                _suppressFxEvents = true;
                try { lazyPicker.Color = currentColor; }
                finally { _suppressFxEvents = false; }
            }
        };

        var colorBtn = new Button
        {
            Height = 28,
            Padding = new Thickness(6, 0, 8, 0),
            CornerRadius = new CornerRadius(6),
            Content = swatchContent,
            Flyout = flyout
        };
        SetColumn(colorBtn, 1);
        row.Children.Add(colorBtn);
        root.Children.Add(row);

        root.Children.Add(new TextBlock
        {
            Text = hint,
            FontSize = 12,
            Foreground = _studioMutedFgBrush,
            TextWrapping = TextWrapping.Wrap
        });

        _fxRefreshers.Add(p =>
        {
            string hex = string.IsNullOrWhiteSpace(getter(p)) ? defaultHex : getter(p);
            currentColor = ParseHexColor(hex);
            swatchBrush.Color = currentColor;
            hexLabel.Text = WallpaperColorMath.ToHex(currentColor.R, currentColor.G, currentColor.B);
            if (lazyPicker is not null) lazyPicker.Color = currentColor;
        });

        return root;
    }

    private static int ReadIntValue(IReadOnlyDictionary<string, JsonNode?> values, string key, int fallback)
    {
        if (!values.TryGetValue(key, out var node)) return fallback;
        return Math.Clamp((int)Math.Round(ReadDouble(node, fallback)), 0, 100);
    }

    private static string ReadStringValue(IReadOnlyDictionary<string, JsonNode?> values, string key, string fallback) =>
        values.TryGetValue(key, out var node) ? ReadString(node, fallback) : fallback;

    private static Color ParseHexColor(string hex)
    {
        if (string.IsNullOrWhiteSpace(hex)) return Color.FromArgb(255, 148, 163, 184);
        string h = hex.TrimStart('#');
        if (h.Length == 6
            && byte.TryParse(h[..2], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte r)
            && byte.TryParse(h[2..4], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte g)
            && byte.TryParse(h[4..6], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte b))
        {
            return Color.FromArgb(255, r, g, b);
        }
        return Color.FromArgb(255, 148, 163, 184);
    }
}
