using System.Numerics;
using DispatcherQueuePriority = Microsoft.UI.Dispatching.DispatcherQueuePriority;
using Microsoft.UI.Composition;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;
using WallArchivist.Classification;
using WallArchivist.Services;
using Windows.Foundation;
using Windows.Graphics;
using Windows.System;
using Windows.UI;

namespace WallArchivist.Views;

internal sealed record InteractiveTourOptions(
    double DefaultSpotlightPadding = TourSpotlightMath.DefaultSpotlightPadding,
    double DefaultBaseCornerRadius = 8.0,
    double CaptionTopClearance = 40.0,
    bool IsDockMode = false,
    bool DismissOnOutsideClick = true);

internal sealed record InteractiveTourStep(
    string Id,
    string Title,
    string Body,
    Func<FrameworkElement?> ResolveTarget,
    TourPlacementSide PreferredPlacement = TourPlacementSide.Auto,
    Action? OnBeforeEnter = null,
    Action? OnAfterLeave = null,
    double? SpotlightPadding = null,
    double? BaseCornerRadius = null,
    Func<FrameworkElement?[]>? ResolveHighlightTargets = null);

/// <summary>
/// Reusable WinUI 3 custom OverlayCallout + Spotlight guided tour controller.
/// Uses a continuous PathGeometry bubble (zero popup/backdrop re-init, zero clipping),
/// peeking chibi mascot with gentle step-change head-tilt, EvenOdd spotlight cutout that keeps
/// the real target control interactive, smart 4-way placement (down to 310 DIP / Dock mode),
/// and zero allocations/visuals when inactive.
/// </summary>
internal sealed class InteractiveTourController : IDisposable
{
    private readonly Panel _hostPanel;
    private readonly string? _tourId;
    private readonly string? _profileDirectory;
    private readonly InteractiveTourOptions _options;
    private readonly KeyEventHandler _hostPreviewKeyDownHandler;
    private readonly PointerEventHandler _hostPointerPressedHandler;

    private IReadOnlyList<InteractiveTourStep>? _steps;
    private TourStateMachine? _stateMachine;
    private Action? _onAfterEnd;
    private bool _disposed;
    private bool _ending;
    private bool _hasEnteredFirstStep;
    private bool _layoutUpdateQueued;
    private int _stepGeneration;
    private TourPlacementSide? _lastPlacedSide;
    private TourSpotlightCutout _lastCutout;
    private TourRect _lastCardRect;
    private double _lastHostWidth = -1;
    private double _lastHostHeight = -1;
    private bool _isDockMode;

    // Dynamically attached visuals (null when inactive — 0 visuals & 0 bytes at rest).
    private Grid? _overlayRoot;
    private Microsoft.UI.Xaml.Shapes.Path? _scrimPath;
    private Canvas? _spotlightCanvas;
    private Border? _spotlightGlow;
    private Border? _spotlightRing;
    private Canvas? _calloutCanvas;
    private Grid? _calloutRoot;
    private Border? _shadowHost;
    private SpriteVisual? _cardShadowVisual;
    private DropShadow? _cardDropShadow;
    private Microsoft.UI.Xaml.Shapes.Path? _bubblePath;
    private Border? _cardTintLayer;
    private Grid? _contentGrid;
    private Grid? _headerRow;
    private Image? _inlineMascot;
    private Border? _stepPill;
    private TextBlock? _stepPillText;
    private Button? _closeButton;
    private TextBlock? _titleText;
    private TextBlock? _bodyText;
    private Button? _backButton;
    private Button? _nextButton;
    private Ellipse? _mascotContactShadow;
    private Image? _peekingMascot;
    private FrameworkElement? _currentTarget;

    // Owned brushes mutated in place on ThemeChanged (0 per-tick allocations).
    private readonly SolidColorBrush _scrimBrush = new();
    private readonly SolidColorBrush _spotlightRingBrush = new();
    private readonly SolidColorBrush _spotlightGlowBrush = new();
    private readonly SolidColorBrush _cardFillBrush = new();
    private readonly SolidColorBrush _cardStrokeBrush = new();
    private readonly SolidColorBrush _topHighlightBrush = new();
    private readonly SolidColorBrush _stepPillBgBrush = new();
    private readonly SolidColorBrush _titleBrush = new();
    private readonly SolidColorBrush _bodyBrush = new();
    private readonly RadialGradientBrush _cardTintBrush = new()
    {
        Center = new Point(0.08, 0.02),
        GradientOrigin = new Point(0.08, 0.02),
        RadiusX = 0.65,
        RadiusY = 0.72,
        GradientStops =
        {
            new GradientStop { Offset = 0.0 },
            new GradientStop { Offset = 1.0 }
        }
    };

    private static BitmapImage? s_sharedMascotImage;
    private static string? s_sharedMascotPath;

    public InteractiveTourController(
        Panel hostPanel,
        string? tourId = null,
        string? profileDirectory = null,
        InteractiveTourOptions? options = null)
    {
        _hostPanel = hostPanel ?? throw new ArgumentNullException(nameof(hostPanel));
        _tourId = tourId;
        _profileDirectory = profileDirectory;
        _options = options ?? new InteractiveTourOptions();
        _isDockMode = _options.IsDockMode;
        _hostPreviewKeyDownHandler = HostPanel_PreviewKeyDown;
        _hostPointerPressedHandler = HostPanel_PointerPressed;
    }

    public bool IsActive => _stateMachine?.IsActive == true && _overlayRoot is not null;

    public bool Start(
        IReadOnlyList<InteractiveTourStep> steps,
        int startIndex = 0,
        Action? onBeforeStart = null,
        Action? onAfterEnd = null,
        bool? isDockMode = null)
    {
        if (_disposed || steps is null || steps.Count == 0)
            return false;
        if (!_hostPanel.IsLoaded || _hostPanel.XamlRoot is null)
            return false;

        if (IsActive)
            StopInternal(TourEndReason.Skipped);

        _isDockMode = isDockMode ?? _options.IsDockMode;
        _steps = steps;
        _onAfterEnd = onAfterEnd;
        _hasEnteredFirstStep = false;
        _lastPlacedSide = null;
        _lastCutout = default;
        _lastCardRect = default;
        _lastHostWidth = -1;
        _lastHostHeight = -1;

        var entries = new TourStepEntry[steps.Count];
        for (int i = 0; i < steps.Count; i++)
        {
            var step = steps[i];
            entries[i] = new TourStepEntry(
                step.Id,
                IsTargetReady: () => IsElementVisibleInHost(step.ResolveTarget()),
                OnBeforeEnter: () => PrepareStepBeforeCheck(step),
                OnAfterLeave: step.OnAfterLeave);
        }

        _stateMachine = new TourStateMachine(entries);
        _stateMachine.StepChanged += StateMachine_StepChanged;
        _stateMachine.Ended += StateMachine_Ended;

        AttachOverlay();
        onBeforeStart?.Invoke();
        SafeUpdateHostLayout();

        bool started = _stateMachine.Start(startIndex);
        if (!started)
        {
            CleanupVisualsAndState(markSeen: false);
            return false;
        }

        return true;
    }

    public bool Next() => IsActive && _stateMachine!.Next();
    public bool Previous() => IsActive && _stateMachine!.Previous();

    public void Skip()
    {
        if (!IsActive) return;
        _stateMachine!.Skip();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (IsActive)
            StopInternal(TourEndReason.Skipped);
        else
            CleanupVisualsAndState(markSeen: false);
    }

    private void PrepareStepBeforeCheck(InteractiveTourStep step)
    {
        step.OnBeforeEnter?.Invoke();
        SafeUpdateHostLayout();

        var target = step.ResolveTarget();
        if (target is { Visibility: Visibility.Visible, IsLoaded: true })
        {
            try
            {
                target.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = !ShouldReduceMotion() });
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                System.Diagnostics.Debug.WriteLine($"InteractiveTour StartBringIntoView warning: {ex.Message}");
            }
            SafeUpdateHostLayout();
        }
    }

    private void StateMachine_StepChanged(object? sender, int stepIndex)
    {
        if (_steps is null || _stateMachine is null || _calloutRoot is null || stepIndex < 0 || stepIndex >= _steps.Count)
            return;

        var step = _steps[stepIndex];
        var target = step.ResolveTarget();
        if (target is null)
            return;

        bool isFirstEnter = !_hasEnteredFirstStep;
        _hasEnteredFirstStep = true;
        int gen = ++_stepGeneration;

        DetachCurrentTargetHandlers();
        _currentTarget = target;
        _currentTarget.LayoutUpdated += Target_LayoutUpdated;

        // Populate copy and navigation buttons
        string counter = _stateMachine.StepCounterText;
        if (_stepPillText is not null) _stepPillText.Text = counter;
        if (_titleText is not null) _titleText.Text = step.Title;
        if (_bodyText is not null) _bodyText.Text = step.Body;
        if (_backButton is not null)
            _backButton.Visibility = _stateMachine.CanGoBack ? Visibility.Visible : Visibility.Collapsed;
        if (_nextButton is not null)
        {
            _nextButton.Content = _stateMachine.IsLastStep
                ? UiText.Get("完成")
                : $"{UiText.Get("下一步")}  \u2192";
            AutomationProperties.SetName(_nextButton, _stateMachine.IsLastStep ? UiText.Get("完成") : UiText.Get("下一步"));
        }

        AutomationProperties.SetName(_calloutRoot, $"{step.Title}, {counter}. {step.Body}");

        var previousCutout = _lastCutout;
        UpdateLayoutAndGeometry(force: true, isStepTransition: true, isFirstEnter: isFirstEnter, previousCutout: previousCutout);

        if (isFirstEnter)
            _nextButton?.Focus(FocusState.Programmatic);

        // Polite screen-reader live announcement
        if (_titleText is not null)
        {
            try
            {
                var peer = FrameworkElementAutomationPeer.FromElement(_titleText);
                peer?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                System.Diagnostics.Debug.WriteLine($"InteractiveTour live region notice: {ex.Message}");
            }
        }

        // Second settle pass on next frame for SplitView animations or ScrollViewer settling
        _hostPanel.DispatcherQueue?.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            if (_disposed || _ending || gen != _stepGeneration || !IsActive)
                return;
            UpdateLayoutAndGeometry(force: false, isStepTransition: false, isFirstEnter: false, previousCutout: default);
        });
    }

    private void StateMachine_Ended(object? sender, TourEndReason reason) =>
        StopInternal(reason);

    private void StopInternal(TourEndReason reason)
    {
        if (_ending) return;
        _ending = true;
        try
        {
            _stepGeneration++;
            bool shouldMarkSeen = reason is TourEndReason.Completed or TourEndReason.Skipped;
            var afterEnd = _onAfterEnd;
            CleanupVisualsAndState(markSeen: shouldMarkSeen);
            afterEnd?.Invoke();
        }
        finally
        {
            _ending = false;
        }
    }

    private void AttachOverlay()
    {
        var theme = ThemeService.Active;

        // Scrim is strictly visual (IsHitTestVisible = false) so real targets remain directly clickable!
        _scrimPath = new Microsoft.UI.Xaml.Shapes.Path
        {
            IsHitTestVisible = false,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch
        };

        _spotlightGlow = new Border
        {
            IsHitTestVisible = false,
            Background = null,
            BorderThickness = new Thickness(3),
            Opacity = 0.14,
            Visibility = Visibility.Collapsed
        };

        _spotlightRing = new Border
        {
            IsHitTestVisible = false,
            Background = null,
            BorderThickness = new Thickness(1.5),
            Visibility = Visibility.Collapsed
        };

        _spotlightCanvas = new Canvas
        {
            IsHitTestVisible = false,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch
        };
        _spotlightCanvas.Children.Add(_spotlightGlow);
        _spotlightCanvas.Children.Add(_spotlightRing);

        _calloutRoot = BuildCalloutVisual();

        // Background = null ensures blank canvas areas NEVER intercept pointer input!
        _calloutCanvas = new Canvas
        {
            Background = null,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch
        };
        _calloutCanvas.Children.Add(_calloutRoot);

        _overlayRoot = new Grid
        {
            Background = null,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch
        };
        _overlayRoot.Children.Add(_scrimPath);
        _overlayRoot.Children.Add(_spotlightCanvas);
        _overlayRoot.Children.Add(_calloutCanvas);

        if (_hostPanel is Grid hostGrid)
        {
            Grid.SetRow(_overlayRoot, 0);
            Grid.SetColumn(_overlayRoot, 0);
            Grid.SetRowSpan(_overlayRoot, Math.Max(1, hostGrid.RowDefinitions.Count));
            Grid.SetColumnSpan(_overlayRoot, Math.Max(1, hostGrid.ColumnDefinitions.Count));
        }
        else if (_hostPanel is Canvas)
        {
            _overlayRoot.Width = Math.Max(0, _hostPanel.ActualWidth);
            _overlayRoot.Height = Math.Max(0, _hostPanel.ActualHeight);
        }

        Canvas.SetZIndex(_overlayRoot, 9999);
        _hostPanel.Children.Add(_overlayRoot);

        ApplyThemeStyling(theme);

        if (!ShouldReduceMotion() && _scrimPath is not null)
            AnimateFadeIn(_scrimPath, durationMs: 150);

        _hostPanel.SizeChanged += HostPanel_SizeChanged;
        _hostPanel.Unloaded += HostPanel_Unloaded;
        _hostPanel.AddHandler(UIElement.PreviewKeyDownEvent, _hostPreviewKeyDownHandler, handledEventsToo: true);
        _hostPanel.AddHandler(UIElement.PointerPressedEvent, _hostPointerPressedHandler, handledEventsToo: true);
        theme.ThemeChanged += Theme_Changed;
    }

    private Grid BuildCalloutVisual()
    {
        _shadowHost = new Border
        {
            IsHitTestVisible = false,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch
        };

        _bubblePath = new Microsoft.UI.Xaml.Shapes.Path
        {
            StrokeThickness = 1,
            StrokeLineJoin = PenLineJoin.Round,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top
        };

        _cardTintLayer = new Border
        {
            IsHitTestVisible = false,
            BorderThickness = new Thickness(0, 1, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch
        };

        var mascotSource = GetSharedMascotImage();

        _inlineMascot = new Image
        {
            Source = mascotSource,
            Width = 28,
            Height = 28,
            Stretch = Stretch.Uniform,
            Margin = new Thickness(0, 0, 8, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed,
            IsHitTestVisible = false
        };

        _stepPillText = new TextBlock
        {
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };

        _stepPill = new Border
        {
            Height = 22,
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(9, 0, 9, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Child = _stepPillText
        };

        _closeButton = new Button
        {
            Width = 28,
            Height = 28,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(7),
            Background = new SolidColorBrush(Color.FromArgb(0, 0, 0, 0)),
            BorderThickness = new Thickness(0),
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Content = new FontIcon { Glyph = "\uE711", FontSize = 11 }
        };
        _closeButton.Click += CloseButton_Click;
        ToolTipService.SetToolTip(_closeButton, UiText.Get("关闭导览"));
        AutomationProperties.SetName(_closeButton, UiText.Get("关闭导览"));

        _headerRow = new Grid { MinHeight = 28 };
        _headerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _headerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _headerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _headerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _headerRow.Children.Add(_inlineMascot);
        Grid.SetColumn(_stepPill, 1);
        _headerRow.Children.Add(_stepPill);
        Grid.SetColumn(_closeButton, 3);
        _headerRow.Children.Add(_closeButton);

        _titleText = new TextBlock
        {
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 8, 0, 0)
        };
        AutomationProperties.SetLiveSetting(_titleText, AutomationLiveSetting.Polite);

        _bodyText = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 5, 0, 0)
        };

        _backButton = new Button
        {
            Content = UiText.Get("上一步"),
            Background = new SolidColorBrush(Color.FromArgb(0, 0, 0, 0)),
            BorderThickness = new Thickness(0),
            Padding = new Thickness(10, 0, 10, 0),
            CornerRadius = new CornerRadius(8),
            FontSize = 13,
            Visibility = Visibility.Collapsed
        };
        _backButton.Click += BackButton_Click;
        AutomationProperties.SetName(_backButton, UiText.Get("上一步"));

        _nextButton = new Button
        {
            Content = $"{UiText.Get("下一步")}  \u2192",
            Padding = new Thickness(14, 0, 14, 0),
            CornerRadius = new CornerRadius(8),
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            BorderThickness = new Thickness(0)
        };
        _nextButton.Click += NextButton_Click;

        var footer = new Grid { Margin = new Thickness(0, 16, 0, 0) };
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        footer.Children.Add(_backButton);
        Grid.SetColumn(_nextButton, 2);
        footer.Children.Add(_nextButton);

        var bodyStack = new StackPanel();
        bodyStack.Children.Add(_headerRow);
        bodyStack.Children.Add(_titleText);
        bodyStack.Children.Add(_bodyText);
        bodyStack.Children.Add(footer);

        _contentGrid = new Grid
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch
        };
        _contentGrid.Children.Add(bodyStack);

        // Soft contact shadow directly under the peeking chibi sticker (no rectangular box artifacts!)
        _mascotContactShadow = new Ellipse
        {
            Width = 34,
            Height = 10,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            IsHitTestVisible = false,
            Visibility = Visibility.Collapsed,
            Fill = new RadialGradientBrush
            {
                GradientStops =
                {
                    new GradientStop { Color = Color.FromArgb(0x38, 0x00, 0x00, 0x00), Offset = 0.0 },
                    new GradientStop { Color = Color.FromArgb(0x00, 0x00, 0x00, 0x00), Offset = 1.0 }
                }
            }
        };

        _peekingMascot = new Image
        {
            Source = mascotSource,
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            IsHitTestVisible = false,
            Visibility = Visibility.Collapsed
        };

        var root = new Grid
        {
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top
        };
        root.Children.Add(_shadowHost);
        root.Children.Add(_bubblePath);
        root.Children.Add(_cardTintLayer);
        root.Children.Add(_contentGrid);
        root.Children.Add(_mascotContactShadow);
        root.Children.Add(_peekingMascot);
        root.KeyDown += CalloutRoot_KeyDown;

        ElementCompositionPreview.SetIsTranslationEnabled(root, true);
        ElementCompositionPreview.SetIsTranslationEnabled(_peekingMascot, true);
        return root;
    }

    private void ApplyThemeStyling(ThemeService theme)
    {
        bool highContrast = theme.IsHighContrast;
        bool lowMemory = theme.Current.LowMemory;
        bool dark = theme.Mode != ElementTheme.Light;

        Color accentColor = ThemeService.Brush("PrimaryBrush").Color;
        if (accentColor.A == 0)
            accentColor = dark ? Color.FromArgb(0xFF, 0x79, 0xD9, 0xF5) : Color.FromArgb(0xFF, 0x00, 0x6C, 0x87);

        // Scrim colors per spec: #99070A12 dark (60%), #660F172A light (40%)
        Color scrimColor = highContrast
            ? Color.FromArgb(0xB8, 0x00, 0x00, 0x00)
            : dark
                ? Color.FromArgb(0x99, 0x07, 0x0A, 0x12)
                : Color.FromArgb(0x66, 0x0F, 0x17, 0x2A);

        // Card fill, border, top highlight, title, body
        Color cardFill = highContrast
            ? theme.CanvasColor
            : dark
                ? Color.FromArgb(lowMemory ? (byte)0xFF : (byte)0xF0, 0x22, 0x25, 0x30)
                : Color.FromArgb(lowMemory ? (byte)0xFF : (byte)0xF5, 0xF8, 0xFA, 0xFF);

        Color cardStroke = highContrast
            ? ThemeService.Brush("TextPrimaryBrush").Color
            : dark
                ? Color.FromArgb(0x32, 0xFF, 0xFF, 0xFF)
                : Color.FromArgb(0x23, 0x0F, 0x17, 0x2A);

        Color topHighlight = highContrast
            ? Color.FromArgb(0x00, 0x00, 0x00, 0x00)
            : dark
                ? Color.FromArgb(0x22, 0xFF, 0xFF, 0xFF)
                : Color.FromArgb(0xB0, 0xFF, 0xFF, 0xFF);

        Color titleColor = highContrast
            ? ThemeService.Brush("TextPrimaryBrush").Color
            : dark
                ? Color.FromArgb(0xFF, 0xF6, 0xF8, 0xFC)
                : Color.FromArgb(0xFF, 0x17, 0x1C, 0x27);

        Color bodyColor = highContrast
            ? ThemeService.Brush("TextPrimaryBrush").Color
            : dark
                ? Color.FromArgb(0xFF, 0xD0, 0xD6, 0xE1)
                : Color.FromArgb(0xFF, 0x46, 0x51, 0x64);

        var accentBrush = ThemeService.Brush("PrimaryBrush");
        var accentInkBrush = ThemeService.Brush("PrimaryActionForegroundBrush");

        if (_scrimPath is not null)
        {
            _scrimBrush.Color = scrimColor;
            _scrimPath.Fill = _scrimBrush;
        }

        if (_spotlightRing is not null)
        {
            _spotlightRingBrush.Color = Color.FromArgb(dark ? (byte)0xCC : (byte)0xD8, accentColor.R, accentColor.G, accentColor.B);
            _spotlightRing.BorderBrush = highContrast ? accentBrush : _spotlightRingBrush;
            _spotlightRing.BorderThickness = new Thickness(highContrast ? 3 : 1.5);
        }

        if (_spotlightGlow is not null)
        {
            _spotlightGlowBrush.Color = Color.FromArgb(0x88, accentColor.R, accentColor.G, accentColor.B);
            _spotlightGlow.BorderBrush = _spotlightGlowBrush;
            if (highContrast || lowMemory)
                _spotlightGlow.Visibility = Visibility.Collapsed;
        }

        if (_bubblePath is not null)
        {
            _cardFillBrush.Color = cardFill;
            _cardStrokeBrush.Color = cardStroke;
            _bubblePath.Fill = _cardFillBrush;
            _bubblePath.Stroke = _cardStrokeBrush;
            _bubblePath.StrokeThickness = highContrast ? 2 : 1;
        }

        if (_cardTintLayer is not null)
        {
            _topHighlightBrush.Color = topHighlight;
            _cardTintLayer.BorderBrush = _topHighlightBrush;
            if (highContrast || lowMemory)
            {
                _cardTintLayer.Background = null;
            }
            else
            {
                // Subtle 7% theme tint radial wash at top-left
                _cardTintBrush.GradientStops[0].Color = Color.FromArgb(0x12, accentColor.R, accentColor.G, accentColor.B);
                _cardTintBrush.GradientStops[1].Color = Color.FromArgb(0x00, accentColor.R, accentColor.G, accentColor.B);
                _cardTintLayer.Background = _cardTintBrush;
            }
        }

        if (_stepPill is not null)
        {
            _stepPillBgBrush.Color = highContrast
                ? Color.FromArgb(0, 0, 0, 0)
                : Color.FromArgb(0x1F, accentColor.R, accentColor.G, accentColor.B);
            _stepPill.Background = _stepPillBgBrush;
            _stepPill.BorderBrush = highContrast ? accentBrush : null;
            _stepPill.BorderThickness = new Thickness(highContrast ? 1 : 0);
        }

        _titleBrush.Color = titleColor;
        _bodyBrush.Color = bodyColor;
        if (_stepPillText is not null) _stepPillText.Foreground = accentBrush;
        if (_titleText is not null) _titleText.Foreground = _titleBrush;
        if (_bodyText is not null) _bodyText.Foreground = _bodyBrush;
        if (_closeButton is not null) _closeButton.Foreground = _bodyBrush;
        if (_backButton is not null) _backButton.Foreground = _bodyBrush;

        if (_nextButton is not null)
        {
            _nextButton.Background = accentBrush;
            _nextButton.Foreground = accentInkBrush;
            _nextButton.BorderBrush = highContrast ? _titleBrush : null;
            _nextButton.BorderThickness = new Thickness(highContrast ? 1 : 0);
        }

        if (_calloutRoot is not null)
            _calloutRoot.RequestedTheme = theme.Mode;

        UpdateCardShadowAppearance(highContrast, lowMemory, dark);
    }

    private void UpdateCardShadowAppearance(bool highContrast, bool lowMemory, bool dark)
    {
        if (_shadowHost is null) return;

        if (highContrast || lowMemory)
        {
            DisposeCardShadowVisual();
            return;
        }

        if (_cardShadowVisual is null)
        {
            var compositor = ElementCompositionPreview.GetElementVisual(_shadowHost).Compositor;
            _cardDropShadow = compositor.CreateDropShadow();
            _cardDropShadow.BlurRadius = 24f;
            _cardDropShadow.Offset = new Vector3(0f, 8f, 0f);
            _cardShadowVisual = compositor.CreateSpriteVisual();
            _cardShadowVisual.Shadow = _cardDropShadow;
            ElementCompositionPreview.SetElementChildVisual(_shadowHost, _cardShadowVisual);
        }

        if (_cardDropShadow is not null)
        {
            _cardDropShadow.Color = dark
                ? Color.FromArgb(0x52, 0x00, 0x00, 0x00)
                : Color.FromArgb(0x26, 0x0F, 0x17, 0x2A);
        }
    }

    private void UpdateLayoutAndGeometry(
        bool force,
        bool isStepTransition,
        bool isFirstEnter,
        TourSpotlightCutout previousCutout)
    {
        if (!IsActive || _overlayRoot is null || _scrimPath is null || _spotlightRing is null
            || _spotlightGlow is null || _calloutRoot is null || _bubblePath is null || _contentGrid is null)
        {
            return;
        }

        double hostWidth = _hostPanel.ActualWidth;
        double hostHeight = _hostPanel.ActualHeight;
        if (hostWidth < 1 || hostHeight < 1)
            return;

        if (_hostPanel is Canvas)
        {
            if (Math.Abs(_overlayRoot.Width - hostWidth) >= 0.5) _overlayRoot.Width = hostWidth;
            if (Math.Abs(_overlayRoot.Height - hostHeight) >= 0.5) _overlayRoot.Height = hostHeight;
        }

        var step = _steps is not null && _stateMachine is { CurrentIndex: >= 0 } && _stateMachine.CurrentIndex < _steps.Count
            ? _steps[_stateMachine.CurrentIndex]
            : null;
        if (step is null)
            return;

        TourRect targetBounds = ResolveHighlightBounds(step);
        double padding = step.SpotlightPadding ?? _options.DefaultSpotlightPadding;
        double baseRadius = step.BaseCornerRadius ?? _options.DefaultBaseCornerRadius;
        TourSpotlightCutout cutout = TourSpotlightMath.ComputeCutout(targetBounds, hostWidth, hostHeight, padding, baseRadius);

        if (!force
            && Math.Abs(hostWidth - _lastHostWidth) < 0.5
            && Math.Abs(hostHeight - _lastHostHeight) < 0.5
            && TourSpotlightMath.AreClose(cutout, _lastCutout, epsilon: 0.5))
        {
            return;
        }

        _lastHostWidth = hostWidth;
        _lastHostHeight = hostHeight;
        _lastCutout = cutout;

        var theme = ThemeService.Active;
        bool highContrast = theme.IsHighContrast;
        bool lowMemory = theme.Current.LowMemory;
        bool reduceMotion = ShouldReduceMotion();

        // 1. Update EvenOdd scrim & spotlight ring + glow
        var scrimGroup = new GeometryGroup { FillRule = FillRule.EvenOdd };
        scrimGroup.Children.Add(new RectangleGeometry { Rect = new Rect(0, 0, hostWidth, hostHeight) });

        if (cutout.IsValid)
        {
            scrimGroup.Children.Add(CreateRoundedRectGeometry(
                cutout.Rect.X, cutout.Rect.Y, cutout.Rect.Width, cutout.Rect.Height, cutout.CornerRadius));

            Canvas.SetLeft(_spotlightRing, cutout.Rect.X);
            Canvas.SetTop(_spotlightRing, cutout.Rect.Y);
            _spotlightRing.Width = cutout.Rect.Width;
            _spotlightRing.Height = cutout.Rect.Height;
            _spotlightRing.CornerRadius = new CornerRadius(cutout.CornerRadius);
            _spotlightRing.Visibility = Visibility.Visible;

            if (!highContrast && !lowMemory)
            {
                const double glowSpread = 2.5;
                double gx = Math.Max(0, cutout.Rect.X - glowSpread);
                double gy = Math.Max(0, cutout.Rect.Y - glowSpread);
                double gr = Math.Min(hostWidth, cutout.Rect.Right + glowSpread);
                double gb = Math.Min(hostHeight, cutout.Rect.Bottom + glowSpread);
                Canvas.SetLeft(_spotlightGlow, gx);
                Canvas.SetTop(_spotlightGlow, gy);
                _spotlightGlow.Width = Math.Max(0, gr - gx);
                _spotlightGlow.Height = Math.Max(0, gb - gy);
                _spotlightGlow.CornerRadius = new CornerRadius(cutout.CornerRadius + glowSpread);
                _spotlightGlow.Visibility = Visibility.Visible;

                if (isStepTransition && !reduceMotion)
                    AnimateSpotlightGlowPulse(_spotlightGlow);
            }
            else
            {
                _spotlightGlow.Visibility = Visibility.Collapsed;
            }
        }
        else
        {
            _spotlightRing.Visibility = Visibility.Collapsed;
            _spotlightGlow.Visibility = Visibility.Collapsed;
        }

        _scrimPath.Data = scrimGroup;

        // 2. Measure callout card with responsive metrics (down to 310 DIP / Dock)
        TourCalloutMetrics metrics = TourSpotlightMath.ComputeCalloutMetrics(hostWidth, _isDockMode);
        ApplyCalloutMetrics(metrics, highContrast);

        _calloutRoot.Width = metrics.CardWidth;
        _calloutRoot.MaxWidth = metrics.MaxWidth;
        _contentGrid.Measure(new Size(metrics.CardWidth, Math.Max(200, hostHeight - 24)));
        double measuredHeight = Math.Max(136, Math.Ceiling(_contentGrid.DesiredSize.Height));

        // 3. Smart 4-way placement solver (avoids edges, caption buttons, mascot-arrow collision)
        bool allowMascot = !highContrast;
        TourRect anchorCutout = cutout.IsValid ? cutout.Rect : new TourRect(hostWidth * 0.5 - 20, hostHeight * 0.5 - 20, 40, 40);
        TourCalloutPlacement placement = TourSpotlightMath.ComputeCalloutPlacement(
            anchorCutout,
            metrics.CardWidth,
            measuredHeight,
            hostWidth,
            hostHeight,
            metrics,
            preferredSide: step.PreferredPlacement,
            previousSide: _lastPlacedSide,
            captionTopClearance: _options.CaptionTopClearance,
            allowMascot: allowMascot);

        _lastPlacedSide = placement.Side;

        // Apply resolved mascot layout (peeking vs inline 28 DIP vs hidden in HighContrast) and re-measure if header indent changed
        ApplyMascotLayout(placement.MascotMode, metrics, highContrast, lowMemory);
        _calloutRoot.Width = placement.CardRect.Width;
        _contentGrid.Measure(new Size(placement.CardRect.Width, Math.Max(200, hostHeight - 24)));
        double finalHeight = Math.Max(136, Math.Ceiling(_contentGrid.DesiredSize.Height));
        if (Math.Abs(finalHeight - placement.CardRect.Height) > 1.5)
        {
            placement = TourSpotlightMath.ComputeCalloutPlacement(
                anchorCutout,
                placement.CardRect.Width,
                finalHeight,
                hostWidth,
                hostHeight,
                metrics,
                preferredSide: step.PreferredPlacement,
                previousSide: _lastPlacedSide,
                captionTopClearance: _options.CaptionTopClearance,
                allowMascot: allowMascot);
            ApplyMascotLayout(placement.MascotMode, metrics, highContrast, lowMemory);
        }

        double cardW = placement.CardRect.Width;
        double cardH = placement.CardRect.Height;
        _calloutRoot.Width = cardW;
        _calloutRoot.Height = cardH;
        _lastCardRect = placement.CardRect;

        Canvas.SetLeft(_calloutRoot, placement.CardRect.X);
        Canvas.SetTop(_calloutRoot, placement.CardRect.Y);

        // 4. Draw continuous BubblePath (rounded card + seamless 18x9 arrow tail)
        _bubblePath.Data = CreateBubblePathGeometry(
            cardW,
            cardH,
            metrics.CornerRadius,
            placement.HasArrow,
            placement.Side,
            placement.ArrowOffset);

        if (_cardTintLayer is not null)
            _cardTintLayer.CornerRadius = new CornerRadius(metrics.CornerRadius);

        if (_cardShadowVisual is not null)
        {
            float sw = MathF.Max(0f, (float)cardW - 8f);
            float sh = MathF.Max(0f, (float)cardH - 8f);
            _cardShadowVisual.Offset = new Vector3(4f, 4f, 0f);
            _cardShadowVisual.Size = new Vector2(sw, sh);
        }

        // 5. Micro-animations on enter / step transition (disabled in LowMemory / HighContrast / reduced motion)
        if (isStepTransition && !reduceMotion)
        {
            bool morph = !isFirstEnter && previousCutout.IsValid && cutout.IsValid
                && TourSpotlightMath.ShouldMorphSpotlight(previousCutout.Rect, cutout.Rect);
            AnimateCalloutEntrance(_calloutRoot, placement.Side, durationMs: isFirstEnter ? 180 : (morph ? 180 : 140));

            if (placement.MascotMode == TourMascotPlacement.PeekingTopLeft && _peekingMascot is not null)
                AnimateMascotTilt(_peekingMascot, metrics, isFirstEnter);
        }
        else if (placement.MascotMode == TourMascotPlacement.PeekingTopLeft && _peekingMascot is not null)
        {
            SetMascotStaticPose(_peekingMascot, metrics);
        }
    }

    private void ApplyCalloutMetrics(TourCalloutMetrics metrics, bool highContrast)
    {
        if (_contentGrid is not null)
            _contentGrid.Padding = new Thickness(metrics.Padding);

        if (_titleText is not null)
        {
            _titleText.FontSize = metrics.TitleFontSize;
            _titleText.LineHeight = metrics.TitleLineHeight;
        }

        if (_bodyText is not null)
        {
            _bodyText.FontSize = metrics.BodyFontSize;
            _bodyText.LineHeight = metrics.BodyLineHeight;
        }

        if (_backButton is not null) _backButton.Height = metrics.ButtonHeight;
        if (_nextButton is not null) _nextButton.Height = metrics.ButtonHeight;

        if (_peekingMascot is not null)
        {
            _peekingMascot.Width = metrics.MascotWidth;
            _peekingMascot.Height = metrics.MascotHeight;
            _peekingMascot.Margin = new Thickness(metrics.MascotLeftOffset, -metrics.MascotTopOverhang, 0, 0);
        }

        if (_mascotContactShadow is not null)
        {
            _mascotContactShadow.Margin = new Thickness(
                metrics.MascotLeftOffset + (metrics.MascotWidth - 34) * 0.5,
                metrics.MascotHeight - metrics.MascotTopOverhang - 8,
                0,
                0);
        }

        if (highContrast && _peekingMascot is not null)
            _peekingMascot.Visibility = Visibility.Collapsed;
    }

    private void ApplyMascotLayout(TourMascotPlacement mode, TourCalloutMetrics metrics, bool highContrast, bool lowMemory)
    {
        if (_peekingMascot is null || _inlineMascot is null || _stepPill is null || _mascotContactShadow is null)
            return;

        if (highContrast || mode == TourMascotPlacement.Hidden)
        {
            _peekingMascot.Visibility = Visibility.Collapsed;
            _mascotContactShadow.Visibility = Visibility.Collapsed;
            _inlineMascot.Visibility = Visibility.Collapsed;
            _stepPill.Margin = new Thickness(0);
            return;
        }

        if (mode == TourMascotPlacement.PeekingTopLeft)
        {
            _peekingMascot.Visibility = Visibility.Visible;
            _mascotContactShadow.Visibility = (!metrics.IsCompact && !lowMemory) ? Visibility.Visible : Visibility.Collapsed;
            _inlineMascot.Visibility = Visibility.Collapsed;
            // Indent step pill right of peeking mascot so they never collide; body below stays full width!
            double indent = Math.Max(0, (metrics.MascotLeftOffset + metrics.MascotWidth + 8) - metrics.Padding);
            _stepPill.Margin = new Thickness(indent, 0, 0, 0);
            SetMascotStaticPose(_peekingMascot, metrics);
        }
        else
        {
            _peekingMascot.Visibility = Visibility.Collapsed;
            _mascotContactShadow.Visibility = Visibility.Collapsed;
            _inlineMascot.Visibility = Visibility.Visible;
            _stepPill.Margin = new Thickness(0);
        }
    }

    private static void SetMascotStaticPose(Image mascot, TourCalloutMetrics metrics)
    {
        var visual = ElementCompositionPreview.GetElementVisual(mascot);
        visual.CenterPoint = new Vector3((float)(metrics.MascotWidth * 0.5), (float)(metrics.MascotHeight * 0.78), 0f);
        visual.RotationAngleInDegrees = (float)metrics.MascotRestAngleDegrees;
        visual.Properties.InsertVector3("Translation", Vector3.Zero);
    }

    private static void AnimateFadeIn(UIElement element, int durationMs)
    {
        var visual = ElementCompositionPreview.GetElementVisual(element);
        var compositor = visual.Compositor;
        var easing = compositor.CreateCubicBezierEasingFunction(new Vector2(0.2f, 0f), new Vector2(0f, 1f));
        var anim = compositor.CreateScalarKeyFrameAnimation();
        anim.Duration = TimeSpan.FromMilliseconds(durationMs);
        anim.InsertKeyFrame(0f, 0f);
        anim.InsertKeyFrame(1f, 1f, easing);
        visual.StartAnimation("Opacity", anim);
    }

    private static void AnimateCalloutEntrance(UIElement callout, TourPlacementSide side, int durationMs)
    {
        var visual = ElementCompositionPreview.GetElementVisual(callout);
        var compositor = visual.Compositor;
        var easing = compositor.CreateCubicBezierEasingFunction(new Vector2(0.2f, 0f), new Vector2(0f, 1f));

        Vector3 startOffset = side switch
        {
            TourPlacementSide.Bottom => new Vector3(0f, -6f, 0f),
            TourPlacementSide.Top => new Vector3(0f, 6f, 0f),
            TourPlacementSide.Right => new Vector3(-6f, 0f, 0f),
            TourPlacementSide.Left => new Vector3(6f, 0f, 0f),
            _ => new Vector3(0f, -6f, 0f)
        };

        var opacityAnim = compositor.CreateScalarKeyFrameAnimation();
        opacityAnim.Duration = TimeSpan.FromMilliseconds(durationMs);
        opacityAnim.InsertKeyFrame(0f, 0f);
        opacityAnim.InsertKeyFrame(1f, 1f, easing);

        var moveAnim = compositor.CreateVector3KeyFrameAnimation();
        moveAnim.Duration = TimeSpan.FromMilliseconds(durationMs);
        moveAnim.InsertKeyFrame(0f, startOffset);
        moveAnim.InsertKeyFrame(1f, Vector3.Zero, easing);

        visual.StartAnimation("Opacity", opacityAnim);
        visual.StartAnimation("Translation", moveAnim);
    }

    private static void AnimateMascotTilt(Image mascot, TourCalloutMetrics metrics, bool isFirstEnter)
    {
        var visual = ElementCompositionPreview.GetElementVisual(mascot);
        var compositor = visual.Compositor;
        var easing = compositor.CreateCubicBezierEasingFunction(new Vector2(0.2f, 0f), new Vector2(0f, 1f));
        visual.CenterPoint = new Vector3((float)(metrics.MascotWidth * 0.5), (float)(metrics.MascotHeight * 0.78), 0f);

        float rest = (float)metrics.MascotRestAngleDegrees;
        var rotAnim = compositor.CreateScalarKeyFrameAnimation();
        if (isFirstEnter)
        {
            // First enter: -15° -> -6° -> -9° (300ms)
            rotAnim.Duration = TimeSpan.FromMilliseconds(300);
            rotAnim.InsertKeyFrame(0f, rest - 6f);
            rotAnim.InsertKeyFrame(0.58f, rest + 3f, easing);
            rotAnim.InsertKeyFrame(1f, rest, easing);
            visual.StartAnimation("RotationAngleInDegrees", rotAnim);
        }
        else
        {
            // Step change: gentle head-tilt (-9° -> -5° -> -9°) + -3 DIP vertical bob (240ms)
            rotAnim.Duration = TimeSpan.FromMilliseconds(240);
            rotAnim.InsertKeyFrame(0f, rest);
            rotAnim.InsertKeyFrame(0.45f, rest + 4f, easing);
            rotAnim.InsertKeyFrame(1f, rest, easing);

            var bobAnim = compositor.CreateVector3KeyFrameAnimation();
            bobAnim.Duration = TimeSpan.FromMilliseconds(240);
            bobAnim.InsertKeyFrame(0f, Vector3.Zero);
            bobAnim.InsertKeyFrame(0.45f, new Vector3(0f, -3f, 0f), easing);
            bobAnim.InsertKeyFrame(1f, Vector3.Zero, easing);

            visual.StartAnimation("RotationAngleInDegrees", rotAnim);
            visual.StartAnimation("Translation", bobAnim);
        }
    }

    private static void AnimateSpotlightGlowPulse(Border glow)
    {
        var visual = ElementCompositionPreview.GetElementVisual(glow);
        var compositor = visual.Compositor;
        var easing = compositor.CreateCubicBezierEasingFunction(new Vector2(0.2f, 0f), new Vector2(0f, 1f));

        var anim = compositor.CreateScalarKeyFrameAnimation();
        anim.Duration = TimeSpan.FromMilliseconds(460);
        anim.InsertKeyFrame(0f, 0.10f);
        anim.InsertKeyFrame(0.42f, 0.24f, easing);
        anim.InsertKeyFrame(1f, 0.14f, easing);
        visual.StartAnimation("Opacity", anim);
    }

    /// <summary>
    /// Builds a single closed PathGeometry combining the rounded card rectangle (0,0,w,h)
    /// and a seamless 18x9 arrow tail with a 2 DIP rounded tip on the edge facing the target.
    /// </summary>
    private static PathGeometry CreateBubblePathGeometry(
        double w,
        double h,
        double radius,
        bool hasArrow,
        TourPlacementSide calloutSide,
        double arrowCenter)
    {
        double safeW = double.IsFinite(w) && w > 0 ? w : 1;
        double safeH = double.IsFinite(h) && h > 0 ? h : 1;
        double maxR = Math.Max(0, Math.Min(safeW, safeH) * 0.5);
        double r = double.IsFinite(radius) ? Math.Clamp(radius, 0, maxR) : 0;
        double halfBase = TourSpotlightMath.ArrowBaseWidth * 0.5; // 9 DIP
        double arrowH = TourSpotlightMath.ArrowHeight;             // 9 DIP
        const double tipOffset = 1.6;                              // ~2 DIP smooth tip radius

        var arcSize = new Size(r, r);
        var figure = new PathFigure
        {
            StartPoint = new Point(r, 0),
            IsClosed = true,
            IsFilled = true
        };

        double minAx = r + halfBase + 2;
        double maxAx = safeW - r - halfBase - 2;
        double minAy = r + halfBase + 2;
        double maxAy = safeH - r - halfBase - 2;

        // Top edge (arrow points UP when card is BELOW target)
        if (hasArrow && calloutSide == TourPlacementSide.Bottom && maxAx >= minAx)
        {
            double ax = double.IsFinite(arrowCenter) ? Math.Clamp(arrowCenter, minAx, maxAx) : (minAx + maxAx) * 0.5;
            figure.Segments.Add(new LineSegment { Point = new Point(ax - halfBase, 0) });
            figure.Segments.Add(new LineSegment { Point = new Point(ax - tipOffset, -arrowH + tipOffset) });
            figure.Segments.Add(new QuadraticBezierSegment
            {
                Point1 = new Point(ax, -arrowH),
                Point2 = new Point(ax + tipOffset, -arrowH + tipOffset)
            });
            figure.Segments.Add(new LineSegment { Point = new Point(ax + halfBase, 0) });
        }
        figure.Segments.Add(new LineSegment { Point = new Point(safeW - r, 0) });
        figure.Segments.Add(new ArcSegment { Point = new Point(safeW, r), Size = arcSize, SweepDirection = SweepDirection.Clockwise });

        // Right edge (arrow points RIGHT when card is LEFT of target)
        if (hasArrow && calloutSide == TourPlacementSide.Left && maxAy >= minAy)
        {
            double ay = double.IsFinite(arrowCenter) ? Math.Clamp(arrowCenter, minAy, maxAy) : (minAy + maxAy) * 0.5;
            figure.Segments.Add(new LineSegment { Point = new Point(safeW, ay - halfBase) });
            figure.Segments.Add(new LineSegment { Point = new Point(safeW + arrowH - tipOffset, ay - tipOffset) });
            figure.Segments.Add(new QuadraticBezierSegment
            {
                Point1 = new Point(safeW + arrowH, ay),
                Point2 = new Point(safeW + arrowH - tipOffset, ay + tipOffset)
            });
            figure.Segments.Add(new LineSegment { Point = new Point(safeW, ay + halfBase) });
        }
        figure.Segments.Add(new LineSegment { Point = new Point(safeW, safeH - r) });
        figure.Segments.Add(new ArcSegment { Point = new Point(safeW - r, safeH), Size = arcSize, SweepDirection = SweepDirection.Clockwise });

        // Bottom edge (arrow points DOWN when card is ABOVE target)
        if (hasArrow && calloutSide == TourPlacementSide.Top && maxAx >= minAx)
        {
            double ax = double.IsFinite(arrowCenter) ? Math.Clamp(arrowCenter, minAx, maxAx) : (minAx + maxAx) * 0.5;
            figure.Segments.Add(new LineSegment { Point = new Point(ax + halfBase, safeH) });
            figure.Segments.Add(new LineSegment { Point = new Point(ax + tipOffset, safeH + arrowH - tipOffset) });
            figure.Segments.Add(new QuadraticBezierSegment
            {
                Point1 = new Point(ax, safeH + arrowH),
                Point2 = new Point(ax - tipOffset, safeH + arrowH - tipOffset)
            });
            figure.Segments.Add(new LineSegment { Point = new Point(ax - halfBase, safeH) });
        }
        figure.Segments.Add(new LineSegment { Point = new Point(r, safeH) });
        figure.Segments.Add(new ArcSegment { Point = new Point(0, safeH - r), Size = arcSize, SweepDirection = SweepDirection.Clockwise });

        // Left edge (arrow points LEFT when card is RIGHT of target)
        if (hasArrow && calloutSide == TourPlacementSide.Right && maxAy >= minAy)
        {
            double ay = double.IsFinite(arrowCenter) ? Math.Clamp(arrowCenter, minAy, maxAy) : (minAy + maxAy) * 0.5;
            figure.Segments.Add(new LineSegment { Point = new Point(0, ay + halfBase) });
            figure.Segments.Add(new LineSegment { Point = new Point(-arrowH + tipOffset, ay + tipOffset) });
            figure.Segments.Add(new QuadraticBezierSegment
            {
                Point1 = new Point(-arrowH, ay),
                Point2 = new Point(-arrowH + tipOffset, ay - tipOffset)
            });
            figure.Segments.Add(new LineSegment { Point = new Point(0, ay - halfBase) });
        }
        figure.Segments.Add(new LineSegment { Point = new Point(0, r) });
        figure.Segments.Add(new ArcSegment { Point = new Point(r, 0), Size = arcSize, SweepDirection = SweepDirection.Clockwise });

        var geometry = new PathGeometry();
        geometry.Figures.Add(figure);
        return geometry;
    }

    private static PathGeometry CreateRoundedRectGeometry(double x, double y, double width, double height, double radius)
    {
        double maxR = Math.Max(0, Math.Min(width, height) * 0.5);
        double r = double.IsFinite(radius) ? Math.Clamp(radius, 0, maxR) : 0;
        var figure = new PathFigure
        {
            StartPoint = new Point(x + r, y),
            IsClosed = true,
            IsFilled = true
        };

        if (r <= 0.25)
        {
            figure.Segments.Add(new LineSegment { Point = new Point(x + width, y) });
            figure.Segments.Add(new LineSegment { Point = new Point(x + width, y + height) });
            figure.Segments.Add(new LineSegment { Point = new Point(x, y + height) });
        }
        else
        {
            var arcSize = new Size(r, r);
            figure.Segments.Add(new LineSegment { Point = new Point(x + width - r, y) });
            figure.Segments.Add(new ArcSegment { Point = new Point(x + width, y + r), Size = arcSize, SweepDirection = SweepDirection.Clockwise });
            figure.Segments.Add(new LineSegment { Point = new Point(x + width, y + height - r) });
            figure.Segments.Add(new ArcSegment { Point = new Point(x + width - r, y + height), Size = arcSize, SweepDirection = SweepDirection.Clockwise });
            figure.Segments.Add(new LineSegment { Point = new Point(x + r, y + height) });
            figure.Segments.Add(new ArcSegment { Point = new Point(x, y + height - r), Size = arcSize, SweepDirection = SweepDirection.Clockwise });
            figure.Segments.Add(new LineSegment { Point = new Point(x, y + r) });
            figure.Segments.Add(new ArcSegment { Point = new Point(x + r, y), Size = arcSize, SweepDirection = SweepDirection.Clockwise });
        }

        var geometry = new PathGeometry();
        geometry.Figures.Add(figure);
        return geometry;
    }

    private TourRect ResolveHighlightBounds(InteractiveTourStep step)
    {
        if (step.ResolveHighlightTargets is not null)
        {
            var elements = step.ResolveHighlightTargets();
            if (elements is { Length: > 0 })
            {
                var rects = new List<TourRect>(elements.Length);
                for (int i = 0; i < elements.Length; i++)
                {
                    if (TryGetBoundsInHost(elements[i], out var rect)
                        && TourSpotlightMath.IntersectsHost(rect, _hostPanel.ActualWidth, _hostPanel.ActualHeight))
                    {
                        rects.Add(rect);
                    }
                }
                if (rects.Count > 0)
                    return TourSpotlightMath.Union(rects);
            }
        }

        var primary = _currentTarget ?? step.ResolveTarget();
        return TryGetBoundsInHost(primary, out var singleRect) ? singleRect : default;
    }

    private bool IsElementVisibleInHost(FrameworkElement? element)
    {
        if (element is null || !element.IsLoaded || element.Visibility != Visibility.Visible)
            return false;
        if (element.ActualWidth < 1 || element.ActualHeight < 1)
            return false;

        DependencyObject? cursor = element;
        bool reachedHost = ReferenceEquals(element, _hostPanel);
        while (cursor is not null)
        {
            if (cursor is UIElement ui && (ui.Visibility != Visibility.Visible || ui.Opacity <= 0.01))
                return false;
            if (ReferenceEquals(cursor, _hostPanel))
            {
                reachedHost = true;
                break;
            }
            cursor = VisualTreeHelper.GetParent(cursor);
        }

        if (!reachedHost)
            return false;

        return TryGetBoundsInHost(element, out var bounds)
            && TourSpotlightMath.IntersectsHost(bounds, _hostPanel.ActualWidth, _hostPanel.ActualHeight);
    }

    private bool TryGetBoundsInHost(FrameworkElement? element, out TourRect bounds)
    {
        bounds = default;
        if (element is null || !element.IsLoaded || element.Visibility != Visibility.Visible
            || element.ActualWidth < 1 || element.ActualHeight < 1)
            return false;

        try
        {
            var transform = element.TransformToVisual(_hostPanel);
            var topLeft = transform.TransformPoint(new Point(0, 0));
            var bottomRight = transform.TransformPoint(new Point(element.ActualWidth, element.ActualHeight));
            double x = Math.Min(topLeft.X, bottomRight.X);
            double y = Math.Min(topLeft.Y, bottomRight.Y);
            double w = Math.Abs(bottomRight.X - topLeft.X);
            double h = Math.Abs(bottomRight.Y - topLeft.Y);
            bounds = new TourRect(x, y, w, h);
            return bounds.IsValid;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return false;
        }
    }

    private static BitmapImage? GetSharedMascotImage()
    {
        string path = App.BrandImagePath;
        if (s_sharedMascotImage is not null && string.Equals(s_sharedMascotPath, path, StringComparison.OrdinalIgnoreCase))
            return s_sharedMascotImage;

        if (string.IsNullOrWhiteSpace(path) || !System.IO.File.Exists(path) || !Uri.TryCreate(path, UriKind.Absolute, out var uri))
            return null;

        s_sharedMascotPath = path;
        s_sharedMascotImage = new BitmapImage
        {
            DecodePixelWidth = 128,
            DecodePixelType = DecodePixelType.Physical,
            UriSource = uri
        };
        return s_sharedMascotImage;
    }

    private static bool ShouldReduceMotion()
    {
        var theme = ThemeService.Active;
        return theme.IsHighContrast || theme.Current.LowMemory || !theme.Animations;
    }

    private void SafeUpdateHostLayout()
    {
        try { _hostPanel.UpdateLayout(); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine($"InteractiveTour UpdateLayout warning: {ex.Message}");
        }
    }

    private void QueueCoalescedLayoutUpdate()
    {
        if (!IsActive || _layoutUpdateQueued)
            return;

        _layoutUpdateQueued = true;
        if (_hostPanel.DispatcherQueue is { } queue)
        {
            queue.TryEnqueue(DispatcherQueuePriority.Normal, () =>
            {
                _layoutUpdateQueued = false;
                if (IsActive && !_disposed && !_ending)
                    UpdateLayoutAndGeometry(force: false, isStepTransition: false, isFirstEnter: false, previousCutout: default);
            });
        }
        else
        {
            _layoutUpdateQueued = false;
            UpdateLayoutAndGeometry(force: false, isStepTransition: false, isFirstEnter: false, previousCutout: default);
        }
    }

    private void DetachCurrentTargetHandlers()
    {
        if (_currentTarget is not null)
        {
            _currentTarget.LayoutUpdated -= Target_LayoutUpdated;
            _currentTarget = null;
        }
    }

    private void DisposeCardShadowVisual()
    {
        if (_shadowHost is not null)
            ElementCompositionPreview.SetElementChildVisual(_shadowHost, null);
        _cardDropShadow?.Dispose();
        _cardDropShadow = null;
        _cardShadowVisual?.Dispose();
        _cardShadowVisual = null;
    }

    private void CleanupVisualsAndState(bool markSeen)
    {
        DetachCurrentTargetHandlers();

        _hostPanel.SizeChanged -= HostPanel_SizeChanged;
        _hostPanel.Unloaded -= HostPanel_Unloaded;
        _hostPanel.RemoveHandler(UIElement.PreviewKeyDownEvent, _hostPreviewKeyDownHandler);
        _hostPanel.RemoveHandler(UIElement.PointerPressedEvent, _hostPointerPressedHandler);
        ThemeService.Active.ThemeChanged -= Theme_Changed;

        if (_closeButton is not null)
        {
            _closeButton.Click -= CloseButton_Click;
            _closeButton = null;
        }
        if (_backButton is not null)
        {
            _backButton.Click -= BackButton_Click;
            _backButton = null;
        }
        if (_nextButton is not null)
        {
            _nextButton.Click -= NextButton_Click;
            _nextButton = null;
        }
        if (_calloutRoot is not null)
        {
            _calloutRoot.KeyDown -= CalloutRoot_KeyDown;
        }

        DisposeCardShadowVisual();

        if (_scrimPath is not null)
        {
            _scrimPath.Data = null;
            _scrimPath = null;
        }
        if (_bubblePath is not null)
        {
            _bubblePath.Data = null;
            _bubblePath = null;
        }

        _shadowHost = null;
        _cardTintLayer = null;
        _contentGrid = null;
        _headerRow = null;
        _inlineMascot = null;
        _stepPill = null;
        _stepPillText = null;
        _titleText = null;
        _bodyText = null;
        _mascotContactShadow = null;
        _peekingMascot = null;
        _calloutRoot = null;
        _calloutCanvas = null;
        _spotlightGlow = null;
        _spotlightRing = null;
        _spotlightCanvas = null;

        if (_overlayRoot is not null)
        {
            _hostPanel.Children.Remove(_overlayRoot);
            _overlayRoot.Children.Clear();
            _overlayRoot = null;
        }

        if (_stateMachine is not null)
        {
            _stateMachine.StepChanged -= StateMachine_StepChanged;
            _stateMachine.Ended -= StateMachine_Ended;
            _stateMachine = null;
        }

        _steps = null;
        _onAfterEnd = null;
        _hasEnteredFirstStep = false;
        _layoutUpdateQueued = false;
        _lastPlacedSide = null;
        _lastCutout = default;
        _lastCardRect = default;
        _lastHostWidth = -1;
        _lastHostHeight = -1;

        if (markSeen && !string.IsNullOrWhiteSpace(_tourId) && !string.IsNullOrWhiteSpace(_profileDirectory))
        {
            string profile = _profileDirectory;
            string id = _tourId;
            _ = Task.Run(() => InteractiveTourState.MarkTourSeen(profile, id));
        }
    }

    private void HostPanel_SizeChanged(object sender, SizeChangedEventArgs e) =>
        QueueCoalescedLayoutUpdate();

    private void HostPanel_Unloaded(object sender, RoutedEventArgs e)
    {
        if (IsActive)
            StopInternal(TourEndReason.Skipped);
        else
            CleanupVisualsAndState(markSeen: false);
    }

    private void Target_LayoutUpdated(object? sender, object e) =>
        QueueCoalescedLayoutUpdate();

    private void Theme_Changed(object? sender, EventArgs e)
    {
        if (_disposed || _ending || !IsActive) return;
        if (_hostPanel.DispatcherQueue is { HasThreadAccess: false } queue)
        {
            queue.TryEnqueue(() => Theme_Changed(sender, e));
            return;
        }
        ApplyThemeStyling(ThemeService.Active);
        UpdateLayoutAndGeometry(force: true, isStepTransition: false, isFirstEnter: false, previousCutout: default);
    }

    private void HostPanel_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (!IsActive || !_options.DismissOnOutsideClick)
            return;

        // Observe click without setting e.Handled = true so real app clicks pass straight through!
        var pt = e.GetCurrentPoint(_hostPanel).Position;

        // Keep tour open if user clicked inside the callout card (including peeking mascot / arrow margin)
        if (_lastCardRect.IsValid)
        {
            var cardHit = new TourRect(
                _lastCardRect.X - 10,
                _lastCardRect.Y - 26,
                _lastCardRect.Width + 20,
                _lastCardRect.Height + 36);
            if (cardHit.Contains(pt.X, pt.Y))
                return;
        }

        // Keep tour open if user clicked inside the highlighted target cutout (real interactive click!)
        if (_lastCutout.IsValid && _lastCutout.Rect.Contains(pt.X, pt.Y))
            return;

        // Clicked anywhere else -> quietly end tour while preserving the user's normal action
        Skip();
    }

    private void HostPanel_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (!IsActive) return;
        if (e.Key == VirtualKey.Escape)
        {
            e.Handled = true;
            Skip();
        }
    }

    private void CalloutRoot_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (!IsActive) return;
        switch (e.Key)
        {
            case VirtualKey.Escape:
                e.Handled = true;
                Skip();
                break;
            case VirtualKey.Right:
                e.Handled = true;
                Next();
                break;
            case VirtualKey.Left:
                if (_stateMachine?.CanGoBack == true)
                {
                    e.Handled = true;
                    Previous();
                }
                break;
        }
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Skip();
    private void BackButton_Click(object sender, RoutedEventArgs e) => Previous();
    private void NextButton_Click(object sender, RoutedEventArgs e) => Next();
}

/// <summary>
/// Reusable secondary-window tour entry strip: 32x32 Help (?) button + optional 1-time
/// non-blocking 6-second auto-fading "看看用法 ×" / "Tour ×" pill (800ms delay, instant dismiss
/// on interaction, backed by InteractiveTourState.HasSeenTour / MarkTourSeen).
/// </summary>
internal sealed class TourEntryChrome : IDisposable
{
    private readonly string _tourId;
    private readonly string _profileDirectory;
    private readonly Action _startTourAction;
    private readonly FrameworkElement? _interactionScope;
    private readonly PointerEventHandler _scopePointerHandler;

    private readonly StackPanel _root;
    private readonly Button _helpButton;
    private readonly FontIcon _helpIcon;
    private readonly Ellipse _unseenDot;
    private readonly Border _hintPill;
    private readonly Button _hintTextButton;
    private readonly Button _hintDismissButton;
    private readonly TextBlock _hintLabel;
    private readonly SolidColorBrush _fgBrush = new();
    private readonly SolidColorBrush _hintPillBgBrush = new();
    private readonly SolidColorBrush _hintDismissFgBrush = new();

    private DispatcherTimer? _delayTimer;
    private DispatcherTimer? _autoHideTimer;
    private bool _compact;
    private bool _hintVisible;
    private bool _tabStopRestored;
    private bool _disposed;

    internal TourEntryChrome(
        string tourId,
        string profileDirectory,
        Action startTourAction,
        FrameworkElement? interactionDismissScope,
        bool compact)
    {
        _tourId = tourId;
        _profileDirectory = profileDirectory;
        _startTourAction = startTourAction;
        _interactionScope = interactionDismissScope;
        _compact = compact;
        _scopePointerHandler = InteractionScope_PointerPressed;

        _hintLabel = new TextBlock
        {
            Text = UiText.Get("看看用法"),
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };

        _hintTextButton = new Button
        {
            Content = _hintLabel,
            Height = 26,
            Padding = new Thickness(9, 0, 4, 0),
            Background = new SolidColorBrush(Color.FromArgb(0, 0, 0, 0)),
            BorderThickness = new Thickness(0),
            CornerRadius = new CornerRadius(13, 0, 0, 13),
            VerticalAlignment = VerticalAlignment.Center
        };
        _hintTextButton.Click += HintTextButton_Click;
        AutomationProperties.SetName(_hintTextButton, UiText.Get("看看用法"));

        _hintDismissButton = new Button
        {
            Width = 22,
            Height = 26,
            Padding = new Thickness(0),
            Background = new SolidColorBrush(Color.FromArgb(0, 0, 0, 0)),
            BorderThickness = new Thickness(0),
            CornerRadius = new CornerRadius(0, 13, 13, 0),
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Content = new FontIcon { Glyph = "\uE711", FontSize = 9 }
        };
        _hintDismissButton.Click += HintDismissButton_Click;
        AutomationProperties.SetName(_hintDismissButton, UiText.Get("关闭"));

        var pillStack = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };
        pillStack.Children.Add(_hintTextButton);
        pillStack.Children.Add(_hintDismissButton);

        _hintPill = new Border
        {
            Height = 26,
            CornerRadius = new CornerRadius(6),
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed,
            Child = pillStack
        };

        _helpIcon = new FontIcon
        {
            Glyph = "\uE897",
            FontSize = 15,
            Opacity = 0.78,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center
        };

        _unseenDot = new Ellipse
        {
            Width = 5,
            Height = 5,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 5, 5, 0),
            IsHitTestVisible = false,
            Visibility = Visibility.Collapsed
        };

        var helpVisual = new Grid { Width = 32, Height = 32 };
        helpVisual.Children.Add(_helpIcon);
        helpVisual.Children.Add(_unseenDot);

        _helpButton = new Button
        {
            Width = 32,
            Height = 32,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(8),
            Background = new SolidColorBrush(Color.FromArgb(0, 0, 0, 0)),
            BorderThickness = new Thickness(0),
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            // Prevent initial window activation from auto-focusing the titlebar '?' button;
            // restored on Loaded (low priority) so keyboard Tab navigation stays intact.
            IsTabStop = false,
            Content = helpVisual
        };
        _helpButton.Click += HelpButton_Click;
        _helpButton.PointerEntered += HelpButton_PointerEntered;
        _helpButton.PointerExited += HelpButton_PointerExited;
        _helpButton.GettingFocus += HelpButton_GettingFocus;
        ToolTipService.SetToolTip(_helpButton, UiText.Get("功能导览"));
        AutomationProperties.SetName(_helpButton, UiText.Get("功能导览"));

        _root = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center
        };
        _root.Loaded += Root_Loaded;
        _root.Children.Add(_hintPill);
        _root.Children.Add(_helpButton);

        var theme = ThemeService.Active;
        UpdateTheme(ThemeService.Brush("TextPrimaryBrush").Color, ThemeService.Brush("PrimaryBrush"));
        _root.RequestedTheme = theme.Mode;
    }

    public FrameworkElement Root => _root;
    public Button HelpButton => _helpButton;
    public Border HintPill => _hintPill;
    public Ellipse UnseenDot => _unseenDot;

    /// <summary>
    /// Schedules the one-time non-blocking 800ms-delayed hint pill (or 5 DIP dot in compact mode)
    /// that auto-fades after 6 seconds and dismisses immediately on any user interaction.
    /// </summary>
    public void ScheduleFirstVisitHintIfUnseen()
    {
        if (_disposed) return;
        if (InteractiveTourState.HasSeenTour(_profileDirectory, _tourId))
            return;

        StopTimers();
        DetachInteractionScope();
        _delayTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(800) };
        _delayTimer.Tick += DelayTimer_Tick;
        _delayTimer.Start();

        if (_interactionScope is not null)
            _interactionScope.AddHandler(UIElement.PointerPressedEvent, _scopePointerHandler, handledEventsToo: true);
    }

    public void DismissHint(bool markSeen = false)
    {
        StopTimers();
        DetachInteractionScope();
        _hintVisible = false;
        _hintPill.Visibility = Visibility.Collapsed;
        _unseenDot.Visibility = Visibility.Collapsed;

        if (markSeen)
            MarkSeenAsync();
    }

    public void UpdateCompactMode(bool compact)
    {
        _compact = compact;
        if (!_hintVisible) return;
        _hintPill.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        _unseenDot.Visibility = compact ? Visibility.Visible : Visibility.Collapsed;
    }

    public void UpdateTheme(Color foregroundColor, Brush accentBrush)
    {
        var activeTheme = ThemeService.Active;
        _root.RequestedTheme = activeTheme.Mode;
        Color accentColor = accentBrush is SolidColorBrush scb ? scb.Color : ThemeService.Brush("PrimaryBrush").Color;
        _fgBrush.Color = foregroundColor;
        _helpButton.Foreground = _fgBrush;
        _helpIcon.Foreground = _fgBrush;
        _unseenDot.Fill = accentBrush;

        bool highContrast = activeTheme.IsHighContrast;
        bool darkLiveGlass = !highContrast
            && activeTheme.Mode != ElementTheme.Light
            && activeTheme.Current.Finish != WindowFinish.Solid
            && activeTheme.Current.Surface < 25;
        byte hintFillAlpha = highContrast || darkLiveGlass ? (byte)0 : (byte)0x1A;
        _hintPillBgBrush.Color = Color.FromArgb(hintFillAlpha, accentColor.R, accentColor.G, accentColor.B);
        _hintPill.Background = _hintPillBgBrush;
        _hintPill.BorderBrush = highContrast || darkLiveGlass ? accentBrush : null;
        _hintPill.BorderThickness = new Thickness(highContrast || darkLiveGlass ? 1 : 0);
        _hintLabel.Foreground = accentBrush;
        _hintDismissFgBrush.Color = Color.FromArgb(0xB8, foregroundColor.R, foregroundColor.G, foregroundColor.B);
        _hintDismissButton.Foreground = _hintDismissFgBrush;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        StopTimers();
        DetachInteractionScope();
        _root.Loaded -= Root_Loaded;
        _helpButton.Click -= HelpButton_Click;
        _helpButton.PointerEntered -= HelpButton_PointerEntered;
        _helpButton.PointerExited -= HelpButton_PointerExited;
        _helpButton.GettingFocus -= HelpButton_GettingFocus;
        _hintTextButton.Click -= HintTextButton_Click;
        _hintDismissButton.Click -= HintDismissButton_Click;
    }

    private void Root_Loaded(object sender, RoutedEventArgs e)
    {
        if (_disposed || _tabStopRestored) return;
        _root.DispatcherQueue?.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            if (_disposed || _tabStopRestored) return;
            _tabStopRestored = true;
            _helpButton.IsTabStop = true;
        });
    }

    private void HelpButton_GettingFocus(UIElement sender, GettingFocusEventArgs args)
    {
        if (_disposed) return;
        if (args.OldFocusedElement is null
            && args.Direction == FocusNavigationDirection.None
            && args.InputDevice is FocusInputDeviceKind.None or FocusInputDeviceKind.Keyboard)
        {
            if (TryFindPrimaryWorkspaceControl() is { } primary && args.TrySetNewFocusedElement(primary))
                return;
            args.TryCancel();
        }
    }

    private Control? TryFindPrimaryWorkspaceControl() =>
        _interactionScope is null ? null : FindFirstWorkspaceTabStop(_interactionScope, _root);

    private static Control? FindFirstWorkspaceTabStop(DependencyObject node, DependencyObject skipSubtree)
    {
        if (ReferenceEquals(node, skipSubtree)) return null;
        if (node is UIElement ui && ui.Visibility != Visibility.Visible) return null;
        if (node is Control ctrl && ctrl.IsTabStop && ctrl.IsEnabled && ctrl.ActualWidth > 0 && ctrl.ActualHeight > 0)
            return ctrl;

        int count = VisualTreeHelper.GetChildrenCount(node);
        for (int i = 0; i < count; i++)
        {
            var found = FindFirstWorkspaceTabStop(VisualTreeHelper.GetChild(node, i), skipSubtree);
            if (found is not null) return found;
        }
        return null;
    }

    private void DelayTimer_Tick(object? sender, object e)
    {
        StopTimers();
        if (_disposed || InteractiveTourState.HasSeenTour(_profileDirectory, _tourId))
            return;

        _hintVisible = true;
        if (_compact)
        {
            _hintPill.Visibility = Visibility.Collapsed;
            _unseenDot.Visibility = Visibility.Visible;
        }
        else
        {
            _unseenDot.Visibility = Visibility.Collapsed;
            _hintPill.Visibility = Visibility.Visible;
            if (!ThemeService.Active.IsHighContrast && !ThemeService.Active.Current.LowMemory && ThemeService.Active.Animations)
            {
                var visual = ElementCompositionPreview.GetElementVisual(_hintPill);
                var anim = visual.Compositor.CreateScalarKeyFrameAnimation();
                anim.Duration = TimeSpan.FromMilliseconds(180);
                anim.InsertKeyFrame(0f, 0f);
                anim.InsertKeyFrame(1f, 1f);
                visual.StartAnimation("Opacity", anim);
            }
        }

        _autoHideTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(6) };
        _autoHideTimer.Tick += AutoHideTimer_Tick;
        _autoHideTimer.Start();
    }

    private void AutoHideTimer_Tick(object? sender, object e) =>
        DismissHint(markSeen: true);

    private void InteractionScope_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (_disposed) return;

        // If user clicked directly inside our pill or help button, let those button handlers manage it
        var pt = e.GetCurrentPoint(_root).Position;
        if (pt.X >= 0 && pt.Y >= 0 && pt.X <= _root.ActualWidth && pt.Y <= _root.ActualHeight)
            return;

        if (_hintVisible)
            DismissHint(markSeen: true);
        else if (_delayTimer is not null)
            DismissHint(markSeen: false);
    }

    private void HelpButton_Click(object sender, RoutedEventArgs e)
    {
        DismissHint(markSeen: true);
        _startTourAction();
    }

    private void HintTextButton_Click(object sender, RoutedEventArgs e)
    {
        DismissHint(markSeen: true);
        _startTourAction();
    }

    private void HintDismissButton_Click(object sender, RoutedEventArgs e) =>
        DismissHint(markSeen: true);

    private void HelpButton_PointerEntered(object sender, PointerRoutedEventArgs e) =>
        _helpIcon.Opacity = 1.0;

    private void HelpButton_PointerExited(object sender, PointerRoutedEventArgs e) =>
        _helpIcon.Opacity = ThemeService.Active.IsHighContrast ? 1.0 : 0.78;

    private void MarkSeenAsync()
    {
        string profile = _profileDirectory;
        string id = _tourId;
        _ = Task.Run(() => InteractiveTourState.MarkTourSeen(profile, id));
    }

    private void StopTimers()
    {
        if (_delayTimer is not null)
        {
            _delayTimer.Stop();
            _delayTimer.Tick -= DelayTimer_Tick;
            _delayTimer = null;
        }
        if (_autoHideTimer is not null)
        {
            _autoHideTimer.Stop();
            _autoHideTimer.Tick -= AutoHideTimer_Tick;
            _autoHideTimer = null;
        }
    }

    private void DetachInteractionScope()
    {
        if (_interactionScope is not null)
            _interactionScope.RemoveHandler(UIElement.PointerPressedEvent, _scopePointerHandler);
    }
}

internal static class TourChromeHelper
{
    public static TourEntryChrome CreateEntry(
        string tourId,
        string profileDirectory,
        Action startTourAction,
        FrameworkElement? interactionDismissScope = null,
        bool compact = false) =>
        new(tourId, profileDirectory, startTourAction, interactionDismissScope, compact);

    /// <summary>
    /// Computes physical-pixel passthrough rectangles for interactive controls placed inside
    /// a custom WinUI 3 title bar so SetTitleBar drag regions never swallow clicks.
    /// </summary>
    public static RectInt32[] ComputePassthroughRects(
        FrameworkElement rootElement,
        double rasterizationScale,
        params FrameworkElement?[] interactiveElements)
    {
        if (rootElement is null || !rootElement.IsLoaded || rasterizationScale <= 0)
            return [];

        var rects = new List<RectInt32>(interactiveElements.Length);
        for (int i = 0; i < interactiveElements.Length; i++)
        {
            var el = interactiveElements[i];
            if (el is null || !el.IsLoaded || el.Visibility != Visibility.Visible
                || el.ActualWidth < 1 || el.ActualHeight < 1)
                continue;

            try
            {
                var pt = el.TransformToVisual(rootElement).TransformPoint(new Point(0, 0));
                int x = (int)Math.Floor(pt.X * rasterizationScale);
                int y = (int)Math.Floor(pt.Y * rasterizationScale);
                int w = (int)Math.Ceiling(el.ActualWidth * rasterizationScale);
                int h = (int)Math.Ceiling(el.ActualHeight * rasterizationScale);
                if (w > 0 && h > 0)
                    rects.Add(new RectInt32(x, y, w, h));
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // Ignore elements mid-detach
            }
        }
        return rects.ToArray();
    }
}
