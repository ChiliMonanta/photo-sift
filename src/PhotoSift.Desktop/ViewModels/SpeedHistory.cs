using System.Collections.ObjectModel;

namespace PhotoSift.Desktop.ViewModels;

/// <summary>
/// The upload speed over a whole upload, for the graph: one sample per second goes in, and at most
/// <c>maxPoints</c> points come out. When it is full, neighbouring points are averaged in pairs and each
/// point then covers twice as many seconds, so a long upload still fits and its whole history shows.
/// </summary>
public sealed class SpeedHistory(int maxPoints = 240)
{
    private double _sum;
    private int _count;

    /// <summary>Bytes per second, oldest first.</summary>
    public ObservableCollection<double> Points { get; } = [];

    /// <summary>The seconds each point covers (1, 2, 4, …).</summary>
    public int SecondsPerPoint { get; private set; } = 1;

    public void Clear()
    {
        Points.Clear();
        SecondsPerPoint = 1;
        _sum = 0;
        _count = 0;
    }

    /// <summary>Adds the speed of the last second.</summary>
    public void Add(double bytesPerSecond)
    {
        _sum += Math.Max(0, bytesPerSecond);
        if (++_count < SecondsPerPoint)
        {
            return;
        }

        Points.Add(_sum / _count);
        _sum = 0;
        _count = 0;
        if (Points.Count < maxPoints)
        {
            return;
        }

        var merged = new List<double>();
        for (var i = 0; i + 1 < Points.Count; i += 2)
        {
            merged.Add((Points[i] + Points[i + 1]) / 2);
        }

        Points.Clear();
        foreach (var point in merged)
        {
            Points.Add(point);
        }

        SecondsPerPoint *= 2;
    }
}
