using PhotoSift.Core;
using PhotoSift.Core.Sorting;
using PhotoSift.Desktop.Services;
using PhotoSift.Desktop.ViewModels;

namespace PhotoSift.Tests;

/// <summary>Selecting photos in Sort photos as in file managers, keyboard focus, and Delete.</summary>
public sealed class SortSelectionTests : IDisposable
{
    private readonly TempFolder _temp = new();
    private readonly FakeTrashService _trash = new();
    private SortViewModel _vm = null!;

    public SortSelectionTests()
    {
        for (var i = 0; i < 8; i++)
        {
            _temp.WriteImage($"Photos/Inbox/IMG_{i}.jpg", seed: i);
        }
    }

    public void Dispose() => _temp.Dispose();

    private async Task OpenAsync()
    {
        var picker = new Picker { Next = [_temp.PathOf("Photos")] };
        _vm = new SortViewModel(new PhotoSorter(trash: _trash), picker, new ThumbnailLoader(), new Settings());
        await _vm.AddPhotoFolderCommand.ExecuteAsync(null);
        _vm.SelectedFolder = _vm.AllFolders.Single(f => f.Name == "Inbox");
        for (var i = 0; i < 100 && _vm.Photos.Count < 8; i++)
        {
            await Task.Delay(10);
        }

        Assert.Equal(8, _vm.Photos.Count);
    }

    private SortPhotoViewModel Photo(int i) => _vm.Photos[i];

    private int[] Selected() => _vm.Photos.Select((p, i) => (p, i)).Where(x => x.p.IsSelected).Select(x => x.i).ToArray();

    [UiFact]
    public async Task A_click_selects_only_that_photo_and_Ctrl_click_adds_or_removes()
    {
        await OpenAsync();
        _vm.ClickPhoto(Photo(1), ctrl: false, shift: false);
        Assert.Equal([1], Selected());

        _vm.ClickPhoto(Photo(3), ctrl: false, shift: false);
        Assert.Equal([3], Selected());

        _vm.ClickPhoto(Photo(5), ctrl: true, shift: false);
        Assert.Equal([3, 5], Selected());
        _vm.ClickPhoto(Photo(3), ctrl: true, shift: false);
        Assert.Equal([5], Selected());
        Assert.Equal("1 of 8 selected", _vm.SelectionText);
        Assert.Same(Photo(3), _vm.FocusedPhoto);
        Assert.True(Photo(3).IsFocused);
        Assert.False(Photo(5).IsFocused);
    }

    [UiFact]
    public async Task Shift_click_selects_a_range_from_the_last_clicked_photo()
    {
        await OpenAsync();
        _vm.ClickPhoto(Photo(2), ctrl: false, shift: false);

        _vm.ClickPhoto(Photo(5), ctrl: false, shift: true);
        Assert.Equal([2, 3, 4, 5], Selected());

        // The range starts at the same photo again, also backwards.
        _vm.ClickPhoto(Photo(0), ctrl: false, shift: true);
        Assert.Equal([0, 1, 2], Selected());

        // Ctrl+Shift adds a range to the selection.
        _vm.ClickPhoto(Photo(6), ctrl: true, shift: false);
        _vm.ClickPhoto(Photo(7), ctrl: true, shift: true);
        Assert.Equal([0, 1, 2, 6, 7], Selected());
    }

    [UiFact]
    public async Task The_checkbox_adds_or_removes_without_clearing_the_others()
    {
        await OpenAsync();
        _vm.TogglePhoto(Photo(1));
        _vm.TogglePhoto(Photo(4));
        _vm.TogglePhoto(Photo(6));
        Assert.Equal([1, 4, 6], Selected());

        _vm.TogglePhoto(Photo(4));
        Assert.Equal([1, 6], Selected());
        Assert.Same(Photo(4), _vm.FocusedPhoto);
    }

    [UiFact]
    public async Task Arrow_keys_move_the_focus_and_the_selection()
    {
        await OpenAsync();

        Assert.Equal(0, _vm.MoveFocus(1, ctrl: false, shift: false)); // the first key focuses the first photo
        Assert.Equal(1, _vm.MoveFocus(1, ctrl: false, shift: false));
        Assert.Equal([1], Selected());

        Assert.Equal(5, _vm.MoveFocus(4, ctrl: false, shift: false)); // down one row of four
        Assert.Equal([5], Selected());

        Assert.Equal(7, _vm.MoveFocus(int.MaxValue / 2, ctrl: false, shift: true)); // Shift+End
        Assert.Equal([5, 6, 7], Selected());

        Assert.Equal(0, _vm.MoveFocus(-100, ctrl: false, shift: false)); // stops at the first photo
        Assert.Equal([0], Selected());
    }

    [UiFact]
    public async Task Ctrl_arrows_move_only_the_focus_and_Space_toggles()
    {
        await OpenAsync();
        _vm.ClickPhoto(Photo(0), ctrl: false, shift: false);

        _vm.MoveFocus(2, ctrl: true, shift: false);
        Assert.Equal([0], Selected());
        Assert.Same(Photo(2), _vm.FocusedPhoto);

        _vm.ToggleFocusedPhoto();
        Assert.Equal([0, 2], Selected());
        _vm.ToggleFocusedPhoto();
        Assert.Equal([0], Selected());
    }

    [UiFact]
    public async Task Delete_moves_the_selected_photos_to_the_trash_without_asking()
    {
        await OpenAsync();
        Assert.False(_vm.DeletePhotosCommand.CanExecute(null));
        _vm.ClickPhoto(Photo(2), ctrl: false, shift: false);
        _vm.ClickPhoto(Photo(3), ctrl: false, shift: true);

        await _vm.DeletePhotosCommand.ExecuteAsync(null);

        Assert.Equal([_temp.PathOf("Photos/Inbox/IMG_2.jpg"), _temp.PathOf("Photos/Inbox/IMG_3.jpg")], _trash.Trashed.Order());
        Assert.Equal(6, _vm.Photos.Count);
        Assert.Equal("Inbox (6)", _vm.SelectedFolder!.Label);
        Assert.Equal("Moved 2 photos and videos to the trash. You can restore them from the trash.", _vm.StatusText);
        Assert.Equal("IMG_4.jpg", _vm.FocusedPhoto?.FileName); // the focus stays at the same place

        // The History says which files went to the trash, with where they were.
        var entry = Assert.Single(_vm.History);
        Assert.Equal(_vm.StatusText, entry.Text);
        Assert.Equal([$"To the trash: {_temp.PathOf("Photos/Inbox/IMG_2.jpg")}", $"To the trash: {_temp.PathOf("Photos/Inbox/IMG_3.jpg")}"], entry.Details.Order());
    }

    [UiFact]
    public async Task Delete_shows_its_progress_batch_by_batch_in_a_dialog()
    {
        await OpenAsync();
        _vm.TrashDialogDelay = TimeSpan.Zero;
        _vm.TrashBatchSize = 2;
        _vm.ClickPhoto(Photo(2), ctrl: false, shift: false);
        _vm.ClickPhoto(Photo(4), ctrl: false, shift: true);
        var seen = new List<string>();
        _trash.BeforeTrash = path =>
            seen.Add($"{_vm.IsTrashDialogVisible} {_vm.TrashDone}/{_vm.TrashTotal} {_vm.TrashProgressText} · {_vm.TrashCurrentFile}");

        await _vm.DeletePhotosCommand.ExecuteAsync(null);

        // The fake trash takes a batch one file at a time: IMG_2 and IMG_3 are the first batch.
        Assert.Equal(
        [
            "True 0/3 0 of 3 photos and videos · IMG_2.jpg … IMG_3.jpg",
            "True 0/3 0 of 3 photos and videos · IMG_2.jpg … IMG_3.jpg",
            "True 2/3 2 of 3 photos and videos · IMG_4.jpg",
        ], seen);
        Assert.False(_vm.IsTrashDialogVisible);
        Assert.False(_vm.IsTrashingPhotos);
        Assert.Equal("Moved 3 photos and videos to the trash. You can restore them from the trash.", _vm.StatusText);
    }

    [UiFact]
    public async Task A_quick_Delete_does_not_flash_the_dialog()
    {
        await OpenAsync();
        _vm.ClickPhoto(Photo(2), ctrl: false, shift: false);
        var seen = new List<(bool Trashing, bool Dialog)>();
        _trash.BeforeTrash = _ => seen.Add((_vm.IsTrashingPhotos, _vm.IsTrashDialogVisible));

        await _vm.DeletePhotosCommand.ExecuteAsync(null);
        await Task.Delay(_vm.TrashDialogDelay * 2); // the dialog does not appear afterwards either

        Assert.Equal([(true, false)], seen);
        Assert.False(_vm.IsTrashDialogVisible);
    }

    [UiFact]
    public async Task Cancel_stops_Delete_after_the_batch_being_moved()
    {
        await OpenAsync();
        _vm.TrashDialogDelay = TimeSpan.Zero;
        _vm.TrashBatchSize = 2;
        _vm.ClickPhoto(Photo(1), ctrl: false, shift: false);
        _vm.ClickPhoto(Photo(4), ctrl: false, shift: true);
        _trash.BeforeTrash = path =>
        {
            if (path.EndsWith("IMG_1.jpg", StringComparison.Ordinal))
            {
                _vm.CancelTrashCommand.Execute(null);
                Assert.Equal("Stopping after the photos being moved…", _vm.TrashProgressText);
            }
        };

        await _vm.DeletePhotosCommand.ExecuteAsync(null);

        // IMG_1 and IMG_2 were being moved when Cancel was clicked: they are moved; IMG_3 and IMG_4 are not touched.
        Assert.Equal([_temp.PathOf("Photos/Inbox/IMG_1.jpg"), _temp.PathOf("Photos/Inbox/IMG_2.jpg")], _trash.Trashed.Order());
        Assert.True(File.Exists(_temp.PathOf("Photos/Inbox/IMG_3.jpg")));
        Assert.Equal(6, _vm.Photos.Count);
        Assert.Equal("Inbox (6)", _vm.SelectedFolder!.Label);
        Assert.Equal("Moved 2 photos and videos to the trash. You can restore them from the trash. Stopped: the other 2 were not moved.", _vm.StatusText);
        Assert.False(_vm.IsTrashDialogVisible);
        Assert.False(_vm.IsBusy);
    }

    [UiFact]
    public async Task After_Delete_the_next_photo_is_selected_so_Delete_works_again()
    {
        await OpenAsync();
        _vm.ClickPhoto(Photo(2), ctrl: false, shift: false);

        await _vm.DeletePhotosCommand.ExecuteAsync(null);
        Assert.Equal("IMG_3.jpg", _vm.FocusedPhoto?.FileName);
        Assert.Equal(["IMG_3.jpg"], _vm.Photos.Where(p => p.IsSelected).Select(p => p.FileName));
        Assert.Equal("1 of 7 selected", _vm.SelectionText);
        Assert.True(_vm.DeletePhotosCommand.CanExecute(null));

        await _vm.DeletePhotosCommand.ExecuteAsync(null);
        Assert.Equal([_temp.PathOf("Photos/Inbox/IMG_2.jpg"), _temp.PathOf("Photos/Inbox/IMG_3.jpg")], _trash.Trashed.Order());
        Assert.Equal(["IMG_4.jpg"], _vm.Photos.Where(p => p.IsSelected).Select(p => p.FileName));

        // The last photo: the one before it is selected next.
        _vm.ClickPhoto(_vm.Photos[^1], ctrl: false, shift: false);
        await _vm.DeletePhotosCommand.ExecuteAsync(null);
        Assert.Equal([_vm.Photos[^1].FileName], _vm.Photos.Where(p => p.IsSelected).Select(p => p.FileName));
    }

    [UiFact]
    public async Task A_photo_changed_since_it_was_shown_is_kept()
    {
        await OpenAsync();
        _vm.ClickPhoto(Photo(1), ctrl: false, shift: false);
        _vm.ClickPhoto(Photo(2), ctrl: true, shift: false);
        _temp.WriteImage("Photos/Inbox/IMG_1.jpg", seed: 99, length: 5000);

        await _vm.DeletePhotosCommand.ExecuteAsync(null);

        Assert.Equal([_temp.PathOf("Photos/Inbox/IMG_2.jpg")], _trash.Trashed);
        Assert.Equal(7, _vm.Photos.Count);
        Assert.Contains(_vm.Problems, p => p.Contains("changed since it was shown"));
        Assert.Equal("Moved \"IMG_2.jpg\" to the trash. You can restore it from the trash. 1 could not be moved; see Problems.", _vm.StatusText);
    }

    [UiFact]
    public async Task Without_a_trash_photos_cannot_be_deleted()
    {
        var picker = new Picker { Next = [_temp.PathOf("Photos")] };
        var vm = new SortViewModel(new PhotoSorter(), picker, new ThumbnailLoader(), new Settings());
        await vm.AddPhotoFolderCommand.ExecuteAsync(null);
        vm.SelectedFolder = vm.AllFolders.Single(f => f.Name == "Inbox");
        for (var i = 0; i < 100 && vm.Photos.Count < 8; i++)
        {
            await Task.Delay(10);
        }

        vm.SelectAllCommand.Execute(null);
        Assert.Equal("8 of 8 selected", vm.SelectionText);
        Assert.False(vm.DeletePhotosCommand.CanExecute(null));
    }

    [UiFact]
    public async Task Plus_expands_all_folders_and_minus_collapses_all_but_the_photo_folder()
    {
        Directory.CreateDirectory(_temp.PathOf("Photos/Trips/2024/Rome"));
        await OpenAsync();
        var trips = _vm.AllFolders.Single(f => f.Name == "Trips");
        var year = _vm.AllFolders.Single(f => f.Name == "2024");

        _vm.ExpandAllCommand.Execute(null);
        Assert.True(trips.IsExpanded);
        Assert.True(year.IsExpanded);

        _vm.CollapseAllCommand.Execute(null);
        Assert.True(_vm.Folders.Single(f => !f.IsSpecial).IsExpanded);
        Assert.False(trips.IsExpanded);
        Assert.False(year.IsExpanded);
    }

    // ---- New folder and rename, typed in the tree ------------------------------------------

    [UiFact]
    public async Task New_folder_adds_a_row_to_type_in_and_Enter_creates_it()
    {
        await OpenAsync();
        var inbox = _vm.SelectedFolder!;

        _vm.NewFolderCommand.Execute(null);
        var row = _vm.EditingFolder!;
        Assert.Same(row, inbox.Children[0]);
        Assert.True(row.IsNew);
        Assert.True(row.IsEditing);
        Assert.Equal("New folder", row.EditName);
        Assert.True(inbox.IsExpanded);
        Assert.False(_vm.NewFolderCommand.CanExecute(null));
        Assert.False(_vm.CanDropOn(row));
        Assert.False(Directory.Exists(_temp.PathOf("Photos/Inbox/New folder")));

        row.EditName = "Rome";
        Assert.True(await _vm.CommitEditAsync());

        Assert.True(Directory.Exists(_temp.PathOf("Photos/Inbox/Rome")));
        Assert.Null(_vm.EditingFolder);
        var rome = Assert.Single(inbox.Children);
        Assert.Equal("Rome", rome.Name);
        Assert.False(rome.IsNew);
        Assert.Same(rome, _vm.MoveTarget);
        Assert.Contains(rome, _vm.AllFolders);
    }

    [UiFact]
    public async Task Esc_removes_the_new_row_and_creates_nothing()
    {
        await OpenAsync();
        var inbox = _vm.SelectedFolder!;
        _vm.NewFolderCommand.Execute(null);

        _vm.CancelEdit();

        Assert.Empty(inbox.Children);
        Assert.Null(_vm.EditingFolder);
        Assert.Empty(Directory.GetDirectories(_temp.PathOf("Photos/Inbox")));
        Assert.True(_vm.NewFolderCommand.CanExecute(null));
    }

    [UiFact]
    public async Task Esc_does_not_save_when_hiding_the_name_box_moves_the_focus()
    {
        await OpenAsync();
        var inbox = _vm.SelectedFolder!;

        // The window saves when the name box loses the focus, which happens as soon as it is hidden.
        void SaveWhenHidden(SortFolderViewModel row) => row.PropertyChanged += async (_, e) =>
        {
            if (e.PropertyName == nameof(SortFolderViewModel.IsEditing) && !row.IsEditing)
            {
                await _vm.CommitOrCancelEditAsync();
            }
        };

        _vm.NewFolderCommand.Execute(null);
        SaveWhenHidden(_vm.EditingFolder!);
        _vm.CancelEdit();
        Assert.Empty(Directory.GetDirectories(_temp.PathOf("Photos/Inbox")));

        _vm.RenameFolderCommand.Execute(null);
        SaveWhenHidden(inbox);
        inbox.EditName = "Typed";
        _vm.CancelEdit();
        Assert.True(Directory.Exists(_temp.PathOf("Photos/Inbox")));
        Assert.False(Directory.Exists(_temp.PathOf("Photos/Typed")));
    }

    [UiFact]
    public async Task The_suggested_name_is_free()
    {
        Directory.CreateDirectory(_temp.PathOf("Photos/Inbox/New folder"));
        await OpenAsync();
        _vm.SelectedFolder = _vm.AllFolders.Single(f => f.Name == "Inbox");

        _vm.NewFolderCommand.Execute(null);

        Assert.Equal("New folder (2)", _vm.EditingFolder!.EditName);
    }

    [UiFact]
    public async Task Clicking_elsewhere_creates_the_folder_or_cancels_an_invalid_name()
    {
        await OpenAsync();
        _vm.NewFolderCommand.Execute(null);
        await _vm.CommitOrCancelEditAsync();
        Assert.True(Directory.Exists(_temp.PathOf("Photos/Inbox/New folder")));

        _vm.SelectedFolder = _vm.AllFolders.Single(f => f.Name == "Inbox");
        _vm.NewFolderCommand.Execute(null);
        _vm.EditingFolder!.EditName = "bad:name";
        await _vm.CommitOrCancelEditAsync();

        Assert.Null(_vm.EditingFolder);
        Assert.StartsWith("The folder was not created: A folder name cannot contain", _vm.StatusText);
        Assert.Single(Directory.GetDirectories(_temp.PathOf("Photos/Inbox")));
    }

    [UiFact]
    public async Task Rename_edits_the_name_in_place_and_Esc_keeps_the_old_name()
    {
        await OpenAsync();
        var inbox = _vm.SelectedFolder!;

        _vm.RenameFolderCommand.Execute(null);
        Assert.True(inbox.IsEditing);
        Assert.Equal("Inbox", inbox.EditName);
        Assert.False(_vm.DeleteFolderCommand.CanExecute(null));
        inbox.EditName = "Something";
        _vm.CancelEdit();
        Assert.False(inbox.IsEditing);
        Assert.Equal("Inbox", inbox.Name);
        Assert.True(Directory.Exists(_temp.PathOf("Photos/Inbox")));

        _vm.RenameFolderCommand.Execute(null);
        inbox.EditName = "Inbox"; // unchanged: nothing to do
        Assert.True(await _vm.CommitEditAsync());
        Assert.Null(_vm.EditingFolder);

        _vm.RenameFolderCommand.Execute(null);
        inbox.EditName = "Holiday";
        Assert.True(await _vm.CommitEditAsync());
        Assert.True(Directory.Exists(_temp.PathOf("Photos/Holiday")));
        Assert.Equal("Photos/Holiday", _vm.SelectedFolder?.DisplayPath);
    }

    [UiFact]
    public async Task Selecting_the_new_row_keeps_its_parent_selected()
    {
        await OpenAsync();
        var inbox = _vm.SelectedFolder!;
        _vm.NewFolderCommand.Execute(null);

        _vm.SelectedFolder = _vm.EditingFolder;

        Assert.Same(inbox, _vm.SelectedFolder);
        Assert.Equal(8, _vm.Photos.Count);
    }

    // ---- Deleting folders: what is selected and focused afterwards --------------------------

    private SortFolderViewModel FolderNamed(string displayPath) => _vm.AllFolders.Single(f => f.DisplayPath == displayPath);

    private async Task DeleteFolderAsync(string displayPath)
    {
        _vm.SelectedFolder = FolderNamed(displayPath);
        await _vm.DeleteFolderCommand.ExecuteAsync(null);
        Assert.True(_vm.IsConfirmingDelete);
        await _vm.ConfirmDeleteCommand.ExecuteAsync(null);
    }

    [UiFact]
    public async Task After_deleting_a_folder_the_one_above_it_is_selected_and_open_folders_stay_open()
    {
        Directory.CreateDirectory(_temp.PathOf("Photos/Trips/2024/Rome"));
        Directory.CreateDirectory(_temp.PathOf("Photos/Trips/2024/Paris"));
        Directory.CreateDirectory(_temp.PathOf("Photos/Work"));
        await OpenAsync();
        _vm.ExpandAllCommand.Execute(null);
        var focusRequests = 0;
        _vm.FocusTreeRequested += () => focusRequests++;

        // Rows: Photos, Inbox, Trips, 2024, Paris, Rome, Work. Above Work is Rome (inside open folders).
        await DeleteFolderAsync("Photos/Work");
        Assert.Equal("Photos/Trips/2024/Rome", _vm.SelectedFolder?.DisplayPath);
        Assert.True(FolderNamed("Photos/Trips").IsExpanded);
        Assert.True(FolderNamed("Photos/Trips/2024").IsExpanded);
        Assert.Equal(1, focusRequests);

        // The first folder in its parent: its parent is above it.
        await DeleteFolderAsync("Photos/Trips/2024/Paris");
        Assert.Equal("Photos/Trips/2024", _vm.SelectedFolder?.DisplayPath);
        Assert.Equal(2, focusRequests);
    }

    [UiFact]
    public async Task Cancelling_the_delete_question_gives_the_focus_back_to_the_tree()
    {
        await OpenAsync();
        var focusRequests = 0;
        _vm.FocusTreeRequested += () => focusRequests++;
        await _vm.DeleteFolderCommand.ExecuteAsync(null);

        _vm.CancelDeleteCommand.Execute(null);

        Assert.False(_vm.IsConfirmingDelete);
        Assert.Equal(1, focusRequests);
        Assert.True(Directory.Exists(_temp.PathOf("Photos/Inbox")));
    }

    [UiFact]
    public async Task Open_folders_stay_open_after_a_rename()
    {
        Directory.CreateDirectory(_temp.PathOf("Photos/Trips/2024/Rome"));
        await OpenAsync();
        _vm.ExpandAllCommand.Execute(null);

        _vm.SelectedFolder = FolderNamed("Photos/Trips");
        _vm.RenameFolderCommand.Execute(null);
        _vm.EditingFolder!.EditName = "Travel";
        Assert.True(await _vm.CommitEditAsync());

        Assert.True(FolderNamed("Photos/Travel").IsExpanded);
        Assert.True(FolderNamed("Photos/Travel/2024").IsExpanded);
        Assert.Equal("Photos/Travel", _vm.SelectedFolder?.DisplayPath);
    }

    // ---- Dragging folders ---------------------------------------------------------------------

    [UiFact]
    public async Task A_dropped_folder_moves_into_the_target_and_stays_selected()
    {
        Directory.CreateDirectory(_temp.PathOf("Photos/Trips/2024"));
        await OpenAsync();
        _vm.ExpandAllCommand.Execute(null);
        var focusRequests = 0;
        _vm.FocusTreeRequested += () => focusRequests++;
        var inbox = FolderNamed("Photos/Inbox");
        var year = FolderNamed("Photos/Trips/2024");

        Assert.True(_vm.CanDropFolderOn(inbox, year));
        _vm.ShowFolderDropTarget(inbox, year);
        Assert.True(year.IsDropTarget);

        await _vm.DropFolderAsync(inbox, year);

        Assert.True(File.Exists(_temp.PathOf("Photos/Trips/2024/Inbox/IMG_0.jpg")));
        Assert.False(Directory.Exists(_temp.PathOf("Photos/Inbox")));
        Assert.Equal("Photos/Trips/2024/Inbox", _vm.SelectedFolder?.DisplayPath);
        Assert.Equal(8, FolderNamed("Photos/Trips/2024/Inbox").PhotoCount);
        Assert.True(FolderNamed("Photos/Trips").IsExpanded);
        Assert.True(FolderNamed("Photos/Trips/2024").IsExpanded);
        Assert.False(FolderNamed("Photos/Trips/2024").IsDropTarget);
        Assert.Equal("Moved \"Inbox\" into \"Photos/Trips/2024\".", _vm.StatusText);
        Assert.Equal(1, focusRequests);

        // And back out, onto the photo folder (once its photos are read: reading them keeps the folder open on Windows).
        await _vm.PhotosTask;
        await _vm.DropFolderAsync(FolderNamed("Photos/Trips/2024/Inbox"), _vm.Folders.First(f => !f.IsSpecial));
        Assert.True(Directory.Exists(_temp.PathOf("Photos/Inbox")));
    }

    [UiFact]
    public async Task Folders_cannot_be_dropped_into_themselves_and_the_photo_folder_cannot_be_dragged()
    {
        Directory.CreateDirectory(_temp.PathOf("Photos/Inbox/Sub"));
        await OpenAsync();
        var root = _vm.Folders.First(f => !f.IsSpecial);
        var inbox = FolderNamed("Photos/Inbox");
        var sub = FolderNamed("Photos/Inbox/Sub");

        Assert.False(_vm.CanDropFolderOn(inbox, inbox));
        Assert.False(_vm.CanDropFolderOn(inbox, sub));
        Assert.False(_vm.CanDropFolderOn(inbox, root)); // already there
        Assert.False(_vm.CanDropFolderOn(root, inbox));

        await _vm.DropFolderAsync(inbox, sub);
        Assert.True(Directory.Exists(_temp.PathOf("Photos/Inbox/Sub")));
        Assert.StartsWith("\"Inbox\" was not moved: A folder cannot be moved into itself", _vm.StatusText);
    }

    private sealed class Picker : IFolderPicker
    {
        public IReadOnlyList<string> Next { get; set; } = [];

        public Task<FolderPickResult> PickFoldersAsync(string title, bool allowMultiple) =>
            Task.FromResult(new FolderPickResult(Next, 0));
    }

    private sealed class Settings : ISettingsStore
    {
        private readonly Dictionary<string, string> _values = [];

        public string? GetSetting(string key) => _values.GetValueOrDefault(key);

        public void SetSetting(string key, string value) => _values[key] = value;
    }
}
