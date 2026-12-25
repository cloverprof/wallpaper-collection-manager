using Microsoft.UI.Xaml.Automation;
using WallArchivist.Services;

namespace WallArchivist.Views;

public sealed partial class MainPage
{
    private bool _checkingWorkshop;
    private bool _showingPendingReviews;
    private bool _classificationOpenBeforeReview;
    private string? _pendingReviewFeedback;

    private async void CheckWorkshopButton_Click(object sender, RoutedEventArgs e)
    {
        if (_checkingWorkshop || ViewModel.IsLoading) return;
        _checkingWorkshop = true;
        UpdateWorkshopCheckButton();
        string message;
        try
        {
            int added = await ViewModel.CheckNewSubscriptionsAsync();
            if (added > 0) _subscriptionTimesReadAt = default;
            message = added == 0 ? UiText.Get("没有新订阅的壁纸。") : UiText.Format($"已将 {added:N0} 张新壁纸加入待确认标签。");
        }
        catch (Exception error) when (IsClassificationError(error) || error is InvalidOperationException)
        {
            message = UiText.Format($"检查失败。{error.Message}");
        }
        finally
        {
            _checkingWorkshop = false;
            UpdateWorkshopCheckButton();
        }
        if (_showingPendingReviews)
        {
            _pendingReviewFeedback = message;
            UpdateUI();
        }
        else ShowToastNotification(UiText.Get("检查新订阅"), message);
    }

    private void UpdateWorkshopCheckButton()
    {
        CheckWorkshopButton.IsEnabled = !_checkingWorkshop && !ViewModel.IsLoading;
        CheckWorkshopIcon.Visibility = _checkingWorkshop ? Visibility.Collapsed : Visibility.Visible;
        CheckWorkshopProgress.Visibility = _checkingWorkshop ? Visibility.Visible : Visibility.Collapsed;
        CheckWorkshopProgress.IsActive = _checkingWorkshop;
    }

    private void PendingReviewButton_Changed(object sender, RoutedEventArgs e)
    {
        bool visible = PendingReviewButton.IsChecked == true;
        if (visible && WallpaperSetsToggle.IsChecked == true) SetWallpaperSetsOpen(false);
        CloseNavigation();
        if (visible == _showingPendingReviews) return;
        SetPendingReviewsVisible(visible);
        UpdateUI(resetScroll: true);
    }

    private void SetPendingReviewsVisible(bool visible)
    {
        if (_showingPendingReviews == visible) return;
        if (visible)
        {
            if (_isBatchMode) SetBatchMode(false);
            _classificationOpenBeforeReview = ClassificationPanel.Visibility == Visibility.Visible;
            _pendingReviewFeedback = null;
        }
        _showingPendingReviews = visible;
        PendingReviewButton.IsChecked = visible;
        PendingReviewPanel.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        bool classificationOpen = !visible && _classificationOpenBeforeReview;
        ClassificationToggle.IsChecked = classificationOpen;
        ClassificationPanel.Visibility = classificationOpen ? Visibility.Visible : Visibility.Collapsed;
        RefreshFolderChromeWash(ThemeService.Active);
        UpdateToolbarLayout();
    }

    private void UpdatePendingReviewControls(int visibleCount)
    {
        UpdateWorkshopCheckButton();
        int count = ViewModel.PendingReviewCount;
        PendingReviewDot.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
        string summary = count == 0 ? UiText.Get("暂无待确认壁纸") : UiText.Format($"{count:N0} 张待确认");
        string description = _showingPendingReviews ? UiText.Get("关闭待确认列表，返回之前浏览的壁纸库。")
            : UiText.Format($"查看新订阅的标签建议，逐张修改或确认。{summary}。");
        AutomationProperties.SetHelpText(PendingReviewButton, description);
        if (!_showingPendingReviews) return;

        PendingReviewSummary.Text = ViewModel.IsLoading ? UiText.Get("正在读取待确认记录…")
            : visibleCount < count ? UiText.Format($"{summary} · 显示 {visibleCount:N0} 张") : summary;
        PendingReviewSummary.Visibility = count > 0 || ViewModel.IsLoading ? Visibility.Visible : Visibility.Collapsed;
        ConfirmAllVisiblePendingButton.Visibility = visibleCount > 0 && !ViewModel.IsLoading && ViewModel.CanReviewClassification
            ? Visibility.Visible : Visibility.Collapsed;
        if (ConfirmAllVisiblePendingButton.Visibility == Visibility.Visible)
        {
            var visibleItems = ViewModel.VisiblePendingReviews();
            int ratingSkipped = visibleItems.Count(w => ViewModel.RatingSuggestionOf(w) is not null);
            int labelConfirmable = Math.Max(0, visibleItems.Count - ratingSkipped);
            ConfirmAllVisiblePendingButton.Content = ratingSkipped > 0
                ? UiText.Format($"批量通过标签 ({labelConfirmable})，跳过分级 ({ratingSkipped})")
                : UiText.Format($"批量通过标签 ({labelConfirmable})");
            ToolTipService.SetToolTip(ConfirmAllVisiblePendingButton, UiText.Get("仅清空无分级变动的待确认提醒，不影响后续在“规则与数据”中导出或交由 AI 补齐缺失标签；含分级建议的项会自动跳过。"));
        }
        PendingReviewInstructions.Visibility = visibleCount > 0 && !ViewModel.IsLoading ? Visibility.Visible : Visibility.Collapsed;
        string? message = ViewModel.ClassificationReviewNotice ?? _pendingReviewFeedback;
        PendingReviewFeedback.Text = message ?? "";
        PendingReviewFeedback.Visibility = message is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private async Task OpenWallpaperReviewAsync(WallpaperInfo wallpaper)
    {
        if (_editingClassification || IsContentDialogOpen || !ViewModel.CanReviewClassification || XamlRoot is not { } root) return;
        if (ViewModel.ReviewRevisionOf(wallpaper) is not { } revision) return;
        _editingClassification = true;
        try
        {
            await TryRunContentDialogScopeAsync(() => new ClassificationTagEditor(ViewModel, wallpaper, root, revision).ShowAsync());
        }
        finally
        {
            _editingClassification = false;
            UpdateUI();
        }
    }

    private async void ConfirmAllVisiblePendingButton_Click(object sender, RoutedEventArgs e)
    {
        if (_editingClassification || _batchOperationRunning || IsContentDialogOpen || !ViewModel.CanReviewClassification || XamlRoot is null) return;
        var visible = ViewModel.VisiblePendingReviews();
        if (visible.Count == 0) return;

        try
        {
            int skipped = visible.Count(w => ViewModel.RatingSuggestionOf(w) is not null);
            int confirmable = visible.Count - skipped;
            if (confirmable == 0)
            {
                ShowToastNotification(
                    UiText.Get("确认批量通过"),
                    UiText.Format($"这 {visible.Count:N0} 张壁纸包含待确认分级建议，请逐张打开确认。"));
                return;
            }

            if (confirmable > 1 || skipped > 0)
            {
                string prompt = skipped > 0
                    ? UiText.Format($"确定按当前标签结果批量确认其中 {confirmable:N0} 张待确认壁纸吗？其余 {skipped:N0} 张含分级建议，已自动跳过，需逐张确认。")
                    : UiText.Format($"确定按当前标签结果批量确认这 {confirmable:N0} 张待确认壁纸吗？");
                var dialog = new ContentDialog
                {
                    XamlRoot = XamlRoot,
                    Title = UiText.Get("确认批量通过"),
                    Content = new TextBlock
                    {
                        Text = prompt,
                        TextWrapping = TextWrapping.Wrap
                    },
                    PrimaryButtonText = UiText.Get("确定"),
                    CloseButtonText = UiText.Get("取消"),
                    DefaultButton = ContentDialogButton.Primary
                };
                FitBatchDialog(dialog);
                if (await TryShowContentDialogAsync(dialog) != ContentDialogResult.Primary) return;
            }

            int confirmed = ViewModel.ConfirmPendingReviewsBatch(visible);
            if (confirmed > 0)
            {
                UpdateUI();
                string message = skipped > 0
                    ? UiText.Format($"已确认 {confirmed:N0} 张壁纸；其余 {skipped:N0} 张含分级建议，已跳过。")
                    : UiText.Format($"已按当前结果确认 {confirmed:N0} 张壁纸。");
                ShowToastNotification(UiText.Get("已确认待确认标签"), message);
            }
            else
            {
                ShowToastNotification(
                    UiText.Get("确认批量通过"),
                    UiText.Get("没有可批量确认的壁纸（含分级建议的条目需逐张确认）。"));
            }
        }
        catch (Exception error) when (IsClassificationError(error) || error is InvalidOperationException)
        {
            ShowToastNotification(UiText.Get("确认批量通过"), error.Message);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine($"ConfirmAllVisiblePendingButton_Click error: {ex.Message}");
        }
    }

}
