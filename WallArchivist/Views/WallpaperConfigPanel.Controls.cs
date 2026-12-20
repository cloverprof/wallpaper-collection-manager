using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using WallArchivist.Services;
using Windows.Storage.Pickers;
using Windows.UI;
using WinRT.Interop;

namespace WallArchivist.Views;

internal sealed partial class WallpaperConfigPanel
{
    private void BuildPropertyControls()
    {
        ResetStudioV2References();
        _sectionsHost.Children.Clear();
        _bindings.Clear();
        _conditionalBindings.Clear();
        _bindingByKey.Clear();

        if (_document is null)
        {
            _sectionsHost.Children.Add(_emptyHint);
            return;
        }

        var playbackProps = _document.Properties.Where(p => p.Section == "playback").ToList();
        var alignmentProps = _document.Properties.Where(p => p.Section == "alignment").ToList();
        var colorProps = _document.Properties.Where(p => p.Section == "color").ToList();
        var customProps = _document.Properties.Where(p => p.Section == "custom").ToList();

        if (playbackProps.Count > 0)
            _sectionsHost.Children.Add(BuildSectionCard(UiText.Get("播放与交互"), playbackProps));
        if (alignmentProps.Count > 0)
        {
            _alignmentExpander = BuildSectionCard(UiText.Get("对齐与位置"), alignmentProps, BuildFramingStudioWidget());
            _sectionsHost.Children.Add(_alignmentExpander);
        }
        if (colorProps.Count > 0)
        {
            _colorExpander = BuildSectionCard(UiText.Get("主题色、调色与滤镜"), colorProps, BuildColorFilterStudioWidget());
            _sectionsHost.Children.Add(_colorExpander);
        }
        if (customProps.Count > 0)
            _sectionsHost.Children.Add(BuildSectionCard(UiText.Format($"壁纸自定义属性 ({customProps.Count})"), customProps));
    }

    private Expander BuildSectionCard(string header, List<WallpaperPropertyDefinition> defs, FrameworkElement? studioHeader = null)
    {
        var panel = new StackPanel { Spacing = 8 };
        if (studioHeader is not null)
            panel.Children.Add(studioHeader);
        foreach (var def in defs)
        {
            var binding = CreatePropertyControl(def);
            _bindings.Add(binding);
            if (!string.IsNullOrWhiteSpace(def.Condition))
                _conditionalBindings.Add(binding);
            if (def.IsValueProperty)
                _bindingByKey[def.Key] = binding;
            panel.Children.Add(binding.Container);
        }

        return new Expander
        {
            Header = new TextBlock { Text = header, FontSize = 13, FontWeight = FontWeights.SemiBold },
            IsExpanded = true,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(10, 8, 10, 10),
            CornerRadius = new CornerRadius(8),
            Background = SectionBgBrush,
            BorderBrush = SectionBorderBrush,
            Content = panel
        };
    }

    private PropertyBinding CreatePropertyControl(WallpaperPropertyDefinition def)
    {
        _values.TryGetValue(def.Key, out var currentVal);
        return def.Type switch
        {
            "group" => CreateGroupHeader(def),
            "text" => CreateTextBlockItem(def),
            "divider" => CreateDividerItem(def),
            "bool" => CreateBoolControl(def, currentVal),
            "slider" or "int" => CreateSliderControl(def, currentVal),
            "color" => CreateColorControl(def, currentVal),
            "combo" => CreateComboControl(def, currentVal),
            "combolutfilters" => CreateRichLutPickerControl(def, currentVal),
            "textinput" => CreateTextInputControl(def, currentVal),
            "file" or "scenetexture" => CreatePathPickerControl(def, currentVal, isDirectory: false),
            "directory" => CreatePathPickerControl(def, currentVal, isDirectory: true),
            "usershortcut" => CreateUserShortcutControl(def, currentVal),
            _ => CreateTextInputControl(def, currentVal)
        };
    }

    private PropertyBinding CreateGroupHeader(WallpaperPropertyDefinition def) =>
        new(def, new Border
        {
            BorderThickness = new Thickness(0, 1, 0, 0),
            BorderBrush = FooterBorderBrush,
            Padding = new Thickness(0, 8, 0, 2),
            Margin = new Thickness(0, 4, 0, 0),
            Child = new TextBlock
            {
                Text = def.Label, FontSize = 13, FontWeight = FontWeights.SemiBold,
                Opacity = 0.92, TextWrapping = TextWrapping.Wrap
            }
        }, _ => { }, null);

    private PropertyBinding CreateDividerItem(WallpaperPropertyDefinition def) =>
        new(def, new Border { Height = 1, Margin = new Thickness(0, 4, 0, 4), Background = DividerBrush }, _ => { }, null);

    private PropertyBinding CreateTextBlockItem(WallpaperPropertyDefinition def)
    {
        var stack = new StackPanel { Spacing = 4 };
        if (!string.IsNullOrWhiteSpace(def.Label))
            stack.Children.Add(new TextBlock { Text = def.Label, FontSize = 12, TextWrapping = TextWrapping.Wrap, Opacity = 0.85 });

        foreach (var link in def.Links)
        {
            var btn = new HyperlinkButton { Content = link.Label, Padding = new Thickness(0, 2, 0, 2), FontSize = 12 };
            string url = link.Url;
            btn.Click += async (_, _) => await SafeRunAsync(async () =>
            {
                if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
                    await Windows.System.Launcher.LaunchUriAsync(uri);
            });
            stack.Children.Add(btn);
        }

        SolidColorBrush bg = def.AlertType?.ToLowerInvariant() switch
        {
            "warning" => AlertWarnBrush,
            "danger" => AlertDangerBrush,
            "success" => AlertSuccessBrush,
            "info" => AlertInfoBrush,
            _ => AlertDefaultBrush
        };
        return new PropertyBinding(def, new Border
        {
            Background = bg, CornerRadius = new CornerRadius(6),
            Padding = new Thickness(8, 6, 8, 6), Child = stack
        }, _ => { }, null);
    }

    private PropertyBinding CreateBoolControl(WallpaperPropertyDefinition def, JsonNode? initial)
    {
        var row = new Grid { ColumnSpacing = 8 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        row.Children.Add(MakePropertyLabel(def.Label));
        var resetBtn = CreateInlineResetButton(def);
        SetColumn(resetBtn, 1);
        row.Children.Add(resetBtn);

        var toggle = new ToggleSwitch
        {
            OnContent = "", OffContent = "", MinWidth = 0,
            VerticalAlignment = VerticalAlignment.Center,
            IsOn = ReadBool(initial, ReadBool(def.DefaultValue, false))
        };
        toggle.Toggled += (_, _) =>
        {
            if (!_suppressEvents) OnPropertyEdited(def, JsonValue.Create(toggle.IsOn), immediate: true);
        };
        SetColumn(toggle, 2);
        row.Children.Add(toggle);

        void Refresh(JsonNode? node)
        {
            toggle.IsOn = ReadBool(node, ReadBool(def.DefaultValue, false));
            UpdateResetButtonVisibility(resetBtn, def, node);
        }

        UpdateResetButtonVisibility(resetBtn, def, initial);
        return new PropertyBinding(def, row, Refresh, resetBtn);
    }

    private PropertyBinding CreateSliderControl(WallpaperPropertyDefinition def, JsonNode? initial)
    {
        var root = new StackPanel { Spacing = 2 };
        var topRow = new Grid { ColumnSpacing = 6 };
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        topRow.Children.Add(MakePropertyLabel(def.Label));
        var resetBtn = CreateInlineResetButton(def);
        SetColumn(resetBtn, 1);
        topRow.Children.Add(resetBtn);

        double safeDefMin = double.IsFinite(def.Min) ? def.Min : 0.0;
        double safeDefMax = double.IsFinite(def.Max) ? def.Max : 100.0;
        double startVal = ReadDouble(initial, ReadDouble(def.DefaultValue, safeDefMin));
        if (!double.IsFinite(startVal)) startVal = safeDefMin;
        double min = Math.Min(safeDefMin, startVal);
        double max = Math.Max(safeDefMax, startVal);
        if (max <= min) max = min + 1;
        double step = double.IsFinite(def.Step) && def.Step > 0 ? def.Step : (def.Fraction ? 0.01 : 1);

        FrameworkElement valueDisplay;
        Action<double> updateDisplay;
        TextBox? editBox = null;

        if (def.Editable)
        {
            editBox = new TextBox
            {
                Text = FormatNumber(startVal, def), Width = 66, MinHeight = 24, Height = 26,
                FontSize = 12, Padding = new Thickness(6, 2, 6, 2),
                CornerRadius = new CornerRadius(5), TextAlignment = TextAlignment.Right
            };
            valueDisplay = editBox;
            updateDisplay = v => editBox.Text = FormatNumber(v, def);
        }
        else
        {
            var readText = new TextBlock
            {
                Text = FormatNumber(startVal, def) + (def.ValueSuffix ?? ""),
                FontSize = 12, Opacity = 0.85, VerticalAlignment = VerticalAlignment.Center
            };
            valueDisplay = readText;
            updateDisplay = v => readText.Text = FormatNumber(v, def) + (def.ValueSuffix ?? "");
        }

        SetColumn(valueDisplay, 2);
        topRow.Children.Add(valueDisplay);
        root.Children.Add(topRow);

        var slider = new Slider
        {
            Minimum = min, Maximum = max,
            StepFrequency = step,
            Value = startVal, IsThumbToolTipEnabled = false,
            Margin = new Thickness(0, -4, 0, 0)
        };
        slider.ValueChanged += (_, e) =>
        {
            if (_suppressEvents || !double.IsFinite(e.NewValue)) return;
            double v = RoundToPrecision(e.NewValue, def);
            if (!double.IsFinite(v)) return;
            _suppressEvents = true;
            try { updateDisplay(v); }
            finally { _suppressEvents = false; }
            OnPropertyEdited(def, CreateNumericNode(v, def), immediate: false);
        };

        if (editBox is not null)
        {
            void CommitBox()
            {
                if (_suppressEvents) return;
                string cleaned = editBox.Text.Trim().TrimEnd('%');
                if (!double.TryParse(cleaned, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed)
                    || !double.IsFinite(parsed))
                {
                    editBox.Text = FormatNumber(slider.Value, def);
                    return;
                }
                double clamped = RoundToPrecision(parsed, def);
                if (!double.IsFinite(clamped))
                {
                    editBox.Text = FormatNumber(slider.Value, def);
                    return;
                }
                _suppressEvents = true;
                try
                {
                    if (clamped < slider.Minimum) slider.Minimum = clamped;
                    if (clamped > slider.Maximum) slider.Maximum = clamped;
                    slider.Value = clamped;
                    editBox.Text = FormatNumber(clamped, def);
                }
                finally { _suppressEvents = false; }
                OnPropertyEdited(def, CreateNumericNode(clamped, def), immediate: true);
            }

            editBox.LostFocus += (_, _) => CommitBox();
            editBox.KeyDown += (_, e) => { if (e.Key == Windows.System.VirtualKey.Enter) { CommitBox(); e.Handled = true; } };
        }

        root.Children.Add(slider);

        void Refresh(JsonNode? node)
        {
            double v = ReadDouble(node, ReadDouble(def.DefaultValue, safeDefMin));
            if (!double.IsFinite(v)) v = safeDefMin;
            if (v < slider.Minimum) slider.Minimum = v;
            if (v > slider.Maximum) slider.Maximum = v;
            slider.Value = v;
            updateDisplay(v);
            UpdateResetButtonVisibility(resetBtn, def, node);
        }

        UpdateResetButtonVisibility(resetBtn, def, initial);
        return new PropertyBinding(def, root, Refresh, resetBtn);
    }

    // Lazy-creates ColorPicker only when flyout opens (saves >60% visual-tree RAM on color-heavy wallpapers).
    private PropertyBinding CreateColorControl(WallpaperPropertyDefinition def, JsonNode? initial)
    {
        var row = new Grid { ColumnSpacing = 8 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        row.Children.Add(MakePropertyLabel(def.Label));
        var resetBtn = CreateInlineResetButton(def);
        SetColumn(resetBtn, 1);
        row.Children.Add(resetBtn);

        string rgbStr = ReadString(initial, ReadString(def.DefaultValue, "0 0 0"));
        var (r0, g0, b0) = WallpaperColorMath.ParseRgbString(rgbStr);
        Color currentColor = Color.FromArgb(255, r0, g0, b0);

        var swatchRect = new Border
        {
            Width = 22, Height = 16, CornerRadius = new CornerRadius(4),
            BorderThickness = new Thickness(1), BorderBrush = SwatchBorderBrush,
            Background = new SolidColorBrush(currentColor)
        };
        var hexLabel = new TextBlock { Text = WallpaperColorMath.ToHex(r0, g0, b0), FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
        var swatchContent = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        swatchContent.Children.Add(swatchRect);
        swatchContent.Children.Add(hexLabel);

        ColorPicker? lazyPicker = null;
        var flyout = new Flyout();
        flyout.Opening += (_, _) =>
        {
            if (lazyPicker is null)
            {
                lazyPicker = new ColorPicker
                {
                    Color = currentColor, IsAlphaEnabled = false,
                    IsColorSpectrumVisible = true, IsColorSliderVisible = true,
                    IsColorChannelTextInputVisible = false, IsHexInputVisible = true, IsMoreButtonVisible = false
                };
                lazyPicker.ColorChanged += (_, e) =>
                {
                    if (_suppressEvents) return;
                    currentColor = e.NewColor;
                    swatchRect.Background = new SolidColorBrush(currentColor);
                    hexLabel.Text = WallpaperColorMath.ToHex(currentColor.R, currentColor.G, currentColor.B);
                    OnPropertyEdited(def, JsonValue.Create(WallpaperColorMath.ToRgbString(currentColor.R, currentColor.G, currentColor.B)), immediate: false);
                };
                flyout.Content = lazyPicker;
            }
            else
            {
                _suppressEvents = true;
                try { lazyPicker.Color = currentColor; }
                finally { _suppressEvents = false; }
            }
        };

        var colorBtn = new Button
        {
            Height = 28, Padding = new Thickness(6, 0, 8, 0),
            CornerRadius = new CornerRadius(6), Content = swatchContent, Flyout = flyout
        };
        SetColumn(colorBtn, 2);
        row.Children.Add(colorBtn);

        void Refresh(JsonNode? node)
        {
            var (r, g, b) = WallpaperColorMath.ParseRgbString(ReadString(node, ReadString(def.DefaultValue, "0 0 0")));
            currentColor = Color.FromArgb(255, r, g, b);
            swatchRect.Background = new SolidColorBrush(currentColor);
            hexLabel.Text = WallpaperColorMath.ToHex(r, g, b);
            if (lazyPicker is not null) lazyPicker.Color = currentColor;
            UpdateResetButtonVisibility(resetBtn, def, node);
        }

        UpdateResetButtonVisibility(resetBtn, def, initial);
        return new PropertyBinding(def, row, Refresh, resetBtn);
    }

    private PropertyBinding CreateComboControl(WallpaperPropertyDefinition def, JsonNode? initial)
    {
        var (root, resetBtn) = CreateStackedHeader(def);
        var combo = new ComboBox
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Height = 30, FontSize = 12, CornerRadius = new CornerRadius(6)
        };
        foreach (var opt in def.Options)
            combo.Items.Add(new ComboBoxItem { Content = opt.Label, Tag = opt });

        void SelectOption(JsonNode? node)
        {
            string targetKey = WallpaperConditionEvaluator.NodeToKeyString(node ?? def.DefaultValue);
            int idx = -1;
            for (int i = 0; i < def.Options.Count; i++)
            {
                if (string.Equals(def.Options[i].RawValueKey, targetKey, StringComparison.OrdinalIgnoreCase))
                {
                    idx = i;
                    break;
                }
            }
            combo.SelectedIndex = idx >= 0 ? idx : (def.Options.Count > 0 ? 0 : -1);
        }

        SelectOption(initial);
        combo.SelectionChanged += (_, _) =>
        {
            if (!_suppressEvents && combo.SelectedItem is ComboBoxItem { Tag: WallpaperPropertyOption opt })
                OnPropertyEdited(def, opt.Value?.DeepClone() ?? JsonValue.Create(""), immediate: true);
        };
        root.Children.Add(combo);

        void Refresh(JsonNode? node) { SelectOption(node); UpdateResetButtonVisibility(resetBtn, def, node); }
        UpdateResetButtonVisibility(resetBtn, def, initial);
        return new PropertyBinding(def, root, Refresh, resetBtn);
    }

    private PropertyBinding CreateTextInputControl(WallpaperPropertyDefinition def, JsonNode? initial)
    {
        var (root, resetBtn) = CreateStackedHeader(def);
        var box = new TextBox
        {
            Text = ReadString(initial, ReadString(def.DefaultValue, "")),
            FontSize = 12, CornerRadius = new CornerRadius(6), Padding = new Thickness(8, 5, 8, 5)
        };
        box.TextChanged += (_, _) => { if (!_suppressEvents) OnPropertyEdited(def, JsonValue.Create(box.Text), immediate: false); };
        root.Children.Add(box);

        void Refresh(JsonNode? node)
        {
            box.Text = ReadString(node, ReadString(def.DefaultValue, ""));
            UpdateResetButtonVisibility(resetBtn, def, node);
        }

        UpdateResetButtonVisibility(resetBtn, def, initial);
        return new PropertyBinding(def, root, Refresh, resetBtn);
    }

    private PropertyBinding CreatePathPickerControl(WallpaperPropertyDefinition def, JsonNode? initial, bool isDirectory)
    {
        var (root, resetBtn) = CreateStackedHeader(def);
        var row = new Grid { ColumnSpacing = 5 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var pathBox = new TextBox
        {
            Text = ReadString(initial, ReadString(def.DefaultValue, "")),
            PlaceholderText = isDirectory ? UiText.Get("未选择文件夹") : UiText.Get("未选择文件"),
            FontSize = 12, Height = 30, CornerRadius = new CornerRadius(6)
        };
        pathBox.LostFocus += (_, _) => { if (!_suppressEvents) OnPropertyEdited(def, JsonValue.Create(pathBox.Text.Trim()), immediate: true); };
        row.Children.Add(pathBox);

        var browseBtn = new Button
        {
            Content = UiText.Get("选择"), Height = 30, Padding = new Thickness(8, 0, 8, 0),
            FontSize = 12, CornerRadius = new CornerRadius(6)
        };
        browseBtn.Click += async (_, _) => await SafeRunAsync(async () =>
        {
            var capturedDoc = _document;
            if (capturedDoc is null || _isDialogOpen) return;
            string? picked = isDirectory ? await PickFolderAsync() : await PickFileAsync(def.FileType, def.Type == "scenetexture");
            if (picked is null || _disposed || !ReferenceEquals(_document, capturedDoc)) return;
            _suppressEvents = true;
            try { pathBox.Text = picked; }
            finally { _suppressEvents = false; }
            OnPropertyEdited(def, JsonValue.Create(picked), immediate: true);
        });
        SetColumn(browseBtn, 1);
        row.Children.Add(browseBtn);

        var clearBtn = CreateClearIconButton(UiText.Get("清除路径"), () =>
        {
            _suppressEvents = true;
            try { pathBox.Text = ""; }
            finally { _suppressEvents = false; }
            OnPropertyEdited(def, JsonValue.Create(""), immediate: true);
        });
        SetColumn(clearBtn, 2);
        row.Children.Add(clearBtn);
        root.Children.Add(row);

        void Refresh(JsonNode? node) { pathBox.Text = ReadString(node, ReadString(def.DefaultValue, "")); UpdateResetButtonVisibility(resetBtn, def, node); }
        UpdateResetButtonVisibility(resetBtn, def, initial);
        return new PropertyBinding(def, root, Refresh, resetBtn);
    }

    private PropertyBinding CreateUserShortcutControl(WallpaperPropertyDefinition def, JsonNode? initial)
    {
        var (root, resetBtn) = CreateStackedHeader(def);
        var row = new Grid { ColumnSpacing = 5 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var displayBox = new TextBox
        {
            Text = FormatShortcutDisplay(ReadString(initial, "")),
            PlaceholderText = UiText.Get("未绑定程序或链接"),
            FontSize = 12, Height = 30, IsReadOnly = true, CornerRadius = new CornerRadius(6)
        };
        row.Children.Add(displayBox);

        var pickBtn = new Button
        {
            Content = UiText.Get("绑定"), Height = 30, Padding = new Thickness(8, 0, 8, 0),
            FontSize = 12, CornerRadius = new CornerRadius(6)
        };
        pickBtn.Click += async (_, _) => await SafeRunAsync(async () =>
        {
            var capturedDoc = _document;
            if (capturedDoc is null || _isDialogOpen) return;
            string? picked = await PickFileAsync("executable", isImage: false);
            if (picked is null || _disposed || !ReferenceEquals(_document, capturedDoc)) return;
            string name = Path.GetFileNameWithoutExtension(picked);
            displayBox.Text = name;
            OnPropertyEdited(def, JsonValue.Create($"file:{picked}:{name}"), immediate: true);
        });
        SetColumn(pickBtn, 1);
        row.Children.Add(pickBtn);

        var clearBtn = CreateClearIconButton(UiText.Get("清除快捷方式"), () =>
        {
            displayBox.Text = "";
            OnPropertyEdited(def, JsonValue.Create(""), immediate: true);
        });
        SetColumn(clearBtn, 2);
        row.Children.Add(clearBtn);
        root.Children.Add(row);

        void Refresh(JsonNode? node) { displayBox.Text = FormatShortcutDisplay(ReadString(node, "")); UpdateResetButtonVisibility(resetBtn, def, node); }
        UpdateResetButtonVisibility(resetBtn, def, initial);
        return new PropertyBinding(def, root, Refresh, resetBtn);
    }

    private (StackPanel Root, Button ResetButton) CreateStackedHeader(WallpaperPropertyDefinition def)
    {
        var root = new StackPanel { Spacing = 4 };
        var topRow = new Grid { ColumnSpacing = 6 };
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        topRow.Children.Add(MakePropertyLabel(def.Label));
        var resetBtn = CreateInlineResetButton(def);
        SetColumn(resetBtn, 1);
        topRow.Children.Add(resetBtn);
        root.Children.Add(topRow);
        return (root, resetBtn);
    }

    private Button CreateInlineResetButton(WallpaperPropertyDefinition def)
    {
        var btn = new Button
        {
            Width = 22, Height = 22, Padding = new Thickness(0),
            CornerRadius = new CornerRadius(4), Background = TransparentBrush,
            BorderThickness = new Thickness(0), Visibility = Visibility.Collapsed,
            Content = new FontIcon { Glyph = "\uE7A7", FontSize = 10.5 }
        };
        ToolTipService.SetToolTip(btn, UiText.Get("恢复此项默认值"));
        btn.Click += (_, _) =>
        {
            var defaultVal = def.DefaultValue?.DeepClone();
            _values[def.Key] = defaultVal;
            _suppressEvents = true;
            try
            {
                if (_bindingByKey.TryGetValue(def.Key, out var b)) b.RefreshControl(defaultVal);
            }
            finally { _suppressEvents = false; }
            OnPropertyEdited(def, defaultVal, immediate: true);
        };
        return btn;
    }

    private static Button CreateClearIconButton(string tooltip, Action onClick)
    {
        var btn = new Button
        {
            Width = 28, Height = 30, Padding = new Thickness(0),
            CornerRadius = new CornerRadius(6), Content = new FontIcon { Glyph = "\uE711", FontSize = 11 }
        };
        ToolTipService.SetToolTip(btn, tooltip);
        btn.Click += (_, _) => onClick();
        return btn;
    }

    private static TextBlock MakePropertyLabel(string text) => new()
    {
        Text = text, FontSize = 12, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center
    };

    private static void UpdateResetButtonVisibility(Button resetBtn, WallpaperPropertyDefinition def, JsonNode? current) =>
        resetBtn.Visibility = JsonValuesRoughlyEqual(current, def.DefaultValue) ? Visibility.Collapsed : Visibility.Visible;

    private Flyout BuildOpacityFlyout()
    {
        var panel = new StackPanel { Spacing = 8, MinWidth = 210 };
        var header = new Grid();
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.Children.Add(new TextBlock { Text = UiText.Get("窗口透明度"), FontSize = 12, FontWeight = FontWeights.SemiBold });
        SetColumn(_opacityValueText, 1);
        header.Children.Add(_opacityValueText);
        panel.Children.Add(header);
        panel.Children.Add(_opacitySlider);

        var presetsRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        foreach (int pct in new[] { 35, 55, 78, 100 })
        {
            var btn = new Button { Content = $"{pct}%", Height = 26, Padding = new Thickness(8, 0, 8, 0), FontSize = 12 };
            int captured = pct;
            btn.Click += (_, _) => _opacitySlider.Value = captured;
            presetsRow.Children.Add(btn);
        }
        panel.Children.Add(presetsRow);
        return new Flyout { Content = panel };
    }

    private async Task<string?> PickFileAsync(string? fileType, bool isImage)
    {
        var host = _hostWindowProvider?.Invoke() ?? App.Current.MainWindow;
        var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.PicturesLibrary };
        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(host));

        string[] exts = isImage || string.Equals(fileType, "image", StringComparison.OrdinalIgnoreCase)
            ? [".png", ".jpg", ".jpeg", ".webp", ".bmp", ".gif", ".tga"]
            : string.Equals(fileType, "video", StringComparison.OrdinalIgnoreCase)
                ? [".mp4", ".webm", ".mkv", ".mov", ".avi"]
                : string.Equals(fileType, "audio", StringComparison.OrdinalIgnoreCase)
                    ? [".mp3", ".wav", ".ogg", ".flac"]
                    : string.Equals(fileType, "executable", StringComparison.OrdinalIgnoreCase)
                        ? [".exe", ".lnk", ".url", ".bat", "*"]
                        : ["*"];
        foreach (string ext in exts) picker.FileTypeFilter.Add(ext);
        return (await picker.PickSingleFileAsync())?.Path;
    }

    private async Task<string?> PickFolderAsync()
    {
        var host = _hostWindowProvider?.Invoke() ?? App.Current.MainWindow;
        var picker = new FolderPicker { SuggestedStartLocation = PickerLocationId.PicturesLibrary };
        picker.FileTypeFilter.Add("*");
        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(host));
        return (await picker.PickSingleFolderAsync())?.Path;
    }

    private static string FormatShortcutDisplay(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        string[] parts = raw.Split(':', 3);
        return parts.Length == 3 && !string.IsNullOrWhiteSpace(parts[2]) ? parts[2] : raw;
    }

    private static bool ReadBool(JsonNode? node, bool fallback)
    {
        if (node is JsonValue v)
        {
            if (v.TryGetValue<bool>(out bool b)) return b;
            if (v.TryGetValue<int>(out int i)) return i != 0;
            if (v.TryGetValue<long>(out long l)) return l != 0;
            if (v.TryGetValue<string>(out var s)) return s.Equals("true", StringComparison.OrdinalIgnoreCase) || s == "1";
        }
        return fallback;
    }

    private static double ReadDouble(JsonNode? node, double fallback)
    {
        double safeFallback = double.IsFinite(fallback) ? fallback : 0.0;
        if (node is JsonValue v)
        {
            if (v.TryGetValue<double>(out double d) && double.IsFinite(d)) return d;
            if (v.TryGetValue<int>(out int i)) return i;
            if (v.TryGetValue<long>(out long l)) return l;
            if (v.TryGetValue<float>(out float f) && float.IsFinite(f)) return f;
            if (v.TryGetValue<decimal>(out decimal m)) return (double)m;
            if (v.TryGetValue<string>(out var s)
                && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double p)
                && double.IsFinite(p))
            {
                return p;
            }
        }
        return safeFallback;
    }

    private static string ReadString(JsonNode? node, string fallback) =>
        node is JsonValue v ? (v.TryGetValue<string>(out var s) ? s : v.ToJsonString()) : fallback;

    private static double RoundToPrecision(double value, WallpaperPropertyDefinition def) =>
        def.Fraction || def.Precision > 0 ? Math.Round(value, Math.Max(1, def.Precision)) : Math.Round(value);

    private static JsonNode CreateNumericNode(double value, WallpaperPropertyDefinition def) =>
        def.Fraction || def.Precision > 0 ? JsonValue.Create(value) : JsonValue.Create((long)Math.Round(value));

    private static string FormatNumber(double value, WallpaperPropertyDefinition def) =>
        def.Fraction || def.Precision > 0
            ? value.ToString($"F{Math.Min(def.Precision, 3)}", CultureInfo.InvariantCulture).TrimEnd('0').TrimEnd('.')
            : ((long)Math.Round(value)).ToString(CultureInfo.InvariantCulture);

    private static bool JsonValuesRoughlyEqual(JsonNode? a, JsonNode? b)
    {
        if (a is null && b is null) return true;
        if (a is null || b is null) return false;
        return string.Equals(
            WallpaperConditionEvaluator.NodeToKeyString(a),
            WallpaperConditionEvaluator.NodeToKeyString(b),
            StringComparison.OrdinalIgnoreCase);
    }
}
