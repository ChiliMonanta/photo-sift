using System.Collections.Specialized;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace PhotoSift.Desktop.Views;

/// <summary>
/// A small line graph of the upload speed over time (bytes per second, one sample per step), with the
/// highest and the latest speed written on it. A flat line at the bottom shows an upload that is stuck.
/// </summary>
public sealed class SpeedGraph : Control
{
    public static readonly StyledProperty<IReadOnlyList<double>?> SamplesProperty =
        AvaloniaProperty.Register<SpeedGraph, IReadOnlyList<double>?>(nameof(Samples));

    /// <summary>The average speed, drawn as a dashed line and written on the graph; 0 hides it.</summary>
    public static readonly StyledProperty<double> AverageProperty =
        AvaloniaProperty.Register<SpeedGraph, double>(nameof(Average));

    private static readonly IPen AverageLine = new Pen(
        new SolidColorBrush(Color.FromArgb(0xB0, 0x80, 0x80, 0x80)), 1, new DashStyle([4, 3], 0));

    private static readonly IBrush Fill = new SolidColorBrush(Color.FromArgb(0x40, 0x00, 0x78, 0xD4));
    private static readonly IPen Line = new Pen(new SolidColorBrush(Color.FromRgb(0x00, 0x78, 0xD4)), 1.5);
    private static readonly IPen Frame = new Pen(new SolidColorBrush(Color.FromArgb(0x40, 0x80, 0x80, 0x80)), 1);

    static SpeedGraph() => AffectsRender<SpeedGraph>(SamplesProperty, AverageProperty);

    public double Average
    {
        get => GetValue(AverageProperty);
        set => SetValue(AverageProperty, value);
    }

    /// <summary>The speeds, oldest first. An <see cref="INotifyCollectionChanged"/> list redraws as it grows.</summary>
    public IReadOnlyList<double>? Samples
    {
        get => GetValue(SamplesProperty);
        set => SetValue(SamplesProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == SamplesProperty)
        {
            if (change.OldValue is INotifyCollectionChanged old)
            {
                old.CollectionChanged -= OnSamplesChanged;
            }

            if (change.NewValue is INotifyCollectionChanged now)
            {
                now.CollectionChanged += OnSamplesChanged;
            }
        }
    }

    private void OnSamplesChanged(object? sender, NotifyCollectionChangedEventArgs e) => InvalidateVisual();

    public override void Render(DrawingContext context)
    {
        var bounds = new Rect(Bounds.Size);
        context.DrawRectangle(null, Frame, bounds.Deflate(0.5), 3, 3);
        if (Samples is not { Count: > 1 } samples || bounds.Width < 4 || bounds.Height < 4)
        {
            return;
        }

        var peak = Math.Max(Math.Max(samples.Max(), Average), 1);
        var step = bounds.Width / (samples.Count - 1);
        Point At(int i) => new(i * step, bounds.Height - 1 - (samples[i] / peak * (bounds.Height - 16)));

        var line = new StreamGeometry();
        using (var g = line.Open())
        {
            g.BeginFigure(At(0), false);
            for (var i = 1; i < samples.Count; i++)
            {
                g.LineTo(At(i));
            }

            g.EndFigure(false);
        }

        var area = new StreamGeometry();
        using (var g = area.Open())
        {
            g.BeginFigure(new Point(0, bounds.Height), true);
            for (var i = 0; i < samples.Count; i++)
            {
                g.LineTo(At(i));
            }

            g.LineTo(new Point(bounds.Width, bounds.Height));
            g.EndFigure(true);
        }

        context.DrawGeometry(Fill, null, area);
        context.DrawGeometry(null, Line, line);
        if (Average > 0)
        {
            var y = bounds.Height - 1 - (Average / peak * (bounds.Height - 16));
            context.DrawLine(AverageLine, new Point(0, y), new Point(bounds.Width, y));
        }

        var foreground = TopLevel.GetTopLevel(this)?.ActualThemeVariant == Avalonia.Styling.ThemeVariant.Dark
            ? Brushes.White
            : Brushes.Black;
        Label(context, $"max {Speed(samples.Max())}" + (Average > 0 ? $"   avg {Speed(Average)}" : string.Empty),
            new Point(4, 1), foreground, alignRight: false, bounds);
        Label(context, $"now {Speed(samples[^1])}", new Point(bounds.Width - 4, 1), foreground, alignRight: true, bounds);
    }

    private static void Label(DrawingContext context, string text, Point at, IBrush brush, bool alignRight, Rect bounds)
    {
        var formatted = new FormattedText(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, Typeface.Default, 11, brush);
        var x = alignRight ? at.X - formatted.Width : at.X;
        if (x >= 0 && x + formatted.Width <= bounds.Width)
        {
            context.DrawText(formatted, new Point(x, at.Y));
        }
    }

    private static string Speed(double bytesPerSecond) => bytesPerSecond >= 1024 * 1024
        ? $"{bytesPerSecond / (1024 * 1024):0.0} MB/s"
        : $"{bytesPerSecond / 1024:0} KB/s";
}
