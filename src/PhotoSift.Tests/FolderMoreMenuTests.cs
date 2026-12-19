using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Interactivity;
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
/// The ⋯ on the Inbox, a photo folder and the Drive folder in Organize's tree, in the real window (rendered without a
/// screen): it opens a menu for that row. It used to open the tree's own menu on the button, which Avalonia refuses
/// with an exception, and that closed PhotoSift.
/// </summary>
[Collection(HeadlessWindowCollection.Name)]
public sealed class FolderMoreMenuTests
{
    [Fact]
    public async Task The_more_button_on_each_row_opens_its_own_menu_for_that_row()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(ScreenshotApp));
        await session.Dispatch(OpenEachMenuAsync, CancellationToken.None);
    }

    private static async Task<bool> OpenEachMenuAsync()
    {
        using var temp = new TempFolder();
        temp.WriteImage("Inbox/IMG_1.jpg", seed: 1);
        Directory.CreateDirectory(temp.PathOf("Photos/2024"));
        using var settings = new SettingsDatabase(temp.PathOf("settings.db"));
        var picker = new Picker { Next = [temp.PathOf("Photos")] };
        var sort = new SortViewModel(new PhotoSorter(trash: new FakeTrashService()), picker, new ThumbnailLoader(), settings,
            inboxFolder: () => temp.PathOf("Inbox"));
        await sort.InitializeAsync();
        await sort.PhotosTask;
        await sort.AddPhotoFolderCommand.ExecuteAsync(null);
        await sort.PhotosTask;
        var hasher = new Md5FileHasher();
        var vm = new MainWindowViewModel(new DuplicateScanner(hasher), new SafeDeleter(hasher, new FakeTrashService()), picker,
            new ThumbnailLoader(), sort: sort, settings: settings) { SelectedTabIndex = 2 };
        var window = new MainWindow { Width = 1280, Height = 940, DataContext = vm };
        window.Show();
        try
        {
            Pump();
            var buttons = window.GetVisualDescendants().OfType<Button>().Where(b => b.Classes.Contains("folderMore") && b.IsEffectivelyVisible).ToList();
            Assert.Equal(["Inbox", "Photos"], buttons.Select(b => ((SortFolderViewModel)b.DataContext!).Name));
            var selected = sort.SelectedFolder;

            foreach (var button in buttons)
            {
                var row = (SortFolderViewModel)button.DataContext!;
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, button)); // threw ArgumentException before the fix
                Pump();

                var menu = Assert.IsType<ContextMenu>(button.ContextMenu);
                Assert.True(menu.IsOpen);
                var items = menu.Items.OfType<MenuItem>().ToList();
                // A photo folder also has Keep photos in this folder (unchecked by default); the Inbox always moves.
                Assert.Equal(row.IsInbox ? ["Change folder…", "Remove from Organize"] : ["Change folder…", "Remove from Organize", "Keep photos in this folder"],
                    items.Select(i => i.Header));
                Assert.All(items.Skip(2), i => Assert.False(i.IsChecked));
                Assert.All(items, i => Assert.Same(row, i.CommandParameter));
                Assert.Same(selected, sort.SelectedFolder); // it acts on the row; the photos shown stay

                menu.Close();
                Pump();
                Assert.Null(button.ContextMenu);
            }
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
        public IReadOnlyList<string> Next { get; set; } = [];

        public Task<FolderPickResult> PickFoldersAsync(string title, bool allowMultiple) => Task.FromResult(new FolderPickResult(Next, 0));
    }
}
