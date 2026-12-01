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
        await _vm.ChangeLibraryCommand.ExecuteAsync(null);
        _vm.SelectedFolder = _vm.AllFolders.Single(f => f.Name == "Inbox");
        for (var i = 0; i < 100 && _vm.Photos.Count < 8; i++)
        {
            await Task.Delay(10);
        }

        Assert.Equal(8, _vm.Photos.Count);
    }

    private SortPhotoViewModel Photo(int i) => _vm.Photos[i];

    private int[] Selected() => _vm.Photos.Select((p, i) => (p, i)).Where(x => x.p.IsSelected).Select(x => x.i).ToArray();

    [Fact]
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

    [Fact]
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

    [Fact]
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

    [Fact]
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

    [Fact]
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

    [Fact]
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
    }

    [Fact]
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

    [Fact]
    public async Task Without_a_trash_photos_cannot_be_deleted()
    {
        var picker = new Picker { Next = [_temp.PathOf("Photos")] };
        var vm = new SortViewModel(new PhotoSorter(), picker, new ThumbnailLoader(), new Settings());
        await vm.ChangeLibraryCommand.ExecuteAsync(null);
        vm.SelectedFolder = vm.AllFolders.Single(f => f.Name == "Inbox");
        for (var i = 0; i < 100 && vm.Photos.Count < 8; i++)
        {
            await Task.Delay(10);
        }

        vm.SelectAllCommand.Execute(null);
        Assert.Equal("8 of 8 selected", vm.SelectionText);
        Assert.False(vm.DeletePhotosCommand.CanExecute(null));
    }

    [Fact]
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
        Assert.True(_vm.Folders.Single().IsExpanded);
        Assert.False(trips.IsExpanded);
        Assert.False(year.IsExpanded);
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
