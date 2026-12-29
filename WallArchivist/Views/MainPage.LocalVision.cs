using WallArchivist.Classification;
using WallArchivist.Services;
using WallArchivist.ViewModels;

namespace WallArchivist.Views;

public sealed partial class MainPage
{
    private bool _runningLocalVision;

    private static bool IsLocalVisionError(Exception ex) =>
        IsClassificationError(ex)
        || ex is InvalidOperationException
        || LazyOnnxSession.IsRecoverableSessionException(ex);

    private static string FormatLocalVisionErrorDetail(Exception ex) =>
        ex is TypeInitializationException tie && tie.InnerException is { Message.Length: > 0 } inner
            ? inner.Message
            : ex.Message;

    private async void LocalSceneryPreClassifyMenu_Click(object sender, RoutedEventArgs e)
    {
        try { await OpenLocalVisualPreClassifyDialogAsync(); }
        catch (Exception ex) when (IsLocalVisionError(ex))
        {
            ShowClassificationNotice(UiText.Format($"本地视觉初筛失败。{FormatLocalVisionErrorDetail(ex)}"));
        }
    }

    private async void ScanVisualVibeMenu_Click(object sender, RoutedEventArgs e)
    {
        try { await OpenVisualVibeScanDialogAsync(); }
        catch (Exception ex) when (IsLocalVisionError(ex))
        {
            ShowClassificationNotice(UiText.Format($"色调与画风扫描失败。{FormatLocalVisionErrorDetail(ex)}"));
        }
    }

    private async void ScanVisualObjectsMenu_Click(object sender, RoutedEventArgs e)
    {
        try { await OpenVisualObjectScanDialogAsync(); }
        catch (Exception ex) when (IsLocalVisionError(ex))
        {
            ShowClassificationNotice(UiText.Format($"物体与元素识别失败。{FormatLocalVisionErrorDetail(ex)}"));
        }
    }

    private async Task OpenLocalVisualPreClassifyDialogAsync()
    {
        if (_runningLocalVision || _editingClassification || _workshopLookup is not null || ViewModel.IsLoading || XamlRoot is null)
            return;

        _runningLocalVision = true;
        try
        {
            if (!LocalVisualClassifier.Shared.IsAvailable)
            {
                ShowClassificationNotice(UiText.Get("未找到内置视觉模型文件（Assets/Models），无法执行本地视觉初筛。"));
                return;
            }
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
                Text = UiText.Get("使用本地离线 TinyCLIP 模型为缺少景色标签的壁纸生成建议，不覆盖手动标签或已有分类。"),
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

            var report = await RunVisionScanAsync<LocalVisualScanProgress, LocalVisualScanReport>(
                chosen.Count, UiText.Get("本地视觉初筛"),
                UiText.Format($"正在加载离线视觉模型并分析 0 / {chosen.Count:N0} 张…"),
                (progress, token) => ViewModel.ScanLocalVisualSceneryAsync(chosen.Scope, progress, token),
                static p => (p.Completed, p.Total, UiText.Format($"已分析 {p.Completed:N0} / {p.Total:N0} 张 · 识别到 {p.Matched:N0} 张高置信度景色")),
                keepPartialResults: false);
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
        catch (Exception ex) when (IsLocalVisionError(ex))
        {
            ShowClassificationNotice(UiText.Format($"本地视觉初筛失败。{FormatLocalVisionErrorDetail(ex)}"));
        }
        finally
        {
            _runningLocalVision = false;
        }
    }

    private async Task<TReport?> RunVisionScanAsync<TProgress, TReport>(
        int totalCount, string title, string initialText,
        Func<IProgress<TProgress>, CancellationToken, Task<TReport>> scan,
        Func<TProgress, (int Completed, int Total, string Text)> describe,
        bool keepPartialResults) where TReport : class
    {
        if (XamlRoot is null) return null;

        using var cts = new CancellationTokenSource();
        var progressBar = new ProgressBar { Minimum = 0, Maximum = Math.Max(1, totalCount), Value = 0 };
        var statusText = new TextBlock
        {
            Text = initialText,
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12
        };
        var content = new StackPanel { Spacing = 10 };
        content.Children.Add(statusText);
        content.Children.Add(progressBar);

        var dialog = new ContentDialog
        {
            Title = title,
            XamlRoot = XamlRoot,
            Content = content,
            CloseButtonText = UiText.Get("取消")
        };
        FitBatchDialog(dialog);

        bool closedByWork = false;
        bool dialogOpened = false;
        void CancelIfRunning()
        {
            if (closedByWork) return;
            try { cts.Cancel(); }
            catch (ObjectDisposedException) { }
        }
        dialog.Opened += (_, _) =>
        {
            dialogOpened = true;
            if (closedByWork) dialog.Hide();
        };
        dialog.CloseButtonClick += (_, _) => CancelIfRunning();
        dialog.Closed += (_, _) =>
        {
            dialogOpened = false;
            CancelIfRunning();
        };

        var progress = new Progress<TProgress>(update =>
        {
            var (completed, total, text) = describe(update);
            progressBar.Maximum = Math.Max(1, total);
            progressBar.Value = completed;
            statusText.Text = text;
        });

        TReport? report = null;
        Exception? failure = null;

        // Snapshot UI-owned collections before the scan hands work to the decoder.
        async Task RunScanAsync()
        {
            try
            {
                report = await scan(progress, cts.Token);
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

        try
        {
            await dialog.ShowAsync();
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException)
        {
            CancelIfRunning();
            await scanTask;
            throw;
        }
        await scanTask;

        if (failure is OperationCanceledException || (!keepPartialResults && cts.IsCancellationRequested)) return null;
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
            Text = UiText.Get("勾选要添加的景色分类（只补充缺失标签，合并前自动保存快照）："),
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
        ShowClassificationNotice(UiText.Format($"已为 {decision.IncludedCount:N0} 张壁纸补充离线视觉景色标签（保留已有与手动标签；可在「设置 → 配置备份与还原 → 回滚历史快照…」撤销）。"));
    }

    private bool IsVisualVibeEmptyPromptNeeded()
    {
        if (ViewModel.VisualStyleIndexedCount > 0 || ViewModel.LibraryCount == 0)
            return false;
        if (ClassificationPanel.Visibility == Visibility.Visible
            && _folderPath.Grouping is { } kind
            && VisualStyleTaxonomy.IsVisualFacet(kind))
            return true;
        return WallpaperSearchQuery.Parse(ViewModel.SearchText, expandAliases: false).UsesVisualStyle;
    }

    private async Task OpenVisualVibeScanDialogAsync()
    {
        if (_runningLocalVision || _editingClassification || _workshopLookup is not null || ViewModel.IsLoading || XamlRoot is null)
            return;

        _runningLocalVision = true;
        try
        {
            var (totalWithPreview, alreadyIndexed, pendingCount) = await ViewModel.CountVisualVibeStatusAsync();
            if (totalWithPreview == 0)
            {
                ShowClassificationNotice(UiText.Get("当前壁纸库中没有可分析预览图的壁纸。"));
                return;
            }

            bool hasSemantic = VisualVibeClassifier.Shared.IsSemanticAvailable;
            var forceCheck = new CheckBox
            {
                Content = UiText.Format($"强制全量重新扫描（全部 {totalWithPreview:N0} 张）"),
                IsChecked = pendingCount == 0 && alreadyIndexed > 0
            };

            var body = new StackPanel { Spacing = 10 };
            body.Children.Add(new TextBlock
            {
                Text = hasSemantic
                    ? UiText.Get("单次解码同步提取视觉色调（含多彩与未分类）、明暗度、画面繁简与画风（不确定则归入未分类）。结果写入独立索引文件，绝不污染你的手动分类规则，模型空闲 18 秒后自动释放内存。")
                    : UiText.Get("未找到离线画风向量库，将仅执行极速像素分析（视觉色调、明暗度、画面繁简）。结果写入独立索引文件，不修改分类规则。"),
                TextWrapping = TextWrapping.Wrap,
                FontSize = 12,
                Foreground = ThemeService.Brush("TextSecondaryBrush")
            });
            body.Children.Add(new TextBlock
            {
                Text = UiText.Format($"全库可扫描 {totalWithPreview:N0} 张 · 已最新 {alreadyIndexed:N0} 张 · 待增量扫描 {pendingCount:N0} 张"),
                TextWrapping = TextWrapping.Wrap,
                FontSize = 13
            });
            if (alreadyIndexed > 0)
                body.Children.Add(forceCheck);

            var startDialog = new ContentDialog
            {
                Title = UiText.Get("扫描色调与画风"),
                XamlRoot = XamlRoot,
                Content = body,
                PrimaryButtonText = pendingCount > 0 ? UiText.Get("开始增量扫描") : UiText.Get("重新扫描"),
                CloseButtonText = UiText.Get("取消"),
                DefaultButton = ContentDialogButton.Primary
            };
            FitBatchDialog(startDialog);

            if (await startDialog.ShowAsync() != ContentDialogResult.Primary)
                return;

            bool forceRescan = forceCheck.IsChecked == true;
            var report = await RunVisionScanAsync<VisualVibeScanProgress, VisualVibeScanReport>(
                totalWithPreview, UiText.Get("扫描色调与画风"),
                UiText.Format($"正在准备扫描 0 / {totalWithPreview:N0} 张壁纸…"),
                (progress, token) => ViewModel.ScanVisualVibeAsync(forceRescan, progress, token),
                static p => (p.Completed, p.Total, UiText.Format($"进度 {p.Completed:N0} / {p.Total:N0} · 新分析 {p.Scanned:N0} 张 · 跳过最新 {p.SkippedUpToDate:N0} 张")),
                keepPartialResults: true);
            if (report is null) return;

            UpdateUI(resetScroll: true);

            if (report.Canceled)
            {
                ShowClassificationNotice(UiText.Format($"已取消视觉扫描，并保留本次新扫描的 {report.ScannedCount:N0} 张结果（累计已索引 {report.IndexedTotalCount:N0} 张）。"));
            }
            else if (report.ScannedCount == 0 && report.SkippedUpToDateCount > 0)
            {
                ShowClassificationNotice(UiText.Format($"全部 {report.SkippedUpToDateCount:N0} 张壁纸视觉索引均已是最新，可直接按色调、明暗、画面繁简或画风浏览与搜索。"));
            }
            else
            {
                ShowClassificationNotice(UiText.Format($"视觉扫描完成：新分析 {report.ScannedCount:N0} 张、跳过最新 {report.SkippedUpToDateCount:N0} 张（耗时 {report.ElapsedMilliseconds / 1000.0:F1}s），累计已索引 {report.IndexedTotalCount:N0} 张。"));
            }
        }
        catch (Exception ex) when (IsLocalVisionError(ex))
        {
            ShowClassificationNotice(UiText.Format($"色调与画风扫描失败。{FormatLocalVisionErrorDetail(ex)}"));
        }
        finally
        {
            _runningLocalVision = false;
        }
    }

    private async Task OpenVisualObjectScanDialogAsync()
    {
        if (_runningLocalVision || _editingClassification || _workshopLookup is not null || ViewModel.IsLoading || XamlRoot is null)
            return;

        _runningLocalVision = true;
        try
        {
            if (!LocalObjectClassifier.Shared.IsAvailable)
            {
                ShowClassificationNotice(UiText.Get("未找到内置物体视觉向量库（Assets/Models），无法执行本地物体/元素识别。"));
                return;
            }

            var (totalWithPreview, alreadyIndexed, pendingCount) = await ViewModel.CountVisualObjectStatusAsync();
            if (totalWithPreview == 0)
            {
                ShowClassificationNotice(UiText.Get("当前壁纸库中没有可分析预览图的壁纸。"));
                return;
            }

            var forceCheck = new CheckBox
            {
                Content = UiText.Format($"强制全量重新识别（全部 {totalWithPreview:N0} 张）"),
                IsChecked = pendingCount == 0 && alreadyIndexed > 0
            };

            var body = new StackPanel { Spacing = 10 };
            body.Children.Add(new TextBlock
            {
                Text = UiText.Get("复用内置 TinyCLIP 模型以 5-crop 局部采样离线识别壁纸中的标志性物体与元素（天空、水面、花木、跑车、列车、建筑、乐器、机甲武器、时钟、雨伞、霓虹灯饰、翅膀光环、书桌窗景等）。结果写入独立本地索引，不覆盖手动标签，模型空闲 18 秒后自动释放内存。"),
                TextWrapping = TextWrapping.Wrap,
                FontSize = 12,
                LineHeight = 18,
                Foreground = ThemeService.Brush("TextSecondaryBrush")
            });
            var countSummary = new TextBlock
            {
                Text = UiText.Format($"全库可识别 {totalWithPreview:N0} 张 · 已最新 {alreadyIndexed:N0} 张 · 待增量识别 {pendingCount:N0} 张"),
                TextWrapping = TextWrapping.Wrap,
                FontSize = 13,
                LineHeight = 19
            };
            Microsoft.UI.Xaml.Documents.Typography.SetNumeralAlignment(countSummary, FontNumeralAlignment.Tabular);
            body.Children.Add(countSummary);
            if (alreadyIndexed > 0)
                body.Children.Add(forceCheck);

            var startDialog = new ContentDialog
            {
                Title = UiText.Get("本地物体/元素识别"),
                XamlRoot = XamlRoot,
                Content = body,
                PrimaryButtonText = pendingCount > 0 ? UiText.Get("开始增量识别") : UiText.Get("重新识别"),
                CloseButtonText = UiText.Get("取消"),
                DefaultButton = ContentDialogButton.Primary
            };
            FitBatchDialog(startDialog);

            if (await startDialog.ShowAsync() != ContentDialogResult.Primary)
                return;

            bool forceRescan = forceCheck.IsChecked == true;
            var report = await RunVisionScanAsync<VisualObjectScanProgress, VisualObjectScanReport>(
                totalWithPreview, UiText.Get("本地物体/元素识别"),
                UiText.Format($"正在准备识别 0 / {totalWithPreview:N0} 张壁纸…"),
                (progress, token) => ViewModel.ScanVisualObjectsAsync(forceRescan, progress, token),
                static p => (p.Completed, p.Total, UiText.Format($"进度 {p.Completed:N0} / {p.Total:N0} · 新识别 {p.Scanned:N0} 张 · 命中 {p.MatchedItems:N0} 张")),
                keepPartialResults: true);
            if (report is null) return;

            UpdateUI(resetScroll: true);

            if (report.Canceled)
            {
                ShowClassificationNotice(UiText.Format($"已取消物体/元素识别，并保留本次新识别的 {report.ScannedCount:N0} 张结果（累计已索引 {report.IndexedTotalCount:N0} 张）。"));
            }
            else if (report.ScannedCount == 0 && report.SkippedUpToDateCount > 0)
            {
                ShowClassificationNotice(UiText.Format($"全部 {report.SkippedUpToDateCount:N0} 张壁纸物体/元素索引均已是最新，可在分类目录按「物体/元素」浏览或用 obj: 搜索。"));
            }
            else
            {
                ShowClassificationNotice(UiText.Format($"物体/元素识别完成：新识别 {report.ScannedCount:N0} 张（命中 {report.MatchedItemsCount:N0} 张）、跳过最新 {report.SkippedUpToDateCount:N0} 张（耗时 {report.ElapsedMilliseconds / 1000.0:F1}s），累计已索引 {report.IndexedTotalCount:N0} 张。"));
            }
        }
        catch (Exception ex) when (IsLocalVisionError(ex))
        {
            ShowClassificationNotice(UiText.Format($"物体与元素识别失败。{FormatLocalVisionErrorDetail(ex)}"));
        }
        finally
        {
            _runningLocalVision = false;
        }
    }
}
