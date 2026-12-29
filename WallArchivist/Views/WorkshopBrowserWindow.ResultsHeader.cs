using System;
using System.Globalization;
using System.Linq;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using WallArchivist.Services;
using Windows.System;

namespace WallArchivist.Views;

public sealed partial class WorkshopBrowserWindow
{
    private string? _lastActiveFilterChipsSignature;

    private void ApplyResultsHeaderLocalizedText()
    {
        NameAction(PrevPageButton, UiText.Get("上一页"));
        NameAction(NextPageButton, UiText.Get("下一页"));
        NameAction(QuickSelectPageButton, UiText.Get("全选本页"));
        PageTotalText.Text = "/ —";

        ClearSelectionButton.Content = new FontIcon { Glyph = "\uE711", FontSize = 12 };
        NameAction(ClearSelectionButton, UiText.Get("取消"));
        SelectAllEligibleButton.Content = UiText.Get("全选本页");
        NameAction(SelectAllEligibleButton, UiText.Get("全选本页"));
        SubscribeSelectedLabel.Text = UiText.Get("批量订阅");
        ToolTipService.SetToolTip(SubscribeSelectedButton, UiText.Get("订阅并让 Steam 开始下载已勾选的工坊作品。"));
        AutomationProperties.SetName(SubscribeSelectedButton, UiText.Get("批量订阅"));

        FooterPrevPageLabel.Text = UiText.Get("上一页");
        FooterNextPageLabel.Text = UiText.Get("下一页");
        FooterBackToTopLabel.Text = UiText.Get("回到顶部");
        NameAction(FooterPrevPageButton, UiText.Get("上一页"));
        NameAction(FooterNextPageButton, UiText.Get("下一页"));
        NameAction(FooterBackToTopButton, UiText.Get("回到顶部"));
    }

    private void ApplyStudioAndPrimaryBrushes(
        ThemeService theme,
        SecondaryGlassSurfacePalette palette,
        SecondaryThemeSignature signature,
        bool light)
    {
        var accentWinUi = WindowMaterialHelper.ToWinUiColor(signature.PrimaryColor);
        var hcBg = theme.IsHighContrast ? ThemeService.Brush("BackgroundBrush").Color : (Windows.UI.Color?)null;
        var hcFg = theme.IsHighContrast ? ThemeService.Brush("TextPrimaryBrush").Color : (Windows.UI.Color?)null;
        var hcAccent = theme.IsHighContrast ? ThemeService.Brush("PrimaryBrush").Color : accentWinUi;
        _glassControls.Update(palette, accentWinUi, theme.IsHighContrast, hcBg, hcFg, hcAccent);
        UpdateCreatorHueBrushes(light, theme.IsHighContrast, hcAccent);

        if (theme.IsHighContrast)
        {
            _primaryActionBgBrush.Color = ThemeService.Brush("SystemColorHighlightColor")?.Color ?? hcAccent;
            _primaryActionFgBrush.Color = ThemeService.Brush("SystemColorHighlightTextColor")?.Color ?? (hcBg ?? Microsoft.UI.Colors.Black);
            _primaryActionBorderBrush.Color = hcFg ?? Microsoft.UI.Colors.White;
        }
        else
        {
            var oklch = OklchColorMath.RgbToOklch(accentWinUi.R, accentWinUi.G, accentWinUi.B);
            var safeRgb = OklchColorMath.OklchToRgb(Math.Min(oklch.L, 0.53), Math.Min(oklch.C, 0.16), oklch.H);
            _primaryActionBgBrush.Color = Windows.UI.Color.FromArgb(255, safeRgb.R, safeRgb.G, safeRgb.B);
            _primaryActionFgBrush.Color = Windows.UI.Color.FromArgb(255, 0xF6, 0xF3, 0xEB);
            _primaryActionBorderBrush.Color = _borderHairlineBrush.Color;
        }
    }

    private void BindInitialThemeBrushes()
    {
        WindowTitleText.Foreground = _textPrimaryBrush;
        TitleIcon.Foreground = _accentBrush;
        ModeSwitchContainer.Background = _panelBrush;
        QueuePopoverButton.Foreground = QueuePopoverIcon.Foreground = _textPrimaryBrush;
        QueueCountBadge.Background = _accentBrush;
        QueueCountText.Foreground = _badgeFgBrush;
        QueueActiveDot.Fill = _safeGreenBrush;
        QueueFlyoutFooter.BorderBrush = _borderHairlineBrush;
        QueueHeaderStatusText.Foreground = QueueEmptyIcon.Foreground = QueueClearDoneButton.Foreground = _textSecondaryBrush;
        QueueRetryAllButton.Foreground = _accentBrush;
        OverlayScrim.Background = _veilBrush;
        EmptyStatePanel.Background = DetailDrawerCard.Background = OverlayDrawerHost.Background = _raisedBrush;
        SearchProgress.Foreground = ContextIcon.Foreground = ScreenshotIcon.Foreground = _accentBrush;
        ContextHeader.BorderBrush = LinksModePanel.BorderBrush = LinksModeInfoCard.BorderBrush = ScreenshotModePanel.BorderBrush = _borderHairlineBrush;
        ContextSeal.Background = _tabActiveBgBrush;
        ContextCaption.Foreground = QueueEmpty.Foreground = EmptyStateIcon.Foreground = EmptyStateSubtitle.Foreground = _textSecondaryBrush;
        ContextTitle.Foreground = ContextBack.Foreground = EmptyStateTitle.Foreground = QueueDrawerHeading.Foreground = _textPrimaryBrush;
        SearchBoxContainer.Background = SortCombo.Background = _pillBgBrush;
        SearchBoxContainer.BorderBrush = SortCombo.BorderBrush = _pillBorderBrush;
        SearchInput.Foreground = _textPrimaryBrush;
        SearchInput.PlaceholderForeground = _textSecondaryBrush;
        Typography.SetNumeralAlignment(Root, FontNumeralAlignment.Tabular);
        FilterRailCard.Background = LinksModePanel.Background = ScreenshotModePanel.Background = _panelBrush;
        LinksModeInfoCard.Background = ScreenshotPlaceholderPanel.Background = _panelSubtleBrush;
        ToggleFiltersButton.Foreground = NavBackButton.Foreground = NavForwardButton.Foreground =
            DensityToggleButton.Foreground = ShortcutsHelpButton.Foreground = SettingsButton.Foreground = _textPrimaryBrush;
        ApplyDiagnosticThemeResources();
        ApplyAliasThemeResources();
        PasteHintBanner.Background = _infoBlueBgBrush;
        PasteHintBanner.BorderBrush = _borderHairlineBrush;
        PasteHintText.Foreground = LinksModeHeading.Foreground = ScreenshotHeading.Foreground = _textPrimaryBrush;
        LinksModeHint.Foreground = BatchLinksCountText.Foreground = LinksModeInfoText.Foreground = ScreenshotDesc.Foreground = _textSecondaryBrush;
    }

    private void ApplyResultsHeaderTheme(bool darkLiveGlass, bool isHighContrast)
    {
        var ink = darkLiveGlass && !isHighContrast ? _textPrimaryBrush : _textSecondaryBrush;

        ResultSummaryText.Foreground = ink;
        PageTotalText.Foreground = _textPrimaryBrush;
        SelectionSummaryText.Foreground = _textPrimaryBrush;
        QuickSelectPageButton.Foreground = ink;
        PrevPageButton.Foreground = _textPrimaryBrush;
        NextPageButton.Foreground = _textPrimaryBrush;
        PageJumpInput.Background = _panelSubtleBrush;
        PageJumpInput.BorderBrush = _borderHairlineBrush;
        PageJumpInput.Foreground = _textPrimaryBrush;
        SelectAllEligibleButton.Foreground = _textPrimaryBrush;
        ClearSelectionButton.Foreground = ink;
        DiskBudgetBar.Background = _borderHairlineBrush;

        BackendBadgeBorder.Background = _panelSubtleBrush;
        BackendBadgeBorder.BorderBrush = _borderHairlineBrush;
        BackendBadgeText.Foreground = _textSecondaryBrush;
        DowngradeNoticeBadge.Background = _warnAmberBgBrush;
        DowngradeNoticeBadge.BorderBrush = _borderHairlineBrush;
        DowngradeNoticeText.Foreground = _warnAmberBrush;

        PageEndSummaryText.Foreground = ink;
        ApplyFooterButtonTheme(FooterPrevPageButton);
        ApplyFooterButtonTheme(FooterNextPageButton);
        ApplyFooterButtonTheme(FooterBackToTopButton);
        ApplyFooterButtonTheme(FooterContinueScanButton);

        QueueDiskSpaceText.Foreground = _textSecondaryBrush;

        // Primary action brushes on SearchSubmitButton, SubscribeSelectedButton, EmptyRetryButton, QueueLinksDirectButton, SaveApiKeyButton, OpenScreenshotLegacyButton
        ApplyPrimaryActionStyleBrushes(SearchSubmitButton);
        ApplyPrimaryActionStyleBrushes(SubscribeSelectedButton);
        ApplyPrimaryActionStyleBrushes(EmptyRetryButton);
        ApplyPrimaryActionStyleBrushes(QueueLinksDirectButton);
        ApplyPrimaryActionStyleBrushes(SaveApiKeyButton);
        ApplyPrimaryActionStyleBrushes(OpenScreenshotLegacyButton);
    }

    private void ApplyFooterButtonTheme(Button btn)
    {
        btn.Background = _cardBrush;
        btn.BorderBrush = _borderHairlineBrush;
        btn.Foreground = _textPrimaryBrush;
    }

    private void ApplyPrimaryActionStyleBrushes(Button? btn)
    {
        if (btn is null) return;
        btn.Background = _primaryActionBgBrush;
        btn.Foreground = _primaryActionFgBrush;
        btn.BorderBrush = _primaryActionBorderBrush;
    }

    private void UpdateStatusAndPagination(WorkshopBrowsePage page)
    {
        bool isFallback = page.BackendSource == WorkshopSearchBackend.NativeSteamUgc
            || (page.DowngradeReasons & WorkshopDowngradeReason.HttpCircuitFallbackToNative) != 0;
        BackendBadgeBorder.Visibility = isFallback ? Visibility.Visible : Visibility.Collapsed;
        if (isFallback) BackendBadgeText.Text = UiText.Get("已回退本地接口");

        string backendLabel = page.BackendSource switch
        {
            WorkshopSearchBackend.HttpSsr => UiText.Get("Web SSR"),
            WorkshopSearchBackend.HttpDetailsApi => UiText.Get("详情 API"),
            WorkshopSearchBackend.NativeSteamUgc => UiText.Get("Steam 本地"),
            WorkshopSearchBackend.UserWebApi => UiText.Get("个人 API Key"),
            WorkshopSearchBackend.SessionCache => UiText.Get("会话缓存"),
            _ => UiText.Get("工坊接口")
        };

        RenderContextHeader(page);
        int visible = _visibleItems.Count;
        int rawCount = _rawPageItems.Count;
        uint totalMatching = page.TotalMatching;
        bool hasLocalFilter = visible != rawCount || page.IsClientFiltered || (_minSizeBytes is > 0) || (_maxSizeBytes is > 0);
        ResultSummaryText.Text = hasLocalFilter
            ? UiText.Format($"显示 {visible} / 本页 {rawCount} · 共 {totalMatching:N0}")
            : UiText.Format($"共 {totalMatching:N0} 项");
        uint effectiveSize = page.EffectivePageSize;
        string pageSizeLabel = UiText.Format($"{effectiveSize} 条/页");
        ToolTipService.SetToolTip(ResultSummaryText, $"{backendLabel} · {pageSizeLabel}");

        if (page.DowngradeReasons != WorkshopDowngradeReason.None || !string.IsNullOrWhiteSpace(page.DowngradeNotice))
        {
            DowngradeNoticeBadge.Visibility = Visibility.Visible;
            DowngradeNoticeText.Text = UiText.Get("已降级");
            ToolTipService.SetToolTip(DowngradeNoticeBadge, FormatDowngradeNotice(page.DowngradeReasons));
        }
        else
        {
            DowngradeNoticeBadge.Visibility = Visibility.Collapsed;
        }

        UpdatePaginationControls(
            page: page.Page,
            totalPages: page.TotalPages,
            hasPrev: page.HasPreviousPage,
            hasNext: page.HasNextPage,
            pageItemCount: visible,
            pageSizeLabel: pageSizeLabel,
            showPager: true,
            libraryScanMore: false);
    }

    private void UpdatePaginationControls(
        uint page,
        uint totalPages,
        bool hasPrev,
        bool hasNext,
        int pageItemCount,
        string? pageSizeLabel,
        bool showPager,
        bool libraryScanMore,
        uint scannedCount = 0,
        uint catalogTotal = 0)
    {
        PagerControlsHost.Visibility = showPager ? Visibility.Visible : Visibility.Collapsed;

        bool cappedTotal = totalPages > WorkshopPagination.MaxPageNumber;
        string totalPagesDisplay = totalPages == 0
            ? "—"
            : cappedTotal
                ? $"{WorkshopPagination.MaxPageNumber}+"
                : totalPages.ToString("N0", CultureInfo.CurrentCulture);

        if (showPager)
        {
            PrevPageButton.IsEnabled = hasPrev;
            NextPageButton.IsEnabled = hasNext;
            PageJumpInput.Text = page.ToString(CultureInfo.InvariantCulture);
            PageTotalText.Text = $"/ {totalPagesDisplay}";
            ToolTipService.SetToolTip(
                PageTotalText,
                cappedTotal ? UiText.Get("Steam 最多可翻到第 1000 页") : pageSizeLabel);
        }

        if (libraryScanMore)
        {
            PageEndFooter.Visibility = Visibility.Visible;
            PageEndSummaryText.Visibility = Visibility.Collapsed;
            FooterPagedButtonsRow.Visibility = Visibility.Collapsed;
            FooterContinueScanButton.Visibility = Visibility.Visible;
            FooterContinueScanButton.Content = UiText.Format($"继续扫描（已扫描 {scannedCount} / {catalogTotal}）");
            NameAction(FooterContinueScanButton, (string)FooterContinueScanButton.Content);
        }
        else if (showPager && (hasPrev || hasNext))
        {
            PageEndFooter.Visibility = Visibility.Visible;
            PageEndSummaryText.Visibility = Visibility.Visible;
            FooterPagedButtonsRow.Visibility = Visibility.Visible;
            FooterContinueScanButton.Visibility = Visibility.Collapsed;

            PageEndSummaryText.Text = UiText.Format($"第 {page} / {totalPagesDisplay} 页 · 本页 {pageItemCount} 项");
            Typography.SetNumeralAlignment(PageEndSummaryText, FontNumeralAlignment.Tabular);
            FooterPrevPageButton.IsEnabled = hasPrev;
            FooterNextPageButton.IsEnabled = hasNext;
        }
        else
        {
            PageEndFooter.Visibility = Visibility.Collapsed;
        }
    }

    private void RenderActiveFilterChips()
    {
        string sig = _selectedTypes.Count == 0
            && _includedTags.Count == 0
            && _excludedTags.Count == 0
            && _selectedResolutionTags.Count == 0
            && _maxSizeBytes is not > 0
            && _selectedDateWindowDays <= 0
            && !_hideLocallyInstalled
            ? ""
            : string.Join("|",
                _hideLocallyInstalled ? "H" : "",
                string.Join(",", _selectedTypes),
                string.Join(",", _includedTags),
                string.Join(",", _excludedTags),
                string.Join(",", _selectedResolutionTags),
                _maxSizeBytes?.ToString(CultureInfo.InvariantCulture) ?? "",
                _selectedDateWindowDays.ToString(CultureInfo.InvariantCulture));
        if (string.Equals(_lastActiveFilterChipsSignature, sig, StringComparison.Ordinal))
            return;
        _lastActiveFilterChipsSignature = sig;

        ActiveChipsHost.Children.Clear();
        if (sig.Length == 0)
        {
            ActiveChipsScroll.Visibility = Visibility.Collapsed;
            return;
        }

        void AddChip(string text, Action onRemove, bool alreadyHasCloseGlyph = false)
        {
            var btn = new Button
            {
                Style = (Style)Root.Resources["WsChipButtonStyle"],
                Background = _panelSubtleBrush,
                BorderBrush = _borderHairlineBrush,
                Foreground = _textPrimaryBrush,
                Content = alreadyHasCloseGlyph ? text : $"{text}  ×"
            };
            NameAction(btn, alreadyHasCloseGlyph ? text : $"{text} ×");
            btn.Click += (_, _) => onRemove();
            ActiveChipsHost.Children.Add(btn);
        }

        if (_hideLocallyInstalled)
        {
            AddChip(UiText.Get("隐藏已在库 ×"), () => SetHideLocallyInstalled(false), alreadyHasCloseGlyph: true);
        }

        foreach (string type in _selectedTypes.ToArray())
            AddChip(LocalizedTypeName(type), () =>
            {
                _selectedTypes.Remove(type);
                if (_typeChecks.TryGetValue(type, out var cb))
                {
                    _suppressUiEvents = true;
                    cb.IsChecked = false;
                    _suppressUiEvents = false;
                }
                _ = ExecuteBrowseAsync(BuildCurrentQuery(page: 1), pushHistory: true);
            });
        foreach (string tag in _includedTags.ToArray())
            AddChip($"+ {WorkshopFacetCatalog.GetDisplayName(tag, !UiText.IsEnglish)}", () =>
            {
                _includedTags.Remove(tag);
                UpdateTagButtonVisual(tag);
                _ = ExecuteBrowseAsync(BuildCurrentQuery(page: 1), pushHistory: true);
            });
        foreach (string tag in _excludedTags.ToArray())
            AddChip($"− {WorkshopFacetCatalog.GetDisplayName(tag, !UiText.IsEnglish)}", () =>
            {
                _excludedTags.Remove(tag);
                UpdateTagButtonVisual(tag);
                _ = ExecuteBrowseAsync(BuildCurrentQuery(page: 1), pushHistory: true);
            });
        foreach (string res in _selectedResolutionTags.ToArray())
            AddChip(WorkshopFacetCatalog.GetDisplayName(res, !UiText.IsEnglish), () =>
            {
                _selectedResolutionTags.Remove(res);
                _suppressUiEvents = true;
                if (_resChipButtons.TryGetValue(res, out var tb)) tb.IsChecked = false;
                if (_primaryMonitorMatchBtn is not null && string.Equals(res, _primaryMonitorTag, StringComparison.OrdinalIgnoreCase))
                    _primaryMonitorMatchBtn.IsChecked = false;
                _suppressUiEvents = false;
                _ = ExecuteBrowseAsync(BuildCurrentQuery(page: 1), pushHistory: true);
            });
        if (_maxSizeBytes is > 0)
            AddChip($"≤ {Math.Round(_maxSizeBytes.Value / (1024.0 * 1024.0))} MB", () =>
            {
                _maxSizeBytes = null;
                if (_sizePresetCombo is not null)
                {
                    _suppressUiEvents = true;
                    _sizePresetCombo.SelectedIndex = 0;
                    _suppressUiEvents = false;
                }
                RebuildVisibleItems();
            });
        if (_selectedDateWindowDays > 0)
            AddChip(UiText.Format($"近 {_selectedDateWindowDays} 天发布"), () =>
            {
                _selectedDateWindowDays = 0;
                if (_dateWindowCombo is not null)
                {
                    _suppressUiEvents = true;
                    _dateWindowCombo.SelectedIndex = 0;
                    _suppressUiEvents = false;
                }
                _ = ExecuteBrowseAsync(BuildCurrentQuery(page: 1), pushHistory: true);
            });

        ActiveChipsScroll.Visibility = ActiveChipsHost.Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void PrevPageButton_Click(object sender, RoutedEventArgs e) => GoToRelativePage(-1);
    private void NextPageButton_Click(object sender, RoutedEventArgs e) => GoToRelativePage(1);

    private void FooterBackToTopButton_Click(object sender, RoutedEventArgs e)
    {
        if (IsClosingOrHidden) return;
        UiSoundService.Shared.Play(UiSoundCue.Tap);
        CardsScrollViewer.ChangeView(null, 0, null, disableAnimation: false);
    }

    private void FooterContinueScanButton_Click(object sender, RoutedEventArgs e)
    {
        if (IsClosingOrHidden) return;
        UiSoundService.Shared.Play(UiSoundCue.Tap);
        _ = ContinueCreatorLibraryScanAsync();
    }

    private void GoToRelativePage(int delta)
    {
        if (_isSearching) return;
        if (_currentMode == WorkshopBrowseMode.MultiAuthor)
        {
            if (_lastMultiCreatorPage is null || _lastMultiCreatorPage.Plan.Strategy == WorkshopCreatorFetchStrategy.LibraryScan)
                return;
            if (_creatorViewMode == WorkshopCreatorViewMode.Folders) return;

            uint cur = _lastMultiCreatorPage.Combined.Page;
            uint maxP = Math.Min(WorkshopPagination.MaxPageNumber, WorkshopMultiCreatorSearchCoordinator.ComputeMaxAuthorPages(_lastMultiCreatorPage));
            if (delta < 0 && cur <= 1u) return;
            if (delta > 0 && cur >= maxP) return;
            uint targetMulti = delta < 0 ? Math.Max(1u, cur - 1u) : cur + 1u;
            _ = ExecuteBrowseAsync(BuildCurrentQuery(targetMulti), pushHistory: false);
            return;
        }

        if (_currentPageData is null) return;
        if (delta < 0 && !_currentPageData.HasPreviousPage) return;
        if (delta > 0 && !_currentPageData.HasNextPage) return;
        uint target = delta < 0 ? Math.Max(1u, _currentPageData.Page - 1u) : _currentPageData.Page + 1u;
        _ = ExecuteBrowseAsync(BuildCurrentQuery(target), pushHistory: false);
    }

    private void PageJumpInput_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter) return;
        e.Handled = true;

        uint currentPage = _currentMode == WorkshopBrowseMode.MultiAuthor
            ? (_lastMultiCreatorPage?.Combined.Page ?? 1u)
            : (_currentPageData?.Page ?? 0u);
        uint maxPages = _currentMode == WorkshopBrowseMode.MultiAuthor
            ? (_lastMultiCreatorPage is { } mp ? WorkshopMultiCreatorSearchCoordinator.ComputeMaxAuthorPages(mp) : 0u)
            : (_currentPageData?.TotalPages ?? 0u);
        if (currentPage == 0) return;

        if (uint.TryParse(PageJumpInput.Text?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out uint target))
        {
            uint maxPage = Math.Max(1u, maxPages);
            target = Math.Clamp(target, 1u, Math.Min(maxPage, WorkshopPagination.MaxPageNumber));
            _ = ExecuteBrowseAsync(BuildCurrentQuery(target), pushHistory: false);
        }
        else
        {
            PageJumpInput.Text = currentPage.ToString(CultureInfo.InvariantCulture);
        }
    }

    private void SetHideLocallyInstalled(bool hide)
    {
        if (_hideLocallyInstalled == hide) return;
        _hideLocallyInstalled = hide;
        if (_hideInstalledRailTile is not null) _hideInstalledRailTile.IsOn = hide;
        _lastActiveFilterChipsSignature = null;
        RenderActiveFilterChips();
        RefreshWorkshopPresetBar();
        RebuildVisibleItems();
        if (_currentMode == WorkshopBrowseMode.MultiAuthor && _lastMultiCreatorPage is not null)
            RefreshCreatorShelvesAfterLocalFilter();
    }
}
