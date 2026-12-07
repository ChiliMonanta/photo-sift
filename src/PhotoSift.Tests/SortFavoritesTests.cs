using PhotoSift.Core;
using PhotoSift.Core.Sorting;
using PhotoSift.Desktop.Services;
using PhotoSift.Desktop.ViewModels;

namespace PhotoSift.Tests;

/// <summary>Favorite folders in Sort photos: shortcuts to drop photos on or move them to with Ctrl+1 … 9.</summary>
public sealed class SortFavoritesTests : IDisposable
{
    private readonly TempFolder _temp = new();
    private readonly Picker _picker = new();
    private readonly Settings _settings = new();

    public SortFavoritesTests()
    {
        _temp.WriteImage("Photos/Inbox/IMG_1.jpg", seed: 1);
        _temp.WriteImage("Photos/Inbox/IMG_2.jpg", seed: 2);
        _temp.WriteImage("Photos/Inbox/IMG_3.jpg", seed: 3);
        Directory.CreateDirectory(_temp.PathOf("Photos/2024/Summer"));
        Directory.CreateDirectory(_temp.PathOf("Photos/2025/Summer"));
        Directory.CreateDirectory(_temp.PathOf("Photos/Kids"));
    }

    public void Dispose() => _temp.Dispose();

    [UiFact]
    public async Task Folders_are_added_to_favorites_numbered_and_remembered()
    {
        var vm = await OpenAsync();
        AddFavorite(vm, "Photos/Kids");
        AddFavorite(vm, "Photos/Inbox");

        Assert.Equal(["Kids", "Inbox"], vm.Favorites.Select(f => f.Label));
        Assert.Equal([1, 2], vm.Favorites.Select(f => f.Number));
        Assert.Equal(Folder(vm, "Photos/Kids"), vm.Favorites[0].Folder);
        Assert.StartsWith("Added \"Photos/Inbox\" to favorites.", vm.StatusText);
        Assert.False(vm.AddFavoriteCommand.CanExecute(null)); // Inbox is selected and already a favorite
        Assert.True(vm.IsSelectedFolderFavorite);

        var again = new SortViewModel(new PhotoSorter(), _picker, new ThumbnailLoader(), _settings);
        await again.InitializeAsync();

        Assert.Equal(["Kids", "Inbox"], again.Favorites.Select(f => f.Label));
        Assert.All(again.Favorites, f => Assert.False(f.IsMissing));
    }

    [UiFact]
    public async Task The_star_in_the_tree_adds_and_removes_a_favorite_without_selecting_the_folder()
    {
        var vm = await OpenAsync();
        var inbox = Folder(vm, "Photos/Inbox");
        var kids = Folder(vm, "Photos/Kids");
        vm.SelectedFolder = inbox;
        Assert.True(inbox.IsCurrent);
        Assert.False(kids.IsCurrent);
        Assert.Equal("☆", kids.Star);

        vm.ToggleFavorite(kids);

        Assert.Same(inbox, vm.SelectedFolder);
        Assert.True(kids.IsFavorite);
        Assert.Equal("★", kids.Star);
        Assert.Equal(["Kids"], vm.Favorites.Select(f => f.Label));

        vm.ToggleFavorite(kids);
        Assert.False(kids.IsFavorite);
        Assert.Empty(vm.Favorites);
        Assert.True(Directory.Exists(kids.Path));
    }

    [UiFact]
    public async Task Stars_stay_filled_after_the_tree_is_read_again_and_follow_the_list()
    {
        var vm = await OpenAsync();
        vm.ToggleFavorite(Folder(vm, "Photos/Kids"));
        await vm.RefreshCommand.ExecuteAsync(null);

        Assert.True(Folder(vm, "Photos/Kids").IsFavorite);
        Assert.False(Folder(vm, "Photos/Inbox").IsFavorite);

        vm.RemoveFavorite(vm.Favorites[0]);
        Assert.False(Folder(vm, "Photos/Kids").IsFavorite);
    }

    [UiFact]
    public async Task Ctrl_number_moves_the_selected_photos_to_that_favorite_and_can_be_undone()
    {
        var vm = await OpenAsync();
        AddFavorite(vm, "Photos/Kids");
        await SelectFolderAsync(vm, Folder(vm, "Photos/Inbox"));
        vm.ClickPhoto(vm.Photos[0], ctrl: false, shift: false);
        vm.ClickPhoto(vm.Photos[2], ctrl: true, shift: false);

        await vm.MoveToFavoriteAsync(1);

        Assert.Equal(["IMG_2.jpg"], vm.Photos.Select(p => p.FileName)); // sorted: they left the folder
        Assert.Equal("Queued 2 photo(s) for \"Photos/Kids\". Nothing is moved until you run the queue.", vm.StatusText);
        Assert.False(File.Exists(_temp.PathOf("Photos/Kids/IMG_1.jpg")));

        await vm.RunQueueAsync();

        Assert.True(File.Exists(_temp.PathOf("Photos/Kids/IMG_1.jpg")));
        Assert.True(File.Exists(_temp.PathOf("Photos/Kids/IMG_3.jpg")));
        Assert.Equal(2, vm.Favorites[0].Folder!.PhotoCount);
        Assert.Equal("Moved 2 photo(s) into their folders.", vm.StatusText);

        await vm.UndoCommand.ExecuteAsync(null);
        Assert.True(File.Exists(_temp.PathOf("Photos/Inbox/IMG_1.jpg")));
    }

    [UiFact]
    public async Task Ctrl_number_can_be_pressed_again_for_the_next_photo()
    {
        var vm = await OpenAsync();
        AddFavorite(vm, "Photos/Kids");
        await SelectFolderAsync(vm, Folder(vm, "Photos/Inbox"));
        vm.ClickPhoto(vm.Photos[0], ctrl: false, shift: false);

        await vm.MoveToFavoriteAsync(1);
        Assert.Equal(["IMG_2.jpg"], vm.Photos.Where(p => p.IsSelected).Select(p => p.FileName));
        await vm.MoveToFavoriteAsync(1);

        Assert.Equal(["IMG_3.jpg"], vm.Photos.Select(p => p.FileName));
        Assert.True(vm.Photos[0].IsSelected);

        await vm.RunQueueAsync();
        Assert.True(File.Exists(_temp.PathOf("Photos/Kids/IMG_1.jpg")));
        Assert.True(File.Exists(_temp.PathOf("Photos/Kids/IMG_2.jpg")));
    }

    [UiFact]
    public async Task Ctrl_number_explains_when_nothing_can_be_moved()
    {
        var vm = await OpenAsync();
        AddFavorite(vm, "Photos/Inbox");
        await SelectFolderAsync(vm, Folder(vm, "Photos/Inbox"));

        await vm.MoveToFavoriteAsync(2);
        Assert.Equal("There is no favorite 2. Right-click a folder and choose Add to favorites.", vm.StatusText);

        await vm.MoveToFavoriteAsync(1);
        Assert.StartsWith("Select photos first, then press", vm.StatusText);

        vm.SelectAllCommand.Execute(null);
        await vm.MoveToFavoriteAsync(1);
        Assert.Equal("The photos are already in \"Photos/Inbox\".", vm.StatusText);
        Assert.Equal(3, vm.Photos.Count);
    }

    [UiFact]
    public async Task Dropping_photos_on_a_favorite_moves_them_into_its_folder()
    {
        var vm = await OpenAsync();
        AddFavorite(vm, "Photos/Kids");
        await SelectFolderAsync(vm, Folder(vm, "Photos/Inbox"));

        var favorite = vm.Favorites[0];
        Assert.True(vm.CanDropOn(favorite.Folder));
        await vm.DropAsync(favorite.Folder!, vm.StartDrag(vm.Photos[1]));
        await vm.RunQueueAsync();

        Assert.True(File.Exists(_temp.PathOf("Photos/Kids/IMG_2.jpg")));
    }

    [UiFact]
    public async Task Removing_a_favorite_leaves_the_folder_alone()
    {
        var vm = await OpenAsync();
        AddFavorite(vm, "Photos/Inbox");

        vm.RemoveSelectedFavoriteCommand.Execute(null);

        Assert.Empty(vm.Favorites);
        Assert.True(Directory.Exists(_temp.PathOf("Photos/Inbox")));
        Assert.Equal(3, Directory.GetFiles(_temp.PathOf("Photos/Inbox")).Length);
        Assert.Equal("Removed \"Inbox\" from favorites. The folder itself is not changed.", vm.StatusText);
        Assert.True(vm.AddFavoriteCommand.CanExecute(null));

        var again = new SortViewModel(new PhotoSorter(), _picker, new ThumbnailLoader(), _settings);
        Assert.Empty(again.Favorites);
    }

    [UiFact]
    public async Task Favorites_with_the_same_name_show_their_parent_folder()
    {
        var vm = await OpenAsync();
        AddFavorite(vm, "Photos/2024/Summer");
        AddFavorite(vm, "Photos/Kids");
        AddFavorite(vm, "Photos/2025/Summer");

        Assert.Equal(["2024/Summer", "Kids", "2025/Summer"], vm.Favorites.Select(f => f.Label));
    }

    [UiFact]
    public async Task A_favorite_follows_its_folder_when_it_is_renamed_or_moved_in_PhotoSift()
    {
        var vm = await OpenAsync();
        AddFavorite(vm, "Photos/2024/Summer");

        vm.SelectedFolder = Folder(vm, "Photos/2024");
        await vm.PhotosTask; // the photos load in the background; Windows cannot rename a folder being read
        vm.RenameFolderCommand.Execute(null);
        vm.EditingFolder!.EditName = "Year 2024";
        Assert.True(await vm.CommitEditAsync());
        Assert.Equal(Folder(vm, "Photos/Year 2024/Summer"), vm.Favorites[0].Folder);
        await vm.PhotosTask;

        await vm.DropFolderAsync(Folder(vm, "Photos/Year 2024/Summer"), Folder(vm, "Photos/Kids"));
        Assert.Equal(Folder(vm, "Photos/Kids/Summer"), vm.Favorites[0].Folder);

        var again = new SortViewModel(new PhotoSorter(), _picker, new ThumbnailLoader(), _settings);
        await again.InitializeAsync();
        Assert.Equal(Folder(again, "Photos/Kids/Summer"), again.Favorites.Single().Folder);
    }

    [UiFact]
    public async Task Deleting_a_folder_in_PhotoSift_removes_its_favorites()
    {
        var trash = new FakeTrashService();
        var vm = new SortViewModel(new PhotoSorter(trash: trash), _picker, new ThumbnailLoader(), _settings);
        _picker.Next = [_temp.PathOf("Photos")];
        await vm.AddPhotoFolderCommand.ExecuteAsync(null);
        AddFavorite(vm, "Photos/2024/Summer");
        AddFavorite(vm, "Photos/Kids");

        vm.SelectedFolder = Folder(vm, "Photos/2024");
        await vm.DeleteFolderCommand.ExecuteAsync(null);
        await vm.ConfirmDeleteCommand.ExecuteAsync(null);

        Assert.Equal([_temp.PathOf("Photos/2024")], trash.Trashed);
        Assert.Equal(["Kids"], vm.Favorites.Select(f => f.Label));
        Assert.Equal(1, vm.Favorites[0].Number);
    }

    [UiFact]
    public async Task A_favorite_whose_folder_is_gone_is_shown_as_missing_until_it_is_back()
    {
        var vm = await OpenAsync();
        AddFavorite(vm, "Photos/Kids");
        Directory.Delete(_temp.PathOf("Photos/Kids"));

        await vm.RefreshCommand.ExecuteAsync(null);
        var favorite = vm.Favorites.Single();
        Assert.True(favorite.IsMissing);

        await SelectFolderAsync(vm, Folder(vm, "Photos/Inbox"));
        vm.SelectAllCommand.Execute(null);
        await vm.MoveToFavoriteAsync(1);
        Assert.Equal("The folder of the favorite \"Kids\" is gone; nothing was moved.", vm.StatusText);
        Assert.Equal(3, vm.Photos.Count);

        Directory.CreateDirectory(_temp.PathOf("Photos/Kids"));
        await vm.RefreshCommand.ExecuteAsync(null);
        Assert.False(vm.Favorites.Single().IsMissing);
    }

    [UiFact]
    public async Task Clicking_a_favorite_shows_its_folder_and_marks_it_current()
    {
        var vm = await OpenAsync();
        AddFavorite(vm, "Photos/Inbox");
        vm.SelectedFolder = vm.Folders.First(f => !f.IsSpecial);
        Assert.False(vm.Favorites[0].IsCurrent);

        vm.OpenFavorite(vm.Favorites[0]);

        Assert.Equal("Photos/Inbox", vm.SelectedFolder?.DisplayPath);
        Assert.True(vm.Favorites[0].IsCurrent);
    }

    [UiFact]
    public async Task Favorites_of_another_photo_folder_are_kept_with_it()
    {
        Directory.CreateDirectory(_temp.PathOf("Other/Album"));
        var vm = await OpenAsync();
        AddFavorite(vm, "Photos/Kids");

        _picker.Next = [_temp.PathOf("Other")];
        await vm.AddPhotoFolderCommand.ExecuteAsync(null);
        AddFavorite(vm, "Other/Album");

        Assert.Equal(["Kids", "Album"], vm.Favorites.Select(f => f.Label));
        Assert.All(vm.Favorites, f => Assert.False(f.IsMissing));
    }

    [UiFact]
    public async Task Only_the_first_nine_favorites_have_a_shortcut()
    {
        for (var i = 1; i <= 10; i++)
        {
            Directory.CreateDirectory(_temp.PathOf($"Photos/Album {i:00}"));
        }

        var vm = await OpenAsync();
        for (var i = 1; i <= 10; i++)
        {
            AddFavorite(vm, $"Photos/Album {i:00}");
        }

        Assert.EndsWith("9", vm.Favorites[8].Shortcut);
        Assert.Equal(string.Empty, vm.Favorites[9].Shortcut);
    }

    [UiFact]
    public void A_damaged_favorites_setting_is_ignored()
    {
        _settings.Values["sort.library"] = _temp.PathOf("Photos");
        _settings.Values["sort.favorites:" + _temp.PathOf("Photos")] = "{not json";

        var vm = new SortViewModel(new PhotoSorter(), _picker, new ThumbnailLoader(), _settings);

        Assert.Empty(vm.Favorites);
    }

    private async Task<SortViewModel> OpenAsync()
    {
        var vm = new SortViewModel(new PhotoSorter(), _picker, new ThumbnailLoader(), _settings);
        _picker.Next = [_temp.PathOf("Photos")];
        await vm.AddPhotoFolderCommand.ExecuteAsync(null);
        return vm;
    }

    private static void AddFavorite(SortViewModel vm, string displayPath)
    {
        vm.SelectedFolder = Folder(vm, displayPath);
        Assert.True(vm.AddFavoriteCommand.CanExecute(null));
        vm.AddFavoriteCommand.Execute(null);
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

    private sealed class Picker : IFolderPicker
    {
        public IReadOnlyList<string> Next { get; set; } = [];

        public Task<FolderPickResult> PickFoldersAsync(string title, bool allowMultiple) =>
            Task.FromResult(new FolderPickResult(Next, 0));
    }

    private sealed class Settings : ISettingsStore
    {
        public Dictionary<string, string> Values { get; } = [];

        public string? GetSetting(string key) => Values.GetValueOrDefault(key);

        public void SetSetting(string key, string value) => Values[key] = value;
    }
}
