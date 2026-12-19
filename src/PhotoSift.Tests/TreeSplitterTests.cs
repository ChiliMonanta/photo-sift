using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PhotoSift.Core;
using PhotoSift.Core.Deletion;
using PhotoSift.Core.Hashing;
using PhotoSift.Core.Scanning;
using PhotoSift.Core.Sorting;
using PhotoSift.Desktop.Services;
using PhotoSift.Desktop.ViewModels;
using PhotoSift.Desktop.Views;

namespace PhotoSift.Tests;

/// <summary>
/// The divider between Organize's folder tree and its photos: the tree's width is remembered, kept within limits,
/// and a double-click on the divider gives the usual width again.
/// </summary>
[Collection(HeadlessWindowCollection.Name)]
public sealed class TreeSplitterTests
{
    [Theory]
    [InlineData(null, 300)]
    [InlineData("420", 420)]
    [InlineData("50", 220)] // too narrow
    [InlineData("5000", 700)] // too wide
    [InlineData("wide", 300)] // damaged
    [InlineData("NaN", 300)]
    public void The_tree_width_is_read_from_the_settings_within_limits(string? saved, double expected)
    {
        using var temp = new TempFolder();
        using var settings = new SettingsDatabase(temp.PathOf("settings.db"));
        if (saved is not null)
        {
            settings.SetSetting("sort.treeWidth", saved);
        }

        var sort = new SortViewModel(new PhotoSorter(trash: new FakeTrashService()), new Picker(), new ThumbnailLoader(), settings);

        Assert.Equal(expected, sort.TreeWidth);
    }

    [Fact]
    public void A_new_tree_width_is_remembered_rounded_and_within_limits()
    {
        using var temp = new TempFolder();
        using var settings = new SettingsDatabase(temp.PathOf("settings.db"));
        var sort = new SortViewModel(new PhotoSorter(trash: new FakeTrashService()), new Picker(), new ThumbnailLoader(), settings);

        sort.TreeWidth = 377.6;
        Assert.Equal("378", settings.GetSetting("sort.treeWidth"));
        sort.TreeWidth = 9999;
        Assert.Equal(700, sort.TreeWidth);

        var again = new SortViewModel(new PhotoSorter(trash: new FakeTrashService()), new Picker(), new ThumbnailLoader(), settings);
        Assert.Equal(700, again.TreeWidth); // as at the next start
    }

    [Fact]
    public async Task The_window_shows_the_remembered_width_and_a_double_click_on_the_divider_resets_it()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(ScreenshotApp));
        await session.Dispatch(ShowAndResetAsync, CancellationToken.None);
    }

    private static async Task<bool> ShowAndResetAsync()
    {
        using var temp = new TempFolder();
        Directory.CreateDirectory(temp.PathOf("Inbox"));
        using var settings = new SettingsDatabase(temp.PathOf("settings.db"));
        settings.SetSetting("sort.treeWidth", "450");
        var picker = new Picker();
        var sort = new SortViewModel(new PhotoSorter(trash: new FakeTrashService()), picker, new ThumbnailLoader(), settings,
            inboxFolder: () => temp.PathOf("Inbox"));
        await sort.InitializeAsync();
        var hasher = new Md5FileHasher();
        var vm = new MainWindowViewModel(new DuplicateScanner(hasher), new SafeDeleter(hasher, new FakeTrashService()), picker,
            new ThumbnailLoader(), sort: sort, settings: settings) { SelectedTabIndex = 2 };
        var window = new MainWindow { Width = 1280, Height = 940, DataContext = vm };
        window.Show();
        try
        {
            Pump();
            var splitter = window.GetVisualDescendants().OfType<GridSplitter>().Single(s => s.Name == "SortTreeSplitter");
            var columns = (Grid)splitter.Parent!;
            Assert.Equal(450, columns.ColumnDefinitions[0].ActualWidth);

            splitter.RaiseEvent(new TappedEventArgs(InputElement.DoubleTappedEvent, null!));
            Pump();

            Assert.Equal(300, columns.ColumnDefinitions[0].ActualWidth);
            Assert.Equal("300", settings.GetSetting("sort.treeWidth"));
        }
        finally
        {
            window.Close();
        }

        return true;
    }

    private static void Pump()
    {
        for (var i = 0; i < 5; i++)
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        }
    }

    private sealed class Picker : IFolderPicker
    {
        public Task<FolderPickResult> PickFoldersAsync(string title, bool allowMultiple) => Task.FromResult(new FolderPickResult([], 0));
    }
}
