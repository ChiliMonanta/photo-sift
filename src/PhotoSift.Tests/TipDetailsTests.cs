using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using PhotoSift.Desktop.Services;
using PhotoSift.Desktop.Views;

namespace PhotoSift.Tests;

/// <summary>
/// A tip with content under its text (Organize's tree tip has the legend of the marks in it): ✕ closes the content
/// with the tip, and ⓘ shows both again.
/// </summary>
[Collection(HeadlessWindowCollection.Name)]
public sealed class TipDetailsTests
{
    [Fact]
    public async Task The_content_under_a_tip_is_closed_and_shown_with_it()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(ScreenshotApp));
        await session.Dispatch(() =>
        {
            // Its own tips: a main window from another test, on another thread, would otherwise be told of the changes.
            var appTips = Tips.Current;
            Tips.Current = new Tips();
            var key = $"test.{Guid.NewGuid():N}";
            var legend = new TextBlock { Text = "→ Waiting to move" };
            var tip = new Tip { Key = key, Text = "Right-click a folder…", Details = legend };
            var window = new Window { Content = tip };
            window.Show();
            try
            {
                Dispatcher.UIThread.RunJobs();
                Assert.True(tip.IsVisible);
                Assert.True(legend.IsEffectivelyVisible);

                Tips.Current.Hide(key); // ✕
                Assert.False(tip.IsVisible);
                Assert.False(legend.IsEffectivelyVisible);

                Tips.Current.Show(key); // ⓘ
                Assert.True(tip.IsVisible);
                Assert.True(legend.IsEffectivelyVisible);
                return Task.FromResult(true);
            }
            finally
            {
                window.Close();
                Tips.Current = appTips;
            }
        }, CancellationToken.None);
    }
}
