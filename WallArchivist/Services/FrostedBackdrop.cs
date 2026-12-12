using Microsoft.UI.Composition;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace WallArchivist.Services;

// Let DWM blur the live background. This never starts a screen-capture session.
internal sealed class FrostedBackdrop : SystemBackdrop
{
    private DesktopAcrylicController? _controller;
    private AppearanceSettings _prefs = new();
    private Color _base;
    private bool _light;

    protected override void OnTargetConnected(ICompositionSupportsSystemBackdrop target, XamlRoot xamlRoot)
    {
        base.OnTargetConnected(target, xamlRoot);
        var config = GetDefaultSystemBackdropConfiguration(target, xamlRoot);
        _controller = new DesktopAcrylicController();
        _controller.SetSystemBackdropConfiguration(config);
        _controller.AddSystemBackdropTarget(target);
        Paint();
    }

    protected override void OnTargetDisconnected(ICompositionSupportsSystemBackdrop target)
    {
        if (_controller is { } previous)
        {
            _controller = null;
            previous.RemoveSystemBackdropTarget(target);
            previous.Dispose();
        }
        base.OnTargetDisconnected(target);
    }

    internal void Configure(AppearanceSettings prefs, Color background, bool light)
    {
        _prefs = prefs;
        _base = background;
        _light = light;
        Paint();
    }

    private void Paint()
    {
        if (_controller is not { } surface) return;
        float frost = _prefs.Frost / 100f;
        float tint = _prefs.Tint / 100f;
        bool clear = _prefs.Finish == WindowFinish.Blur;
        bool glass = _prefs.Finish == WindowFinish.Glass;
        surface.FallbackColor = _base;
        surface.TintColor = clear ? (_light ? Microsoft.UI.Colors.White : Microsoft.UI.Colors.Black) : _base;
        // Windows chooses the actual kernel. Adjust the wash and luminosity of the frosting.
        surface.TintOpacity = clear ? tint * .18f : glass ? tint * .46f : .19f + tint * .67f;
        surface.LuminosityOpacity = clear ? .04f + frost * .48f : glass ? .08f + frost * .72f : .31f + frost * .65f;
    }
}
