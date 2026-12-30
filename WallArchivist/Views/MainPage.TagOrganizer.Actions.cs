using Microsoft.UI.Input;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using WallArchivist.Classification;
using WallArchivist.Services;
using WallArchivist.ViewModels;
using Windows.System;
using Windows.UI.Core;

namespace WallArchivist.Views;

public sealed partial class MainPage
{
    private void RebuildOrganizerValueRow()
    {
        if (_organizerLeadingInputHost is null || _organizerChipsHost is null || _organizerMoreButton is null) return;
        _organizerLeadingInputHost.Children.Clear();
        _organizerChipsHost.Children.Clear();
        _organizerChipSlots.Clear();
        _organizerQuickValues.Clear();
        _organizerAllCandidates.Clear();
        _organizerEnumSearchBox = null;
        _organizerObjectScanButton = null;
        _organizerSuggestBox = null;
        _organizerPendingCreateLabel = null;
        _organizerPendingCreateRawName = null;

        var dim = _tagOrganizer.Dimension;
        var scope = CurrentOrganizerViewScope();

        switch (dim)
        {
            case TagOrganizerDimension.Rating:
            {
                _organizerQuickValues.AddRange(TagOrganizerTaxonomy.RatingValues());
                for (int i = 0; i < _organizerQuickValues.Count; i++)
                    AddQuickChipButton(_organizerQuickValues[i], i + 1, isNeutralRating: true);
                var restoreVal = TagOrganizerTaxonomy.RestoreRatingValue();
                var restoreBtn = new Button
                {
                    Content = restoreVal.Label,
                    Height = 32,
                    MinHeight = 32,
                    Padding = new Thickness(10, 0, 10, 0),
                    CornerRadius = new CornerRadius(6),
                    BorderThickness = new Thickness(1),
                    Background = _organizerBrushes.Card,
                    BorderBrush = _organizerBrushes.Border,
                    Foreground = _organizerBrushes.TextSecondary,
                    FontSize = 12,
                    VerticalAlignment = VerticalAlignment.Center
                };
                ApplyOrganizerGlassButtonResources(restoreBtn);
                restoreBtn.Click += async (_, _) => await HandleOrganizerQuickValueClickAsync(restoreVal);
                _organizerChipsHost.Children.Add(restoreBtn);
                _organizerMoreButton.Visibility = Visibility.Collapsed;
                break;
            }

            case TagOrganizerDimension.Style:
            case TagOrganizerDimension.Scenery:
            case TagOrganizerDimension.ObjectElement:
            {
                _organizerEnumSearchBox = new TextBox
                {
                    Style = TryGetOrganizerGlassStyle("GlassCompactTextBoxStyle"),
                    Width = 180,
                    Height = 32,
                    MinHeight = 32,
                    FontSize = 12,
                    Padding = new Thickness(8, 0, 8, 0),
                    CornerRadius = new CornerRadius(6),
                    Background = _organizerBrushes.Card,
                    BorderBrush = _organizerBrushes.Border,
                    Foreground = _organizerBrushes.TextPrimary,
                    PlaceholderForeground = _organizerBrushes.TextSecondary,
                    PlaceholderText = dim switch
                    {
                        TagOrganizerDimension.Style => UiText.Get("筛选画风…"),
                        TagOrganizerDimension.ObjectElement => UiText.Get("筛选物体/元素…"),
                        _ => UiText.Get("筛选景色…")
                    },
                    Text = _organizerEnumQuery,
                    VerticalAlignment = VerticalAlignment.Center,
                    VerticalContentAlignment = VerticalAlignment.Center
                };
                ApplyOrganizerGlassInputResources(_organizerEnumSearchBox);
                _organizerEnumSearchBox.TextChanged += (_, _) =>
                {
                    _organizerEnumQuery = _organizerEnumSearchBox.Text ?? "";
                    PopulateFilteredEnumChips();
                };
                _organizerLeadingInputHost.Children.Add(_organizerEnumSearchBox);
                _organizerAllCandidates = (dim switch
                {
                    TagOrganizerDimension.Style => ViewModel.GetOrganizerStyleCandidates(scope),
                    TagOrganizerDimension.ObjectElement => ViewModel.GetOrganizerObjectElementCandidates(scope),
                    _ => ViewModel.GetOrganizerSceneryCandidates(scope)
                }).ToList();
                if (dim == TagOrganizerDimension.ObjectElement
                    && !_organizerAllCandidates.Any(v => v.Count > 0)
                    && LocalObjectClassifier.Shared.IsAvailable)
                {
                    _organizerObjectScanButton = CreateOrganizerObjectScanButton();
                    _organizerLeadingInputHost.Children.Add(_organizerObjectScanButton);
                }
                PopulateFilteredEnumChips();
                _organizerMoreButton.Visibility = Visibility.Visible;
                break;
            }

            case TagOrganizerDimension.WorkCharacter:
            {
                _organizerAllCandidates = ViewModel.GetOrganizerWorkCharacterCandidates(scope).ToList();
                _organizerSuggestBox = CreateOrganizerSuggestBox(240, UiText.Get("搜索作品或角色…"));
                _organizerLeadingInputHost.Children.Add(_organizerSuggestBox);
                var recents = _tagOrganizer.GetRecentValues(dim);
                _organizerQuickValues.AddRange(recents.Take(6));
                for (int i = 0; i < _organizerQuickValues.Count; i++)
                    AddQuickChipButton(_organizerQuickValues[i], i + 1, isNeutralRating: false);
                _organizerMoreButton.Visibility = Visibility.Collapsed;
                break;
            }

            case TagOrganizerDimension.CustomTag:
            {
                _organizerAllCandidates = ViewModel.GetOrganizerCustomTagCandidates(scope).ToList();
                _organizerSuggestBox = CreateOrganizerSuggestBox(200, UiText.Get("输入或新建自定义标签…"));
                _organizerLeadingInputHost.Children.Add(_organizerSuggestBox);
                var recents = _tagOrganizer.GetRecentValues(dim);
                _organizerQuickValues.AddRange(recents.Take(8));
                for (int i = 0; i < _organizerQuickValues.Count; i++)
                    AddQuickChipButton(_organizerQuickValues[i], i + 1, isNeutralRating: false);
                _organizerMoreButton.Visibility = Visibility.Visible;
                break;
            }

            case TagOrganizerDimension.WallpaperSet:
            {
                _organizerAllCandidates = ViewModel.GetOrganizerManualSetCandidates().ToList();
                _organizerSuggestBox = CreateOrganizerSuggestBox(200, UiText.Get("搜索手动壁纸集…"));
                _organizerLeadingInputHost.Children.Add(_organizerSuggestBox);
                var recents = _tagOrganizer.GetRecentValues(dim);
                _organizerQuickValues.AddRange(recents.Take(8));
                for (int i = 0; i < _organizerQuickValues.Count; i++)
                    AddQuickChipButton(_organizerQuickValues[i], i + 1, isNeutralRating: false);
                _organizerMoreButton.Visibility = _organizerAllCandidates.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
                break;
            }
        }

        MeasureOrganizerChips();
    }

    private void PopulateFilteredEnumChips()
    {
        if (_organizerChipsHost is null) return;
        _organizerChipsHost.Children.Clear();
        _organizerChipSlots.Clear();
        _organizerQuickValues.Clear();
        string q = (_organizerEnumQuery ?? "").Trim();
        string normQ = TextKey.Normalize(q);
        var filtered = string.IsNullOrEmpty(q)
            ? _organizerAllCandidates.Take(8)
            : _organizerAllCandidates.Where(v => v.Label.Contains(q, StringComparison.OrdinalIgnoreCase)
                || v.Id.Contains(q, StringComparison.OrdinalIgnoreCase)
                || (v.Dimension == TagOrganizerDimension.ObjectElement && ObjectElementTaxonomy.MatchesQuery(v.Id, q, normQ))).Take(8);
        _organizerQuickValues.AddRange(filtered);
        for (int i = 0; i < _organizerQuickValues.Count; i++)
            AddQuickChipButton(_organizerQuickValues[i], i + 1, isNeutralRating: false);
        MeasureOrganizerChips();
        RefreshTagOrganizerStatusAndTriStates();
        UpdateTagOrganizerLayout(_lastTagOrganizerWidth > 0 ? _lastTagOrganizerWidth : Workspace.ActualWidth);
    }

    private void ApplyOrganizerGlassInputResources(FrameworkElement input)
    {
        input.Resources["TextControlBackground"] = _organizerBrushes.Card;
        input.Resources["TextControlBackgroundPointerOver"] = _organizerBrushes.CardHover;
        input.Resources["TextControlBackgroundFocused"] = _organizerBrushes.Card;
        input.Resources["TextControlBorderBrush"] = _organizerBrushes.Border;
        input.Resources["TextControlBorderBrushPointerOver"] = _organizerBrushes.BorderHover;
        input.Resources["TextControlForeground"] = _organizerBrushes.TextPrimary;
        input.Resources["TextControlForegroundPointerOver"] = _organizerBrushes.TextPrimary;
        input.Resources["TextControlForegroundFocused"] = _organizerBrushes.TextPrimary;
        input.Resources["TextControlPlaceholderForeground"] = _organizerBrushes.TextSecondary;
        input.Resources["TextControlPlaceholderForegroundPointerOver"] = _organizerBrushes.TextSecondary;
        input.Resources["TextControlPlaceholderForegroundFocused"] = _organizerBrushes.TextSecondary;
    }

    private static Style? TryGetOrganizerGlassStyle(string key) =>
        Application.Current.Resources.TryGetValue(key, out var value) ? value as Style : null;

    private AutoSuggestBox CreateOrganizerSuggestBox(double width, string placeholder)
    {
        var compactStyle = TryGetOrganizerGlassStyle("GlassCompactTextBoxStyle");
        var box = new AutoSuggestBox
        {
            Width = width,
            Height = 32,
            MinHeight = 32,
            FontSize = 12,
            CornerRadius = new CornerRadius(6),
            Background = _organizerBrushes.Card,
            BorderBrush = _organizerBrushes.Border,
            Foreground = _organizerBrushes.TextPrimary,
            PlaceholderText = placeholder,
            VerticalAlignment = VerticalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center
        };
        if (compactStyle is not null)
            box.TextBoxStyle = compactStyle;
        ApplyOrganizerGlassInputResources(box);
        box.TextChanged += (sender, args) =>
        {
            if (args.Reason != AutoSuggestionBoxTextChangeReason.UserInput) return;
            string q = (sender.Text ?? "").Trim();
            var dim = _tagOrganizer.Dimension;
            var matches = _organizerAllCandidates
                .Where(v => string.IsNullOrEmpty(q)
                    || v.Label.Contains(q, StringComparison.OrdinalIgnoreCase)
                    || v.Id.Contains(q, StringComparison.OrdinalIgnoreCase))
                .Take(12)
                .Select(v => v.Count > 0 || dim == TagOrganizerDimension.WorkCharacter ? $"{v.Label} · {v.Count:N0}" : v.Label)
                .ToList();
            if (dim == TagOrganizerDimension.CustomTag && q.Length > 0
                && !_organizerAllCandidates.Any(v => string.Equals(v.Label, q, StringComparison.OrdinalIgnoreCase)))
            {
                _organizerPendingCreateRawName = q;
                _organizerPendingCreateLabel = UiText.Format($"新建「{q}」");
                matches.Add(_organizerPendingCreateLabel);
            }
            else
            {
                _organizerPendingCreateLabel = null;
                _organizerPendingCreateRawName = null;
            }
            sender.ItemsSource = matches;
        };
        box.SuggestionChosen += (sender, args) =>
        {
            if (args.SelectedItem is string chosen)
            {
                sender.Text = string.Equals(chosen, _organizerPendingCreateLabel, StringComparison.Ordinal)
                    ? (_organizerPendingCreateRawName ?? chosen)
                    : StripOrganizerCountSuffix(chosen);
            }
        };
        box.QuerySubmitted += async (sender, args) =>
        {
            string raw = (args.ChosenSuggestion as string) ?? args.QueryText ?? "";
            raw = raw.Trim();
            if (raw.Length == 0) return;
            var resolved = ResolveSubmittedOrganizerValue(raw);
            if (resolved is null) return;
            sender.Text = "";
            await HandleOrganizerQuickValueClickAsync(resolved);
        };
        return box;
    }

    private static string StripOrganizerCountSuffix(string label)
    {
        int idx = label.LastIndexOf(" · ", StringComparison.Ordinal);
        return idx > 0 ? label[..idx] : label;
    }

    private TagOrganizerValue? ResolveSubmittedOrganizerValue(string raw)
    {
        var dim = _tagOrganizer.Dimension;
        string cleaned = string.Equals(raw, _organizerPendingCreateLabel, StringComparison.Ordinal)
            ? (_organizerPendingCreateRawName ?? "").Trim()
            : StripOrganizerCountSuffix(raw).Trim();
        if (dim == TagOrganizerDimension.CustomTag)
        {
            string normId = TagOrganizerTaxonomy.CustomTagId(cleaned);
            var existing = _organizerAllCandidates.FirstOrDefault(v =>
                string.Equals(v.Id, normId, StringComparison.Ordinal)
                || string.Equals(v.Label, cleaned, StringComparison.OrdinalIgnoreCase));
            if (existing is not null) return existing;
            if (cleaned.Length == 0 || normId.Length == 0) return null;
            return TagOrganizerTaxonomy.CreateCustomTagValue(cleaned);
        }
        return _organizerAllCandidates.FirstOrDefault(v =>
            string.Equals(v.Label, cleaned, StringComparison.OrdinalIgnoreCase)
            || string.Equals(v.Id, cleaned, StringComparison.OrdinalIgnoreCase));
    }

    private void AddQuickChipButton(TagOrganizerValue value, int shortcutDigit, bool isNeutralRating)
    {
        if (_organizerChipsHost is null) return;
        var btn = new Button
        {
            Content = $"{shortcutDigit} {value.Label}",
            Height = 32,
            MinHeight = 32,
            Padding = new Thickness(10, 0, 10, 0),
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            FontSize = 12,
            Background = _organizerBrushes.Card,
            BorderBrush = _organizerBrushes.Border,
            Foreground = _organizerBrushes.TextPrimary,
            Tag = shortcutDigit,
            VerticalAlignment = VerticalAlignment.Center
        };
        ApplyOrganizerGlassButtonResources(btn);
        if (isNeutralRating)
            ToolTipService.SetToolTip(btn, UiText.Format($"按 {shortcutDigit} 设为「{value.Label}」"));
        else
            ToolTipService.SetToolTip(btn, UiText.Format($"快捷键 {shortcutDigit} · {value.Label}"));
        var captured = value;
        btn.Click += async (_, _) => await HandleOrganizerQuickValueClickAsync(captured);
        _organizerChipsHost.Children.Add(btn);
        _organizerChipSlots.Add((btn, value));
    }

    private Button CreateOrganizerObjectScanButton()
    {
        string label = UiText.Get("识别物体/元素");
        string tip = UiText.Get("当前尚无物体/元素识别结果，点击执行本地离线识别。");
        var btn = new Button
        {
            Style = TryGetOrganizerGlassStyle("GlassPrimaryButtonStyle")
                ?? TryGetOrganizerGlassStyle("GlassCompactButtonStyle"),
            Height = 32,
            MinHeight = 32,
            Padding = new Thickness(12, 0, 12, 0),
            CornerRadius = new CornerRadius(6),
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6,
                Children =
                {
                    new FontIcon { Glyph = "\uE721", FontSize = 12, VerticalAlignment = VerticalAlignment.Center },
                    new TextBlock { Text = label, FontSize = 12, VerticalAlignment = VerticalAlignment.Center }
                }
            }
        };
        ToolTipService.SetToolTip(btn, tip);
        AutomationProperties.SetName(btn, label);
        btn.Click += async (_, _) =>
        {
            try
            {
                await RunOrganizerObjectElementScanAsync();
            }
            catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or ObjectDisposedException)
            {
                System.Diagnostics.Debug.WriteLine($"Organizer object scan skipped during teardown: 0x{ex.HResult:X8} {ex.Message}");
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Organizer object scan failed: {ex}");
                if (CanTouchUi && IsLoaded && !App.Current.IsExiting && XamlRoot is not null)
                {
                    try
                    {
                        ShowClassificationNotice(UiText.Format($"物体与元素识别失败。{FormatLocalVisionErrorDetail(ex)}"));
                    }
                    catch (Exception notifyEx) when (notifyEx is System.Runtime.InteropServices.COMException or ObjectDisposedException)
                    {
                        System.Diagnostics.Debug.WriteLine($"Organizer object scan notice skipped: 0x{notifyEx.HResult:X8} {notifyEx.Message}");
                    }
                }
            }
        };
        return btn;
    }

    private async Task RunOrganizerObjectElementScanAsync()
    {
        if (_runningLocalVision || _organizerOperationRunning || !CanTouchUi || !IsLoaded || App.Current.IsExiting || XamlRoot is null)
            return;
        await OpenVisualObjectScanDialogAsync();
        if (!CanTouchUi || !IsLoaded || App.Current.IsExiting || XamlRoot is null)
            return;
        if (_tagOrganizer.IsActive)
        {
            RefreshTagOrganizerBar();
            RefreshRealizedOrganizerCards();
        }
    }

    private void MeasureOrganizerChips()
    {
        var infinite = new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity);
        _organizerLeadingInputHost?.Measure(infinite);
        _organizerChipWidths = new double[_organizerChipSlots.Count];
        for (int i = 0; i < _organizerChipSlots.Count; i++)
        {
            var btn = _organizerChipSlots[i].Button;
            var prev = btn.Visibility;
            btn.Visibility = Visibility.Visible;
            btn.Measure(infinite);
            _organizerChipWidths[i] = Math.Ceiling(btn.DesiredSize.Width);
            btn.Visibility = prev;
        }
    }

    private void UpdateTagOrganizerLayout(double width)
    {
        if (!_tagOrganizer.IsActive || _tagOrganizerCard is null || width <= 0) return;
        _lastTagOrganizerWidth = width;

        bool collapseDims = TagOrganizerLayout.ShouldCollapseDimensions(width, UiText.IsEnglish);
        if (_organizerDimensionStrip is not null)
            _organizerDimensionStrip.Visibility = collapseDims ? Visibility.Collapsed : Visibility.Visible;
        if (_organizerDimensionDropdown is not null)
            _organizerDimensionDropdown.Visibility = collapseDims ? Visibility.Visible : Visibility.Collapsed;
        if (_organizerStatusText is not null)
            _organizerStatusText.Visibility = TagOrganizerLayout.ShouldHideStatusText(width) ? Visibility.Collapsed : Visibility.Visible;

        if (_organizerChipsHost is null || _organizerChipSlots.Count == 0) return;
        double leadingWidth = _organizerLeadingInputHost is { Children.Count: > 0 } lead
            ? (lead.DesiredSize.Width > 0 ? lead.DesiredSize.Width : (_tagOrganizer.Dimension == TagOrganizerDimension.WorkCharacter ? 246 : 206))
            : 0;
        double moreWidth = _organizerMoreButton?.Visibility == Visibility.Visible ? 64 : 0;
        double available = Math.Max(0, width - 58 - leadingWidth);
        int visibleCount = TagOrganizerLayout.ComputeVisibleChipCount(available, _organizerChipWidths, moreWidth);
        for (int i = 0; i < _organizerChipSlots.Count; i++)
            _organizerChipSlots[i].Button.Visibility = i < visibleCount ? Visibility.Visible : Visibility.Collapsed;
        if (_organizerMoreButton is not null && visibleCount < _organizerChipSlots.Count)
            _organizerMoreButton.Visibility = Visibility.Visible;
    }

    private void RefreshTagOrganizerStatusAndTriStates()
    {
        if (!_tagOrganizer.IsActive) return;
        var summary = ComputeOrganizerSelectionSummary(out var expanded);
        if (_organizerStatusText is not null)
            _organizerStatusText.Text = TagOrganizerState.FormatStatusText(
                _tagOrganizer.Mode, summary.DirectCount, expanded.Length, _tagOrganizer.ActiveBrushTarget);

        bool isMultiMode = _tagOrganizer.Mode == TagOrganizerMode.MultiSelect;
        bool isMultiDim = TagOrganizerTaxonomy.IsMultiValue(_tagOrganizer.Dimension);
        Dictionary<Guid, HashSet<string>>? setLookup = null;
        if (_tagOrganizer.Dimension == TagOrganizerDimension.WallpaperSet && expanded.Length > 0)
        {
            var store = ViewModel.GetWallpaperSetsStore();
            setLookup = store.ManualFolders.ToDictionary(
                f => f.Id,
                f => f.Wallpapers.Select(w => w.Key).ToHashSet(StringComparer.OrdinalIgnoreCase));
        }

        bool anyContentChanged = false;
        for (int i = 0; i < _organizerChipSlots.Count; i++)
        {
            var (btn, val) = _organizerChipSlots[i];
            int digit = i + 1;
            bool isBrushActive = !isMultiMode && _tagOrganizer.ActiveBrushTarget is { } active && string.Equals(active.Id, val.Id, StringComparison.OrdinalIgnoreCase);

            string prefix = "";
            bool hasSomeOrAll = false;
            if (isMultiMode && isMultiDim && expanded.Length > 0)
            {
                int matched = 0;
                foreach (var wp in expanded)
                    if (ViewModel.WallpaperHasOrganizerValue(wp, val, setLookup)) matched++;
                var tri = TagOrganizerState.ComputeTriState(matched, expanded.Length);
                prefix = TagOrganizerState.TriStatePrefix(tri);
                hasSomeOrAll = tri != TagOrganizerChipTriState.None;
            }
            string nextContent = $"{digit} {prefix}{val.Label}";
            if (!string.Equals(btn.Content as string, nextContent, StringComparison.Ordinal))
            {
                btn.Content = nextContent;
                anyContentChanged = true;
            }
            btn.IsEnabled = !isMultiMode || expanded.Length > 0 || val.IsRestoreRating;

            if (isBrushActive || (hasSomeOrAll && val.Dimension != TagOrganizerDimension.Rating))
            {
                btn.Background = _organizerBrushes.CardOn;
                btn.BorderBrush = _organizerBrushes.BorderHover;
                btn.Foreground = _organizerBrushes.TextPrimary;
            }
            else
            {
                btn.Background = _organizerBrushes.Card;
                btn.BorderBrush = _organizerBrushes.Border;
                btn.Foreground = _organizerBrushes.TextPrimary;
            }
        }
        if (anyContentChanged)
        {
            MeasureOrganizerChips();
            UpdateTagOrganizerLayout(_lastTagOrganizerWidth > 0 ? _lastTagOrganizerWidth : Workspace.ActualWidth);
        }
    }

    private (int FolderCount, int DirectCount) ComputeOrganizerSelectionSummary(out WallpaperInfo[] expanded)
    {
        var entries = SelectedGalleryEntries();
        expanded = ResolveGalleryPlaylistSelection(entries).Wallpapers;
        int folders = entries.Count(e => e.Folder is not null);
        int direct = entries.Length - folders;
        return (folders, direct);
    }

    private void OrganizerMoreButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement anchor) return;
        var menu = UiFlyouts.CreateMenu(FlyoutPlacementMode.BottomEdgeAlignedRight);
        var dim = _tagOrganizer.Dimension;

        // Include any right-overflowed quick values first so narrow windows keep full access.
        var overflowed = _organizerChipSlots.Where(s => s.Button.Visibility == Visibility.Collapsed).ToArray();
        if (overflowed.Length > 0)
        {
            foreach (var (_, val) in overflowed)
            {
                var captured = val;
                var item = new MenuFlyoutItem { Text = val.Label };
                item.Click += async (_, _) => await HandleOrganizerQuickValueClickAsync(captured);
                menu.Items.Add(item);
            }
            menu.Items.Add(new MenuFlyoutSeparator());
        }

        if (dim == TagOrganizerDimension.Style)
        {
            foreach (var (groupName, ids) in TagOrganizerTaxonomy.StyleGroups)
            {
                var sub = new MenuFlyoutSubItem { Text = UiText.Get(groupName) };
                foreach (string id in ids)
                {
                    if (!VisualStyleTaxonomy.TryGet(FacetKind.StyleScale, id, out var def)) continue;
                    var val = new TagOrganizerValue(dim, def.Id, UiText.Get(def.Name), StyleId: def.Id, Group: groupName);
                    var item = new MenuFlyoutItem { Text = val.Label };
                    item.Click += async (_, _) => await HandleOrganizerQuickValueClickAsync(val);
                    sub.Items.Add(item);
                }
                menu.Items.Add(sub);
            }
        }
        else if (dim == TagOrganizerDimension.CustomTag)
        {
            foreach (var group in TagOrganizerTaxonomy.StandardCustomTagGroups)
            {
                var sub = new MenuFlyoutSubItem { Text = UiText.Get(group.GroupName) };
                foreach (string tag in group.Tags)
                {
                    var val = TagOrganizerTaxonomy.CreateCustomTagValue(tag, group: group.GroupName);
                    var item = new MenuFlyoutItem { Text = tag };
                    item.Click += async (_, _) => await HandleOrganizerQuickValueClickAsync(val);
                    sub.Items.Add(item);
                }
                menu.Items.Add(sub);
            }
        }
        else
        {
            foreach (var val in _organizerAllCandidates)
            {
                var captured = val;
                var item = new MenuFlyoutItem { Text = val.Count > 0 ? $"{val.Label} · {val.Count:N0}" : val.Label };
                item.Click += async (_, _) => await HandleOrganizerQuickValueClickAsync(captured);
                menu.Items.Add(item);
            }
        }

        if (menu.Items.Count > 0) menu.ShowAt(anchor);
    }

    private async Task HandleOrganizerQuickValueClickAsync(TagOrganizerValue value)
    {
        if (value.IsRestoreRating)
        {
            await ApplyOrganizerValueToSelectionAsync(value);
            return;
        }
        if (_tagOrganizer.Mode == TagOrganizerMode.Brush)
        {
            _tagOrganizer.ActiveBrushTarget = value;
            _tagOrganizer.AddRecent(value.Dimension, value);
            RefreshTagOrganizerBar();
            RefreshRealizedOrganizerCards();
            return;
        }
        await ApplyOrganizerValueToSelectionAsync(value);
    }

    private async Task HandleTagOrganizerItemClickAsync(WallpaperGalleryEntry entry)
    {
        if (_organizerOperationRunning) return;
        if (entry.Folder is { } folder)
        {
            bool shiftDown = (InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift) & CoreVirtualKeyStates.Down) != 0;
            if (!shiftDown)
            {
                UiSoundService.Shared.Play(UiSoundCue.Tap);
                OpenClassificationFolder(folder);
                return;
            }
            if (_tagOrganizer.ActiveBrushTarget is not { } target)
            {
                ShowToastNotification(UiText.Get("标签整理"), UiText.Get("请先在上方选择画笔目标值。"));
                return;
            }
            var folderWalls = ResolveGalleryPlaylistSelection([entry]).Wallpapers;
            if (folderWalls.Length == 0 || XamlRoot is null) return;
            var confirm = new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = UiText.Get("批量应用到文件夹"),
                Content = new TextBlock
                {
                    Text = TagOrganizerState.FormatFolderBrushConfirm(folder.Name, folderWalls.Length, target.Label),
                    TextWrapping = TextWrapping.Wrap
                },
                PrimaryButtonText = UiText.Get("应用"),
                CloseButtonText = UiText.Get("取消"),
                DefaultButton = ContentDialogButton.Close
            };
            FitBatchDialog(confirm);
            if (await TryShowContentDialogAsync(confirm) != ContentDialogResult.Primary) return;
            await ApplyOrganizerValueToWallpapersAsync(folderWalls, folderCount: 1, target, isBrush: true);
            return;
        }

        if (entry.Wallpaper is not { } wp) return;
        if (_tagOrganizer.Mode != TagOrganizerMode.Brush) return;
        if (_tagOrganizer.ActiveBrushTarget is not { } brushVal)
        {
            ShowToastNotification(UiText.Get("标签整理"), UiText.Get("请先在上方选择画笔目标值。"));
            return;
        }
        await ApplyOrganizerValueToWallpapersAsync([wp], folderCount: 0, brushVal, isBrush: true);
    }

    private async Task ApplyOrganizerValueToSelectionAsync(TagOrganizerValue value)
    {
        var (folderCount, _) = ComputeOrganizerSelectionSummary(out var expanded);
        if (expanded.Length == 0)
        {
            ShowToastNotification(UiText.Get("标签整理"), UiText.Get("请先选择壁纸或文件夹。"));
            return;
        }
        await ApplyOrganizerValueToWallpapersAsync(expanded, folderCount, value, isBrush: false);
    }

    private async Task ApplyOrganizerValueToWallpapersAsync(
        WallpaperInfo[] targets,
        int folderCount,
        TagOrganizerValue value,
        bool isBrush)
    {
        if (_organizerOperationRunning || targets.Length == 0) return;
        _organizerOperationRunning = true;
        try
        {
            bool add = true;
            if (!isBrush && TagOrganizerTaxonomy.IsMultiValue(value.Dimension) && !value.IsRestoreRating)
            {
                int matched = targets.Count(w => ViewModel.WallpaperHasOrganizerValue(w, value));
                var tri = TagOrganizerState.ComputeTriState(matched, targets.Length);
                add = TagOrganizerState.ShouldAddOnClick(tri);
            }

            if (value.Dimension == TagOrganizerDimension.Rating && value.Rating is { } rating && rating < ArchiveRating.Adult)
            {
                int matureCount = targets.Count(w => w.RawWorkshopRating == WallpaperContentRating.Mature);
                if (matureCount > 0 && !(isBrush && _tagOrganizer.BrushMatureDowngradeConfirmed))
                {
                    if (!await ConfirmOrganizerMatureDowngradeAsync(matureCount, isBrush))
                        return;
                }
            }

            int changed = value.Dimension switch
            {
                TagOrganizerDimension.Rating => value.IsRestoreRating
                    ? ViewModel.SetWallpapersArchiveRating(targets, null, null, recordUndo: true)
                    : ViewModel.SetWallpapersArchiveRatingTier(
                        targets,
                        new RatingTier(
                            value.Label,
                            value.RatingFlags ?? WallpaperContentRatings.ToFilterFlag(value.Rating!.Value),
                            value.Rating!.Value),
                        RatingSource.Manual,
                        recordUndo: true),
                TagOrganizerDimension.Style => ViewModel.ApplyOrganizerStyleScale(targets, value.StyleId!, add, recordUndo: true, refreshFilter: false),
                TagOrganizerDimension.WallpaperSet => ViewModel.ApplyOrganizerWallpaperSetMutation(targets, value.SetId!.Value, value.Label, add, recordUndo: true),
                _ => ViewModel.ApplyOrganizerTagMutation(targets, value, add, recordUndo: true, refreshFilter: false)
            };

            if (changed <= 0) return;
            _tagOrganizer.AddRecent(value.Dimension, value);
            if (value.Dimension == TagOrganizerDimension.WallpaperSet)
            {
                _wallpaperSetsView?.ReloadFromDisk();
                RefreshPinnedSavedViews(force: true);
            }

            string valueLabel = value.IsRestoreRating ? UiText.Get("工坊原分级") : value.Label;
            foreach (var wp in targets)
            {
                string id = MainViewModel.OrganizerIdentityOf(wp);
                bool stillMatches = ViewModel.WallpaperMatchesCurrentOrganizerScope(wp);
                string cardLabel = value.Dimension == TagOrganizerDimension.Rating
                    ? RatingLabels.Name(wp.EffectiveArchiveRating)
                    : valueLabel;
                _tagOrganizer.RecordModified(id, stillMatches, cardLabel, wasRemoved: !add, dimension: value.Dimension);
            }

            UiSoundService.Shared.Play(UiSoundCue.Confirm);
            RefreshRealizedOrganizerCards();
            RefreshTagOrganizerBar();

            string message = TagOrganizerState.FormatActionToast(changed, folderCount, valueLabel, add);
            long? undoToken = ViewModel.UndoManager.PeekToken;
            if (undoToken is { } token)
            {
                ShowToastNotification(UiText.Get("标签整理"), message, UiText.Get("撤销"), () =>
                {
                    if (ViewModel.UndoManager.MatchesTop(token)) PerformUndo();
                });
            }
            else
            {
                ShowToastNotification(UiText.Get("标签整理"), message);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            UiSoundService.Shared.Play(UiSoundCue.SoftBack);
            ShowToastNotification(UiText.Get("标签整理失败"), ex.Message);
        }
        finally
        {
            _organizerOperationRunning = false;
        }
    }

    private async Task<bool> ConfirmOrganizerMatureDowngradeAsync(int matureCount, bool isBrush)
    {
        if (XamlRoot is null) return false;
        var panel = new StackPanel { Spacing = 10 };
        panel.Children.Add(new TextBlock
        {
            Text = TagOrganizerState.FormatMatureDowngradePrompt(matureCount),
            TextWrapping = TextWrapping.Wrap
        });
        CheckBox? suppressCheck = null;
        if (isBrush)
        {
            suppressCheck = new CheckBox
            {
                Content = UiText.Get("本次整理不再提示"),
                IsChecked = true
            };
            panel.Children.Add(suppressCheck);
        }
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = UiText.Get("覆盖工坊 Mature 标记"),
            Content = panel,
            PrimaryButtonText = UiText.Get("覆盖"),
            CloseButtonText = UiText.Get("取消"),
            DefaultButton = ContentDialogButton.Close
        };
        FitBatchDialog(dialog);
        var result = await TryShowContentDialogAsync(dialog);
        if (result != ContentDialogResult.Primary) return false;
        if (isBrush && suppressCheck?.IsChecked == true)
            _tagOrganizer.BrushMatureDowngradeConfirmed = true;
        return true;
    }

    private void SyncOrganizerPendingAfterUndo()
    {
        foreach (var entry in WallpaperList.Items.OfType<WallpaperGalleryEntry>())
        {
            if (entry.Wallpaper is not { } wp) continue;
            string id = MainViewModel.OrganizerIdentityOf(wp);
            if (!_tagOrganizer.IsModified(id) && !_tagOrganizer.IsPendingRemoval(id, out _)) continue;
            bool matches = ViewModel.WallpaperMatchesCurrentOrganizerScope(wp);
            string label = TagOrganizerState.FormatDimensionMeta(_tagOrganizer.Dimension, ViewModel.GetOrganizerLabels(wp, _tagOrganizer.Dimension));
            _tagOrganizer.SyncPendingRemoval(id, matches, label, dimension: _tagOrganizer.Dimension);
        }
    }

    private bool IsOrganizerBrushHoverEligible(WallpaperGalleryEntry entry) =>
        _tagOrganizer.IsActive
        && _tagOrganizer.Mode == TagOrganizerMode.Brush
        && entry.Folder is null
        && entry.Wallpaper is not null
        && _tagOrganizer.ActiveBrushTarget is not null;

    private TagOrganizerCardDisplay? BuildOrganizerCardDisplay(
        WallpaperGalleryEntry entry,
        bool isBrushHovered,
        IReadOnlyDictionary<string, List<string>>? setNamesByKey = null)
    {
        if (!_tagOrganizer.IsActive) return null;
        if (entry.Folder is { } folder)
        {
            return new TagOrganizerCardDisplay(
                folder.ShortCountLabel,
                IsEmpty: false,
                IsModified: false,
                IsPendingRemoval: false,
                PendingRemovalLabel: null,
                IsBrushHovered: false,
                BrushHoverLabel: null);
        }
        if (entry.Wallpaper is not { } wp) return null;
        string id = MainViewModel.OrganizerIdentityOf(wp);
        var labels = ViewModel.GetOrganizerLabels(wp, _tagOrganizer.Dimension, setNamesByKey);
        string meta = TagOrganizerState.FormatDimensionMeta(_tagOrganizer.Dimension, labels);
        bool isPending = _tagOrganizer.IsPendingRemoval(id, out var pendingLabel, out bool pendingWasRemoved);
        bool isMod = _tagOrganizer.IsModified(id);
        string? hoverLabel = isBrushHovered && _tagOrganizer.ActiveBrushTarget is { } bt ? bt.Label : null;
        return new TagOrganizerCardDisplay(
            meta,
            IsEmpty: labels.Length == 0,
            IsModified: isMod,
            IsPendingRemoval: isPending,
            PendingRemovalLabel: pendingLabel,
            IsBrushHovered: isBrushHovered && hoverLabel is not null,
            BrushHoverLabel: hoverLabel,
            PendingRemovalWasRemoved: pendingWasRemoved);
    }

    private void RefreshRealizedOrganizerCards()
    {
        if (WallpaperList?.ItemsPanelRoot is not { } panel) return;
        Dictionary<string, List<string>>? setNames = _tagOrganizer.IsActive && _tagOrganizer.Dimension == TagOrganizerDimension.WallpaperSet
            ? ViewModel.BuildManualSetNamesByWallpaperKey()
            : null;
        foreach (var child in panel.Children)
        {
            if (child is GridViewItem { Content: WallpaperGalleryEntry entry, ContentTemplateRoot: WallpaperItem item })
                item.SetOrganizerDisplay(_tagOrganizer.IsActive ? BuildOrganizerCardDisplay(entry, isBrushHovered: false, setNames) : null);
        }
    }
}
