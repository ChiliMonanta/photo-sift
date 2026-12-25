using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using PhotoSift.Desktop.Services;
using PhotoSift.Desktop.Views;

namespace PhotoSift.Tests;

/// <summary>
/// Organize's notices at the top (Drive reading, the Outbox, the tip) are in a card that takes no room when none of
/// them is shown, e.g. when Google Drive is not connected and the tip is closed.
/// </summary>
[Collection(HeadlessWindowCollection.Name)]
public sealed class AutoHideCardTests
{
    [Fact]
    public async Task The_card_is_shown_only_while_one_of_its_notices_is()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(ScreenshotApp));
        await session.Dispatch(() =>
        {
            var appTips = Tips.Current;
            Tips.Current = new Tips();
            var key = $"test.{Guid.NewGuid():N}";
            var status = new TextBlock { Text = "Reading Google Drive…", IsVisible = false };
            var tip = new Tip { Key = key, Text = "Drag photos onto a folder." };
            var card = new AutoHideCard { Child = new StackPanel { Children = { status, tip } } };
            var window = new Window { Content = card };
            window.Show();
            try
            {
                Dispatcher.UIThread.RunJobs();
                Assert.True(card.IsVisible); // the tip

                Tips.Current.Hide(key);
                Assert.False(card.IsVisible); // nothing to show: no empty row

                status.IsVisible = true;
                Assert.True(card.IsVisible);

                status.IsVisible = false;
                Assert.False(card.IsVisible);

                Tips.Current.Show(key);
                Assert.True(card.IsVisible);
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
