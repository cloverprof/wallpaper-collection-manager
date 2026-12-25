using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using WallArchivist.Services;
using static WallArchivist.Services.BilibiliCompareViewModel;

namespace WallArchivist.Views;

public sealed partial class BilibiliHarvestWindow
{
    private readonly List<ImageSlot> _activeCompilationSlots = [];
    private readonly List<(Border Frame, CompilationEntry Entry, ulong? WorkshopId, bool IsSelected)> _activeCompilationCards = [];

    private void ReleaseCompilationSlots()
    {
        foreach (var slot in _activeCompilationSlots)
            ReleaseImageSlot(slot);
        _activeCompilationSlots.Clear();
        _activeCompilationCards.Clear();
    }

    private void RenderCompilationWorkspace(BilibiliHarvestItem item, WorkbenchWorkspaceSnapshot snap)
    {
        ReleaseActiveCards();
        ReleaseCompilationSlots();
        _currentWorkspacePlan = null;
        _currentWorkspacePlanItemKey = null;
        CandidateGridHost.Children.Clear();
        CandidateGridHost.RowDefinitions.Clear();
        CandidateGridHost.ColumnDefinitions.Clear();
        _focusedCandidateIndex = -1;
        _hoveredCandidateIndex = -1;

        var entries = snap.CompilationEntries;
        if (entries.Length == 0)
        {
            WorkspaceSearchHost.Visibility = Visibility.Visible;
            var stack = new StackPanel { Spacing = 10 };
            bool hasNoListedItems = (item.ParsedCompilationItems is null || item.ParsedCompilationItems.Length == 0)
                && item.DirectIds.AllIds.Length == 0;
            string emptyMsg = item.NeedsCompilationResolution
                ? UiText.Get("等待后台搜索合集条目…")
                : hasNoListedItems
                    ? (snap.CloudLinks.Length > 0
                        ? UiText.Get("视频简介和置顶评论未列出壁纸清单（仅含网盘链接），可在上方搜索同主题壁纸")
                        : UiText.Get("视频简介和置顶评论未列出壁纸清单，可在上方手动搜索"))
                    : UiText.Get("没找到对应的工坊作品");
            stack.Children.Add(new TextBlock
            {
                Text = emptyMsg,
                FontSize = 14,
                Foreground = _textSecondaryBrush,
                TextWrapping = TextWrapping.Wrap,
                TextAlignment = TextAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 20, 0, 0)
            });
            CandidateGridHost.Children.Add(stack);
            return;
        }
        WorkspaceSearchHost.Visibility = Visibility.Collapsed;

        double availW = ResolveCandidateViewportWidth();
        var gridPlan = BilibiliComparisonLayout.ComputeV3GridPlan(availW, Math.Max(1, entries.Length), _userPrefersCompact);
        _lastGridPlan = gridPlan;
        _currentGridIsCompact = gridPlan.IsCompact;
        _currentGridColumns = Math.Max(1, gridPlan.Columns);
        UpdateDensityToggleVisuals();

        int cols = Math.Max(1, gridPlan.Columns);
        int rows = (int)Math.Ceiling(entries.Length / (double)cols);
        double gap = gridPlan.Gap;
        double squareSide = gridPlan.SquareSide > 0
            ? gridPlan.SquareSide
            : Math.Max(140, gridPlan.CardWidth - (gridPlan.IsCompact ? 16 : 20));

        var grid = new Grid { ColumnSpacing = gap, RowSpacing = gap };
        for (int c = 0; c < cols; c++) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        for (int r = 0; r < rows; r++) grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        double scale = Root.XamlRoot?.RasterizationScale ?? 1.0;
        var wsTarget = BilibiliComparisonLayout.ResolveWorkshopListDecodeTarget(squareSide, scale);

        for (int i = 0; i < entries.Length; i++)
        {
            var entry = entries[i];
            var cardEl = BuildCompilationEntryCard(item, entry, squareSide, gridPlan.IsCompact, wsTarget);
            Grid.SetRow(cardEl, i / cols);
            Grid.SetColumn(cardEl, i % cols);
            grid.Children.Add(cardEl);
        }

        CandidateGridHost.Children.Add(grid);
        UpdateFailedImageRetryButton();
    }

    private Border BuildCompilationEntryCard(
        BilibiliHarvestItem item,
        CompilationEntry entry,
        double squareSideDip,
        bool compact,
        DecodeTarget decodeTarget)
    {
        var active = entry.SelectedWorkshopId is { } selId
            ? entry.Candidates.FirstOrDefault(c => c.Item.Id == selId)
            : entry.Candidates.FirstOrDefault();
        bool isSelected = entry.SelectedWorkshopId is > 0;
        bool isPulsing = _pulseWorkshopId != 0 && entry.SelectedWorkshopId == _pulseWorkshopId;

        double squareSide = Math.Max(120, Math.Floor(squareSideDip));
        var cover = CreateImageSlot(cornerRadius: 8, showErrorOverlay: active is not null, preferredStretch: Stretch.UniformToFill);
        _activeCompilationSlots.Add(cover);
        cover.Frame.Width = squareSide;
        cover.Frame.Height = squareSide;
        cover.Frame.HorizontalAlignment = HorizontalAlignment.Center;
        if (active is not null)
        {
            var ws = active.Item;
            int requestSide = Math.Clamp(decodeTarget.PixelWidth, 256, 1024);
            string url = WorkshopSubscriptions.BuildCardPreviewUrl(ws.PreviewUrl, requestSide);
            _coordinator.TryGetCardPreview(ws.Id, out var bytes);
            if (bytes is null) _coordinator.TryGetCachedPreviewBytes(ws.Id, out bytes);
            BindImageSlot(cover, false, ws.Id.ToString(), ws.UpdatedUnix, string.IsNullOrEmpty(url) ? ws.PreviewUrl : url, bytes, decodeTarget, cacheWorkshopId: ws.Id, priorityOverride: ImageFetchPriority.P1, originalFallbackUrl: ws.PreviewUrl);
        }
        else
        {
            cover.ClearAll();
            // Do not leave an eternal skeleton when no candidate exists for this compilation slot.
            cover.Skeleton.Visibility = Visibility.Collapsed;
            var emptyBadge = new StackPanel
            {
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Spacing = 6,
                Padding = new Thickness(12)
            };
            emptyBadge.Children.Add(new FontIcon { Glyph = "\uE721", FontSize = 22, Foreground = _textSecondaryBrush, HorizontalAlignment = HorizontalAlignment.Center });
            emptyBadge.Children.Add(new TextBlock
            {
                Text = entry.LookupState == AlternativeLookupState.LookingUp
                    ? UiText.Get("正在查找…")
                    : UiText.Get("没找到对应的工坊作品"),
                FontSize = 12,
                Foreground = _textSecondaryBrush,
                TextWrapping = TextWrapping.Wrap,
                TextAlignment = TextAlignment.Center
            });
            cover.Frame.Background = _panelSubtleBrush;
            if (cover.Frame.Child is Grid g)
                g.Children.Add(emptyBadge);
        }

        var title = new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(active?.Item.Title) ? entry.RawTitle : active!.Item.Title,
            FontSize = compact ? 13 : 15,
            LineHeight = compact ? 18 : 20,
            LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
            FontWeight = FontWeights.SemiBold,
            Foreground = _textPrimaryBrush,
            TextWrapping = TextWrapping.Wrap,
            MaxLines = 2,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        if (active is not null)
            ToolTipService.SetToolTip(title, $"{entry.RawTitle}\n{active.Item.Title}");

        string metaStr;
        if (active is not null)
        {
            var ws = active.Item;
            string type = LocalizeWallpaperType(BilibiliCandidateRanker.NormalizeWallpaperType(ws.WallpaperType, ws.Tags));
            string res = NormalizeResolution(ws.Resolution);
            string sz = ws.FileSizeBytes > 0 ? FormatFileSize(ws.FileSizeBytes) : "—";
            string subs = FormatCompactCount(ws.Subscriptions, ws.HasSubscriptionCount);
            metaStr = res != "—" ? $"{type} · {res} · {sz} · {subs}" : $"{type} · {sz} · {subs}";
        }
        else
        {
            metaStr = entry.LookupState == AlternativeLookupState.LookingUp
                ? UiText.Get("正在查找…")
                : entry.LookupState == AlternativeLookupState.Empty
                    ? UiText.Get("没找到对应的工坊作品")
                    : UiText.Get("还没选");
        }
        var meta = new TextBlock
        {
            Text = metaStr,
            FontSize = compact ? 12 : 12.5,
            Foreground = _textSecondaryBrush,
            TextTrimming = TextTrimming.CharacterEllipsis
        };

        int altCount = entry.Candidates.Count;
        int activeIdx = -1;
        if (active is not null)
        {
            for (int cIdx = 0; cIdx < entry.Candidates.Count; cIdx++)
            {
                if (entry.Candidates[cIdx].Item.Id == active.Item.Id) { activeIdx = cIdx; break; }
            }
        }
        string altLabel = entry.LookupState == AlternativeLookupState.LookingUp
            ? UiText.Get("正在查找…")
            : entry.LookupState == AlternativeLookupState.NotLookedUp && altCount <= 1
                ? UiText.Get("找其他版本")
                : altCount > 1 && activeIdx >= 0
                    ? UiText.Format($"版本 {activeIdx + 1}/{altCount}") + " ▾"
                    : altCount > 1
                        ? UiText.Format($"其他版本 {altCount}") + " ▾"
                        : UiText.Get("没找到其他版本");
        var altBtn = new Button
        {
            Content = altLabel,
            Height = compact ? 30 : 34,
            Padding = new Thickness(8, 0, 8, 0),
            CornerRadius = new CornerRadius(6),
            FontSize = compact ? 11.5 : 12,
            VerticalContentAlignment = VerticalAlignment.Center,
            IsEnabled = entry.LookupState != AlternativeLookupState.LookingUp && !_isScanning && !_isExecuting
        };
        altBtn.Click += (_, _) => OpenCompilationVersionFlyout(altBtn, item, entry);

        bool isOwned = active is not null && (item.AlreadyOwnedWorkshopIds.Contains(active.Item.Id) || _coordinator.IsOwned(active.Item));
        FrameworkElement rightActionControl;
        if (isOwned)
        {
            rightActionControl = new TextBlock
            {
                Text = UiText.Get("已在库中"),
                FontSize = compact ? 12 : 12.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = _dotExactBrush,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(6, 0, 4, 0)
            };
        }
        else
        {
            var pickBtn = new Button
            {
                Content = isSelected ? UiText.Get("✓ 已选") : UiText.Get("选择"),
                Height = compact ? 30 : 34,
                Padding = new Thickness(12, 0, 12, 0),
                CornerRadius = new CornerRadius(6),
                FontSize = compact ? 12 : 12.5,
                VerticalContentAlignment = VerticalAlignment.Center,
                Style = (Style)Application.Current.Resources[isSelected ? "AccentButtonStyle" : "DefaultButtonStyle"],
                IsEnabled = active is not null && !_isScanning && !_isExecuting
            };
            pickBtn.Click += (_, _) =>
            {
                if (active is null) return;
                var res = _coordinator.SelectCompilationVersion(item.Key, entry.EntryId, isSelected ? null : active.Item.Id);
                if (!res.Succeeded)
                {
                    if (res.Reason == WorkbenchActionReason.AlreadyOwned)
                    {
                        _options.ShowToast(UiText.Get("已在库中"), active.Item.Title);
                        BindWorkspaceForItem(item);
                    }
                    return;
                }
                UiSoundService.Shared.Play(UiSoundCue.Tap);
                AfterItemMutated(item);
            };
            rightActionControl = pickBtn;
        }

        cover.Frame.Tapped += (_, e) =>
        {
            if (IsEventFromRetryButton(e.OriginalSource))
                return;
            if (active is null) return;
            e.Handled = true;
            OpenInspectorForCompilationEntry(item, entry, active);
        };

        var bottomRow = new Grid { ColumnSpacing = 6 };
        bottomRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        bottomRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(rightActionControl, 1);
        bottomRow.Children.Add(altBtn);
        bottomRow.Children.Add(rightActionControl);

        var stack = new StackPanel { Spacing = 6 };
        stack.Children.Add(cover.Frame);
        stack.Children.Add(title);
        stack.Children.Add(meta);
        stack.Children.Add(bottomRow);

        // Fixed 2 DIP border matches normal CandidateCardView with zero layout shift.
        var cardBorder = new Border
        {
            CornerRadius = new CornerRadius(compact ? 8 : 10),
            Padding = new Thickness(compact ? 6 : 8),
            Background = isSelected || isPulsing ? _selectedTintBrush : _cardBrush,
            BorderBrush = isSelected || isPulsing ? _tabAccentLineBrush : _borderHairlineBrush,
            BorderThickness = new Thickness(2),
            Child = stack
        };
        _activeCompilationCards.Add((cardBorder, entry, active?.Item.Id, isSelected));
        return cardBorder;
    }

    private void OpenCompilationVersionFlyout(FrameworkElement target, BilibiliHarvestItem item, CompilationEntry entry)
    {
        if (_isClosed) return;
        var flyout = UiFlyouts.Decorate(new Flyout { Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft });
        var host = new StackPanel { Width = 360, Spacing = 8, Padding = new Thickness(4) };

        host.Children.Add(new TextBlock
        {
            Text = $"{entry.RawTitle} · {UiText.Get("选择版本")}",
            FontSize = 13.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = _textPrimaryBrush,
            TextTrimming = TextTrimming.CharacterEllipsis
        });

        var liveEntry = entry;
        bool dirty = false;
        bool flyoutClosed = false;
        var listHost = new StackPanel { Spacing = 4 };
        var listScroll = new ScrollViewer
        {
            Content = listHost,
            MaxHeight = 360,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        host.Children.Add(listScroll);

        void PopulateVersions(CompilationEntry currentEntry)
        {
            listHost.Children.Clear();
            if (currentEntry.Candidates.Count == 0)
            {
                listHost.Children.Add(new TextBlock
                {
                    Text = currentEntry.LookupState == AlternativeLookupState.LookingUp
                        ? UiText.Get("正在查找…")
                        : UiText.Get("没找到其他版本"),
                    FontSize = 12.5,
                    Foreground = _textSecondaryBrush
                });
                return;
            }

            foreach (var cand in currentEntry.Candidates)
            {
                var ws = cand.Item;
                bool active = currentEntry.SelectedWorkshopId == ws.Id;
                bool candOwned = item.AlreadyOwnedWorkshopIds.Contains(ws.Id) || _coordinator.IsOwned(ws);
                string type = LocalizeWallpaperType(BilibiliCandidateRanker.NormalizeWallpaperType(ws.WallpaperType, ws.Tags));
                string res = NormalizeResolution(ws.Resolution);
                string sz = ws.FileSizeBytes > 0 ? FormatFileSize(ws.FileSizeBytes) : "—";
                string subs = FormatCompactCount(ws.Subscriptions, ws.HasSubscriptionCount);

                var row = new Grid { ColumnSpacing = 8, RowSpacing = 2 };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(16) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                if (candOwned)
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                row.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

                var tCheck = new TextBlock { Text = active ? "✓" : (candOwned ? "●" : ""), Foreground = _dotExactBrush, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
                Grid.SetRowSpan(tCheck, 2);
                row.Children.Add(tCheck);

                var tTitle = new TextBlock
                {
                    Text = string.IsNullOrWhiteSpace(ws.Title) ? $"#{ws.Id}" : ws.Title,
                    FontSize = 12.5,
                    FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal,
                    Foreground = _textPrimaryBrush,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    MaxLines = 1,
                    VerticalAlignment = VerticalAlignment.Center
                };
                Grid.SetColumn(tTitle, 1);
                row.Children.Add(tTitle);

                if (candOwned)
                {
                    var tOwned = new TextBlock
                    {
                        Text = UiText.Get("已在库中"),
                        FontSize = 11.5,
                        FontWeight = FontWeights.SemiBold,
                        Foreground = _dotExactBrush,
                        VerticalAlignment = VerticalAlignment.Center
                    };
                    Grid.SetColumn(tOwned, 2);
                    row.Children.Add(tOwned);
                }

                var metaRow = new Grid { ColumnSpacing = 8 };
                metaRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                metaRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                var tMeta = new TextBlock
                {
                    Text = $"{type} · {res} · {sz}",
                    FontSize = 11.5,
                    Foreground = _textSecondaryBrush,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    VerticalAlignment = VerticalAlignment.Center
                };
                var tSubs = new TextBlock
                {
                    Text = subs == "—" ? "—" : $"{subs} {UiText.Get("订阅")}",
                    FontSize = 11.5,
                    Foreground = _textSecondaryBrush,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    VerticalAlignment = VerticalAlignment.Center
                };
                Grid.SetColumn(tSubs, 1);
                metaRow.Children.Add(tMeta);
                metaRow.Children.Add(tSubs);
                Grid.SetColumn(metaRow, 1);
                if (candOwned)
                    Grid.SetColumnSpan(metaRow, 2);
                Grid.SetRow(metaRow, 1);
                row.Children.Add(metaRow);

                if (candOwned)
                {
                    var ownedRow = new Border
                    {
                        Child = row,
                        HorizontalAlignment = HorizontalAlignment.Stretch,
                        Padding = new Thickness(8, 6, 8, 6),
                        CornerRadius = new CornerRadius(6),
                        Background = active ? _selectedTintBrush : _transparentBrush,
                        BorderThickness = new Thickness(active ? 1 : 0),
                        BorderBrush = _tabAccentLineBrush
                    };
                    ToolTipService.SetToolTip(ownedRow, string.IsNullOrWhiteSpace(ws.Title) ? UiText.Get("已在库中") : $"{ws.Title} · {UiText.Get("已在库中")}");
                    listHost.Children.Add(ownedRow);
                }
                else
                {
                    var btn = new Button
                    {
                        Content = row,
                        HorizontalAlignment = HorizontalAlignment.Stretch,
                        HorizontalContentAlignment = HorizontalAlignment.Stretch,
                        Padding = new Thickness(8, 6, 8, 6),
                        CornerRadius = new CornerRadius(6),
                        Background = active ? _selectedTintBrush : _transparentBrush,
                        BorderThickness = new Thickness(active ? 1 : 0),
                        BorderBrush = _tabAccentLineBrush
                    };
                    ToolTipService.SetToolTip(btn, ws.Title);
                    ulong chosenId = ws.Id;
                    btn.Click += (_, _) =>
                    {
                        var resMut = _coordinator.SelectCompilationVersion(item.Key, currentEntry.EntryId, chosenId);
                        if (resMut.Succeeded)
                        {
                            dirty = false;
                            UiSoundService.Shared.Play(UiSoundCue.Tap);
                            flyout.Hide();
                            AfterItemMutated(item);
                        }
                        else if (resMut.Reason == WorkbenchActionReason.AlreadyOwned)
                        {
                            _options.ShowToast(UiText.Get("已在库中"), ws.Title);
                        }
                    };
                    listHost.Children.Add(btn);
                }
            }
        }

        PopulateVersions(entry);

        var footer = new Grid { ColumnSpacing = 8 };
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var lookupBtn = new Button
        {
            Content = UiText.Get("查找更多"),
            Height = 30,
            Padding = new Thickness(12, 0, 12, 0),
            CornerRadius = new CornerRadius(6),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Center,
            IsEnabled = !_isScanning && !_isExecuting
        };
        var compareBtn = new Button
        {
            Content = UiText.Get("对比封面"),
            Height = 30,
            Padding = new Thickness(12, 0, 12, 0),
            CornerRadius = new CornerRadius(6),
            VerticalContentAlignment = VerticalAlignment.Center,
            IsEnabled = entry.Candidates.Count > 0
        };
        compareBtn.Click += (_, _) =>
        {
            var latest = liveEntry;
            flyout.Hide();
            var cur = latest.Candidates.FirstOrDefault(c => c.Item.Id == latest.SelectedWorkshopId) ?? latest.Candidates.FirstOrDefault();
            if (cur is not null) OpenInspectorForCompilationEntry(item, latest, cur);
        };
        lookupBtn.Click += async (_, _) =>
        {
            lookupBtn.IsEnabled = false;
            lookupBtn.Content = UiText.Get("正在查找…");
            try
            {
                var res = await _coordinator.LookupAlternativesAsync(item.Key, liveEntry.EntryId, _windowCts.Token);
                if (_isClosed) return;
                liveEntry = _coordinator.EnsureCompilationEntries(item).FirstOrDefault(e => e.EntryId == liveEntry.EntryId) ?? liveEntry;
                if (!flyoutClosed)
                {
                    PopulateVersions(liveEntry);
                    compareBtn.IsEnabled = liveEntry.Candidates.Count > 0;
                    lookupBtn.Content = res.State == AlternativeLookupState.Empty ? UiText.Get("没找到其他版本") : UiText.Get("查找更多");
                    dirty = true;
                }
                else if (ReferenceEquals(CurrentItem, item))
                {
                    BindWorkspaceForItem(item);
                }
                RefreshVisibleWheelStates();
                UpdateExecutionBar();
                PersistCheckpointNowIfIdle();
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                if (!_isClosed) _options.ShowToast(UiText.Get("查找失败"), ex.Message);
            }
            finally
            {
                if (!_isClosed && !flyoutClosed) lookupBtn.IsEnabled = !_isScanning && !_isExecuting;
            }
        };

        flyout.Closed += (_, _) =>
        {
            flyoutClosed = true;
            if (dirty && !_isClosed && ReferenceEquals(CurrentItem, item))
                BindWorkspaceForItem(item);
        };

        Grid.SetColumn(compareBtn, 1);
        footer.Children.Add(lookupBtn);
        footer.Children.Add(compareBtn);
        host.Children.Add(footer);

        flyout.Content = host;
        flyout.ShowAt(target);

        if (entry.LookupState == AlternativeLookupState.NotLookedUp && entry.Candidates.Count <= 1)
            lookupBtn.Content = UiText.Get("找其他版本");
    }

    private async Task SelectAllCompilationEntriesAsync(BilibiliHarvestItem item)
    {
        var entries = _coordinator.EnsureCompilationEntries(item);
        foreach (var entry in entries)
        {
            if (entry.SelectedWorkshopId is > 0) continue;
            var best = entry.Candidates.FirstOrDefault();
            if (best is not null)
                _coordinator.SelectCompilationVersion(item.Key, entry.EntryId, best.Item.Id);
        }
        AfterItemMutated(item);
        await Task.CompletedTask;
    }

    private void DeselectAllCompilationEntries(BilibiliHarvestItem item)
    {
        var entries = _coordinator.EnsureCompilationEntries(item);
        foreach (var entry in entries)
        {
            if (entry.SelectedWorkshopId is > 0)
                _coordinator.SelectCompilationVersion(item.Key, entry.EntryId, null);
        }
        AfterItemMutated(item);
    }

    private async Task LookupAllCompilationAlternativesAsync(BilibiliHarvestItem item)
    {
        if (_isScanning || _isExecuting) return;
        var entries = _coordinator.EnsureCompilationEntries(item);
        foreach (var entry in entries)
        {
            if (_isClosed) return;
            if (entry.LookupState == AlternativeLookupState.Loaded) continue;
            try
            {
                await _coordinator.LookupAlternativesAsync(item.Key, entry.EntryId, _windowCts.Token);
                if (!_isClosed) AfterItemMutated(item);
            }
            catch (OperationCanceledException) { return; }
            catch (Exception) { }
        }
    }
}
