using WallArchivist.Classification;
using WallArchivist.Services;
using WallArchivist.ViewModels;

namespace WallArchivist.Views;

public sealed partial class MainPage
{
    private bool _localVisionMenuAdded;
    private bool _runningLocalVision;

    private void InitializeLocalVisionMenu()
    {
        if (_localVisionMenuAdded || ClassificationDataButton.Flyout is not MenuFlyout flyout)
            return;
        _localVisionMenuAdded = true;

        var item = new MenuFlyoutItem
        {
            Text = UiText.Get("本地视觉初筛…"),
            Icon = new FontIcon { Glyph = "\uE7B3" }
        };
        ToolTipService.SetToolTip(item, UiText.Get("使用内置离线视觉模型为缺少景色标签的壁纸补充景色建议，不覆盖手动和已有词典分类。"));
        item.Click += async (_, _) => await OpenLocalVisualPreClassifyDialogAsync();

        // Insert right inside the AI & Rules submenu (or at top of the flyout if not found).
        MenuFlyoutSubItem? aiSubmenu = flyout.Items
            .OfType<MenuFlyoutSubItem>()
            .FirstOrDefault(s => string.Equals(s.Text, UiText.Get("AI 分类与规则"), StringComparison.Ordinal));
        if (aiSubmenu is not null)
        {
            aiSubmenu.Items.Insert(0, item);
            aiSubmenu.Items.Insert(1, new MenuFlyoutSeparator());
        }
        else
        {
            flyout.Items.Insert(Math.Min(4, flyout.Items.Count), item);
        }
    }

    private async Task OpenLocalVisualPreClassifyDialogAsync()
    {
        if (_runningLocalVision || _editingClassification || _workshopLookup is not null || ViewModel.IsLoading || XamlRoot is null)
            return;

        if (!LocalVisualClassifier.Shared.IsAvailable)
        {
            ShowClassificationNotice(UiText.Get("未找到内置视觉模型文件（Assets/Models），无法执行本地视觉初筛。"));
            return;
        }

        _runningLocalVision = true;
        try
        {
            var counts = ViewModel.CountLocalVisualCandidates();
            var scopeOptions = new List<(LocalVisualScanScope Scope, string Label, int Count)>
            {
                (LocalVisualScanScope.UnclassifiedMissingScenery,
                    UiText.Format($"未分类且缺少景色的壁纸（{counts.UnclassifiedMissingScenery:N0} 张，推荐）"),
                    counts.UnclassifiedMissingScenery),
                (LocalVisualScanScope.AllMissingScenery,
                    UiText.Format($"全库缺少景色标签的壁纸（{counts.AllMissingScenery:N0} 张）"),
                    counts.AllMissingScenery)
            };
            if (counts.FilteredMissingScenery > 0 && counts.FilteredMissingScenery < counts.AllMissingScenery)
            {
                scopeOptions.Add((LocalVisualScanScope.FilteredMissingScenery,
                    UiText.Format($"当前筛选结果中缺少景色的壁纸（{counts.FilteredMissingScenery:N0} 张）"),
                    counts.FilteredMissingScenery));
            }

            var scopeBox = new ComboBox
            {
                Header = UiText.Get("初筛范围"),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                ItemsSource = scopeOptions.Select(o => o.Label).ToArray(),
                SelectedIndex = counts.UnclassifiedMissingScenery > 0 ? 0 : 1
            };

            var faceFramingToggle = new ToggleSwitch
            {
                Header = UiText.Get("启用智能人脸取景（横幅与左栏）"),
                IsOn = ThemeService.Active.Current.SmartFaceFraming,
                OnContent = UiText.Get("开启"),
                OffContent = UiText.Get("关闭")
            };

            var body = new StackPanel { Spacing = 10 };
            body.Children.Add(new TextBlock
            {
                Text = UiText.Get("使用内置离线 TinyCLIP 模型为缺少景色标签的壁纸生成初步景色建议。绝不覆盖你的手动标签或已有词典/社区分类，应用前可预览并支持快照回滚。模型在空闲 18 秒后自动释放内存。"),
                TextWrapping = TextWrapping.Wrap,
                FontSize = 12,
                Foreground = ThemeService.Brush("TextSecondaryBrush")
            });
            body.Children.Add(scopeBox);
            body.Children.Add(faceFramingToggle);

            var startDialog = new ContentDialog
            {
                Title = UiText.Get("本地视觉初筛"),
                XamlRoot = XamlRoot,
                Content = body,
                PrimaryButtonText = UiText.Get("开始离线初筛"),
                CloseButtonText = UiText.Get("取消"),
                DefaultButton = ContentDialogButton.Primary,
                IsPrimaryButtonEnabled = scopeOptions[Math.Clamp(scopeBox.SelectedIndex, 0, scopeOptions.Count - 1)].Count > 0
            };
            scopeBox.SelectionChanged += (_, _) =>
            {
                int idx = Math.Clamp(scopeBox.SelectedIndex, 0, scopeOptions.Count - 1);
                startDialog.IsPrimaryButtonEnabled = scopeOptions[idx].Count > 0;
            };
            FitBatchDialog(startDialog);

            var startChoice = await startDialog.ShowAsync();

            // Persist SmartFaceFraming toggle change even if user only toggled it and clicked Close or Start.
            if (faceFramingToggle.IsOn != ThemeService.Active.Current.SmartFaceFraming)
            {
                var updated = ThemeService.Active.Current with { SmartFaceFraming = faceFramingToggle.IsOn };
                updated.Save(LocalDataPaths.ProfileDirectory);
                ThemeService.Active.RecordPersisted(updated);
                ThemeService.Active.Apply(updated);
            }

            if (startChoice != ContentDialogResult.Primary) return;

            var chosen = scopeOptions[Math.Clamp(scopeBox.SelectedIndex, 0, scopeOptions.Count - 1)];
            if (chosen.Count == 0)
            {
                ShowClassificationNotice(UiText.Get("当前范围内没有缺少景色标签的工坊壁纸。"));
                return;
            }

            var report = await RunLocalVisualScanWithProgressAsync(chosen.Scope, chosen.Count);
            if (report is null) return;

            if (report.Suggestions.Count == 0)
            {
                ShowClassificationNotice(UiText.Format($"已离线分析 {report.ScannedCount:N0} 张壁纸（耗时 {report.ElapsedMilliseconds / 1000.0:F1}s），未发现高置信度景色建议（纯人物/抽象壁纸已自动过滤）。"));
                return;
            }

            await ShowLocalVisualPreviewAndApplyDialogAsync(report);
        }
        catch (OperationCanceledException)
        {
            ShowClassificationNotice(UiText.Get("已取消本地视觉初筛。"));
        }
        catch (Exception ex) when (IsClassificationError(ex) || ex is InvalidOperationException)
        {
            ShowClassificationNotice(UiText.Format($"本地视觉初筛失败。{ex.Message}"));
        }
        finally
        {
            _runningLocalVision = false;
        }
    }

    private async Task<LocalVisualScanReport?> RunLocalVisualScanWithProgressAsync(LocalVisualScanScope scope, int totalCount)
    {
        if (XamlRoot is null) return null;

        using var cts = new CancellationTokenSource();
        var progressBar = new ProgressBar { Minimum = 0, Maximum = Math.Max(1, totalCount), Value = 0 };
        var statusText = new TextBlock
        {
            Text = UiText.Format($"正在加载离线视觉模型并分析 0 / {totalCount:N0} 张…"),
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12
        };
        var content = new StackPanel { Spacing = 10 };
        content.Children.Add(statusText);
        content.Children.Add(progressBar);

        var dialog = new ContentDialog
        {
            Title = UiText.Get("本地视觉初筛"),
            XamlRoot = XamlRoot,
            Content = content,
            CloseButtonText = UiText.Get("取消")
        };
        FitBatchDialog(dialog);

        bool closedByWork = false;
        bool dialogOpened = false;
        dialog.Opened += (_, _) =>
        {
            dialogOpened = true;
            if (closedByWork) dialog.Hide();
        };
        dialog.CloseButtonClick += (_, _) =>
        {
            if (!closedByWork) cts.Cancel();
        };

        var progress = new Progress<LocalVisualScanProgress>(p =>
        {
            progressBar.Maximum = Math.Max(1, p.Total);
            progressBar.Value = p.Completed;
            statusText.Text = UiText.Format($"已分析 {p.Completed:N0} / {p.Total:N0} 张 · 识别到 {p.Matched:N0} 张高置信度景色");
        });

        LocalVisualScanReport? report = null;
        Exception? failure = null;

        // Start on UI thread so CollectLocalVisualCandidates snapshots UI-owned collections safely
        // before ScanLocalVisualSceneryAsync hops to Task.Run for WIC decode + ONNX inference.
        async Task RunScanAsync()
        {
            try
            {
                report = await ViewModel.ScanLocalVisualSceneryAsync(scope, progress, cts.Token);
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            finally
            {
                closedByWork = true;
                if (dialogOpened) dialog.Hide();
            }
        }

        var scanTask = RunScanAsync();

        await dialog.ShowAsync();
        await scanTask;

        if (failure is OperationCanceledException) return null;
        if (failure is not null) throw failure;
        return report;
    }

    private async Task ShowLocalVisualPreviewAndApplyDialogAsync(LocalVisualScanReport report)
    {
        if (XamlRoot is null) return;

        // Group suggestions by scenery category so the user can review and toggle categories cleanly.
        var countsByScenery = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var s in report.Suggestions)
        {
            foreach (string id in s.SceneryIds)
                countsByScenery[id] = countsByScenery.GetValueOrDefault(id) + 1;
        }

        var categoryChecks = new List<(string Id, CheckBox Box)>();
        var categoryPanel = new StackPanel { Spacing = 4 };
        foreach (var kv in countsByScenery.OrderByDescending(k => k.Value).ThenBy(k => k.Key, StringComparer.Ordinal))
        {
            string name = report.SceneryDisplayNames.TryGetValue(kv.Key, out var n) ? n : kv.Key;
            var cb = new CheckBox
            {
                Content = UiText.Format($"{name}（{kv.Value:N0} 张）"),
                IsChecked = true
            };
            categoryChecks.Add((kv.Key, cb));
            categoryPanel.Children.Add(cb);
        }

        var samplesPanel = new StackPanel { Spacing = 3 };
        foreach (var s in report.Suggestions.OrderByDescending(x => x.Matches[0].Probability).Take(12))
        {
            samplesPanel.Children.Add(new TextBlock
            {
                Text = $"• {s.DisplayName}  →  {s.EvidenceClue}",
                FontSize = 12,
                TextTrimming = TextTrimming.CharacterEllipsis
            });
        }

        var body = new StackPanel { Spacing = 10 };
        body.Children.Add(new TextBlock
        {
            Text = UiText.Format($"共扫描 {report.ScannedCount:N0} 张壁纸（耗时 {report.ElapsedMilliseconds / 1000.0:F1}s），为 {report.Suggestions.Count:N0} 张生成了高置信度景色建议（{report.SuppressedByAnchorCount:N0} 张人物/纯图已自动跳过）。"),
            TextWrapping = TextWrapping.Wrap
        });
        body.Children.Add(new TextBlock
        {
            Text = UiText.Get("勾选要保留的景色分类（仅补充缺失景色，不覆盖已有标签，合并前会自动生成回滚快照）："),
            FontSize = 12,
            Foreground = ThemeService.Brush("TextSecondaryBrush"),
            TextWrapping = TextWrapping.Wrap
        });
        body.Children.Add(categoryPanel);
        if (samplesPanel.Children.Count > 0)
        {
            body.Children.Add(new TextBlock
            {
                Text = UiText.Get("高置信度样例预览："),
                FontSize = 12,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
            });
            body.Children.Add(samplesPanel);
        }

        var previewDialog = new ContentDialog
        {
            Title = UiText.Get("预览本地视觉初筛结果"),
            XamlRoot = XamlRoot,
            Content = new ScrollViewer
            {
                MaxHeight = 400,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Content = body
            },
            PrimaryButtonText = UiText.Get("合并应用"),
            CloseButtonText = UiText.Get("取消"),
            DefaultButton = ContentDialogButton.Primary
        };

        void UpdateApplyEnabled()
        {
            previewDialog.IsPrimaryButtonEnabled = categoryChecks.Any(c => c.Box.IsChecked == true);
        }
        foreach (var (_, box) in categoryChecks)
        {
            box.Checked += (_, _) => UpdateApplyEnabled();
            box.Unchecked += (_, _) => UpdateApplyEnabled();
        }
        FitBatchDialog(previewDialog);

        if (await previewDialog.ShowAsync() != ContentDialogResult.Primary)
            return;

        var allowed = categoryChecks.Where(c => c.Box.IsChecked == true).Select(c => c.Id).ToHashSet(StringComparer.Ordinal);
        var filtered = new List<LocalVisualSuggestion>();
        foreach (var s in report.Suggestions)
        {
            var keptMatches = s.Matches.Where(m => allowed.Contains(m.SceneryId)).ToArray();
            if (keptMatches.Length == 0) continue;
            filtered.Add(s with
            {
                SceneryIds = keptMatches.Select(m => m.SceneryId).ToArray(),
                Matches = keptMatches,
                EvidenceClue = LocalVisualClassifier.FormatEvidenceClue(keptMatches, report.SceneryDisplayNames)
            });
        }

        if (filtered.Count == 0) return;

        var decision = await ViewModel.ApplyLocalVisualSuggestionsAsync(filtered);
        UpdateUI();
        ShowClassificationNotice(UiText.Format($"已为 {decision.IncludedCount:N0} 张壁纸补充离线视觉景色标签（保留已有与手动标签；可在「规则与数据 → 备份 → 回滚快照」一键撤销）。"));
    }
}
