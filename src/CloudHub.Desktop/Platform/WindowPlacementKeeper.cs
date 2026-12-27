using CloudHub.Core.Services;
using Microsoft.UI.Windowing;
using Windows.Graphics;

namespace CloudHub.Desktop.Platform;

/// <summary>Puts the window back where it was, unless that place is no longer on any screen.</summary>
internal sealed class WindowPlacementKeeper
{
    private readonly AppWindow _window;
    private readonly ISettingsService _settings;
    private RectInt32 _normal;

    public WindowPlacementKeeper(AppWindow window, ISettingsService settings, double scale)
    {
        (_window, _settings) = (window, settings);
        var area = DisplayArea.GetFromWindowId(window.Id, DisplayAreaFallback.Primary).WorkArea;
        if (settings.Current.Window is { } saved && IsOnScreen(saved))
        {
            window.MoveAndResize(new RectInt32(saved.X, saved.Y, saved.Width, saved.Height));
            if (saved.Maximized && window.Presenter is OverlappedPresenter p) p.Maximize();
            _normal = new RectInt32(saved.X, saved.Y, saved.Width, saved.Height);
        }
        else
        {
            var (width, height) = (Math.Min((int)(1280 * scale), area.Width * 9 / 10), Math.Min((int)(820 * scale), area.Height * 9 / 10));
            _normal = new RectInt32(area.X + (area.Width - width) / 2, area.Y + (area.Height - height) / 2, width, height);
            window.MoveAndResize(_normal);
        }
        window.Changed += (_, e) =>
        {
            if ((e.DidPositionChange || e.DidSizeChange) && window.IsVisible && window.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Restored })
                _normal = new RectInt32(window.Position.X, window.Position.Y, window.Size.Width, window.Size.Height);
        };
    }

    private static bool IsOnScreen(WindowPlacement p)
    {
        if (p.Width < 200 || p.Height < 200) return false;
        // Enough of the title bar to get hold of it.
        var areas = DisplayArea.FindAll();
        for (var i = 0; i < areas.Count; i++)
        {
            var a = areas[i].WorkArea;
            if (p.X + p.Width > a.X + 100 && p.X < a.X + a.Width - 100 && p.Y >= a.Y - 10 && p.Y < a.Y + a.Height - 50) return true;
        }
        return false;
    }

    public void Save() => _settings.Update(s => s with
    {
        Window = new WindowPlacement(_normal.X, _normal.Y, _normal.Width, _normal.Height, _window.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Maximized }),
    });
}
