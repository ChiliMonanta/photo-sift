using PhotoSift.Core;
using PhotoSift.Core.Sorting;
using PhotoSift.Desktop.Services;
using PhotoSift.Desktop.ViewModels;

namespace PhotoSift.Tests;

/// <summary>
/// What Organize shows, each part optional: an Inbox, any number of photo folders, and the Drive folder. Settings
/// from the version with one photo folder are kept; removing a part never changes a file.
/// </summary>
public sealed class OrganizeSourcesTests : IDisposable
{
    private readonly TempFolder _temp = new();
    private readonly Settings _settings = new();
    private readonly Picker _picker = new();
    private string? _importDestination;

    public OrganizeSourcesTests()
    {
        _temp.WriteImage("Inbox/IMG_1.jpg", seed: 1);
        _temp.WriteImage("Inbox/DCIM/IMG_2.jpg", seed: 2);
        Directory.CreateDirectory(_temp.PathOf("Photos/2024"));
        Directory.CreateDirectory(_temp.PathOf("Archive/Travel"));
        _importDestination = _temp.PathOf("Inbox");
    }

    public void Dispose() => _temp.Dispose();

    private async Task<SortViewModel> OpenAsync()
    {
        var vm = new SortViewModel(new PhotoSorter(trash: new FakeTrashService()), _picker, new ThumbnailLoader(), _settings,
            inboxFolder: () => _importDestination);
        await vm.InitializeAsync();
        await vm.PhotosTask;
        return vm;
    }

    private static async Task AddPhotoFolderAsync(SortViewModel vm, Picker picker, string path)
    {
        picker.Next = [path];
        await vm.AddPhotoFolderCommand.ExecuteAsync(null);
        await vm.PhotosTask;
    }

    private static SortFolderViewModel Folder(SortViewModel vm, string displayPath) => vm.AllFolders.Single(f => f.DisplayPath == displayPath);

    private static SortFolderViewModel Root(SortViewModel vm, string name) => vm.Folders.Single(f => f.Parent is null && f.Name == name);

    [UiFact]
    public async Task The_photo_folder_of_the_version_with_one_is_the_first_photo_folder_and_keeps_its_favorites()
    {
        _settings.Values["sort.library"] = _temp.PathOf("Photos");
        _settings.Values["sort.favorites:" + _temp.PathOf("Photos")] = """["2024"]""";

        var vm = await OpenAsync();

        Assert.Equal([_temp.PathOf("Photos")], vm.PhotoFolders);
        Assert.Equal(_temp.PathOf("Photos"), vm.Scope);
        Assert.Equal(["Inbox", "Outbox", "Photos"], vm.Folders.Select(f => f.Name));
        Assert.Equal(Folder(vm, "Photos/2024"), vm.Favorites.Single().Folder);
    }

    [UiFact]
    public async Task Nothing_added_says_how_to_start()
    {
        _importDestination = null;

        var vm = await OpenAsync();

        Assert.True(vm.IsEmpty);
        Assert.DoesNotContain(vm.Folders, f => !f.IsSpecial);
        Assert.Contains("+ Add", vm.StatusText);
    }

    [UiFact]
    public async Task Several_photo_folders_are_shown_each_with_its_folders_and_photos_are_moved_into_either()
    {
        var vm = await OpenAsync();
        await AddPhotoFolderAsync(vm, _picker, _temp.PathOf("Photos"));
        await AddPhotoFolderAsync(vm, _picker, _temp.PathOf("Archive"));

        Assert.Equal(["Inbox", "Outbox", "Photos", "Archive"], vm.Folders.Select(f => f.Name));
        Assert.Contains(vm.AllFolders, f => f.DisplayPath == "Archive/Travel");
        Assert.True(Root(vm, "Archive").IsSource);

        vm.SelectedFolder = vm.Inbox;
        await vm.PhotosTask;
        await vm.DropAsync(Folder(vm, "Photos/2024"), [vm.Photos.Single(p => p.FileName == "IMG_1.jpg")]);
        await vm.DropAsync(Folder(vm, "Archive/Travel"), [vm.Photos.Single(p => p.FileName == "IMG_2.jpg")]);
        await vm.RunQueueAsync();

        Assert.True(File.Exists(_temp.PathOf("Photos/2024/IMG_1.jpg")));
        Assert.True(File.Exists(_temp.PathOf("Archive/Travel/IMG_2.jpg")));

        var again = await OpenAsync(); // remembered
        Assert.Equal([_temp.PathOf("Photos"), _temp.PathOf("Archive")], again.PhotoFolders);
    }

    [UiFact]
    public async Task A_folder_inside_a_photo_folder_or_holding_one_is_not_added()
    {
        var vm = await OpenAsync();
        await AddPhotoFolderAsync(vm, _picker, _temp.PathOf("Photos"));

        await AddPhotoFolderAsync(vm, _picker, _temp.PathOf("Photos/2024"));
        Assert.Contains("inside the photo folder", vm.StatusText);

        await AddPhotoFolderAsync(vm, _picker, _temp.PathOf("Photos"));
        Assert.Contains("already a photo folder", vm.StatusText);

        await AddPhotoFolderAsync(vm, _picker, _temp.Root);
        Assert.Contains("holds the photo folder", vm.StatusText);
        Assert.Single(vm.PhotoFolders);
    }

    [UiFact]
    public async Task The_Inbox_can_be_removed_and_added_again_without_changing_a_file()
    {
        var vm = await OpenAsync();
        await AddPhotoFolderAsync(vm, _picker, _temp.PathOf("Photos"));

        await vm.RemoveSourceCommand.ExecuteAsync(vm.Inbox);

        Assert.Null(vm.Inbox);
        Assert.False(vm.HasInboxFolder);
        Assert.True(File.Exists(_temp.PathOf("Inbox/IMG_1.jpg")));
        Assert.Null((await OpenAsync()).Inbox); // remembered

        _picker.Next = [_temp.PathOf("Inbox")];
        await vm.AddInboxCommand.ExecuteAsync(null);

        Assert.Equal(2, vm.Inbox!.PhotoCount);
    }

    [UiFact]
    public async Task An_Inbox_that_is_set_but_not_shown_can_still_be_chosen_with_Add()
    {
        _importDestination = _temp.PathOf("Not imported yet"); // the import folder before the first import
        var vm = await OpenAsync();
        Assert.Null(vm.Inbox);
        Assert.True(vm.CanAddInbox);

        _picker.Next = [_temp.PathOf("Inbox")];
        await vm.AddInboxCommand.ExecuteAsync(null);

        Assert.Equal(2, vm.Inbox!.PhotoCount);
        Assert.False(vm.CanAddInbox);
    }

    [UiFact]
    public async Task An_Inbox_that_is_a_photo_folder_can_be_changed_with_Add()
    {
        var vm = await OpenAsync();
        await AddPhotoFolderAsync(vm, _picker, _temp.PathOf("Inbox"));
        Assert.Null(vm.Inbox);
        Assert.True(vm.CanAddInbox);

        _picker.Next = [_temp.PathOf("Archive")];
        await vm.AddInboxCommand.ExecuteAsync(null);

        Assert.NotNull(vm.Inbox);
    }

    [UiFact]
    public async Task A_removed_photo_folder_leaves_its_files_and_its_favorites_come_back_with_it()
    {
        var vm = await OpenAsync();
        await AddPhotoFolderAsync(vm, _picker, _temp.PathOf("Photos"));
        await AddPhotoFolderAsync(vm, _picker, _temp.PathOf("Archive"));
        vm.SelectedFolder = Folder(vm, "Archive/Travel");
        vm.AddFavoriteCommand.Execute(null);

        await vm.RemoveSourceCommand.ExecuteAsync(Root(vm, "Archive"));

        Assert.Equal([_temp.PathOf("Photos")], vm.PhotoFolders);
        Assert.DoesNotContain(vm.Folders, f => f.Name == "Archive");
        Assert.True(Directory.Exists(_temp.PathOf("Archive/Travel")));
        Assert.True(vm.Favorites.Single().IsMissing);

        await AddPhotoFolderAsync(vm, _picker, _temp.PathOf("Archive"));
        Assert.Equal(Folder(vm, "Archive/Travel"), vm.Favorites.Single().Folder);
    }

    [UiFact]
    public async Task A_photo_folder_can_be_changed_to_another_folder()
    {
        var vm = await OpenAsync();
        await AddPhotoFolderAsync(vm, _picker, _temp.PathOf("Photos"));

        _picker.Next = [_temp.PathOf("Archive")];
        await vm.ChangeSourceCommand.ExecuteAsync(Root(vm, "Photos"));

        Assert.Equal([_temp.PathOf("Archive")], vm.PhotoFolders);
        Assert.Equal(["Inbox", "Outbox", "Archive"], vm.Folders.Select(f => f.Name));
    }

    private sealed class Picker : IFolderPicker
    {
        public IReadOnlyList<string> Next { get; set; } = [];

        public Task<FolderPickResult> PickFoldersAsync(string title, bool allowMultiple) => Task.FromResult(new FolderPickResult(Next, 0));
    }

    private sealed class Settings : ISettingsStore
    {
        public Dictionary<string, string> Values { get; } = [];

        public string? GetSetting(string key) => Values.GetValueOrDefault(key);

        public void SetSetting(string key, string value) => Values[key] = value;
    }
}
