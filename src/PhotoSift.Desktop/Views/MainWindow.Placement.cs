using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using PhotoSift.Core;
using PhotoSift.Desktop.Services;

namespace PhotoSift.Desktop.Views;

/// <summary>Remembers the window's size, position and maximized state between runs.</summary>
public partial class MainWindow
{
    private const string PlacementSetting = "window.placement";

    // The size and position the last time the window was neither maximized nor minimized.
    private PixelPoint _normalPosition;
    private Size _normalSize;

    // A change of size or position counts only if the window is still in the normal state a moment later:
    // when the window is maximized, its size changes just before its state does.
    private DispatcherTimer? _placementSettled;

    /// <summary>
    /// Opens the window as it was when the app was closed. Call before the window is shown. A saved position
    /// that is no longer on any screen is not used (the window opens where the system puts it), and a saved
    /// size larger than the screen is made to fit.
    /// </summary>
    public void RememberPlacement(ISettingsStore? settings)
    {
        if (settings is null)
        {
            return;
        }

        if (WindowPlacement.Parse(settings.GetSetting(PlacementSetting)) is { } saved)
        {
            var screens = Screens.All.Select(s => (s.WorkingArea, s.Scaling)).ToList();
            var area = saved.FindScreen(screens);
            var scaling = screens.FirstOrDefault(s => s.WorkingArea == area).Scaling;
            var (width, height) = area is { } a && scaling > 0 ? saved.FitTo(a, scaling) : (saved.Width, saved.Height);
            Width = Math.Max(width, MinWidth);
            Height = Math.Max(height, MinHeight);
            if (area is not null)
            {
                WindowStartupLocation = WindowStartupLocation.Manual;
                Position = new PixelPoint(saved.X, saved.Y);
            }

            if (saved.Maximized)
            {
                // Only once the window is open: maximized before that, the system takes the maximized size
                // as the normal size too, and leaving the maximized state would not shrink the window.
                Opened += (_, _) => WindowState = WindowState.Maximized;
            }
        }

        _normalPosition = Position;
        _normalSize = new Size(Width, Height);
        _placementSettled = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        _placementSettled.Tick += (_, _) =>
        {
            _placementSettled.Stop();
            TrackNormalPlacement();
        };
        PositionChanged += (_, _) => _placementSettled.Start();
        PropertyChanged += (_, e) =>
        {
            if (e.Property == ClientSizeProperty)
            {
                _placementSettled.Stop(); // restart the wait
                _placementSettled.Start();
            }
            else if (e.Property == WindowStateProperty)
            {
                _placementSettled.Stop(); // the change came from maximizing or minimizing: not a normal size
            }
        };
        Closing += (_, _) =>
        {
            _placementSettled.Stop();
            TrackNormalPlacement();
            var placement = new WindowPlacement(_normalPosition.X, _normalPosition.Y, _normalSize.Width, _normalSize.Height,
                WindowState == WindowState.Maximized);
            try
            {
                settings.SetSetting(PlacementSetting, placement.ToString());
            }
            catch (Exception ex)
            {
                // Closing must not fail because the window's size could not be saved; it opens as on a first start.
                System.Diagnostics.Trace.TraceWarning($"The window's size and position could not be saved: {ex.Message}");
            }
        };
    }

    private void TrackNormalPlacement()
    {
        if (WindowState == WindowState.Normal && ClientSize is { Width: > 0, Height: > 0 } size)
        {
            _normalPosition = Position;
            _normalSize = size;
        }
    }
}
