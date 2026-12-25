using PhotoSift.Core.Sorting;
using PhotoSift.Desktop.Services;
using PhotoSift.Desktop.ViewModels;

namespace PhotoSift.Tests;

public sealed class PhotoSorterTests : IDisposable
{
    private readonly TempFolder _temp = new();
    private readonly PhotoSorter _sorter = new();

    public void Dispose() => _temp.Dispose();

    [Theory]
    [InlineData("Rome 2025", null)]
    [InlineData("", "Enter a folder name.")]
    [InlineData("a/b", "cannot contain")]
    [InlineData("a:b", "cannot contain")]
    [InlineData(" Rome", "cannot start or end")]
    [InlineData("Rome.", "cannot start or end")]
    [InlineData("..", "cannot start or end")]
    [InlineData("CON", "reserved")]
    [InlineData("nul.txt", "reserved")]
    public void Folder_names_are_checked(string name, string? problem)
    {
        var result = PhotoSorter.ValidateFolderName(name);

        if (problem is null)
        {
            Assert.Null(result);
        }
        else
        {
            Assert.Contains(problem, result);
        }
    }

    [UiFact]
    public void Folders_are_created_but_never_replaced()
    {
        var created = _sorter.CreateFolder(_temp.Root, "Rome");

        Assert.True(Directory.Exists(created));
        Assert.Throws<IOException>(() => _sorter.CreateFolder(_temp.Root, "Rome"));
        Assert.Throws<ArgumentException>(() => _sorter.CreateFolder(_temp.Root, "../escape"));
    }

    [UiFact]
    public void Moving_never_overwrites()
    {
        var a = _temp.WriteImage("Inbox/IMG_1.jpg", seed: 1);
        var b = _temp.WriteImage("Inbox/IMG_2.jpg", seed: 2);
        var existing = _temp.WriteImage("Rome/IMG_1.jpg", seed: 3);
        var existingBytes = File.ReadAllBytes(existing);
        var aBytes = File.ReadAllBytes(a);

        var report = _sorter.Move([a, b], _temp.PathOf("Rome"));

        Assert.Empty(report.Problems);
        Assert.Equal(
            [new MovedFile(a, _temp.PathOf("Rome/IMG_1 (2).jpg")), new MovedFile(b, _temp.PathOf("Rome/IMG_2.jpg"))],
            report.Moved);
        Assert.Equal(existingBytes, File.ReadAllBytes(existing));
        Assert.Equal(aBytes, File.ReadAllBytes(_temp.PathOf("Rome/IMG_1 (2).jpg")));
        Assert.False(File.Exists(a));
    }

    [UiFact]
    public void Missing_files_and_files_already_in_the_folder_are_reported()
    {
        var here = _temp.WriteImage("Rome/a.jpg", seed: 1);

        var report = _sorter.Move([here, _temp.PathOf("Inbox/gone.jpg")], _temp.PathOf("Rome"));

        Assert.Empty(report.Moved);
        Assert.Equal(["The file is already in that folder.", "The file is no longer there."], report.Problems.Select(p => p.Reason));
        Assert.True(File.Exists(here));
    }

    [UiFact]
    public void Folders_can_be_renamed_but_not_onto_another_folder()
    {
        _temp.WriteImage("Trips/Rome/a.jpg", seed: 1);
        Directory.CreateDirectory(_temp.PathOf("Trips/Paris"));

        var renamed = _sorter.RenameFolder(_temp.PathOf("Trips/Rome"), "Rome 2025");

        Assert.Equal(_temp.PathOf("Trips/Rome 2025"), renamed);
        Assert.True(File.Exists(_temp.PathOf("Trips/Rome 2025/a.jpg")));
        Assert.Throws<IOException>(() => _sorter.RenameFolder(renamed, "Paris"));
        Assert.Throws<ArgumentException>(() => _sorter.RenameFolder(renamed, "a/b"));
        Assert.True(Directory.Exists(renamed));
    }

    [UiFact]
    public void Changing_only_the_case_of_a_folder_name_works()
    {
        _temp.WriteImage("rome/a.jpg", seed: 1);

        var renamed = _sorter.RenameFolder(_temp.PathOf("rome"), "Rome");

        Assert.Equal("Rome", new DirectoryInfo(_temp.Root).GetDirectories().Single().Name);
        Assert.True(File.Exists(Path.Combine(renamed, "a.jpg")));
    }

    [UiFact]
    public async Task Folders_are_deleted_by_moving_them_to_the_trash()
    {
        _temp.WriteImage("Old/a.jpg", seed: 1);
        _temp.WriteBytes("Old/sub/Thumbs.db", [1]);
        var trash = new FakeTrashService();

        Assert.Equal(new FolderContents(1, 1, 1), PhotoSorter.CountContents(_temp.PathOf("Old")));
        await new PhotoSorter(trash: trash).MoveFolderToTrashAsync(_temp.PathOf("Old"));

        Assert.Equal([_temp.PathOf("Old")], trash.Trashed);
        Assert.False(Directory.Exists(_temp.PathOf("Old")));
    }

    [UiFact]
    public async Task A_folder_that_could_not_be_trashed_is_reported()
    {
        Directory.CreateDirectory(_temp.PathOf("Old"));
        var trash = new FakeTrashService();
        trash.FailFor.Add(_temp.PathOf("Old"));

        await Assert.ThrowsAsync<IOException>(() => new PhotoSorter(trash: trash).MoveFolderToTrashAsync(_temp.PathOf("Old")));
        await Assert.ThrowsAsync<InvalidOperationException>(() => _sorter.MoveFolderToTrashAsync(_temp.PathOf("Old")));
        Assert.True(Directory.Exists(_temp.PathOf("Old")));
    }

    [UiFact]
    public void A_folder_moves_with_everything_in_it()
    {
        _temp.WriteImage("Photos/Rome/2024/a.jpg", seed: 1);
        _temp.WriteBytes("Photos/Rome/notes.txt", [1]);
        Directory.CreateDirectory(_temp.PathOf("Photos/Trips"));

        var moved = new PhotoSorter().MoveFolder(_temp.PathOf("Photos/Rome"), _temp.PathOf("Photos/Trips"));

        Assert.Equal(_temp.PathOf("Photos/Trips/Rome"), moved);
        Assert.False(Directory.Exists(_temp.PathOf("Photos/Rome")));
        Assert.True(File.Exists(_temp.PathOf("Photos/Trips/Rome/2024/a.jpg")));
        Assert.True(File.Exists(_temp.PathOf("Photos/Trips/Rome/notes.txt")));
    }

    [UiFact]
    public void A_folder_is_not_moved_into_itself_where_it_is_or_onto_a_taken_name()
    {
        Directory.CreateDirectory(_temp.PathOf("Photos/Rome/2024"));
        Directory.CreateDirectory(_temp.PathOf("Photos/Trips/Rome"));
        string Why(string folder, string parent) => PhotoSorter.WhyFolderCannotMove(_temp.PathOf(folder), _temp.PathOf(parent))!;

        Assert.Contains("into itself", Why("Photos/Rome", "Photos/Rome"));
        Assert.Contains("into itself", Why("Photos/Rome", "Photos/Rome/2024"));
        Assert.Equal("The folder is already there.", Why("Photos/Rome", "Photos"));
        Assert.Contains("already exists there", Why("Photos/Rome", "Photos/Trips"));
        Assert.Null(PhotoSorter.WhyFolderCannotMove(_temp.PathOf("Photos/Rome/2024"), _temp.PathOf("Photos")));
        Assert.Throws<IOException>(() => _sorter.MoveFolder(_temp.PathOf("Photos/Rome"), _temp.PathOf("Photos/Trips")));
        Assert.True(Directory.Exists(_temp.PathOf("Photos/Rome/2024")));
    }

}

public sealed class SortViewModelTests : IDisposable
{
    private readonly TempFolder _temp = new();
    private readonly Picker _picker = new();
    private readonly Settings _settings = new();

    public SortViewModelTests()
    {
        _temp.WriteImage("Photos/Inbox/IMG_1.jpg", seed: 1);
        _temp.WriteImage("Photos/Inbox/IMG_2.jpg", seed: 2);
        _temp.WriteBytes("Photos/Inbox/VID_1.mp4", [1, 2, 3]);
        _temp.WriteBytes("Photos/Inbox/notes.txt", [1]);
        Directory.CreateDirectory(_temp.PathOf("Photos/Trips"));
    }

    public void Dispose() => _temp.Dispose();

    private async Task<SortViewModel> OpenAsync()
    {
        var vm = new SortViewModel(new PhotoSorter(), _picker, new ThumbnailLoader(), _settings);
        _picker.Next = [_temp.PathOf("Photos")];
        await vm.AddPhotoFolderCommand.ExecuteAsync(null);
        return vm;
    }

    private static SortFolderViewModel Folder(SortViewModel vm, string displayPath) =>
        vm.AllFolders.Single(f => f.DisplayPath == displayPath);

    private static async Task SelectFolderAsync(SortViewModel vm, SortFolderViewModel folder)
    {
        vm.SelectedFolder = folder;
        for (var i = 0; i < 100 && vm.Photos.Count != folder.PhotoCount; i++)
        {
            await Task.Delay(10);
        }
    }

    [UiFact]
    public async Task The_library_shows_its_folders_with_photo_counts()
    {
        var vm = await OpenAsync();

        Assert.Equal(["Photos", "Photos/Inbox", "Photos/Trips"], vm.AllFolders.Select(f => f.DisplayPath));
        Assert.Equal("Inbox (3)", Folder(vm, "Photos/Inbox").Label);
        Assert.Contains("Photos", _settings.Values["organize.photoFolders"]);
    }

    [UiFact]
    public async Task Photos_can_be_moved_into_a_new_folder()
    {
        var vm = await OpenAsync();
        await SelectFolderAsync(vm, Folder(vm, "Photos/Inbox"));
        Assert.Equal(["IMG_1.jpg", "IMG_2.jpg", "VID_1.mp4"], vm.Photos.Select(p => p.FileName));

        vm.SelectedFolder = Folder(vm, "Photos/Trips");
        vm.NewFolderCommand.Execute(null);
        vm.EditingFolder!.EditName = "Rome";
        Assert.True(await vm.CommitEditAsync());
        var rome = Folder(vm, "Photos/Trips/Rome");
        Assert.True(Directory.Exists(rome.Path));

        await SelectFolderAsync(vm, Folder(vm, "Photos/Inbox"));
        vm.Photos[0].IsSelected = true;
        vm.Photos[2].IsSelected = true;
        Assert.Equal("2 of 3 selected", vm.SelectionText);
        Assert.True(vm.CanDropOn(rome));

        await vm.DropAsync(rome, vm.Photos.Where(p => p.IsSelected).ToList());

        Assert.Equal(["IMG_2.jpg"], vm.Photos.Select(p => p.FileName)); // queued: they left the folder
        Assert.Equal("→ 2", rome.DriveBadge);
        Assert.False(File.Exists(_temp.PathOf("Photos/Trips/Rome/IMG_1.jpg"))); // not moved before the queue runs

        await vm.RunQueueAsync();

        Assert.True(File.Exists(_temp.PathOf("Photos/Trips/Rome/IMG_1.jpg")));
        Assert.True(File.Exists(_temp.PathOf("Photos/Trips/Rome/VID_1.mp4")));
        Assert.Equal(["IMG_2.jpg"], vm.Photos.Select(p => p.FileName));
        Assert.Equal(2, Folder(vm, "Photos/Trips/Rome").PhotoCount);
        Assert.Equal("Moved 2 photo(s) into their folders.", vm.StatusText);

        // The History tells what was done, newest first, file by file with full paths.
        Assert.Equal(
            [
                "Ran the queue: Moved 2.",
                "Queued 2 photo(s) for \"Photos/Trips/Rome\". Nothing is moved until you run the queue.",
                "Created \"Rome\". Drag photos onto it.",
            ],
            vm.History.Select(h => h.Text));
        Assert.Contains($"Moved: {_temp.PathOf("Photos/Inbox/IMG_1.jpg")} → {_temp.PathOf("Photos/Trips/Rome/IMG_1.jpg")}", vm.History[0].Details);
        Assert.Equal([$"{_temp.PathOf("Photos/Inbox/IMG_1.jpg")} → {rome.Path}", $"{_temp.PathOf("Photos/Inbox/VID_1.mp4")} → {rome.Path}"], vm.History[1].Details.Order());
        Assert.Equal([rome.Path], vm.History[2].Details);
    }

    [UiFact]
    public async Task The_History_starts_empty_and_Clear_empties_it_without_changing_anything()
    {
        var vm = await OpenAsync();
        Assert.False(vm.HasHistory);
        vm.ShowHistoryCommand.Execute(null);
        Assert.False(vm.IsHistoryOpen); // nothing to show yet

        await SelectFolderAsync(vm, Folder(vm, "Photos/Inbox"));
        vm.Photos[0].IsSelected = true;
        await vm.DropAsync(Folder(vm, "Photos/Trips"), vm.Photos.Where(p => p.IsSelected).ToList());
        Assert.True(vm.HasHistory);
        Assert.Equal("History (1)", vm.HistoryHeader);

        // History (1) on the status line opens the dialog; Close closes it, and nothing changes.
        vm.ShowHistoryCommand.Execute(null);
        Assert.True(vm.IsHistoryOpen);
        vm.CloseHistoryCommand.Execute(null);
        Assert.False(vm.IsHistoryOpen);
        Assert.True(vm.HasHistory);

        vm.ShowHistoryCommand.Execute(null);
        vm.ClearHistoryCommand.Execute(null);

        Assert.False(vm.IsHistoryOpen); // nothing left to show
        Assert.False(vm.HasHistory);
        Assert.Empty(vm.History);
        Assert.Equal(2, vm.Photos.Count); // the photo is still queued
        Assert.True(vm.ReviewUploadCommand.CanExecute(null));
    }

    [UiFact]
    public async Task Invalid_or_existing_folder_names_are_explained()
    {
        var vm = await OpenAsync();
        vm.SelectedFolder = vm.Folders.First(f => !f.IsSpecial);
        vm.NewFolderCommand.Execute(null);
        var row = vm.EditingFolder!;

        row.EditName = "a?b";
        Assert.False(await vm.CommitEditAsync());
        Assert.Contains("cannot contain", row.EditProblem);

        row.EditName = "Trips";
        Assert.False(await vm.CommitEditAsync());
        Assert.Contains("already exists", row.EditProblem);
        Assert.True(row.IsEditing); // still editable
    }

    [UiFact]
    public async Task Moving_to_the_same_folder_is_not_offered()
    {
        var vm = await OpenAsync();
        var inbox = Folder(vm, "Photos/Inbox");
        await SelectFolderAsync(vm, inbox);
        vm.SelectAllCommand.Execute(null);

        Assert.False(vm.CanDropOn(inbox));
    }

    [UiFact]
    public async Task Dragging_an_unselected_photo_moves_only_it()
    {
        var vm = await OpenAsync();
        await SelectFolderAsync(vm, Folder(vm, "Photos/Inbox"));
        vm.Photos[0].IsSelected = true;

        var dragged = vm.StartDrag(vm.Photos[1]);

        Assert.Equal(["IMG_2.jpg"], dragged.Select(p => p.FileName));
        Assert.Equal([false, true, false], vm.Photos.Select(p => p.IsSelected));
    }

    [UiFact]
    public async Task A_Ctrl_drag_from_a_photo_that_is_not_selected_adds_it_to_the_selected_photos()
    {
        var vm = await OpenAsync();
        await SelectFolderAsync(vm, Folder(vm, "Photos/Inbox"));
        vm.Photos[0].IsSelected = true;

        var dragged = vm.StartDrag(vm.Photos[1], ctrl: true);

        Assert.Equal(["IMG_1.jpg", "IMG_2.jpg"], dragged.Select(p => p.FileName));
        Assert.Equal([true, true, false], vm.Photos.Select(p => p.IsSelected));
    }

    [UiFact]
    public async Task Dragging_a_selected_photo_drops_all_selected_photos_on_the_folder()
    {
        var vm = await OpenAsync();
        var trips = Folder(vm, "Photos/Trips");
        await SelectFolderAsync(vm, Folder(vm, "Photos/Inbox"));
        vm.Photos[0].IsSelected = true;
        vm.Photos[1].IsSelected = true;

        var dragged = vm.StartDrag(vm.Photos[1]);
        vm.ShowDropTarget(trips);
        Assert.True(trips.IsDropTarget);
        await vm.DropAsync(trips, dragged);

        Assert.False(trips.IsDropTarget);
        Assert.Equal(["VID_1.mp4"], vm.Photos.Select(p => p.FileName));

        await vm.RunQueueAsync();
        Assert.True(File.Exists(_temp.PathOf("Photos/Trips/IMG_1.jpg")));
        Assert.True(File.Exists(_temp.PathOf("Photos/Trips/IMG_2.jpg")));
    }

    [UiFact]
    public async Task Photos_cannot_be_dropped_on_their_own_folder()
    {
        var vm = await OpenAsync();
        var inbox = Folder(vm, "Photos/Inbox");
        await SelectFolderAsync(vm, inbox);

        var dragged = vm.StartDrag(vm.Photos[0]);
        vm.ShowDropTarget(inbox);
        await vm.DropAsync(inbox, dragged);

        Assert.False(vm.CanDropOn(inbox));
        Assert.False(inbox.IsDropTarget);
        Assert.Equal(3, vm.Photos.Count);
        Assert.True(File.Exists(_temp.PathOf("Photos/Inbox/IMG_1.jpg")));
    }

    [UiFact]
    public async Task The_selected_folder_can_be_renamed_but_not_the_photo_folder()
    {
        var vm = await OpenAsync();
        vm.SelectedFolder = vm.Folders.First(f => !f.IsSpecial);
        Assert.False(vm.RenameFolderCommand.CanExecute(null));

        vm.SelectedFolder = Folder(vm, "Photos/Trips");
        vm.RenameFolderCommand.Execute(null);
        Assert.Equal("Trips", vm.EditingFolder!.EditName);
        vm.EditingFolder.EditName = "Other";
        Assert.True(await vm.CommitEditAsync());

        Assert.True(Directory.Exists(_temp.PathOf("Photos/Other")));
        Assert.Equal("Photos/Other", vm.SelectedFolder?.DisplayPath);
        Assert.Equal("Renamed \"Trips\" to \"Other\".", vm.StatusText);
    }

    [UiFact]
    public async Task Deleting_a_folder_asks_first_and_moves_it_to_the_trash()
    {
        var trash = new FakeTrashService();
        var vm = new SortViewModel(new PhotoSorter(trash: trash), _picker, new ThumbnailLoader(), _settings);
        _picker.Next = [_temp.PathOf("Photos")];
        await vm.AddPhotoFolderCommand.ExecuteAsync(null);
        await SelectFolderAsync(vm, Folder(vm, "Photos/Inbox"));

        await vm.DeleteFolderCommand.ExecuteAsync(null);
        Assert.True(vm.IsConfirmingDelete);
        Assert.Equal(
            "Delete the whole folder \"Photos/Inbox\", with 3 photo(s) and video(s), 1 other file(s)? It is moved to the trash, where you can restore it.",
            vm.DeleteConfirmationText);
        vm.CancelDeleteCommand.Execute(null);
        Assert.Empty(trash.Trashed);

        await vm.DeleteFolderCommand.ExecuteAsync(null);
        await vm.ConfirmDeleteCommand.ExecuteAsync(null);

        Assert.Equal([_temp.PathOf("Photos/Inbox")], trash.Trashed);
        Assert.Equal(["Photos", "Photos/Trips"], vm.AllFolders.Select(f => f.DisplayPath));
        Assert.Equal("Photos", vm.SelectedFolder?.DisplayPath);
        Assert.Equal("Moved \"Photos/Inbox\" to the trash.", vm.StatusText);
    }

    [UiFact]
    public async Task A_folder_that_changed_after_the_question_is_asked_about_again()
    {
        var trash = new FakeTrashService();
        var vm = new SortViewModel(new PhotoSorter(trash: trash), _picker, new ThumbnailLoader(), _settings);
        _picker.Next = [_temp.PathOf("Photos")];
        await vm.AddPhotoFolderCommand.ExecuteAsync(null);
        vm.SelectedFolder = Folder(vm, "Photos/Trips");

        await vm.DeleteFolderCommand.ExecuteAsync(null);
        Assert.Equal("Delete the empty folder \"Photos/Trips\"? It is moved to the trash.", vm.DeleteConfirmationText);
        _temp.WriteImage("Photos/Trips/new.jpg", seed: 5);
        await vm.ConfirmDeleteCommand.ExecuteAsync(null);

        Assert.Empty(trash.Trashed);
        Assert.True(vm.IsConfirmingDelete);
        Assert.StartsWith("The folder changed. Delete the whole folder \"Photos/Trips\", with 1 photo(s)", vm.DeleteConfirmationText);
    }

    [UiFact]
    public async Task The_photo_folder_itself_cannot_be_deleted()
    {
        var vm = await OpenAsync();
        vm.SelectedFolder = vm.Folders.First(f => !f.IsSpecial);

        Assert.False(vm.DeleteFolderCommand.CanExecute(null));
    }

    [UiFact]
    public async Task The_library_is_remembered()
    {
        await OpenAsync();

        var again = new SortViewModel(new PhotoSorter(), _picker, new ThumbnailLoader(), _settings);
        await again.InitializeAsync();

        Assert.Equal(3, again.AllFolders.Count);
    }

    private sealed class Picker : IFolderPicker
    {
        public IReadOnlyList<string> Next { get; set; } = [];

        public Task<FolderPickResult> PickFoldersAsync(string title, bool allowMultiple) =>
            Task.FromResult(new FolderPickResult(Next, 0));
    }

    private sealed class Settings : PhotoSift.Core.ISettingsStore
    {
        public Dictionary<string, string> Values { get; } = [];

        public string? GetSetting(string key) => Values.GetValueOrDefault(key);

        public void SetSetting(string key, string value) => Values[key] = value;
    }
}

internal static class TestExtensions
{
    public static string Also(this string value, Func<string, object> action)
    {
        action(value);
        return value;
    }
}
