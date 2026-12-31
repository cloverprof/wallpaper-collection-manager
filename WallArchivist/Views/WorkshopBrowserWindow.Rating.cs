using System;
using System.Collections.Generic;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using WallArchivist.Controls;
using WallArchivist.Services;

namespace WallArchivist.Views;

public sealed partial class WorkshopBrowserWindow
{
    private ToggleTileCard? _ratingTileEveryone;
    private ToggleTileCard? _ratingTileQuestionable;
    private ToggleTileCard? _ratingTileMature;
    private ToggleTileCard? _ratingTileUnknown;
    private StackPanel? _ratingBlurSection;
    private TextBlock? _ratingBlurHeading;
    private SegmentedIconStrip? _ratingBlurStrip;
    private TextBlock? _ratingFlyoutTitleText;
    private Button? _ratingResetSafeButton;
    private TextBlock? _ratingResetSafeLabel;

    private void InitializeRatingFlyout()
    {
        RatingFlyoutHost.Children.Clear();

        _ratingFlyoutTitleText = new TextBlock
        {
            Text = UiText.Get("工坊分级"),
            FontSize = 13,
            LineHeight = 18,
            FontWeight = FontWeights.SemiBold,
            Foreground = _textPrimaryBrush
        };

        var tileGrid = new ToggleTileGrid { Margin = new Thickness(0, 10, 0, 0) };
        _ratingTileEveryone = new ToggleTileCard(
            UiText.Get("大众级（G）"), defaultValue: true, initialValue: true, _glassControls, spanTwoColumns: false);
        _ratingTileQuestionable = new ToggleTileCard(
            UiText.Get("家长指导级（PG-13）"), defaultValue: false, initialValue: false, _glassControls, spanTwoColumns: false);
        _ratingTileMature = new ToggleTileCard(
            UiText.Get("限制级/成人级（R-18）"), defaultValue: false, initialValue: false, _glassControls, spanTwoColumns: false);
        _ratingTileUnknown = new ToggleTileCard(
            UiText.Get("未分级"), defaultValue: false, initialValue: false, _glassControls, spanTwoColumns: false);

        _ratingTileEveryone.Toggled += on => OnRatingTileToggled(WallpaperRatingFilter.Everyone, on);
        _ratingTileQuestionable.Toggled += on => OnRatingTileToggled(WallpaperRatingFilter.Questionable, on);
        _ratingTileMature.Toggled += on => OnRatingTileToggled(WallpaperRatingFilter.Mature, on);
        _ratingTileUnknown.Toggled += on => OnRatingTileToggled(WallpaperRatingFilter.Unknown, on);

        tileGrid.Children.Add(_ratingTileEveryone);
        tileGrid.Children.Add(_ratingTileQuestionable);
        tileGrid.Children.Add(_ratingTileMature);
        tileGrid.Children.Add(_ratingTileUnknown);

        _ratingBlurHeading = new TextBlock
        {
            Text = UiText.Get("非大众级封面"),
            FontSize = 12,
            LineHeight = 18,
            Foreground = _textSecondaryBrush
        };
        _ratingBlurStrip = new SegmentedIconStrip(
            [
                new SegmentedOption(UiText.Get("直接显示")),
                new SegmentedOption(UiText.Get("模糊遮罩"))
            ],
            initialIndex: _maskSensitive ? 1 : 0,
            _glassControls,
            automationName: UiText.Get("非大众级封面"));
        _ratingBlurStrip.SelectionChanged += OnBlurModeChanged;

        _ratingBlurSection = new StackPanel
        {
            Spacing = 6,
            Margin = new Thickness(0, 16, 0, 0),
            Visibility = Visibility.Collapsed,
            Children = { _ratingBlurHeading, _ratingBlurStrip }
        };

        _ratingResetSafeLabel = new TextBlock
        {
            Text = UiText.Get("仅看大众级"),
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };
        var shortcutHint = new TextBlock
        {
            Text = "Ctrl+Shift+G",
            FontSize = 11,
            Foreground = _textSecondaryBrush,
            VerticalAlignment = VerticalAlignment.Center
        };
        var resetContent = new Grid { ColumnSpacing = 8 };
        resetContent.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        resetContent.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        resetContent.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        resetContent.Children.Add(new FontIcon
        {
            Glyph = "\uEA18",
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center
        });
        Grid.SetColumn(_ratingResetSafeLabel, 1);
        resetContent.Children.Add(_ratingResetSafeLabel);
        Grid.SetColumn(shortcutHint, 2);
        resetContent.Children.Add(shortcutHint);

        _ratingResetSafeButton = new Button
        {
            Style = (Style)Root.Resources["WsGhostButtonStyle"],
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Height = 32,
            Margin = new Thickness(0, 16, 0, 0),
            Foreground = _textPrimaryBrush,
            Content = resetContent
        };
        NameAction(_ratingResetSafeButton, $"{UiText.Get("仅看大众级")} (Ctrl+Shift+G)");
        _ratingResetSafeButton.Click += ResetSafeGButton_Click;

        RatingFlyoutHost.Children.Add(_ratingFlyoutTitleText);
        RatingFlyoutHost.Children.Add(tileGrid);
        RatingFlyoutHost.Children.Add(_ratingBlurSection);
        RatingFlyoutHost.Children.Add(_ratingResetSafeButton);

        SyncRatingTiles();
    }

    private void OnRatingTileToggled(WallpaperRatingFilter flag, bool isOn)
    {
        if (_suppressUiEvents || _isClosed) return;
        var next = isOn ? (_ratingFilter | flag) : (_ratingFilter & ~flag);
        if (next == WallpaperRatingFilter.None)
            next = WallpaperRatingFilter.Everyone;
        SetRatingFilterImmediate(next);
    }

    internal void ResetToSafeEveryoneOnly()
    {
        _maskSensitive = true;
        if (_isHidden)
        {
            _suppressUiEvents = true;
            try
            {
                _ratingFilter = WallpaperRatingFilter.Everyone;
                SyncRatingTiles();
            }
            finally { _suppressUiEvents = false; }
            UpdateRatingSafetyPill();
            return;
        }
        SetRatingFilterImmediate(WallpaperRatingFilter.Everyone);
        _options.ShowToast?.Invoke(UiText.Get("仅看大众级"), UiText.Get("仅显示大众级（G）壁纸，已清除其他分级结果。"));
    }

    private void ResetSafeGButton_Click(object sender, RoutedEventArgs e)
    {
        RatingSafetyFlyout.Hide();
        ResetToSafeEveryoneOnly();
    }

    private void SetRatingFilterImmediate(WallpaperRatingFilter next)
    {
        var rev = WorkshopBrowseSessionHelper.ApplyRatingRevocation(
            _ratingFilter,
            next,
            _rawPageItems,
            _selectedItems,
            _activeDetailItem);

        _ratingFilter = rev.EffectiveFilter;
        SyncRatingTiles();
        UpdateRatingSafetyPill();

        // Hard anti-NSFW-leak rule: immediately detach live images, remove items/selection/detail,
        // rebuild visible list, and ONLY THEN dispose underlying GIF streams (prevents 0xc000027b).
        if (rev.RemovedIds.Length > 0)
            DetachPreviewElements(rev.RemovedIds);
        if (rev.ShouldCloseDetail)
            CloseDetailDrawer();

        RebuildVisibleItems();
        if (_currentMode == WorkshopBrowseMode.MultiAuthor && _lastMultiCreatorPage is not null)
            RefreshCreatorShelvesAfterLocalFilter();
        if (rev.RemovedIds.Length > 0)
            PurgePreviewEntries(rev.RemovedIds);
        UpdateSelectionSummary();
        if (_screenshotCoordinator is not null)
        {
            foreach (var card in _screenshotCoordinator.Cards)
            {
                if (card.SelectedCandidateId is { } selId
                    && card.Candidates.FirstOrDefault(c => c.Item.Id == selId) is { } chosen
                    && !CanPreview(chosen.Item.Rating))
                {
                    card.SelectedCandidateId = null;
                }
            }
            RefreshScreenshotCandidateStates();
        }

        if (rev.Widened && _activeTab == WorkshopBrowserTab.Explore)
            _ = ExecuteBrowseAsync(BuildCurrentQuery(page: 1), pushHistory: false);
    }

    private void SyncRatingTiles()
    {
        _suppressUiEvents = true;
        try
        {
            bool g = (_ratingFilter & WallpaperRatingFilter.Everyone) != 0;
            bool pg = (_ratingFilter & WallpaperRatingFilter.Questionable) != 0;
            bool r18 = (_ratingFilter & WallpaperRatingFilter.Mature) != 0;
            bool unk = (_ratingFilter & WallpaperRatingFilter.Unknown) != 0;

            if (_ratingTileEveryone is not null) _ratingTileEveryone.IsOn = g;
            if (_ratingTileQuestionable is not null) _ratingTileQuestionable.IsOn = pg;
            if (_ratingTileMature is not null) _ratingTileMature.IsOn = r18;
            if (_ratingTileUnknown is not null) _ratingTileUnknown.IsOn = unk;

            bool anyNonG = pg || r18 || unk;
            if (_ratingBlurSection is not null)
                _ratingBlurSection.Visibility = anyNonG ? Visibility.Visible : Visibility.Collapsed;
            if (_ratingBlurStrip is not null)
                _ratingBlurStrip.SelectedIndex = _maskSensitive ? 1 : 0;
        }
        finally
        {
            _suppressUiEvents = false;
        }
    }

    private void UpdateRatingSafetyPill()
    {
        bool hasG = (_ratingFilter & WallpaperRatingFilter.Everyone) != 0;
        bool hasPg = (_ratingFilter & WallpaperRatingFilter.Questionable) != 0;
        bool hasR18 = (_ratingFilter & WallpaperRatingFilter.Mature) != 0;
        bool hasUnk = (_ratingFilter & WallpaperRatingFilter.Unknown) != 0;
        bool anyNonG = hasPg || hasR18 || hasUnk;

        string label;
        if (hasG && !anyNonG)
        {
            label = UiText.Get("大众级（G）");
            if (!UiText.IsEnglish) label = "大众级";
        }
        else if (hasG && hasPg && hasR18 && hasUnk)
        {
            label = UiText.Get("全部分级");
        }
        else
        {
            var parts = new List<string>(4);
            if (hasG) parts.Add("G");
            if (hasPg) parts.Add("PG-13");
            if (hasR18) parts.Add("R-18");
            if (hasUnk) parts.Add(UiText.Get("未分级"));
            label = string.Join(" · ", parts);
        }

        RatingSafetyLabel.Text = label;
        Typography.SetNumeralAlignment(RatingSafetyLabel, FontNumeralAlignment.Tabular);
        RatingSafetyBlurIcon.Visibility = (_maskSensitive && anyNonG) ? Visibility.Visible : Visibility.Collapsed;

        RatingSafetyPillButton.Background = _pillBgBrush;
        RatingSafetyPillButton.Foreground = _textPrimaryBrush;
        RatingSafetyPillButton.BorderBrush = _pillBorderBrush;
        AutomationProperties.SetName(RatingSafetyPillButton, $"{UiText.Get("工坊分级")}：{label}");
    }

    private void OnBlurModeChanged(int selectedIndex)
    {
        if (IsClosingOrHidden || _suppressUiEvents) return;
        bool nextMask = selectedIndex == 1;
        if (_maskSensitive == nextMask) return;

        _maskSensitive = nextMask;
        UpdateRatingSafetyPill();

        var affected = new HashSet<ulong>();
        for (int i = 0; i < _rawPageItems.Count; i++)
        {
            if (_rawPageItems[i].Item.Rating != WallpaperContentRating.Everyone)
                affected.Add(_rawPageItems[i].Id);
        }
        if (_lastMultiCreatorPage is not null)
        {
            for (int s = 0; s < _lastMultiCreatorPage.Slices.Count; s++)
            {
                var items = _lastMultiCreatorPage.Slices[s].Items;
                for (int k = 0; k < items.Count; k++)
                {
                    if (items[k].Item.Rating != WallpaperContentRating.Everyone)
                        affected.Add(items[k].Id);
                }
            }
        }

        if (_maskSensitive && affected.Count > 0)
            DetachPreviewElements(affected);
        foreach (var holder in _realizedCards)
        {
            if (!holder.Root.IsLoaded || holder.BoundItem is not { } item || !affected.Contains(item.Id)) continue;
            ApplyCardStateVisuals(holder, item);
            if (!_maskSensitive) StartCardPreview(holder, item);
        }
        if (_activeDetailItem is { } detail)
            ShowDetailMedia(detail);
        if (_maskSensitive && affected.Count > 0)
            PurgePreviewEntries(affected);
    }
}
