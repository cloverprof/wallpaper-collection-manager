using System;
using System.Collections.Generic;
using System.Text.Json.Nodes;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using WallArchivist.Services;

namespace WallArchivist.Views;

internal sealed partial class WallpaperConfigPanel
{
    private static readonly LutToneCategory?[] LutCategoryOrder =
    [
        null,
        LutToneCategory.Warm,
        LutToneCategory.Cool,
        LutToneCategory.Film,
        LutToneCategory.Cyber,
        LutToneCategory.Retro,
        LutToneCategory.Dark,
        LutToneCategory.HighContrast,
        LutToneCategory.Fresh
    ];

    // Color & LUT studio state
    private FrameworkElement? _colorStudioRoot;
    private double _shadowMood;
    private int _baseBrightness = 50;
    private int _baseContrast = 50;
    private StudioScrubberBar? _shadowMoodSlider;
    private TextBlock? _shadowMoodValueText;
    private Border? _activeLutSwatch;
    private TextBlock? _activeLutTitle;
    private TextBlock? _activeLutDesc;
    private TextBlock? _activeLutTagsHost;
    private ToggleButton? _lutBrowserToggle;
    private Border? _lutBrowserDrawer;
    private TextBox? _lutSearchBox;
    private StackPanel? _lutListHost;
    private LutToneCategory? _selectedLutCategory;
    private readonly Dictionary<LutToneCategory, ToggleButton> _lutCategoryChips = new();
    private ToggleButton? _lutAllCategoryChip;
    private string _activeLutId = "";
    private bool _suppressShadowMoodSync;

    private void ResetColorLutReferences()
    {
        _colorStudioRoot = null;
        _shadowMoodSlider = null;
        _shadowMoodValueText = null;
        _activeLutSwatch = null;
        _activeLutTitle = null;
        _activeLutDesc = null;
        _activeLutTagsHost = null;
        _lutBrowserToggle = null;
        _lutBrowserDrawer = null;
        _lutSearchBox = null;
        _lutListHost = null;
        _lutCategoryChips.Clear();
        _lutAllCategoryChip = null;
    }

    // =========================================================================
    // 2. READABLE 25-LUT PICKER & SHADOW MOOD STUDIO
    // =========================================================================

    private FrameworkElement BuildColorFilterStudioWidget()
    {
        var moodStack = new StackPanel { Spacing = 4 };
        var moodTop = new Grid { ColumnSpacing = 6 };
        moodTop.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        moodTop.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var lightHeader = new TextBlock
        {
            Text = UiText.Get("光影"),
            FontSize = 15,
            LineHeight = 20,
            FontWeight = FontWeights.SemiBold,
            Foreground = _glassBrushes.TextPrimary
        };
        RegisterScrolledShadowTarget(lightHeader);
        moodTop.Children.Add(lightHeader);

        _shadowMoodValueText = new TextBlock
        {
            Text = UiText.Get("均衡"),
            FontSize = 12,
            Foreground = _studioMutedFgBrush,
            VerticalAlignment = VerticalAlignment.Center,
            IsTextSelectionEnabled = true
        };
        Typography.SetNumeralAlignment(_shadowMoodValueText, FontNumeralAlignment.Tabular);
        SetColumn(_shadowMoodValueText, 1);
        moodTop.Children.Add(_shadowMoodValueText);
        moodStack.Children.Add(moodTop);

        _shadowMoodSlider = MakeScrubber(UiText.Get("暗部氛围"), -100, 100, 2, 0,
            x => $"{x:+0;-0;0}%", StudioRamp.Light);
        _shadowMoodSlider.Edited += (x, immediate) =>
        {
            if (_suppressEvents || _suppressShadowMoodSync) return;
            _shadowMood = x / 100;
            ApplyShadowMoodCurve(immediate);
        };
        moodStack.Children.Add(_shadowMoodSlider);

        return moodStack;
    }

    private void ResetShadowMoodSliderQuietly()
    {
        _shadowMood = 0.0;
        if (_shadowMoodSlider is null) return;
        _suppressShadowMoodSync = true;
        try { _shadowMoodSlider.Value = 0; }
        finally { _suppressShadowMoodSync = false; }
        UpdateShadowMoodLabel();
    }

    private void UpdateShadowMoodLabel()
    {
        if (_shadowMoodValueText is null) return;
        int pct = (int)Math.Round(_shadowMood * 100);
        _shadowMoodValueText.Text = pct == 0
            ? UiText.Get("均衡")
            : pct < 0
                ? UiText.Format($"深邃 {pct}%")
                : UiText.Format($"通透 +{pct}%");
    }

    private void ApplyShadowMoodCurve(bool immediate)
    {
        if (_document is null || _disposed) return;
        UpdateShadowMoodLabel();

        var recipe = new WallpaperFilterRecipe
        {
            Brightness = _baseBrightness,
            Contrast = _baseContrast,
            Saturation = ReadIntValue(_values, "wec_sa", 50),
            HueShift = ReadIntValue(_values, "wec_hue", 50),
            ShadowMood = _shadowMood,
            BaseLutId = ReadStringValue(_values, "wcc_v", ""),
            LutStrength = ReadIntValue(_values, "wcc_amt", 100)
        };
        var eff = WallpaperColorFilters.ResolveEffectiveWeColorParams(recipe);
        var updates = new (string Key, JsonNode Node)[]
        {
            ("wec_e", JsonValue.Create(eff.ShowColorOptions)),
            ("wec_brs", JsonValue.Create(eff.Brightness)),
            ("wec_con", JsonValue.Create(eff.Contrast))
        };

        _suppressShadowMoodSync = true;
        _suppressEvents = true;
        try
        {
            foreach (var (key, node) in updates)
            {
                _values[key] = node.DeepClone();
                lock (_pendingDelta) { _pendingDelta[key] = node.DeepClone(); }
                if (_bindingByKey.TryGetValue(key, out var binding))
                    binding.RefreshControl(node);
            }
        }
        finally
        {
            _suppressEvents = false;
            _suppressShadowMoodSync = false;
        }

        ApplyFilterAndConditions(fullPass: false);
        if (immediate)
        {
            _debounceTimer?.Stop();
            _ = SafeRunAsync(FlushPendingDeltaAsync);
        }
        else
        {
            ScheduleDebouncedFlush();
        }
    }

    private PropertyBinding CreateRichLutPickerControl(WallpaperPropertyDefinition def, JsonNode? initial)
    {
        _activeLutId = ReadString(initial, ReadString(def.DefaultValue, ""));
        var (root, resetBtn) = CreateStackedHeader(def);

        // Selected LUT summary card
        var cardGrid = new Grid { ColumnSpacing = 8 };
        cardGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        cardGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        cardGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        _activeLutSwatch = new Border
        {
            Width = 22,
            Height = 22,
            CornerRadius = new CornerRadius(11),
            BorderThickness = new Thickness(1),
            BorderBrush = SwatchBorderBrush,
            VerticalAlignment = VerticalAlignment.Center
        };
        cardGrid.Children.Add(_activeLutSwatch);

        var summaryText = new StackPanel { Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        var titleAndTags = new StackPanel { Spacing = 4 };
        _activeLutTitle = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            IsTextSelectionEnabled = true
        };
        _activeLutTagsHost = new TextBlock
        {
            FontSize = 12,
            Foreground = _studioMutedFgBrush,
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true
        };
        titleAndTags.Children.Add(_activeLutTitle);
        titleAndTags.Children.Add(_activeLutTagsHost);
        summaryText.Children.Add(titleAndTags);

        _activeLutDesc = new TextBlock
        {
            FontSize = 12,
            Foreground = _studioMutedFgBrush,
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true
        };
        summaryText.Children.Add(_activeLutDesc);
        SetColumn(summaryText, 1);
        cardGrid.Children.Add(summaryText);

        _lutBrowserToggle = new ToggleButton
        {
            Style = TryGetAppStyle("GlassPillToggleStyle"),
            Height = 28,
            Padding = new Thickness(8, 0, 8, 0),
            FontSize = 12,
            CornerRadius = new CornerRadius(6),
            VerticalAlignment = VerticalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Content = UiText.Get("浏览 25 款")
        };
        SetColumn(_lutBrowserToggle, 2);
        cardGrid.Children.Add(_lutBrowserToggle);

        var summaryCard = new Border
        {
            Background = _studioCardBgBrush,
            BorderBrush = _studioCardBorderBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(8, 7, 8, 7),
            Child = cardGrid
        };
        root.Children.Add(summaryCard);

        // Expandable visual LUT browser drawer
        var drawerStack = new StackPanel { Spacing = 6 };
        _lutSearchBox = new TextBox
        {
            Style = TryGetAppStyle("GlassCompactTextBoxStyle"),
            PlaceholderText = UiText.Get("搜索滤镜名称、氛围或标签…"),
            Height = 30,
            MinHeight = 28,
            FontSize = 12,
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(8, 0, 8, 0),
            VerticalContentAlignment = VerticalAlignment.Center
        };
        _lutSearchBox.TextChanged += (_, _) => PopulateLutList();
        drawerStack.Children.Add(_lutSearchBox);

        var chipsRow = new DeckChipWrapPanel { HorizontalSpacing = 4, VerticalSpacing = 4 };
        _lutCategoryChips.Clear();
        var lutChipStyle = TryGetAppStyle("GlassPillToggleStyle");
        foreach (var cat in LutCategoryOrder)
        {
            string label = cat is { } c ? WallpaperColorFilters.GetCategoryLabel(c) : UiText.Get("全部");
            var chip = new ToggleButton
            {
                Style = lutChipStyle,
                Content = label,
                Height = 28,
                Padding = new Thickness(10, 0, 10, 0),
                VerticalContentAlignment = VerticalAlignment.Center,
                FontSize = 12,
                CornerRadius = new CornerRadius(6),
                IsChecked = cat == _selectedLutCategory
            };
            var captured = cat;
            chip.Click += (_, _) =>
            {
                _selectedLutCategory = captured;
                UpdateLutCategoryChipStates();
                PopulateLutList();
            };
            if (cat is { } keyCat) _lutCategoryChips[keyCat] = chip;
            else _lutAllCategoryChip = chip;
            chipsRow.Children.Add(chip);
        }
        drawerStack.Children.Add(chipsRow);

        _lutListHost = new StackPanel { Spacing = 4 };
        drawerStack.Children.Add(new ScrollViewer
        {
            MaxHeight = 230,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = _lutListHost
        });

        _lutBrowserDrawer = new Border
        {
            Background = _studioCardBgBrush,
            BorderBrush = _studioCardBorderBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(7),
            Visibility = Visibility.Collapsed,
            Child = drawerStack
        };
        _lutBrowserToggle.Click += (_, _) =>
        {
            bool open = _lutBrowserToggle.IsChecked == true;
            _lutBrowserDrawer.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
            _lutBrowserToggle.Content = open ? UiText.Get("收起") : UiText.Get("浏览 25 款");
            if (open) PopulateLutList();
        };
        root.Children.Add(_lutBrowserDrawer);

        UpdateActiveLutCard();
        UpdateResetButtonVisibility(resetBtn, def, initial);

        void Refresh(JsonNode? node)
        {
            _activeLutId = ReadString(node, ReadString(def.DefaultValue, ""));
            UpdateActiveLutCard();
            if (_lutBrowserDrawer.Visibility == Visibility.Visible) PopulateLutList();
            UpdateResetButtonVisibility(resetBtn, def, node);
        }

        return new PropertyBinding(def, root, Refresh, resetBtn);
    }

    private void UpdateLutCategoryChipStates()
    {
        if (_lutAllCategoryChip is not null)
            _lutAllCategoryChip.IsChecked = _selectedLutCategory is null;
        foreach (var (cat, chip) in _lutCategoryChips)
            chip.IsChecked = _selectedLutCategory == cat;
    }

    private void UpdateActiveLutCard()
    {
        if (_activeLutTitle is null || _activeLutDesc is null || _activeLutSwatch is null || _activeLutTagsHost is null)
            return;

        var desc = WallpaperColorFilters.FindById(_activeLutId) ?? WallpaperColorFilters.AllDescriptors[0];
        _activeLutSwatch.Background = MoodSwatch(desc.AccentHex);
        _activeLutTitle.Text = desc.GetDisplayName();
        _activeLutDesc.Text = desc.GetDescription();

        var activeTags = desc.GetTags();
        _activeLutTagsHost.Text = string.Join(" · ", activeTags);
        _activeLutTagsHost.Visibility = activeTags.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void PopulateLutList()
    {
        if (_lutListHost is null || _lutBrowserDrawer?.Visibility != Visibility.Visible) return;
        _lutListHost.Children.Clear();

        string query = _lutSearchBox?.Text ?? "";
        var matches = WallpaperColorFilters.Search(query, _selectedLutCategory, includeNone: true);
        if (matches.Count == 0)
        {
            _lutListHost.Children.Add(new TextBlock
            {
                Text = UiText.Get("没有匹配的滤镜，试试其他关键词或分类。"),
                FontSize = 12,
                Foreground = _glassBrushes.TextSecondary,
                Margin = new Thickness(4, 8, 4, 8)
            });
            return;
        }

        foreach (var desc in matches)
        {
            bool isSelected = string.Equals(desc.Id, _activeLutId, StringComparison.OrdinalIgnoreCase);
            var row = new Grid { ColumnSpacing = 8 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            row.Children.Add(new Border
            {
                Width = 14,
                Height = 14,
                CornerRadius = new CornerRadius(7),
                Background = new SolidColorBrush(ParseHexColor(desc.AccentHex)),
                BorderBrush = SwatchBorderBrush,
                BorderThickness = new Thickness(1),
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 2, 0, 0)
            });

            var textCol = new StackPanel { Spacing = 2 };
            var head = new StackPanel { Spacing = 4 };
            head.Children.Add(new TextBlock
            {
                Text = desc.GetDisplayName(), TextWrapping = TextWrapping.Wrap,
                FontSize = 13,
                FontWeight = isSelected ? FontWeights.Bold : FontWeights.SemiBold
            });
            var cardTags = desc.GetTags();
            if (cardTags.Count > 0)
            {
                head.Children.Add(new TextBlock
                {
                    Text = string.Join(" · ", cardTags),
                    FontSize = 12,
                    Foreground = _studioMutedFgBrush,
                    TextWrapping = TextWrapping.Wrap
                });
            }
            textCol.Children.Add(head);
            textCol.Children.Add(new TextBlock
            {
                Text = desc.GetDescription(),
                FontSize = 12,
                Foreground = _glassBrushes.TextSecondary,
                TextWrapping = TextWrapping.Wrap
            });
            SetColumn(textCol, 1);
            row.Children.Add(textCol);

            var itemBtn = new Button
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Padding = new Thickness(7, 6, 7, 6),
                CornerRadius = new CornerRadius(5),
                BorderThickness = new Thickness(1),
                Background = isSelected ? _studioAccentTintBrush : TransparentBrush,
                BorderBrush = isSelected ? _studioAccentBorderBrush : _studioCardBorderBrush,
                Content = row
            };
            var captured = desc;
            itemBtn.Click += (_, _) => SelectLutFilter(captured.Id);
            _lutListHost.Children.Add(itemBtn);
        }
    }

    private void SelectLutFilter(string lutId)
    {
        if (_document is null) return;
        _activeLutId = lutId;
        if (_bindingByKey.TryGetValue("wcc_v", out var binding))
        {
            var node = JsonValue.Create(lutId);
            _values["wcc_v"] = node.DeepClone();
            lock (_pendingDelta) { _pendingDelta["wcc_v"] = node.DeepClone(); }
            UpdateActiveLutCard();
            PopulateLutList();
            UpdateResetButtonVisibility(binding.ResetButton!, binding.Definition, node);
            ApplyFilterAndConditions(fullPass: false);
            _debounceTimer?.Stop();
            _ = SafeRunAsync(FlushPendingDeltaAsync);
        }
    }
}
