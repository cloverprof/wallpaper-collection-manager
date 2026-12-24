using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Media;
using WallArchivist.Classification;
using WallArchivist.Services;

namespace WallArchivist.Views;

public sealed partial class MainPage
{
    private SolidColorBrush? _sharedTransparentBrush;
    private SolidColorBrush SharedTransparentBrush => _sharedTransparentBrush ??= new(Microsoft.UI.Colors.Transparent);
    private string _lastFilterStripSignature = "";

    private void InvalidateFilterStrip()
    {
        _lastFilterStripSignature = "";
        if (IsLoaded && ActiveFilterStrip is not null)
            UpdateActiveFilterStrip();
    }

    private bool HasAnyActiveFilter()
    {
        if (ViewModel.GeneralSceneryOnly) return true;
        if (ViewModel.AgeRatings != WallpaperRatingFilter.All) return true;
        if (_searchChips.HasCommitted || !string.IsNullOrWhiteSpace(ViewModel.SearchText)) return true;
        if (ViewModel.MissingCharacterOnly || ViewModel.UnclassifiedOnly || ViewModel.WorkshopFavoriteFilter is not null || ViewModel.ThemeCachedOnly) return true;
        return false;
    }

    private void UpdateActiveFilterStrip()
    {
        if (ActiveFilterStrip is null || ActiveFilterChipsPanel is null) return;
        if (ViewModel.IsLoading || WallpaperSetsHost.Visibility == Visibility.Visible)
        {
            if (ActiveFilterStrip.Visibility != Visibility.Collapsed)
                ActiveFilterStrip.Visibility = Visibility.Collapsed;
            UpdateSmartSetSaveHost(canSave: false);
            return;
        }

        bool sceneryOnly = ViewModel.GeneralSceneryOnly;
        bool nonDefaultRatings = !sceneryOnly && ViewModel.AgeRatings != WallpaperRatingFilter.All;
        var committedSearch = _searchChips.CommittedTokens;
        bool hasCommittedSearch = committedSearch.Count > 0;
        bool hasDraftSearch = !string.IsNullOrWhiteSpace(ViewModel.SearchText);
        bool missingChar = !sceneryOnly && ViewModel.MissingCharacterOnly;
        bool unclassified = !sceneryOnly && ViewModel.UnclassifiedOnly;
        bool workshopFav = !sceneryOnly && ViewModel.WorkshopFavoriteFilter is not null;
        bool themeCached = !sceneryOnly && ViewModel.ThemeCachedOnly;
        var sortRules = ViewModel.GallerySortRules;
        bool hasCustomSort = sortRules.Count > 0;
        bool hasAnyFilter = sceneryOnly || nonDefaultRatings || hasCommittedSearch || hasDraftSearch || missingChar || unclassified || workshopFav || themeCached;

        if (!hasAnyFilter && !hasCustomSort)
        {
            if (ActiveFilterStrip.Visibility != Visibility.Collapsed)
                ActiveFilterStrip.Visibility = Visibility.Collapsed;
            if (_lastFilterStripSignature.Length > 0)
            {
                _lastFilterStripSignature = "";
                ActiveFilterChipsPanel.Children.Clear();
            }
            UpdateSmartSetSaveHost(canSave: false);
            return;
        }

        bool canSaveSmartSet = !sceneryOnly
            && (nonDefaultRatings || hasCommittedSearch || missingChar || unclassified || workshopFav || themeCached || hasCustomSort);
        UpdateSmartSetSaveHost(canSaveSmartSet);

        string sortSig = hasCustomSort
            ? string.Join(",", sortRules.Select(r => $"{(int)r.Field}:{(r.Descending ? 1 : 0)}"))
            : "";
        string committedSig = hasCommittedSearch ? string.Join("\u001F", committedSearch) : "";
        string signature = $"{(UiText.IsEnglish ? 1 : 0)}|{ThemeService.Active.Current.Theme.Id}|{(sceneryOnly ? 1 : 0)}|{(int)ViewModel.AgeRatings}|{committedSig}|{(hasAnyFilter ? 1 : 0)}|{(missingChar ? 1 : 0)}|{(unclassified ? 1 : 0)}|{(workshopFav ? 1 : 0)}|{(themeCached ? 1 : 0)}|{sortSig}";

        ActiveFilterStrip.Visibility = Visibility.Visible;
        if (signature == _lastFilterStripSignature) return;
        _lastFilterStripSignature = signature;

        ActiveFilterChipsPanel.Children.Clear();

        if (sceneryOnly)
        {
            ActiveFilterChipsPanel.Children.Add(BuildFilterChip(
                UiText.Get("大众级风景"),
                UiText.Get("大众级风景"),
                () => SetGeneralSceneryOnly(false)));
        }

        if (nonDefaultRatings)
        {
            string ratingSummary = FormatCompactRatings(ViewModel.AgeRatings);
            string label = UiText.Format($"分级：{ratingSummary}");
            ActiveFilterChipsPanel.Children.Add(BuildFilterChip(
                label,
                label,
                () =>
                {
                    ViewModel.AgeRatings = WallpaperRatingFilter.All;
                    RefreshAgeRatingFilters();
                    UpdateUI(resetScroll: true);
                }));
        }

        if (hasCommittedSearch)
        {
            foreach (string token in committedSearch)
            {
                string display = SearchChipState.FormatDisplayValue(token, out bool isNegated);
                string trimmed = display.Length > 22 ? display[..21] + "…" : display;
                string label = isNegated ? UiText.Format($"排除：{trimmed}") : UiText.Format($"搜索：{trimmed}");
                string tooltip = isNegated ? UiText.Format($"排除：{display}") : UiText.Format($"搜索：{display}");
                string captured = token;
                ActiveFilterChipsPanel.Children.Add(BuildFilterChip(
                    label,
                    tooltip,
                    () => RemoveCommittedSearchChip(captured)));
            }
        }

        if (unclassified)
        {
            string label = UiText.Get("未归类作品");
            ActiveFilterChipsPanel.Children.Add(BuildFilterChip(
                label,
                label,
                () =>
                {
                    UnclassifiedOnlyToggle.IsChecked = false;
                    ViewModel.UnclassifiedOnly = false;
                    UpdateUI(resetScroll: true);
                }));
        }

        if (missingChar)
        {
            string label = UiText.Get("缺角色");
            ActiveFilterChipsPanel.Children.Add(BuildFilterChip(
                label,
                label,
                () =>
                {
                    MissingCharacterToggle.IsChecked = false;
                    ViewModel.MissingCharacterOnly = false;
                    UpdateUI(resetScroll: true);
                }));
        }

        if (workshopFav)
        {
            string label = UiText.Get("WE 收藏");
            ActiveFilterChipsPanel.Children.Add(BuildFilterChip(
                label,
                label,
                () =>
                {
                    WorkshopFavoritesToggle.IsChecked = false;
                    ViewModel.SetWorkshopFavoriteFilter(null);
                    UpdateUI(resetScroll: true);
                }));
        }

        if (themeCached)
        {
            string label = UiText.Get("仅有主题缓存");
            ActiveFilterChipsPanel.Children.Add(BuildFilterChip(
                label,
                label,
                () =>
                {
                    ThemeCachedOnlyToggle.IsChecked = false;
                    ViewModel.ThemeCachedOnly = false;
                    UpdateUI(resetScroll: true);
                }));
        }

        if (hasCustomSort)
        {
            ActiveFilterChipsPanel.Children.Add(BuildSortChip(sortRules));
        }

        if (hasAnyFilter)
        {
            var reset = new Button
            {
                Content = UiText.Get("清空筛选"),
                Height = 26,
                Padding = new Thickness(8, 0, 8, 0),
                CornerRadius = new CornerRadius(13),
                FontSize = 12,
                Background = SharedTransparentBrush,
                BorderThickness = new Thickness(0),
                Foreground = ThemeService.Brush("PrimaryBrush")
            };
            ToolTipService.SetToolTip(reset, UiText.Get("清除全部筛选条件并恢复默认年龄分级"));
            AutomationProperties.SetName(reset, UiText.Get("清空筛选"));
            reset.Click += (_, _) => ResetAllActiveFilters();
            ActiveFilterChipsPanel.Children.Add(reset);
        }
    }

    private void ResetAllActiveFilters()
    {
        _searchDebounceTimer?.Stop();
        bool wasScenery = ViewModel.GeneralSceneryOnly;
        if (wasScenery)
        {
            _searchBeforeSceneryMode = "";
            SetGeneralSceneryOnly(false);
        }
        bool changed = false;
        if (ViewModel.AgeRatings != WallpaperRatingFilter.All)
        {
            ViewModel.AgeRatings = WallpaperRatingFilter.All;
            RefreshAgeRatingFilters();
            changed = true;
        }
        if (HasActiveSearchQuery)
        {
            ClearAllSearchState(updateUi: false);
            changed = true;
        }
        if (ViewModel.UnclassifiedOnly)
        {
            UnclassifiedOnlyToggle.IsChecked = false;
            ViewModel.UnclassifiedOnly = false;
            changed = true;
        }
        if (ViewModel.MissingCharacterOnly)
        {
            MissingCharacterToggle.IsChecked = false;
            ViewModel.MissingCharacterOnly = false;
            changed = true;
        }
        if (ViewModel.WorkshopFavoriteFilter is not null)
        {
            WorkshopFavoritesToggle.IsChecked = false;
            ViewModel.SetWorkshopFavoriteFilter(null);
            changed = true;
        }
        if (ViewModel.ThemeCachedOnly)
        {
            ThemeCachedOnlyToggle.IsChecked = false;
            ViewModel.ThemeCachedOnly = false;
            changed = true;
        }
        if (changed) UpdateUI(resetScroll: true);
        if (changed || wasScenery) UiSoundService.Shared.Play(UiSoundCue.SoftBack);
    }

    private Border BuildFilterChip(string label, string tooltip, Action onRemove)
    {
        var border = new Border
        {
            Height = 26,
            CornerRadius = new CornerRadius(13),
            BorderThickness = new Thickness(1),
            BorderBrush = ThemeService.Brush("BorderBrush"),
            Background = ThemeService.Brush("SurfaceBrush")
        };

        var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var text = new TextBlock
        {
            Text = label,
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(10, 0, 2, 0),
            Foreground = ThemeService.Brush("TextPrimaryBrush")
        };
        ToolTipService.SetToolTip(text, tooltip);

        var close = new Button
        {
            Width = 22,
            Height = 22,
            Padding = new Thickness(0),
            Margin = new Thickness(0, 0, 2, 0),
            CornerRadius = new CornerRadius(11),
            Background = SharedTransparentBrush,
            BorderThickness = new Thickness(0),
            Content = new FontIcon
            {
                Glyph = "\uE711",
                FontSize = 9,
                Foreground = ThemeService.Brush("TextSecondaryBrush")
            }
        };
        string removeTip = UiText.Format($"移除筛选「{label}」");
        AutomationProperties.SetName(close, removeTip);
        ToolTipService.SetToolTip(close, removeTip);
        close.Click += (_, _) =>
        {
            UiSoundService.Shared.Play(UiSoundCue.SoftBack);
            onRemove();
        };

        row.Children.Add(text);
        row.Children.Add(close);
        border.Child = row;
        return border;
    }

    private Border BuildSortChip(IReadOnlyList<GallerySortRule> rules)
    {
        bool isRandom = rules[0].Field == GallerySortField.Random;
        string sortText = FormatSortSummary(rules);
        string chipLabel = UiText.Format($"排序：{sortText}");

        var border = new Border
        {
            Height = 26,
            CornerRadius = new CornerRadius(13),
            BorderThickness = new Thickness(1),
            BorderBrush = ThemeService.Brush("PrimaryBrush"),
            Background = ThemeService.Brush("SurfaceBrush")
        };

        var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var action = new Button
        {
            Height = 24,
            Padding = new Thickness(9, 0, 4, 0),
            CornerRadius = new CornerRadius(12, 0, 0, 12),
            Background = SharedTransparentBrush,
            BorderThickness = new Thickness(0),
            Content = new TextBlock
            {
                Text = chipLabel,
                FontSize = 12,
                Foreground = ThemeService.Brush("TextPrimaryBrush")
            }
        };
        string actionTip = isRandom
            ? UiText.Get("点击重新随机排列；点右侧关闭恢复默认排序。")
            : UiText.Get("点击切换正序 / 倒序；点右侧关闭恢复默认排序。");
        ToolTipService.SetToolTip(action, actionTip);
        AutomationProperties.SetName(action, chipLabel);
        action.Click += async (_, _) =>
        {
            var current = ViewModel.GallerySortRules;
            if (current.Count == 0) return;
            if (current[0].Field == GallerySortField.Random)
            {
                ViewModel.RerollRandomSortSeed();
                UpdateUI(resetScroll: true);
                return;
            }
            var flipped = current.ToArray();
            flipped[0] = flipped[0] with { Descending = !flipped[0].Descending };
            try
            {
                if (ViewModel.HasActiveViewSortOverride)
                    ViewModel.SetActiveViewSortOverride(flipped, rerollRandom: false);
                else
                    ViewModel.SaveGallerySortRules(flipped);
                UpdateUI(resetScroll: true);
                await RefreshSortSubscriptionTimesAsync(forceRetry: false, showFailureToast: false);
            }
            catch (Exception error) when (IsBatchError(error))
            {
                ShowToastNotification(UiText.Get("排序保存失败"), error.Message);
            }
        };

        var close = new Button
        {
            Width = 22,
            Height = 22,
            Padding = new Thickness(0),
            Margin = new Thickness(0, 0, 2, 0),
            CornerRadius = new CornerRadius(11),
            Background = SharedTransparentBrush,
            BorderThickness = new Thickness(0),
            Content = new FontIcon
            {
                Glyph = "\uE711",
                FontSize = 9,
                Foreground = ThemeService.Brush("TextSecondaryBrush")
            }
        };
        string resetTip = UiText.Get("恢复默认排序");
        AutomationProperties.SetName(close, resetTip);
        ToolTipService.SetToolTip(close, resetTip);
        close.Click += (_, _) =>
        {
            try
            {
                if (ViewModel.HasActiveViewSortOverride)
                    ViewModel.SetActiveViewSortOverride(null);
                else
                    ViewModel.SaveGallerySortRules([]);
                UpdateUI(resetScroll: true);
            }
            catch (Exception error) when (IsBatchError(error))
            {
                ShowToastNotification(UiText.Get("排序保存失败"), error.Message);
            }
        };

        row.Children.Add(action);
        row.Children.Add(close);
        border.Child = row;
        return border;
    }

    /// <summary>Short sort label shared by the expanded chip and the collapsed context pill, e.g. "大小 ↓ +1".</summary>
    private static string FormatSortSummary(IReadOnlyList<GallerySortRule> rules)
    {
        var primary = rules[0];
        string arrow = primary.Field == GallerySortField.Random ? "" : (primary.Descending ? " ↓" : " ↑");
        string extra = rules.Count > 1 ? $" +{rules.Count - 1}" : "";
        return $"{ShortSortFieldName(primary.Field)}{arrow}{extra}";
    }

    private static string FormatCompactRatings(WallpaperRatingFilter ratings)
    {
        if (ratings == WallpaperRatingFilter.None) return UiText.Get("未选");
        var parts = new List<string>(4);
        if ((ratings & WallpaperRatingFilter.Everyone) != 0) parts.Add("G");
        if ((ratings & WallpaperRatingFilter.Questionable) != 0) parts.Add("PG-13");
        if ((ratings & WallpaperRatingFilter.Mature) != 0) parts.Add("R-18");
        if ((ratings & WallpaperRatingFilter.Unknown) != 0) parts.Add("?");
        return string.Join(" / ", parts);
    }

    internal static string ShortSortFieldName(GallerySortField field) => field switch
    {
        GallerySortField.WallpaperCount => UiText.Get("壁纸数"),
        GallerySortField.DiskSize => UiText.Get("大小"),
        GallerySortField.Name => UiText.Get("名称"),
        GallerySortField.SubscriptionTime => UiText.Get("订阅时间"),
        GallerySortField.CreationTime => UiText.Get("创建时间"),
        GallerySortField.UpdateTime => UiText.Get("修改时间"),
        GallerySortField.WorkshopSubscribers => UiText.Get("订阅量"),
        GallerySortField.WorkshopFavorites => UiText.Get("收藏量"),
        GallerySortField.WorkshopScore => UiText.Get("好评率"),
        GallerySortField.ApprovedTrophy => UiText.Get("精选"),
        GallerySortField.Random => UiText.Get("随机"),
        _ => field.ToString()
    };
}
