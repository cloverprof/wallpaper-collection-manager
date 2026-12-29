using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Input;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using WallArchivist.Classification;
using WallArchivist.Controls;
using WallArchivist.Services;
using Windows.System;

namespace WallArchivist.Views;

public sealed partial class WorkshopBrowserWindow
{
    private enum PickerRowKind { Header, Creator, Resolvable }

    private sealed class CreatorPickerRowModel
    {
        public required PickerRowKind Kind { get; init; }
        public required string Title { get; init; }
        public string? Meta { get; init; }
        public WorkshopCreatorRef? Creator { get; init; }
        public WorkshopCreatorInput? ResolvableInput { get; init; }
        public bool IsResolving { get; set; }
        public string? StatusTag { get; set; }
    }

    private sealed class CreatorPickerRowHolder
    {
        public required Grid Root { get; init; }
        public required TextBlock HeaderText { get; init; }
        public required Border RowSurface { get; init; }
        public required Border SealBorder { get; init; }
        public required TextBlock SealGlyph { get; init; }
        public required TextBlock NameText { get; init; }
        public required TextBlock MetaText { get; init; }
        public required Button ActionButton { get; init; }
        public required ProgressRing BusyRing { get; init; }
        public CreatorPickerRowModel? Model { get; set; }
        public bool Hovered { get; set; }
    }

    private sealed class CreatorPickerRowFactory(WorkshopBrowserWindow owner) : IElementFactory
    {
        private readonly Stack<CreatorPickerRowHolder> _pool = new();

        public UIElement GetElement(ElementFactoryGetArgs args)
        {
            var holder = _pool.TryPop(out var spare) ? spare : owner.CreateCreatorPickerRow();
            if (args.Data is CreatorPickerRowModel model)
            {
                holder.Model = model;
                owner.BindCreatorPickerRow(holder, model);
            }
            return holder.Root;
        }

        public void RecycleElement(ElementFactoryRecycleArgs args)
        {
            if (args.Element is not Grid { Tag: CreatorPickerRowHolder holder }) return;
            holder.Model = null;
            holder.Hovered = false;
            holder.BusyRing.IsActive = false;
            if (!owner._isClosed && _pool.Count < 24)
                _pool.Push(holder);
        }
    }

    private readonly ObservableCollection<CreatorPickerRowModel> _pickerRows = [];
    private readonly List<(WorkshopCreatorRef Creator, string? StatusTag)> _pickerResolved = [];
    private readonly Dictionary<string, (bool IsResolving, string? StatusTag)> _pickerResolveStates = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<WorkshopCreatorRef> _pickerDiscovered = [];
    private DispatcherTimer? _pickerDebounceTimer;
    private CancellationTokenSource? _pickerAsyncCts;
    private bool _pickerOpen;
    private bool _pickerScopeDirty;
    private int _pickerFocusedIndex = -1;

    private TextBlock? _pickerTitleText;
    private TextBlock? _pickerCountText;
    private TextBox? _pickerInputBox;
    private StackPanel? _pickerSelectedHost;
    private WrapPanelHost? _pickerChipsHost;
    private ItemsRepeater? _pickerListRepeater;
    private Button? _pickerDiscoverButton;
    private SegmentedIconStrip? _pickerViewStrip;
    private Button? _pickerDoneButton;
    private TextBlock? _pickerViewLabel;

    private sealed class WrapPanelHost : StackPanel { }

    private void InitializeCreatorPickerFlyout()
    {
        UiFlyouts.Decorate(CreatorPickerFlyout);
        CreatorPickerHost.Children.Clear();
        CreatorPickerHost.RowDefinitions.Clear();
        CreatorPickerHost.RowSpacing = 8;

        for (int i = 0; i < 6; i++)
        {
            CreatorPickerHost.RowDefinitions.Add(new RowDefinition
            {
                Height = i == 3 ? new GridLength(1, GridUnitType.Star) : GridLength.Auto
            });
        }

        // Row 0: Header
        var header = new Grid();
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _pickerTitleText = new TextBlock
        {
            Text = UiText.Get("按作者搜索"),
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            Foreground = _textPrimaryBrush,
            VerticalAlignment = VerticalAlignment.Center
        };
        _pickerCountText = new TextBlock
        {
            FontSize = 12,
            Foreground = _textSecondaryBrush,
            VerticalAlignment = VerticalAlignment.Center
        };
        Typography.SetNumeralAlignment(_pickerCountText, FontNumeralAlignment.Tabular);
        header.Children.Add(_pickerTitleText);
        Grid.SetColumn(_pickerCountText, 1);
        header.Children.Add(_pickerCountText);
        CreatorPickerHost.Children.Add(header);

        // Row 1: Search / Paste Input (GlassCompactTextBoxStyle, 32 DIP)
        _pickerInputBox = new TextBox
        {
            Height = 32,
            FontSize = 13,
            PlaceholderText = UiText.Get("名称、Steam ID、主页链接或自定义网址")
        };
        if (Application.Current.Resources.TryGetValue("GlassCompactTextBoxStyle", out object? compactStyleObj)
            && compactStyleObj is Style compactStyle)
        {
            _pickerInputBox.Style = compactStyle;
        }
        AutomationProperties.SetName(_pickerInputBox, UiText.Get("按作者搜索"));
        _pickerInputBox.TextChanged += PickerInputBox_TextChanged;
        _pickerInputBox.KeyDown += PickerInputBox_KeyDown;
        Grid.SetRow(_pickerInputBox, 1);
        CreatorPickerHost.Children.Add(_pickerInputBox);

        // Row 2: Selected chips
        _pickerChipsHost = new WrapPanelHost
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6
        };
        var chipsScroll = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = _pickerChipsHost
        };
        _pickerSelectedHost = new StackPanel
        {
            Spacing = 4,
            Visibility = Visibility.Collapsed,
            Children =
            {
                new TextBlock
                {
                    Text = UiText.Get("已选"),
                    FontSize = 11,
                    FontWeight = FontWeights.SemiBold,
                    CharacterSpacing = 50,
                    Foreground = _textSecondaryBrush
                },
                chipsScroll
            }
        };
        Grid.SetRow(_pickerSelectedHost, 2);
        CreatorPickerHost.Children.Add(_pickerSelectedHost);

        // Row 3: Scrollable list (ItemsRepeater + StackLayout, pool <= 24)
        _pickerListRepeater = new ItemsRepeater
        {
            Layout = new StackLayout { Spacing = 4 },
            ItemTemplate = new CreatorPickerRowFactory(this),
            ItemsSource = _pickerRows
        };
        var listScroll = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            MaxHeight = 290,
            Margin = new Thickness(0, 8, 0, 0),
            Content = _pickerListRepeater
        };
        Grid.SetRow(listScroll, 3);
        CreatorPickerHost.Children.Add(listScroll);

        // Row 4: Explicit Discover button (<=1 request)
        _pickerDiscoverButton = new Button
        {
            Style = (Style)Root.Resources["WsGhostButtonStyle"],
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Left,
            Height = 32,
            Visibility = Visibility.Collapsed,
            Foreground = _accentBrush
        };
        _pickerDiscoverButton.Click += PickerDiscoverButton_Click;
        Grid.SetRow(_pickerDiscoverButton, 4);
        CreatorPickerHost.Children.Add(_pickerDiscoverButton);

        // Row 5: Footer (View segmented strip + Done primary 32 DIP)
        var footer = new Grid { ColumnSpacing = 10, Margin = new Thickness(0, 8, 0, 0) };
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        _pickerViewLabel = new TextBlock
        {
            Text = UiText.Get("视图"),
            FontSize = 12,
            Foreground = _textSecondaryBrush,
            VerticalAlignment = VerticalAlignment.Center
        };
        _pickerViewStrip = new SegmentedIconStrip(
            [
                new SegmentedOption(UiText.Get("文件夹"), "\uE8B7"),
                new SegmentedOption(UiText.Get("合并"), "\uE8FD")
            ],
            initialIndex: _creatorViewMode == WorkshopCreatorViewMode.Combined ? 1 : 0,
            _glassControls,
            automationName: UiText.Get("视图"));
        _pickerViewStrip.SelectionChanged += idx =>
        {
            if (_suppressUiEvents || IsClosingOrHidden) return;
            SetCreatorViewMode(idx == 1 ? WorkshopCreatorViewMode.Combined : WorkshopCreatorViewMode.Folders);
        };

        _pickerDoneButton = new Button
        {
            Style = (Style)Root.Resources["WsSearchSubmitButtonStyle"],
            Height = 32,
            Padding = new Thickness(16, 0, 16, 0),
            Content = UiText.Get("完成")
        };
        NameAction(_pickerDoneButton, UiText.Get("完成"));
        _pickerDoneButton.Click += (_, _) => CreatorPickerFlyout.Hide();

        footer.Children.Add(_pickerViewLabel);
        Grid.SetColumn(_pickerViewStrip, 1);
        footer.Children.Add(_pickerViewStrip);
        Grid.SetColumn(_pickerDoneButton, 2);
        footer.Children.Add(_pickerDoneButton);
        Grid.SetRow(footer, 5);
        CreatorPickerHost.Children.Add(footer);

        CreatorPickerFlyout.Opening += CreatorPickerFlyout_Opening;
        CreatorPickerFlyout.Closed += CreatorPickerFlyout_Closed;
    }

    private void ApplyCreatorPickerTheme()
    {
        if (_pickerTitleText is not null) _pickerTitleText.Foreground = _textPrimaryBrush;
        if (_pickerCountText is not null) _pickerCountText.Foreground = _textSecondaryBrush;
        if (_pickerViewLabel is not null) _pickerViewLabel.Foreground = _textSecondaryBrush;
        if (_pickerDiscoverButton is not null) _pickerDiscoverButton.Foreground = _accentBrush;
        ApplyPrimaryActionStyleBrushes(_pickerDoneButton);
        UiFlyouts.RefreshTheme(CreatorPickerFlyout);
    }

    private void ApplyCreatorPickerLocalizedText()
    {
        if (_pickerTitleText is not null) _pickerTitleText.Text = UiText.Get("按作者搜索");
        if (_pickerInputBox is not null) _pickerInputBox.PlaceholderText = UiText.Get("名称、Steam ID、主页链接或自定义网址");
        if (_pickerViewLabel is not null) _pickerViewLabel.Text = UiText.Get("视图");
        if (_pickerDoneButton is not null) _pickerDoneButton.Content = UiText.Get("完成");
    }

    private void OpenCreatorPicker(string? prefillText = null)
    {
        if (IsClosingOrHidden) return;
        _pickerScopeDirty = false;
        _pickerResolved.Clear();
        _pickerResolveStates.Clear();
        _pickerDiscovered.Clear();
        _pickerFocusedIndex = -1;

        if (_pickerInputBox is not null)
        {
            _suppressUiEvents = true;
            try { _pickerInputBox.Text = prefillText ?? ""; }
            finally { _suppressUiEvents = false; }
        }

        FrameworkElement anchor = CreatorScopeToken.Visibility == Visibility.Visible
            ? CreatorScopeToken
            : SearchBoxContainer;
        FlyoutBase.SetAttachedFlyout(anchor, CreatorPickerFlyout);
        CreatorPickerFlyout.ShowAt(anchor);
    }

    private void CreatorPickerFlyout_Opening(object? sender, object e)
    {
        _pickerOpen = true;
        RefreshCreatorPickerSelectedChips();
        if (_pickerViewStrip is not null)
            _pickerViewStrip.SelectedIndex = _creatorViewMode == WorkshopCreatorViewMode.Combined ? 1 : 0;

        _ = RebuildCreatorDirectoryOffThreadAsync();
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_pickerOpen && !IsClosingOrHidden)
                _pickerInputBox?.Focus(FocusState.Programmatic);
        });
    }

    private void CreatorPickerFlyout_Closed(object? sender, object e)
    {
        _pickerOpen = false;
        CancelCreatorPickerTasks();
        if (_pickerScopeDirty && !IsClosingOrHidden)
        {
            _pickerScopeDirty = false;
            _ = ExecuteBrowseAsync(BuildCurrentQuery(page: 1), pushHistory: true);
        }
    }

    private async Task RebuildCreatorDirectoryOffThreadAsync()
    {
        int hideEpoch = Volatile.Read(ref _hideEpoch);
        var book = GetOrCreateCreatorBookStore();
        await Task.Run(() =>
        {
            var local = _options.GetLocalCreators?.Invoke();
            var pinned = book.GetPinnedRefs();
            var recent = book.GetRecentRefs();
            var session = SteamWorkshopCatalog.SnapshotSessionAuthors(8192);
            _creatorDirectory.RebuildIfChanged(local, pinned, recent, session, book.Generation);
        });

        if (IsClosingOrHidden || !_pickerOpen || Volatile.Read(ref _hideEpoch) != hideEpoch) return;
        RefreshCreatorPickerRows(_pickerInputBox?.Text ?? "");
    }

    private void PickerInputBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressUiEvents || IsClosingOrHidden || !_pickerOpen) return;
        if (_pickerDebounceTimer is null)
        {
            _pickerDebounceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
            _pickerDebounceTimer.Tick += OnPickerDebounceTick;
        }
        _pickerDebounceTimer.Stop();
        _pickerDebounceTimer.Start();
    }

    private void OnPickerDebounceTick(object? sender, object e)
    {
        _pickerDebounceTimer?.Stop();
        if (IsClosingOrHidden || !_pickerOpen) return;
        _pickerDiscovered.Clear();
        _pickerResolveStates.Clear();
        RefreshCreatorPickerRows(_pickerInputBox?.Text ?? "");
    }

    private void PickerInputBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (IsClosingOrHidden || !_pickerOpen) return;
        bool ctrl = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);

        if (ctrl && e.Key == VirtualKey.Enter)
        {
            e.Handled = true;
            CreatorPickerFlyout.Hide();
            return;
        }

        if (e.Key == VirtualKey.Down)
        {
            e.Handled = true;
            MovePickerFocus(+1);
        }
        else if (e.Key == VirtualKey.Up)
        {
            e.Handled = true;
            MovePickerFocus(-1);
        }
        else if (e.Key == VirtualKey.Enter)
        {
            e.Handled = true;
            ActivateFocusedPickerRow();
        }
    }

    private void MovePickerFocus(int delta)
    {
        if (_pickerRows.Count == 0) return;
        int idx = _pickerFocusedIndex;
        for (int step = 0; step < _pickerRows.Count; step++)
        {
            idx = (idx + delta + _pickerRows.Count) % _pickerRows.Count;
            if (_pickerRows[idx].Kind != PickerRowKind.Header)
            {
                _pickerFocusedIndex = idx;
                return;
            }
        }
    }

    private void ActivateFocusedPickerRow()
    {
        if (_pickerFocusedIndex < 0 || _pickerFocusedIndex >= _pickerRows.Count)
        {
            for (int i = 0; i < _pickerRows.Count; i++)
            {
                if (_pickerRows[i].Kind != PickerRowKind.Header)
                {
                    _pickerFocusedIndex = i;
                    break;
                }
            }
        }
        if (_pickerFocusedIndex < 0 || _pickerFocusedIndex >= _pickerRows.Count) return;

        var model = _pickerRows[_pickerFocusedIndex];
        if (model.Kind == PickerRowKind.Creator && model.Creator is { } c)
            ToggleCreatorInPicker(c);
        else if (model.Kind == PickerRowKind.Resolvable && model.ResolvableInput is { } input)
            _ = ResolvePickerInputAsync(model, input);
    }

    private void RefreshCreatorPickerSelectedChips()
    {
        if (_pickerCountText is not null)
            _pickerCountText.Text = $"{_scopedCreators.Count} / {WorkshopCreatorInputParser.MaxCreatorScope}";
        if (_pickerSelectedHost is null || _pickerChipsHost is null) return;

        _pickerChipsHost.Children.Clear();
        _pickerSelectedHost.Visibility = _scopedCreators.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        for (int i = 0; i < _scopedCreators.Count; i++)
        {
            var creator = _scopedCreators[i];
            int hueIdx = i % _creatorHueBrushes.Length;
            ulong idToRemove = creator.SteamId64;

            var chipBtn = new Button
            {
                Height = 30,
                MinHeight = 30,
                Padding = new Thickness(8, 0, 8, 0),
                CornerRadius = new CornerRadius(6),
                BorderThickness = new Thickness(1),
                Background = _glassControls.CardOn,
                BorderBrush = _glassControls.BorderOn,
                Foreground = _textPrimaryBrush,
                Content = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 6,
                    VerticalAlignment = VerticalAlignment.Center,
                    Children =
                    {
                        new Ellipse { Width = 8, Height = 8, Fill = _creatorHueBrushes[hueIdx], VerticalAlignment = VerticalAlignment.Center },
                        new TextBlock { Text = creator.SafeDisplayName, FontSize = 12, MaxWidth = 110, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center },
                        new FontIcon { Glyph = "\uE711", FontSize = 10, Foreground = _textSecondaryBrush, VerticalAlignment = VerticalAlignment.Center }
                    }
                }
            };
            NameAction(chipBtn, $"{creator.SafeDisplayName} ×");
            chipBtn.Click += (_, _) =>
            {
                _pickerScopeDirty = true;
                RemoveScopedCreator(idToRemove, executeImmediately: false);
                RefreshCreatorPickerSelectedChips();
                RefreshCreatorPickerRows(_pickerInputBox?.Text ?? "");
            };
            _pickerChipsHost.Children.Add(chipBtn);
        }
    }

    private void RefreshCreatorPickerRows(string raw)
    {
        _pickerRows.Clear();
        string trimmed = (raw ?? "").Trim();
        var parsedInputs = WorkshopCreatorInputParser.Parse(trimmed);
        var seenIds = new HashSet<ulong>();

        // 1. Free parsed IDs + resolvable tokens (zero network requests until explicit click!)
        var resolveRows = new List<CreatorPickerRowModel>();
        foreach (var (resolved, statusTag) in _pickerResolved)
        {
            if (seenIds.Add(resolved.SteamId64))
            {
                resolveRows.Add(new CreatorPickerRowModel
                {
                    Kind = PickerRowKind.Creator,
                    Title = resolved.SafeDisplayName,
                    Meta = resolved.SteamId64.ToString(CultureInfo.InvariantCulture),
                    Creator = resolved,
                    StatusTag = statusTag
                });
            }
        }

        for (int i = 0; i < parsedInputs.Length; i++)
        {
            var inp = parsedInputs[i];
            if (inp.Kind is WorkshopCreatorInputKind.SteamId64 or WorkshopCreatorInputKind.ProfileUrl && inp.SteamId64 != 0 && seenIds.Add(inp.SteamId64))
            {
                var c = new WorkshopCreatorRef(inp.SteamId64, ResolveBestCreatorName(inp.SteamId64, null), WorkshopCreatorSource.Resolved);
                resolveRows.Add(new CreatorPickerRowModel { Kind = PickerRowKind.Creator, Title = c.SafeDisplayName, Meta = inp.SteamId64.ToString(CultureInfo.InvariantCulture), Creator = c });
            }
            else if (inp.Kind is WorkshopCreatorInputKind.VanityUrl or WorkshopCreatorInputKind.MaybeVanity or WorkshopCreatorInputKind.ItemOwnerLookup)
            {
                string label = inp.Kind == WorkshopCreatorInputKind.ItemOwnerLookup ? $"#{inp.WorkshopItemId}" : (inp.Vanity ?? inp.RawToken);
                _pickerResolveStates.TryGetValue(inp.RawToken, out var rState);
                resolveRows.Add(new CreatorPickerRowModel
                {
                    Kind = PickerRowKind.Resolvable,
                    Title = label,
                    Meta = inp.Kind == WorkshopCreatorInputKind.ItemOwnerLookup ? UiText.Get("工坊号") : inp.RawToken,
                    ResolvableInput = inp,
                    IsResolving = rState.IsResolving,
                    StatusTag = rState.StatusTag
                });
            }
        }

        if (resolveRows.Count > 0)
        {
            _pickerRows.Add(new CreatorPickerRowModel { Kind = PickerRowKind.Header, Title = UiText.Get("解析结果") });
            for (int i = 0; i < resolveRows.Count; i++) _pickerRows.Add(resolveRows[i]);
        }
        if (_pickerDiscovered.Count > 0)
        {
            _pickerRows.Add(new CreatorPickerRowModel { Kind = PickerRowKind.Header, Title = UiText.Get("发现的作者") });
            for (int i = 0; i < _pickerDiscovered.Count; i++)
            {
                var d = _pickerDiscovered[i];
                if (seenIds.Add(d.SteamId64))
                    _pickerRows.Add(new CreatorPickerRowModel { Kind = PickerRowKind.Creator, Title = d.SafeDisplayName, Meta = d.SteamId64.ToString(CultureInfo.InvariantCulture), Creator = d });
            }
        }

        // 3. Local directory query grouped by source
        var matches = _creatorDirectory.Query(trimmed, WorkshopCreatorDirectory.DefaultQueryLimit);
        var libraryList = new List<WorkshopCreatorRef>();
        var recentList = new List<WorkshopCreatorRef>();
        var sessionList = new List<WorkshopCreatorRef>();

        for (int i = 0; i < matches.Count; i++)
        {
            var m = matches[i];
            if (!seenIds.Add(m.SteamId64)) continue;
            if ((m.Sources & (WorkshopCreatorSource.Pinned | WorkshopCreatorSource.Library)) != 0)
                libraryList.Add(m);
            else if ((m.Sources & WorkshopCreatorSource.Recent) != 0)
                recentList.Add(m);
            else
                sessionList.Add(m);
        }

        void AppendSection(string heading, List<WorkshopCreatorRef> items)
        {
            if (items.Count == 0) return;
            _pickerRows.Add(new CreatorPickerRowModel { Kind = PickerRowKind.Header, Title = heading });
            for (int i = 0; i < items.Count; i++)
            {
                var c = items[i];
                string meta = c.LocalCount > 0 ? UiText.Format($"本地 {c.LocalCount} 张") : c.SteamId64.ToString(CultureInfo.InvariantCulture);
                _pickerRows.Add(new CreatorPickerRowModel { Kind = PickerRowKind.Creator, Title = c.SafeDisplayName, Meta = meta, Creator = c });
            }
        }

        AppendSection(UiText.Get("本地壁纸库作者"), libraryList);
        AppendSection(UiText.Get("最近浏览"), recentList);
        AppendSection(UiText.Get("本次浏览中见过"), sessionList);

        // 4. Explicit Workshop discover CTA (only when non-empty non-ID query)
        if (_pickerDiscoverButton is not null)
        {
            bool showDiscover = trimmed.Length >= 2 && !WorkshopCreatorInputParser.TryParseSteamId64(trimmed, out _);
            _pickerDiscoverButton.Visibility = showDiscover ? Visibility.Visible : Visibility.Collapsed;
            if (showDiscover)
            {
                string label = UiText.Format($"在创意工坊中发现「{trimmed}」的作者");
                _pickerDiscoverButton.Content = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 6,
                    Children =
                    {
                        new FontIcon { Glyph = "\uE721", FontSize = 12, VerticalAlignment = VerticalAlignment.Center },
                        new TextBlock { Text = label, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center }
                    }
                };
                NameAction(_pickerDiscoverButton, label);
            }
        }
    }

    private CreatorPickerRowHolder CreateCreatorPickerRow()
    {
        var headerText = new TextBlock { FontSize = 11, FontWeight = FontWeights.SemiBold, CharacterSpacing = 50, Foreground = _textSecondaryBrush, Margin = new Thickness(4, 10, 4, 2), Visibility = Visibility.Collapsed };
        var sealGlyph = new TextBlock { FontSize = 12, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        var sealBorder = new Border { Width = 28, Height = 28, CornerRadius = new CornerRadius(6), VerticalAlignment = VerticalAlignment.Center, Child = sealGlyph };
        var nameText = new TextBlock { FontSize = 13, LineHeight = 18, MaxLines = 1, TextTrimming = TextTrimming.CharacterEllipsis, Foreground = _textPrimaryBrush };
        var metaText = new TextBlock { FontSize = 12, LineHeight = 16, MaxLines = 1, TextTrimming = TextTrimming.CharacterEllipsis, Foreground = _textSecondaryBrush };
        Typography.SetNumeralAlignment(metaText, FontNumeralAlignment.Tabular);
        var textStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children = { nameText, metaText } };
        var busyRing = new ProgressRing { Width = 14, Height = 14, IsActive = false, Visibility = Visibility.Collapsed, VerticalAlignment = VerticalAlignment.Center };
        var actionBtn = new Button { Height = 30, MinHeight = 30, MinWidth = 32, Padding = new Thickness(8, 0, 8, 0), CornerRadius = new CornerRadius(6), BorderThickness = new Thickness(1), FontSize = 12, Background = _glassControls.Card, BorderBrush = _glassControls.Border, Foreground = _textPrimaryBrush, VerticalAlignment = VerticalAlignment.Center };

        var rowGrid = new Grid { ColumnSpacing = 8 };
        rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        rowGrid.Children.Add(sealBorder);
        Grid.SetColumn(textStack, 1);
        rowGrid.Children.Add(textStack);
        var rightStack = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        rightStack.Children.Add(busyRing);
        rightStack.Children.Add(actionBtn);
        Grid.SetColumn(rightStack, 2);
        rowGrid.Children.Add(rightStack);

        var rowSurface = new Border
        {
            Height = 40,
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(8, 0, 8, 0),
            Background = _glassControls.Card,
            BorderBrush = _glassControls.Border,
            Child = rowGrid
        };

        var root = new Grid();
        root.Children.Add(headerText);
        root.Children.Add(rowSurface);

        var holder = new CreatorPickerRowHolder
        {
            Root = root,
            HeaderText = headerText,
            RowSurface = rowSurface,
            SealBorder = sealBorder,
            SealGlyph = sealGlyph,
            NameText = nameText,
            MetaText = metaText,
            ActionButton = actionBtn,
            BusyRing = busyRing
        };
        root.Tag = holder;

        rowSurface.PointerEntered += (_, _) =>
        {
            holder.Hovered = true;
            if (holder.Model?.Kind != PickerRowKind.Header)
                holder.RowSurface.Background = _glassControls.CardHover;
        };
        rowSurface.PointerExited += (_, _) =>
        {
            holder.Hovered = false;
            if (holder.Model is { } m) PaintPickerRowState(holder, m);
        };
        rowSurface.Tapped += (_, args) =>
        {
            if (IsDescendantOfInteractiveChild(args.OriginalSource as DependencyObject)) return;
            TriggerPickerRowAction(holder);
        };
        rowSurface.RightTapped += (_, args) =>
        {
            if (holder.Model?.Creator is not { SteamId64: > 0 } c) return;
            args.Handled = true;
            var menu = UiFlyouts.CreateMenu();
            var copyItem = new MenuFlyoutItem { Text = UiText.Get("复制 Steam ID"), Icon = new FontIcon { Glyph = "\uE8C8" } };
            ulong copyId = c.SteamId64;
            copyItem.Click += (_, _) =>
            {
                string idStr = copyId.ToString(CultureInfo.InvariantCulture);
                if (WallpaperClipboardHelper.TryCopyText(idStr))
                    _options.ShowToast?.Invoke(UiText.Get("已复制"), idStr);
            };
            menu.Items.Add(copyItem);
            menu.ShowAt(rowSurface);
        };
        actionBtn.Click += (_, _) => TriggerPickerRowAction(holder);

        return holder;
    }

    private void TriggerPickerRowAction(CreatorPickerRowHolder holder)
    {
        if (holder.Model is not { } model) return;
        if (model.Kind == PickerRowKind.Creator && model.Creator is { } creator)
            ToggleCreatorInPicker(creator);
        else if (model.Kind == PickerRowKind.Resolvable && model.ResolvableInput is { } input && !model.IsResolving)
            _ = ResolvePickerInputAsync(model, input);
    }

    private void BindCreatorPickerRow(CreatorPickerRowHolder holder, CreatorPickerRowModel model)
    {
        if (model.Kind == PickerRowKind.Header)
        {
            holder.HeaderText.Text = model.Title;
            holder.HeaderText.Visibility = Visibility.Visible;
            holder.RowSurface.Visibility = Visibility.Collapsed;
            return;
        }

        holder.HeaderText.Visibility = Visibility.Collapsed;
        holder.RowSurface.Visibility = Visibility.Visible;
        holder.NameText.Text = model.Title;
        holder.MetaText.Text = model.StatusTag ?? model.Meta ?? "";
        holder.MetaText.Visibility = string.IsNullOrEmpty(holder.MetaText.Text) ? Visibility.Collapsed : Visibility.Visible;

        ulong idForHue = model.Creator?.SteamId64 ?? (ulong)Math.Abs(StringComparer.Ordinal.GetHashCode(model.Title));
        holder.SealBorder.Background = GetCreatorHueTintBrush(idForHue);
        holder.SealGlyph.Foreground = GetCreatorHueBrush(idForHue);
        holder.SealGlyph.Text = GetMonogram(model.Title);

        PaintPickerRowState(holder, model);
    }

    private void PaintPickerRowState(CreatorPickerRowHolder holder, CreatorPickerRowModel model)
    {
        if (model.Kind == PickerRowKind.Resolvable)
        {
            holder.RowSurface.IsHitTestVisible = true;
            holder.RowSurface.Opacity = 1.0;
            holder.RowSurface.Background = holder.Hovered ? _glassControls.CardHover : _glassControls.Card;
            holder.RowSurface.BorderBrush = _glassControls.Border;
            holder.BusyRing.IsActive = model.IsResolving;
            holder.BusyRing.Visibility = model.IsResolving ? Visibility.Visible : Visibility.Collapsed;
            holder.ActionButton.Visibility = model.IsResolving ? Visibility.Collapsed : Visibility.Visible;
            holder.ActionButton.Content = UiText.Get("解析");
            holder.ActionButton.IsEnabled = !model.IsResolving;
            ToolTipService.SetToolTip(holder.RowSurface, null);
            return;
        }

        bool selected = model.Creator is { } c && _scopedCreators.Any(s => s.SteamId64 == c.SteamId64);
        bool fullAndUnselected = !selected && _scopedCreators.Count >= WorkshopCreatorInputParser.MaxCreatorScope;

        holder.BusyRing.IsActive = false;
        holder.BusyRing.Visibility = Visibility.Collapsed;
        holder.ActionButton.Visibility = Visibility.Visible;
        holder.ActionButton.IsEnabled = !fullAndUnselected;
        holder.ActionButton.Content = selected ? "✓" : "＋";
        holder.RowSurface.Opacity = 1.0;
        holder.NameText.Foreground = fullAndUnselected ? _textSecondaryBrush : _textPrimaryBrush;
        holder.RowSurface.Background = selected
            ? _glassControls.CardOn
            : (holder.Hovered && !fullAndUnselected ? _glassControls.CardHover : _glassControls.Card);
        holder.RowSurface.BorderBrush = selected ? _glassControls.BorderOn : _glassControls.Border;
        ToolTipService.SetToolTip(holder.RowSurface, fullAndUnselected ? UiText.Get("最多同时 5 位作者") : null);
    }

    private void ToggleCreatorInPicker(WorkshopCreatorRef creator)
    {
        bool exists = _scopedCreators.Any(c => c.SteamId64 == creator.SteamId64);
        if (exists)
        {
            _pickerScopeDirty = true;
            RemoveScopedCreator(creator.SteamId64, executeImmediately: false);
        }
        else if (_scopedCreators.Count < WorkshopCreatorInputParser.MaxCreatorScope)
        {
            _pickerScopeDirty = true;
            AddScopedCreator(creator.SteamId64, creator.SafeDisplayName, executeImmediately: false);
        }
        RefreshCreatorPickerSelectedChips();
        RefreshCreatorPickerRows(_pickerInputBox?.Text ?? "");
    }

    private async Task ResolvePickerInputAsync(CreatorPickerRowModel row, WorkshopCreatorInput input)
    {
        if (IsClosingOrHidden || !_pickerOpen) return;
        string stateKey = input.RawToken;
        if (_pickerResolveStates.TryGetValue(stateKey, out var existingState) && existingState.IsResolving)
            return;

        CancelCreatorPickerTasks();
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_windowCts.Token);
        _pickerAsyncCts = cts;
        _pickerResolveStates[stateKey] = (true, null);
        RefreshCreatorPickerRows(_pickerInputBox?.Text ?? "");

        try
        {
            WorkshopCreatorRef? resolved = null;
            string? statusTag = null;

            if (input.Kind is WorkshopCreatorInputKind.VanityUrl or WorkshopCreatorInputKind.MaybeVanity
                && !string.IsNullOrWhiteSpace(input.Vanity))
            {
                var prof = await SteamWorkshopCatalog.ResolveVanityAsync(input.Vanity, cts.Token);
                if (prof.Status is WorkshopProfileStatus.Ok or WorkshopProfileStatus.Private && prof.SteamId64 != 0)
                {
                    resolved = new WorkshopCreatorRef(prof.SteamId64, prof.Persona ?? input.Vanity, WorkshopCreatorSource.Resolved);
                    statusTag = prof.Status == WorkshopProfileStatus.Private ? UiText.Get("资料私密") : UiText.Get("资料公开");
                }
            }
            else if (input.Kind == WorkshopCreatorInputKind.ItemOwnerLookup && input.WorkshopItemId != 0)
            {
                var detail = await _options.Gateway.GetItemDetailAsync(input.WorkshopItemId, false, false, false, cts.Token);
                if (detail is { OwnerSteamId: > 0 })
                {
                    string name = FriendlyAuthor(detail) ?? await SteamWorkshopCatalog.LookupAuthorNameAsync(detail.OwnerSteamId, cts.Token)
                        ?? detail.OwnerSteamId.ToString(CultureInfo.InvariantCulture);
                    resolved = new WorkshopCreatorRef(detail.OwnerSteamId, name, WorkshopCreatorSource.Resolved);
                    statusTag = UiText.Get("资料公开");
                }
            }

            if (IsClosingOrHidden || !_pickerOpen || cts.IsCancellationRequested) return;

            if (resolved is not null)
            {
                _pickerResolveStates.Remove(stateKey);
                _pickerResolved.RemoveAll(r => r.Creator.SteamId64 == resolved.SteamId64);
                _pickerResolved.Insert(0, (resolved, statusTag));
                RefreshCreatorPickerRows(_pickerInputBox?.Text ?? "");
            }
            else
            {
                _pickerResolveStates[stateKey] = (false, UiText.Get("未找到"));
                RefreshCreatorPickerRows(_pickerInputBox?.Text ?? "");
            }
        }
        catch (OperationCanceledException)
        {
            _pickerResolveStates.Remove(stateKey);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (_pickerOpen && !IsClosingOrHidden)
            {
                _pickerResolveStates[stateKey] = (false, FormatFriendlyError(ex));
                RefreshCreatorPickerRows(_pickerInputBox?.Text ?? "");
            }
        }
    }

    private async void PickerDiscoverButton_Click(object sender, RoutedEventArgs e)
    {
        if (IsClosingOrHidden || !_pickerOpen || _pickerInputBox is null) return;
        string queryText = _pickerInputBox.Text.Trim();
        if (queryText.Length < 2) return;

        CancelCreatorPickerTasks();
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_windowCts.Token);
        _pickerAsyncCts = cts;
        if (_pickerDiscoverButton is not null) _pickerDiscoverButton.IsEnabled = false;

        try
        {
            // Reuse _currentPageData when the search text matches (0 requests!), otherwise <= 1 Items request (§3.3).
            WorkshopBrowsePage page;
            if (_currentPageData is not null
                && _currentMode == WorkshopBrowseMode.Items
                && string.Equals(SearchInput.Text?.Trim(), queryText, StringComparison.OrdinalIgnoreCase))
            {
                page = _currentPageData;
            }
            else
            {
                var discoverQuery = new WorkshopSearchQuery
                {
                    SearchText = queryText,
                    RatingFilter = _ratingFilter,
                    Sort = WorkshopBrowseSort.Relevance,
                    Mode = WorkshopBrowseMode.Items,
                    Page = 1u
                };
                page = await _options.Gateway.BrowseAsync(discoverQuery, cts.Token);
            }

            if (IsClosingOrHidden || !_pickerOpen || cts.IsCancellationRequested) return;
            var hits = WorkshopCreatorDirectory.DiscoverFromPage(page, queryText, WorkshopCreatorDirectory.DefaultDiscoverLimit);
            _pickerDiscovered.Clear();
            for (int i = 0; i < hits.Count; i++)
            {
                _pickerDiscovered.Add(new WorkshopCreatorRef(
                    hits[i].SteamId64,
                    hits[i].DisplayName,
                    WorkshopCreatorSource.Discovered));
            }
            RefreshCreatorPickerRows(queryText);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (_pickerOpen && !IsClosingOrHidden)
                _options.ShowToast?.Invoke(UiText.Get("按作者搜索"), FormatFriendlyError(ex));
        }
        finally
        {
            if (_pickerDiscoverButton is not null && !IsClosingOrHidden)
                _pickerDiscoverButton.IsEnabled = true;
        }
    }

    private void CancelCreatorPickerTasks()
    {
        _pickerDebounceTimer?.Stop();
        if (_pickerAsyncCts is null) return;
        try { _pickerAsyncCts.Cancel(); } catch (ObjectDisposedException) { }
        _pickerAsyncCts.Dispose();
        _pickerAsyncCts = null;
    }

    private void DisposeCreatorPickerTimers()
    {
        CancelCreatorPickerTasks();
        if (_pickerDebounceTimer is not null)
        {
            _pickerDebounceTimer.Stop();
            _pickerDebounceTimer.Tick -= OnPickerDebounceTick;
            _pickerDebounceTimer = null;
        }
    }

    private static string GetMonogram(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "?";
        string s = name.Trim();
        var enumerator = StringInfo.GetTextElementEnumerator(s);
        return enumerator.MoveNext() ? enumerator.GetTextElement().ToUpperInvariant() : "?";
    }
}
