using PhotoSift.Core;
using PhotoSift.Core.Sorting;
using PhotoSift.Desktop.Services;
using PhotoSift.Desktop.ViewModels;

namespace PhotoSift.Tests;

/// <summary>
/// The folder tiles in Organize's photo grid: a photo folder (and a folder in it) shows its subfolders before its
/// photos; the Inbox and the Outbox show photos only. Tiles open on a double-click (the tree follows), Up goes back,
/// they are selected like photos, and several can be dragged onto a folder at once.
/// </summary>
public sealed class FolderTilesTests : IDisposable
{
    private readonly TempFolder _temp = new();
    private readonly SettingsDatabase _settings;
    private readonly Picker _picker = new();

    public FolderTilesTests()
    {
        _settings = new SettingsDatabase(_temp.PathOf("settings.db"));
        _temp.WriteImage("Inbox/IMG_1.jpg", seed: 1);
        _temp.WriteImage("Photos/2024/Summer/beach.jpg", seed: 2);
        _temp.WriteImage("Photos/2024/Rome/forum.jpg", seed: 3);
        _temp.WriteImage("Photos/2024/Kids/park.jpg", seed: 4);
        _temp.WriteImage("Photos/2024/top.jpg", seed: 5);
        Directory.CreateDirectory(_temp.PathOf("Photos/Archive"));
    }

    public void Dispose()
    {
        _settings.Dispose();
        _temp.Dispose();
    }

    private async Task<SortViewModel> OpenAsync()
    {
        var vm = new SortViewModel(new PhotoSorter(trash: new FakeTrashService()), _picker, new ThumbnailLoader(), _settings,
            inboxFolder: () => _temp.PathOf("Inbox"));
        await vm.InitializeAsync();
        await vm.PhotosTask;
        _picker.Next = [_temp.PathOf("Photos")];
        await vm.AddPhotoFolderCommand.ExecuteAsync(null);
        await vm.PhotosTask;
        return vm;
    }

    private static IEnumerable<SortFolderViewModel> Walk(SortFolderViewModel f) => f.Children.SelectMany(Walk).Prepend(f);

    private static SortFolderViewModel Folder(SortViewModel vm, string name) =>
        vm.Folders.SelectMany(Walk).First(f => !f.IsSpecial && f.Name == name);

    private static async Task ShowAsync(SortViewModel vm, SortFolderViewModel folder)
    {
        vm.SelectedFolder = folder;
        await vm.PhotosTask;
    }

    [UiFact]
    public async Task A_photo_folder_shows_its_folders_as_tiles_and_the_Inbox_and_the_Outbox_do_not()
    {
        var vm = await OpenAsync();

        await ShowAsync(vm, vm.Inbox!);
        Assert.False(vm.ShowsFolderTiles);
        Assert.False(vm.HasParentFolder);

        await ShowAsync(vm, vm.OutboxFolder!);
        Assert.False(vm.ShowsFolderTiles);

        await ShowAsync(vm, Folder(vm, "2024"));
        Assert.True(vm.ShowsFolderTiles);
        Assert.Equal(["Kids", "Rome", "Summer"], vm.SelectedFolder!.Children.Select(f => f.Name));
        Assert.Equal("top.jpg", Assert.Single(vm.Photos).FileName); // the photos after the folders, only its own
    }

    [UiFact]
    public async Task A_tile_opens_its_folder_with_the_tree_open_above_it_and_Up_goes_back_with_it_selected()
    {
        var vm = await OpenAsync();
        var photos = Folder(vm, "Photos");
        await ShowAsync(vm, photos);
        var y2024 = Folder(vm, "2024");
        y2024.IsExpanded = false;

        vm.OpenFolderTile(y2024);
        await vm.PhotosTask;
        var summer = Folder(vm, "Summer");
        vm.OpenFolderTile(summer);
        await vm.PhotosTask;

        Assert.Same(summer, vm.SelectedFolder);
        Assert.True(y2024.IsExpanded);
        Assert.Equal("beach.jpg", Assert.Single(vm.Photos).FileName);
        Assert.Equal("↑ 2024", vm.UpText);

        vm.GoUpCommand.Execute(null);
        await vm.PhotosTask;

        Assert.Same(y2024, vm.SelectedFolder);
        Assert.Equal([summer], vm.SelectedFolderTiles);

        vm.GoUpCommand.Execute(null);
        await vm.PhotosTask;
        Assert.Same(photos, vm.SelectedFolder);
        Assert.False(vm.GoUpCommand.CanExecute(null)); // a photo folder is the top
    }

    [UiFact]
    public async Task Tiles_are_selected_like_photos_and_a_photo_click_clears_them()
    {
        var vm = await OpenAsync();
        await ShowAsync(vm, Folder(vm, "2024"));
        var (kids, rome, summer) = (Folder(vm, "Kids"), Folder(vm, "Rome"), Folder(vm, "Summer"));
        vm.ClickPhoto(vm.Photos[0], ctrl: false, shift: false);

        vm.ClickFolderTile(kids, ctrl: false, shift: false);
        Assert.Equal([kids], vm.SelectedFolderTiles);
        Assert.DoesNotContain(vm.Photos, p => p.IsSelected); // the folder, not the photo

        vm.ClickFolderTile(summer, ctrl: false, shift: true);
        Assert.Equal([kids, rome, summer], vm.SelectedFolderTiles);

        vm.ClickFolderTile(rome, ctrl: true, shift: false);
        Assert.Equal([kids, summer], vm.SelectedFolderTiles);

        vm.ClickPhoto(vm.Photos[0], ctrl: false, shift: false);
        Assert.Empty(vm.SelectedFolderTiles);
        Assert.True(vm.Photos[0].IsSelected);
    }

    [UiFact]
    public async Task Several_tiles_dropped_on_a_folder_on_this_computer_are_moved_into_it_and_the_grid_stays()
    {
        var vm = await OpenAsync();
        await ShowAsync(vm, Folder(vm, "2024"));
        vm.ClickFolderTile(Folder(vm, "Kids"), ctrl: false, shift: false);
        vm.ClickFolderTile(Folder(vm, "Rome"), ctrl: true, shift: false);

        var dragged = vm.StartFolderTileDrag(Folder(vm, "Rome"));
        Assert.False(vm.CanDropFoldersOn(dragged, Folder(vm, "Rome"))); // not into one of them
        Assert.True(vm.CanDropFoldersOn(dragged, Folder(vm, "Summer")));
        await vm.DropFoldersAsync(dragged, Folder(vm, "Summer"), fromGrid: true);

        Assert.True(File.Exists(_temp.PathOf("Photos/2024/Summer/Kids/park.jpg")));
        Assert.True(File.Exists(_temp.PathOf("Photos/2024/Summer/Rome/forum.jpg")));
        Assert.Equal("2024", vm.SelectedFolder!.Name); // still in 2024
        Assert.Equal(["Summer"], vm.SelectedFolder.Children.Select(f => f.Name));
    }

    [UiFact]
    public async Task Folders_and_photos_selected_together_are_dropped_together()
    {
        var vm = await OpenAsync();
        await ShowAsync(vm, Folder(vm, "2024"));
        vm.ClickFolderTile(Folder(vm, "Kids"), ctrl: false, shift: false);
        vm.ClickPhoto(vm.Photos.Single(p => p.FileName == "top.jpg"), ctrl: true, shift: false);
        var archive = Folder(vm, "Archive");

        Assert.Equal([Folder(vm, "Kids")], vm.DraggableSelectedTiles);
        Assert.Equal(["top.jpg"], vm.SelectedPhotos.Select(p => p.FileName));
        Assert.True(vm.CanDropSelectionOn(vm.DraggableSelectedTiles, vm.SelectedPhotos, archive));
        await vm.DropSelectionAsync(vm.DraggableSelectedTiles, vm.SelectedPhotos, archive, fromGrid: true);

        Assert.True(File.Exists(_temp.PathOf("Photos/Archive/Kids/park.jpg"))); // the folder is moved now
        Assert.Equal(1, Folder(vm, "Archive").WaitingCount); // the photo is queued, as when dragged alone
        Assert.Equal("2024", vm.SelectedFolder!.Name);
    }

    private sealed class Picker : IFolderPicker
    {
        public IReadOnlyList<string> Next { get; set; } = [];

        public Task<FolderPickResult> PickFoldersAsync(string title, bool allowMultiple) => Task.FromResult(new FolderPickResult(Next, 0));
    }
}
