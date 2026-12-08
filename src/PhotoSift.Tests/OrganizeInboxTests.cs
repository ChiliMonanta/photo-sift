using PhotoSift.Core;
using PhotoSift.Core.Sorting;
using PhotoSift.Desktop.Services;
using PhotoSift.Desktop.ViewModels;

namespace PhotoSift.Tests;

/// <summary>
/// The Inbox in Organize (stage 1): the import folder at the top of the tree, with all photos in it and its
/// subfolders except the library's; sorting moves photos out of it, and folders it leaves empty go to the trash.
/// </summary>
public sealed class OrganizeInboxTests : IDisposable
{
    private readonly TempFolder _temp = new();
    private readonly FakeTrashService _trash = new();
    private readonly Settings _settings = new();
    private string? _inbox;

    public OrganizeInboxTests()
    {
        // Pictures is the import folder; the library is Pictures/Photos, inside it (the default setup).
        _temp.WriteImage("Pictures/Pixel 8/DCIM/Camera/IMG_1.jpg", seed: 1);
        _temp.WriteImage("Pictures/Pixel 8/DCIM/Camera/IMG_2.jpg", seed: 2);
        _temp.WriteImage("Pictures/Pixel 8/DCIM/Screenshots/SHOT_1.png", seed: 3);
        _temp.WriteImage("Pictures/loose.jpg", seed: 4);
        _temp.WriteImage("Pictures/Photos/2024/Summer/old.jpg", seed: 5);
        Directory.CreateDirectory(_temp.PathOf("Pictures/Photos/2025/Trips"));
        File.SetLastWriteTimeUtc(_temp.PathOf("Pictures/Pixel 8/DCIM/Camera/IMG_1.jpg"), new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        File.SetLastWriteTimeUtc(_temp.PathOf("Pictures/Pixel 8/DCIM/Camera/IMG_2.jpg"), new DateTime(2025, 3, 1, 0, 0, 0, DateTimeKind.Utc));
        File.SetLastWriteTimeUtc(_temp.PathOf("Pictures/Pixel 8/DCIM/Screenshots/SHOT_1.png"), new DateTime(2025, 2, 1, 0, 0, 0, DateTimeKind.Utc));
        File.SetLastWriteTimeUtc(_temp.PathOf("Pictures/loose.jpg"), new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        _inbox = _temp.PathOf("Pictures");
    }

    public void Dispose() => _temp.Dispose();

    private async Task<SortViewModel> OpenAsync(string library = "Pictures/Photos")
    {
        _settings.Values["sort.library"] = _temp.PathOf(library);
        var vm = new SortViewModel(new PhotoSorter(trash: _trash), new NoPicker(), new ThumbnailLoader(), _settings,
            inboxFolder: () => _inbox);
        await vm.InitializeAsync();
        await vm.PhotosTask; // the photos load in the background, as on the UI thread
        return vm;
    }

    private static SortFolderViewModel Folder(SortViewModel vm, string name) => vm.AllFolders.Single(f => f.Name == name);

    private static async Task SelectInboxAsync(SortViewModel vm)
    {
        vm.SelectedFolder = vm.Inbox;
        for (var i = 0; i < 100 && vm.Photos.Count == 0; i++)
        {
            await Task.Delay(10); // the photos load in the background
        }
    }

    private static async Task SelectAsync(SortViewModel vm, SortFolderViewModel folder)
    {
        vm.SelectedFolder = folder;
        for (var i = 0; i < 100 && vm.Photos.Count < folder.PhotoCount; i++)
        {
            await Task.Delay(10);
        }
    }

    [UiFact]
    public async Task The_Inbox_is_at_the_top_with_all_its_photos_except_the_librarys()
    {
        var vm = await OpenAsync();

        Assert.NotNull(vm.Inbox);
        Assert.Same(vm.Inbox, vm.Folders[0]);
        Assert.Equal(["Inbox", "Outbox", "Photos"], vm.Folders.Select(f => f.Name));
        Assert.Equal(4, vm.Inbox!.PhotoCount); // three from the phone and the loose one; not the library's
        Assert.Equal("Inbox (4)", vm.Inbox.Label);
        Assert.DoesNotContain(vm.AllFolders, f => f.IsInbox); // not a "Move to" target
    }

    [UiFact]
    public async Task Selecting_the_Inbox_shows_all_its_photos_oldest_first()
    {
        var vm = await OpenAsync();

        await SelectInboxAsync(vm);

        Assert.Equal(["loose.jpg", "IMG_1.jpg", "SHOT_1.png", "IMG_2.jpg"], vm.Photos.Select(p => p.FileName));
    }

    [UiFact]
    public async Task The_Inbox_is_ordered_by_when_photos_were_taken_not_when_the_files_were_changed()
    {
        // Taken (from the names) 2023, 2025, 2024; changed (copied, edited) in the opposite order.
        _temp.WriteImage("Pictures/WhatsApp/IMG-20230105-WA0001.jpg", seed: 11);
        _temp.WriteImage("Pictures/Pixel 8/DCIM/Camera/PXL_20250610_101500000.jpg", seed: 12);
        _temp.WriteImage("Pictures/Pixel 8/DCIM/Camera/PXL_20240610_101500000.jpg", seed: 13);
        File.SetLastWriteTimeUtc(_temp.PathOf("Pictures/WhatsApp/IMG-20230105-WA0001.jpg"), new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        File.SetLastWriteTimeUtc(_temp.PathOf("Pictures/Pixel 8/DCIM/Camera/PXL_20250610_101500000.jpg"), new DateTime(2023, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        File.SetLastWriteTimeUtc(_temp.PathOf("Pictures/Pixel 8/DCIM/Camera/PXL_20240610_101500000.jpg"), new DateTime(2025, 6, 1, 0, 0, 0, DateTimeKind.Utc));
        var vm = await OpenAsync();

        await SelectInboxAsync(vm);

        // Photos with no date in their contents or name go by their modified date (IMG_2: 2025-03, IMG_1: 2025-01).
        Assert.Equal(
            ["IMG-20230105-WA0001.jpg", "loose.jpg", "PXL_20240610_101500000.jpg", "IMG_1.jpg", "SHOT_1.png", "IMG_2.jpg", "PXL_20250610_101500000.jpg"],
            vm.Photos.Select(p => p.FileName));
    }

    [UiFact]
    public async Task Sorting_moves_photos_out_of_the_Inbox_and_emptied_folders_go_to_the_trash()
    {
        var vm = await OpenAsync();
        await SelectInboxAsync(vm);
        foreach (var photo in vm.Photos.Where(p => p.FileName.StartsWith("IMG_", StringComparison.Ordinal)))
        {
            photo.IsSelected = true;
        }

        vm.MoveTarget = Folder(vm, "Trips");
        await vm.MoveCommand.ExecuteAsync(null);
        await vm.RunQueueAsync();

        Assert.True(File.Exists(_temp.PathOf("Pictures/Photos/2025/Trips/IMG_1.jpg")));
        Assert.True(File.Exists(_temp.PathOf("Pictures/Photos/2025/Trips/IMG_2.jpg")));
        Assert.Equal(2, vm.Inbox!.PhotoCount);
        Assert.Equal(["loose.jpg", "SHOT_1.png"], vm.Photos.Select(p => p.FileName));

        // Camera is empty now and goes; DCIM still holds Screenshots, and the Inbox folder itself always stays.
        Assert.Equal([_temp.PathOf("Pictures/Pixel 8/DCIM/Camera")], _trash.Trashed);
        Assert.True(Directory.Exists(_temp.PathOf("Pictures/Pixel 8/DCIM/Screenshots")));
        Assert.Empty(vm.Problems);
    }

    [UiFact]
    public async Task Emptying_the_whole_phone_folder_trashes_it_but_never_the_Inbox_or_the_library()
    {
        var vm = await OpenAsync();
        await SelectInboxAsync(vm);
        vm.SelectAllCommand.Execute(null);

        vm.MoveTarget = Folder(vm, "Trips");
        await vm.MoveCommand.ExecuteAsync(null);
        await vm.RunQueueAsync();

        Assert.Equal(0, vm.Inbox!.PhotoCount);
        Assert.False(Directory.Exists(_temp.PathOf("Pictures/Pixel 8")));
        Assert.True(Directory.Exists(_temp.PathOf("Pictures")));
        Assert.True(Directory.Exists(_temp.PathOf("Pictures/Photos")));
        Assert.DoesNotContain(_trash.Trashed, p => PathUtil.Comparer.Equals(p, _temp.PathOf("Pictures")));
    }

    [UiFact]
    public async Task A_folder_with_other_files_left_is_kept_without_a_problem()
    {
        File.WriteAllText(_temp.PathOf("Pictures/Pixel 8/DCIM/Camera/notes.txt"), "keep me");
        var vm = await OpenAsync();
        await SelectInboxAsync(vm);
        foreach (var photo in vm.Photos.Where(p => p.FileName.StartsWith("IMG_", StringComparison.Ordinal)))
        {
            photo.IsSelected = true;
        }

        vm.MoveTarget = Folder(vm, "Trips");
        await vm.MoveCommand.ExecuteAsync(null);
        await vm.RunQueueAsync();

        Assert.True(File.Exists(_temp.PathOf("Pictures/Pixel 8/DCIM/Camera/notes.txt")));
        Assert.Empty(_trash.Trashed);
        Assert.Empty(vm.Problems);
    }

    [UiFact]
    public async Task Undo_puts_photos_back_in_a_folder_that_went_to_the_trash()
    {
        var vm = await OpenAsync();
        await SelectInboxAsync(vm);
        foreach (var photo in vm.Photos.Where(p => p.FileName.StartsWith("IMG_", StringComparison.Ordinal)))
        {
            photo.IsSelected = true;
        }

        vm.MoveTarget = Folder(vm, "Trips");
        await vm.MoveCommand.ExecuteAsync(null);
        await vm.RunQueueAsync();
        await vm.UndoCommand.ExecuteAsync(null);

        Assert.True(File.Exists(_temp.PathOf("Pictures/Pixel 8/DCIM/Camera/IMG_1.jpg")));
        Assert.Equal(4, vm.Inbox!.PhotoCount);
    }

    [UiFact]
    public async Task Moving_Inbox_photos_to_the_trash_also_trashes_emptied_folders()
    {
        var vm = await OpenAsync();
        await SelectInboxAsync(vm);
        vm.Photos.Single(p => p.FileName == "SHOT_1.png").IsSelected = true;

        await vm.DeletePhotosCommand.ExecuteAsync(null);

        Assert.Contains(_temp.PathOf("Pictures/Pixel 8/DCIM/Screenshots/SHOT_1.png"), _trash.Trashed);
        Assert.Contains(_temp.PathOf("Pictures/Pixel 8/DCIM/Screenshots"), _trash.Trashed);
        Assert.Equal(3, vm.Inbox!.PhotoCount);
    }

    [UiFact]
    public async Task Moving_photos_within_the_library_trashes_no_folders()
    {
        var vm = await OpenAsync();
        await SelectAsync(vm, Folder(vm, "Summer"));
        vm.SelectAllCommand.Execute(null);

        vm.MoveTarget = Folder(vm, "Trips");
        await vm.MoveCommand.ExecuteAsync(null);
        await vm.RunQueueAsync();

        Assert.True(Directory.Exists(_temp.PathOf("Pictures/Photos/2024/Summer"))); // empty, but a library folder
        Assert.Empty(_trash.Trashed);
    }

    [UiFact]
    public async Task The_Inbox_cannot_be_renamed_deleted_made_a_favorite_or_dropped_on()
    {
        var vm = await OpenAsync();
        vm.SelectedFolder = vm.Inbox;

        Assert.False(vm.NewFolderCommand.CanExecute(null));
        Assert.False(vm.RenameFolderCommand.CanExecute(null));
        Assert.False(vm.DeleteFolderCommand.CanExecute(null));
        Assert.False(vm.AddFavoriteCommand.CanExecute(null));
        vm.ToggleFavorite(vm.Inbox!);
        Assert.Empty(vm.Favorites);
        Assert.False(vm.Inbox!.ShowStar);

        vm.SelectedFolder = Folder(vm, "Summer");
        Assert.False(vm.CanDropOn(vm.Inbox));
        Assert.False(vm.CanDropFolderOn(Folder(vm, "Summer"), vm.Inbox));
    }

    [UiFact]
    public async Task Sort_by_date_with_the_library_inside_the_Inbox_queues_every_selected_photo()
    {
        foreach (var (name, seed) in new[] { ("PXL_20240601_120000000.jpg", 51), ("PXL_20240702_120000000.jpg", 52), ("PXL_20240703_120000000.jpg", 53), ("PXL_20250101_120000000.jpg", 54) })
        {
            _temp.WriteImage($"Pictures/Pixel 8/DCIM/Camera/{name}", seed: seed);
        }

        Directory.CreateDirectory(_temp.PathOf("Pictures/Photos/2024/202407"));
        var vm = await OpenAsync();
        await SelectInboxAsync(vm);
        foreach (var photo in vm.Photos.Where(p => p.FileName.StartsWith("PXL_", StringComparison.Ordinal)))
        {
            photo.IsSelected = true;
        }

        await vm.SortByDateTargets.Single().Command.ExecuteAsync(null);

        Assert.StartsWith("Queued 4 photo(s) into 3 month folder(s)", vm.StatusText);
        Assert.DoesNotContain(vm.Photos, p => p.FileName.StartsWith("PXL_", StringComparison.Ordinal));
        await vm.RunQueueAsync();
        Assert.Equal(2, Directory.GetFiles(_temp.PathOf("Pictures/Photos/2024/202407")).Length);
        Assert.Single(Directory.GetFiles(_temp.PathOf("Pictures/Photos/2025/202501")));
        Assert.Single(Directory.GetFiles(_temp.PathOf("Pictures/Photos/2024/202406")));
    }

    [UiFact]
    public async Task Problems_show_as_one_line_with_their_count_and_Clear_empties_them()
    {
        var vm = await OpenAsync();
        Assert.False(vm.HasProblems); // hidden when there are none

        vm.Problems.Add("a.png: no capture date");
        vm.Problems.Add("b.png: no capture date");
        Assert.True(vm.HasProblems);
        Assert.Equal("⚠ Problems (2)", vm.ProblemsHeader);

        vm.ClearProblemsCommand.Execute(null);
        Assert.False(vm.HasProblems);
        Assert.Equal("⚠ Problems (0)", vm.ProblemsHeader);
    }

    [UiFact]
    public async Task An_Inbox_inside_the_library_is_shown_only_as_the_Inbox()
    {
        _temp.WriteImage("Pictures/Photos/Import/Pixel 8/IMG_9.jpg", seed: 9);
        _inbox = _temp.PathOf("Pictures/Photos/Import");

        var vm = await OpenAsync();

        Assert.Equal(1, vm.Inbox!.PhotoCount);
        Assert.DoesNotContain(vm.AllFolders, f => f.Name == "Import");
        Assert.DoesNotContain(vm.AllFolders, f => f.Name == "Pixel 8");
    }

    [UiFact]
    public async Task An_Inbox_that_is_the_library_itself_is_not_shown_and_the_tab_says_why()
    {
        _inbox = _temp.PathOf("Pictures/Photos");

        var vm = await OpenAsync();

        Assert.Null(vm.Inbox);
        Assert.Contains("its folder is the photo folder", vm.InboxNote);
        Assert.Equal("Photos", vm.Folders.Single(f => !f.IsSpecial).Name);
    }

    [UiFact]
    public async Task Without_an_import_folder_yet_there_is_no_Inbox_and_no_note()
    {
        _inbox = _temp.PathOf("Not imported yet");

        var vm = await OpenAsync();

        Assert.Null(vm.Inbox);
        Assert.Null(vm.InboxNote);
    }

    [UiFact]
    public async Task Showing_the_tab_again_counts_photos_imported_meanwhile()
    {
        var vm = await OpenAsync();
        await SelectInboxAsync(vm);

        _temp.WriteImage("Pictures/Pixel 8/DCIM/Camera/IMG_3.jpg", seed: 6);
        await vm.RefreshInboxAsync();

        Assert.Equal(5, vm.Inbox!.PhotoCount);
        Assert.Equal(5, vm.Photos.Count);
    }

    [UiFact]
    public async Task Choosing_another_import_folder_shows_that_Inbox_when_the_tab_is_shown()
    {
        var vm = await OpenAsync();
        _temp.WriteImage("Camera roll/IMG_7.jpg", seed: 7);
        _inbox = _temp.PathOf("Camera roll");

        await vm.RefreshInboxAsync();

        Assert.Equal(_temp.PathOf("Camera roll"), vm.Inbox!.Path);
        Assert.Equal(1, vm.Inbox.PhotoCount);
    }

    [UiFact]
    public async Task The_selected_Inbox_is_selected_again_after_a_restart()
    {
        var vm = await OpenAsync();
        vm.SelectedFolder = vm.Inbox;

        var again = await OpenAsync();

        Assert.Same(again.Inbox, again.SelectedFolder);
    }

    private sealed class NoPicker : IFolderPicker
    {
        public Task<FolderPickResult> PickFoldersAsync(string title, bool allowMultiple) => Task.FromResult(new FolderPickResult([], 0));
    }

    private sealed class Settings : ISettingsStore
    {
        public Dictionary<string, string> Values { get; } = [];

        public string? GetSetting(string key) => Values.GetValueOrDefault(key);

        public void SetSetting(string key, string value) => Values[key] = value;
    }
}
