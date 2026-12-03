using System.Globalization;
using Avalonia;

namespace PhotoSift.Desktop.Services;

/// <summary>
/// The window's size and position when it is not maximized, and whether it was maximized, remembered
/// between runs. The position is in screen pixels; the size in device-independent units, as Avalonia uses.
/// </summary>
public sealed record WindowPlacement(int X, int Y, double Width, double Height, bool Maximized)
{
    /// <summary>How much of the window's top edge must be on a screen for the saved position to be used.</summary>
    private const int MinVisibleWidth = 100;
    private const int MinVisibleHeight = 30;

    public override string ToString() => string.Join(";",
        X.ToString(CultureInfo.InvariantCulture),
        Y.ToString(CultureInfo.InvariantCulture),
        Width.ToString("0.##", CultureInfo.InvariantCulture),
        Height.ToString("0.##", CultureInfo.InvariantCulture),
        Maximized ? "max" : "normal");

    /// <summary>Reads a saved placement; null when there is none or it is damaged.</summary>
    public static WindowPlacement? Parse(string? text)
    {
        var parts = text?.Split(';');
        if (parts is not { Length: 5 } ||
            !int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var x) ||
            !int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var y) ||
            !double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var width) ||
            !double.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out var height) ||
            parts[4] is not ("max" or "normal") ||
            !(width > 0) || !(height > 0) || double.IsInfinity(width) || double.IsInfinity(height))
        {
            return null;
        }

        return new WindowPlacement(x, y, width, height, parts[4] == "max");
    }

    /// <summary>
    /// The screen area the saved position is on: the working area that holds enough of the window's top edge
    /// (where the title bar is) to grab it. Null when no screen does, e.g. after a second monitor was removed;
    /// the window then opens where the system puts it.
    /// </summary>
    public PixelRect? FindScreen(IEnumerable<(PixelRect WorkingArea, double Scaling)> screens)
    {
        foreach (var (area, scaling) in screens)
        {
            var top = new PixelRect(X, Y, Math.Max(1, (int)(Width * scaling)), MinVisibleHeight);
            var visible = area.Intersect(top);
            if (visible.Width >= Math.Min(MinVisibleWidth, top.Width) && visible.Height >= MinVisibleHeight)
            {
                return area;
            }
        }

        return null;
    }

    /// <summary>The size made to fit within a screen's working area (e.g. after the resolution was lowered).</summary>
    public (double Width, double Height) FitTo(PixelRect workingArea, double scaling) =>
        (Math.Min(Width, workingArea.Width / scaling), Math.Min(Height, workingArea.Height / scaling));
}
