using System;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using WallArchivist.Services;
using Windows.System;

namespace WallArchivist.Controls;

/// <summary>
/// Compact bento toggle tile (§2.2): min 44 DIP tall, whole-tile click target,
/// 28x16 mini switch with TranslateTransform knob, reserved 5-DIP modified dot,
/// lazy right-click "恢复默认" MenuFlyout, zero ThemeService subscriptions.
/// </summary>
internal sealed class ToggleTileCard : UserControl
{
    private const double TrackWidth = 28.0;
    private const double TrackHeight = 16.0;
    private const double KnobSize = 12.0;
    private const double KnobOffX = 2.0;
    private const double KnobOnX = 14.0;

    private readonly GlassControlBrushes _brushes;
    private readonly Border _surface;
    private readonly Border _modifiedDot;
    private readonly TextBlock _labelText;
    private readonly Border _switchTrack;
    private readonly Border _switchKnob;
    private readonly TranslateTransform _knobOffset = new();
    private readonly string _label;
    private readonly bool _defaultValue;

    private MenuFlyout? _contextMenu;
    private MenuFlyoutItem? _resetMenuItem;
    private bool _isOn;
    private bool _hovered;
    private bool _pressed;
    private uint? _pressPointerId;

    public event Action<bool>? Toggled;

    public bool SpanTwoColumns { get; }
    public bool DefaultValue => _defaultValue;

    /// <summary>
    /// Quiet setter: never raises <see cref="Toggled"/>.
    /// </summary>
    public bool IsOn
    {
        get => _isOn;
        set
        {
            if (_isOn == value) return;
            bool old = _isOn;
            _isOn = value;
            SyncVisualState();
            RaiseAutomationToggleState(old, _isOn);
        }
    }

    public ToggleTileCard(string label, bool defaultValue, bool initialValue, GlassControlBrushes brushes, bool? spanTwoColumns = null)
    {
        _label = label;
        _defaultValue = defaultValue;
        _brushes = brushes;
        SpanTwoColumns = spanTwoColumns ?? StudioV2TextMetrics.ShouldSpanFullRow(label);

        IsTabStop = true;
        UseSystemFocusVisuals = true;
        HorizontalAlignment = HorizontalAlignment.Stretch;
        VerticalAlignment = VerticalAlignment.Stretch;
        AutomationProperties.SetName(this, label);

        var row = new Grid { ColumnSpacing = 0 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) }); // reserved slot for 5-DIP modified dot
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        _modifiedDot = new Border
        {
            Width = 5,
            Height = 5,
            CornerRadius = new CornerRadius(2.5),
            Background = _brushes.Accent,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed
        };
        row.Children.Add(_modifiedDot);

        _labelText = new TextBlock
        {
            Text = label,
            FontSize = 13,
            LineHeight = 18,
            FontWeight = FontWeights.Normal,
            Foreground = _brushes.TextPrimary,
            TextWrapping = TextWrapping.Wrap,
            MaxLines = 2,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0)
        };
        _labelText.IsTextTrimmedChanged += (tb, _) =>
            ToolTipService.SetToolTip(this, tb.IsTextTrimmed ? _label : null);
        Grid.SetColumn(_labelText, 1);
        row.Children.Add(_labelText);

        _switchKnob = new Border
        {
            Width = KnobSize,
            Height = KnobSize,
            CornerRadius = new CornerRadius(KnobSize / 2.0),
            Background = _brushes.Knob,
            BorderBrush = _brushes.KnobBorder,
            BorderThickness = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            RenderTransform = _knobOffset,
            IsHitTestVisible = false
        };
        _switchTrack = new Border
        {
            Width = TrackWidth,
            Height = TrackHeight,
            CornerRadius = new CornerRadius(TrackHeight / 2.0),
            Background = _brushes.Track,
            BorderBrush = _brushes.Border,
            BorderThickness = new Thickness(1),
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false,
            Child = _switchKnob
        };
        Grid.SetColumn(_switchTrack, 2);
        row.Children.Add(_switchTrack);

        _surface = new Border
        {
            MinHeight = 44,
            VerticalAlignment = VerticalAlignment.Stretch,
            Padding = new Thickness(8, 9, 10, 9),
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            Background = _brushes.Card,
            BorderBrush = _brushes.Border,
            Child = row
        };
        Content = _surface;

        _isOn = initialValue;
        SyncVisualState();

        PointerEntered += (_, _) => { _hovered = true; SyncVisualState(); };
        PointerExited += (_, _) => { _hovered = false; SyncVisualState(); };
        PointerPressed += OnPointerPressed;
        PointerReleased += OnPointerReleased;
        PointerCanceled += (_, _) => ClearPress();
        PointerCaptureLost += (_, _) => ClearPress();
        KeyDown += OnKeyDown;
        ContextRequested += OnContextRequested;
        IsEnabledChanged += (_, _) => Opacity = IsEnabled ? 1.0 : 0.45;
    }

    internal void ToggleFromUser()
    {
        if (!IsEnabled) return;
        bool old = _isOn;
        _isOn = !_isOn;
        SyncVisualState();
        RaiseAutomationToggleState(old, _isOn);
        Toggled?.Invoke(_isOn);
    }

    internal void ResetToDefaultFromUser()
    {
        if (!IsEnabled || _isOn == _defaultValue) return;
        bool old = _isOn;
        _isOn = _defaultValue;
        SyncVisualState();
        RaiseAutomationToggleState(old, _isOn);
        Toggled?.Invoke(_isOn);
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new ToggleTileAutomationPeer(this);

    private void OnPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (!IsEnabled) return;
        var pt = e.GetCurrentPoint(this);
        if (!pt.Properties.IsLeftButtonPressed) return;
        _pressPointerId = e.Pointer.PointerId;
        _pressed = true;
        CapturePointer(e.Pointer);
        Focus(FocusState.Pointer);
        SyncVisualState();
        e.Handled = true;
    }

    private void OnPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_pressPointerId != e.Pointer.PointerId) return;
        var pos = e.GetCurrentPoint(this).Position;
        bool inside = pos.X >= 0 && pos.Y >= 0 && pos.X <= ActualWidth && pos.Y <= ActualHeight;
        _pressPointerId = null;
        _pressed = false;
        ReleasePointerCapture(e.Pointer);
        if (inside)
            ToggleFromUser();
        else
            SyncVisualState();
        e.Handled = true;
    }

    private void ClearPress()
    {
        if (!_pressed && !_pressPointerId.HasValue) return;
        _pressPointerId = null;
        _pressed = false;
        SyncVisualState();
    }

    private void OnKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (!IsEnabled) return;
        if (e.Key is VirtualKey.Space or VirtualKey.Enter)
        {
            ToggleFromUser();
            e.Handled = true;
        }
        else if (e.Key == VirtualKey.Delete)
        {
            ResetToDefaultFromUser();
            e.Handled = true;
        }
    }

    private void OnContextRequested(UIElement sender, ContextRequestedEventArgs args)
    {
        if (_contextMenu is null)
        {
            _resetMenuItem = new MenuFlyoutItem
            {
                Text = UiText.Get("恢复默认"),
                Icon = new FontIcon { Glyph = "\uE7A7" }
            };
            _resetMenuItem.Click += (_, _) => ResetToDefaultFromUser();
            _contextMenu = UiFlyouts.CreateMenu();
            _contextMenu.Items.Add(_resetMenuItem);
        }

        if (_resetMenuItem is not null)
            _resetMenuItem.IsEnabled = _isOn != _defaultValue;

        if (args.TryGetPosition(this, out var pt))
            _contextMenu.ShowAt(this, pt);
        else
            _contextMenu.ShowAt(this);
        args.Handled = true;
    }

    private void SyncVisualState()
    {
        _modifiedDot.Visibility = _isOn != _defaultValue ? Visibility.Visible : Visibility.Collapsed;
        _knobOffset.X = _isOn ? KnobOnX : KnobOffX;
        _switchTrack.Background = _isOn ? _brushes.Accent : _brushes.Track;
        _switchTrack.BorderBrush = _isOn ? _brushes.Accent : _brushes.Border;

        if (_pressed)
        {
            _surface.Background = _brushes.CardPressed;
            _surface.BorderBrush = _brushes.BorderHover;
        }
        else if (_hovered)
        {
            _surface.Background = _isOn ? _brushes.CardOnHover : _brushes.CardHover;
            _surface.BorderBrush = _brushes.BorderHover;
        }
        else if (_isOn)
        {
            _surface.Background = _brushes.CardOn;
            _surface.BorderBrush = _brushes.BorderOn;
        }
        else
        {
            _surface.Background = _brushes.Card;
            _surface.BorderBrush = _brushes.Border;
        }
    }

    private void RaiseAutomationToggleState(bool oldValue, bool newValue)
    {
        if (oldValue == newValue) return;
        if (FrameworkElementAutomationPeer.FromElement(this) is ToggleTileAutomationPeer peer)
            peer.RaiseToggleStateChanged(oldValue, newValue);
    }

    private sealed class ToggleTileAutomationPeer : FrameworkElementAutomationPeer, IToggleProvider
    {
        private readonly ToggleTileCard _owner;

        public ToggleTileAutomationPeer(ToggleTileCard owner) : base(owner) => _owner = owner;

        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.CheckBox;

        protected override string GetClassNameCore() => nameof(ToggleTileCard);

        protected override object GetPatternCore(PatternInterface patternInterface) =>
            patternInterface == PatternInterface.Toggle ? this : base.GetPatternCore(patternInterface);

        public ToggleState ToggleState => _owner.IsOn ? ToggleState.On : ToggleState.Off;

        public void Toggle() => _owner.ToggleFromUser();

        internal void RaiseToggleStateChanged(bool oldVal, bool newVal) =>
            RaisePropertyChangedEvent(
                TogglePatternIdentifiers.ToggleStateProperty,
                oldVal ? ToggleState.On : ToggleState.Off,
                newVal ? ToggleState.On : ToggleState.Off);
    }
}
