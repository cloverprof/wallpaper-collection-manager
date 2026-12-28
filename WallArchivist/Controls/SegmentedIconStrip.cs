using System;
using System.Collections.Generic;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace WallArchivist.Controls;

internal readonly record struct SegmentedOption(string Label, string? Glyph = null, string? ToolTip = null);

/// <summary>
/// Text-first 32 DIP segmented selector strip for <=4-option discrete parameters (§2.5).
/// Active segment = CardOn + 1px BorderHover, SemiBold. Optional 14-DIP Segoe Fluent glyph.
/// Supports Left/Right keyboard nav and UIA SelectionItem pattern.
/// </summary>
internal sealed class SegmentedIconStrip : UserControl
{
    private readonly GlassControlBrushes _brushes;
    private readonly List<SegmentButton> _segments = [];
    private int _selectedIndex;

    public event Action<int>? SelectionChanged;

    /// <summary>
    /// Quiet setter: never raises <see cref="SelectionChanged"/>.
    /// </summary>
    public int SelectedIndex
    {
        get => _selectedIndex;
        set
        {
            int clamped = _segments.Count == 0 ? -1 : Math.Clamp(value, 0, _segments.Count - 1);
            if (clamped == _selectedIndex) return;
            _selectedIndex = clamped;
            SyncSelectionVisuals();
        }
    }

    public int OptionCount => _segments.Count;

    public SegmentedIconStrip(IReadOnlyList<SegmentedOption> options, int initialIndex, GlassControlBrushes brushes, string? automationName = null)
    {
        _brushes = brushes;
        Height = 32;
        MinHeight = 32;
        HorizontalAlignment = HorizontalAlignment.Stretch;
        if (!string.IsNullOrWhiteSpace(automationName))
            AutomationProperties.SetName(this, automationName);

        var grid = new Grid { ColumnSpacing = 2 };
        for (int i = 0; i < options.Count; i++)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            int idx = i;
            var seg = new SegmentButton(this, idx, options[i], _brushes);
            Grid.SetColumn(seg, i);
            grid.Children.Add(seg);
            _segments.Add(seg);
        }

        Content = new Border
        {
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            Background = _brushes.Card,
            BorderBrush = _brushes.Border,
            Padding = new Thickness(2),
            Child = grid
        };

        _selectedIndex = _segments.Count > 0 ? Math.Clamp(initialIndex, 0, _segments.Count - 1) : -1;
        SyncSelectionVisuals();
        IsEnabledChanged += (_, _) => Opacity = IsEnabled ? 1.0 : 0.45;
    }

    internal void SelectFromUser(int index, bool focusTarget = false)
    {
        if (index < 0 || index >= _segments.Count) return;
        bool changed = index != _selectedIndex;
        _selectedIndex = index;
        SyncSelectionVisuals();
        if (focusTarget)
            _segments[index].Focus(FocusState.Keyboard);
        if (changed)
            SelectionChanged?.Invoke(index);
    }

    internal void HandleSegmentKeyDown(int index, KeyRoutedEventArgs e)
    {
        if (_segments.Count <= 1) return;
        if (e.Key == VirtualKey.Left)
        {
            SelectFromUser(Math.Max(0, index - 1), focusTarget: true);
            e.Handled = true;
        }
        else if (e.Key == VirtualKey.Right)
        {
            SelectFromUser(Math.Min(_segments.Count - 1, index + 1), focusTarget: true);
            e.Handled = true;
        }
        else if (e.Key == VirtualKey.Home)
        {
            SelectFromUser(0, focusTarget: true);
            e.Handled = true;
        }
        else if (e.Key == VirtualKey.End)
        {
            SelectFromUser(_segments.Count - 1, focusTarget: true);
            e.Handled = true;
        }
    }

    private void SyncSelectionVisuals()
    {
        for (int i = 0; i < _segments.Count; i++)
            _segments[i].SetSelected(i == _selectedIndex);
    }

    private sealed class SegmentButton : UserControl
    {
        private readonly SegmentedIconStrip _owner;
        private readonly int _index;
        private readonly GlassControlBrushes _brushes;
        private readonly Border _surface;
        private readonly TextBlock _label;
        private readonly FontIcon? _icon;
        private bool _selected;
        private bool _hovered;
        private bool _pressed;

        public bool IsSelected => _selected;

        public SegmentButton(SegmentedIconStrip owner, int index, SegmentedOption option, GlassControlBrushes brushes)
        {
            _owner = owner;
            _index = index;
            _brushes = brushes;

            IsTabStop = true;
            UseSystemFocusVisuals = true;
            HorizontalAlignment = HorizontalAlignment.Stretch;
            VerticalAlignment = VerticalAlignment.Stretch;
            AutomationProperties.SetName(this, option.Label);
            if (!string.IsNullOrWhiteSpace(option.ToolTip))
                ToolTipService.SetToolTip(this, option.ToolTip);

            _label = new TextBlock
            {
                Text = option.Label,
                FontSize = 13,
                LineHeight = 18,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxLines = 1,
                VerticalAlignment = VerticalAlignment.Center,
                IsHitTestVisible = false
            };

            UIElement inner;
            if (!string.IsNullOrWhiteSpace(option.Glyph))
            {
                _icon = new FontIcon
                {
                    Glyph = option.Glyph,
                    FontSize = 14,
                    VerticalAlignment = VerticalAlignment.Center,
                    IsHitTestVisible = false
                };
                var row = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 4,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                };
                row.Children.Add(_icon);
                row.Children.Add(_label);
                inner = row;
            }
            else
            {
                _label.HorizontalAlignment = HorizontalAlignment.Center;
                inner = _label;
            }

            _surface = new Border
            {
                CornerRadius = new CornerRadius(6),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(4, 0, 4, 0),
                Background = _brushes.Transparent,
                BorderBrush = _brushes.Transparent,
                Child = inner
            };
            Content = _surface;

            PointerEntered += (_, _) => { _hovered = true; SyncVisuals(); };
            PointerExited += (_, _) => { _hovered = false; SyncVisuals(); };
            PointerPressed += (_, e) =>
            {
                if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
                _pressed = true;
                Focus(FocusState.Pointer);
                SyncVisuals();
                e.Handled = true;
            };
            PointerReleased += (_, e) =>
            {
                if (!_pressed) return;
                _pressed = false;
                var pos = e.GetCurrentPoint(this).Position;
                bool inside = pos.X >= 0 && pos.Y >= 0 && pos.X <= ActualWidth && pos.Y <= ActualHeight;
                if (inside) _owner.SelectFromUser(_index);
                else SyncVisuals();
                e.Handled = true;
            };
            PointerCanceled += (_, _) => { _pressed = false; SyncVisuals(); };
            PointerCaptureLost += (_, _) => { _pressed = false; SyncVisuals(); };
            KeyDown += (_, e) =>
            {
                if (e.Key is VirtualKey.Space or VirtualKey.Enter)
                {
                    _owner.SelectFromUser(_index);
                    e.Handled = true;
                    return;
                }
                _owner.HandleSegmentKeyDown(_index, e);
            };
        }

        public void SetSelected(bool selected)
        {
            if (_selected != selected)
            {
                _selected = selected;
                if (FrameworkElementAutomationPeer.FromElement(this) is SegmentedOptionAutomationPeer peer)
                    peer.RaiseIsSelectedChanged(!selected, selected);
            }
            SyncVisuals();
        }

        private void SyncVisuals()
        {
            if (_selected)
            {
                _surface.Background = _hovered ? _brushes.CardOnHover : _brushes.CardOn;
                _surface.BorderBrush = _brushes.BorderHover;
                _label.FontWeight = FontWeights.SemiBold;
                _label.Foreground = _brushes.TextPrimary;
                if (_icon is not null) _icon.Foreground = _brushes.TextPrimary;
            }
            else
            {
                _surface.Background = _pressed ? _brushes.CardPressed : (_hovered ? _brushes.CardHover : _brushes.Transparent);
                _surface.BorderBrush = _brushes.Transparent;
                _label.FontWeight = FontWeights.Normal;
                _label.Foreground = _brushes.TextSecondary;
                if (_icon is not null) _icon.Foreground = _brushes.TextSecondary;
            }
        }

        protected override AutomationPeer OnCreateAutomationPeer() => new SegmentedOptionAutomationPeer(this);

        private sealed class SegmentedOptionAutomationPeer : FrameworkElementAutomationPeer, ISelectionItemProvider
        {
            private readonly SegmentButton _seg;

            public SegmentedOptionAutomationPeer(SegmentButton seg) : base(seg) => _seg = seg;

            protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.RadioButton;

            protected override string GetClassNameCore() => nameof(SegmentButton);

            protected override object GetPatternCore(PatternInterface patternInterface) =>
                patternInterface == PatternInterface.SelectionItem ? this : base.GetPatternCore(patternInterface);

            public bool IsSelected => _seg.IsSelected;

            public IRawElementProviderSimple? SelectionContainer =>
                FrameworkElementAutomationPeer.FromElement(_seg._owner) is { } parentPeer
                    ? ProviderFromPeer(parentPeer)
                    : null;

            public void AddToSelection() => _seg._owner.SelectFromUser(_seg._index);
            public void RemoveFromSelection() { }
            public void Select() => _seg._owner.SelectFromUser(_seg._index);

            internal void RaiseIsSelectedChanged(bool oldVal, bool newVal) =>
                RaisePropertyChangedEvent(SelectionItemPatternIdentifiers.IsSelectedProperty, oldVal, newVal);
        }
    }
}
