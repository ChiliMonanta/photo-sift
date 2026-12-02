using PhotoSift.Desktop.ViewModels;

namespace PhotoSift.Tests;

/// <summary>The upload speed graph's data: one sample per second, the whole upload in a fixed number of points.</summary>
public sealed class SpeedHistoryTests
{
    [Fact]
    public void Each_second_adds_a_point_until_it_is_full()
    {
        var history = new SpeedHistory(maxPoints: 8);

        foreach (var speed in new double[] { 100, 200, 300 })
        {
            history.Add(speed);
        }

        Assert.Equal([100, 200, 300], history.Points);
        Assert.Equal(1, history.SecondsPerPoint);
    }

    [Fact]
    public void A_full_history_merges_pairs_so_a_long_upload_still_fits()
    {
        var history = new SpeedHistory(maxPoints: 4);

        for (var second = 1; second <= 4; second++)
        {
            history.Add(second * 100);
        }

        Assert.Equal([150, 350], history.Points); // (100+200)/2, (300+400)/2
        Assert.Equal(2, history.SecondsPerPoint);
        Assert.Equal(250, history.Average); // over all four seconds, also after merging

        history.Add(500);
        Assert.Equal([150, 350], history.Points); // half a point so far
        history.Add(700);
        Assert.Equal([150, 350, 600], history.Points);
    }

    [Fact]
    public void A_stuck_upload_shows_as_zero_and_clear_starts_over()
    {
        var history = new SpeedHistory();
        history.Add(-5); // e.g. a restarted file: never below zero
        history.Add(0);

        Assert.Equal([0, 0], history.Points);

        Assert.Equal(0, history.Average);
        history.Clear();
        Assert.Empty(history.Points);
        Assert.Equal(1, history.SecondsPerPoint);
    }
}
