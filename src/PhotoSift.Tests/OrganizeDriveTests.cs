using System.Collections.Concurrent;
using System.Security.Cryptography;
using PhotoSift.Core;
using PhotoSift.Core.Caching;
using PhotoSift.Core.GoogleDrive;
using PhotoSift.Core.Hashing;
using PhotoSift.Core.Organize;
using PhotoSift.Core.Sorting;
using PhotoSift.Desktop.Services;
using PhotoSift.Desktop.ViewModels;

namespace PhotoSift.Tests;

/// <summary>
/// Organize, stage 2: the library paired with a Google Drive folder and compared by relative path and MD5.
/// Drive is a fake; the photos are generated in a temp folder.
/// </summary>
public sealed class OrganizeDriveTests : IDisposable
{
    private readonly TempFolder _temp = new();
    private readonly FakeDriveApi _api = new();
    private readonly FakeDriveSession _session;
    private readonly Settings _settings = new();
    private readonly MemoryHashCache _cache = new();
    private readonly string _photosId;
    private readonly string _summerId;
    private DriveFolderChoice? _choice;

    public OrganizeDriveTests()
    {
        _session = new FakeDriveSession(_api);

        // On this computer: Photos/{root.jpg, 2024/Summer/{beach.jpg, new.jpg}, 2025/Trips (empty)}.
        _temp.WriteImage("Photos/root.jpg", seed: 1);
        _temp.WriteImage("Photos/2024/Summer/beach.jpg", seed: 2);
        _temp.WriteImage("Photos/2024/Summer/new.jpg", seed: 3);
        Directory.CreateDirectory(_temp.PathOf("Photos/2025/Trips"));

        // In Drive: My Drive/Photos/{root.jpg, 2024/Summer/{beach.jpg, old.jpg}, 2023/Winter/ski.jpg, notes.txt}.
        _photosId = _api.AddFolder("Photos");
        _api.AddFile("root.jpg", _photosId, Md5Of("Photos/root.jpg"));
        _api.AddFile("notes.txt", _photosId, "notes", mimeType: "text/plain");
        var y2024 = _api.AddFolder("2024", _photosId);
        _summerId = _api.AddFolder("Summer", y2024);
        _api.AddFile("beach-renamed.jpg", _summerId, Md5Of("Photos/2024/Summer/beach.jpg"));
        _api.AddFile("old.jpg", _summerId, "0123456789abcdef0123456789abcdef");
        var y2023 = _api.AddFolder("2023", _photosId);
        var winter = _api.AddFolder("Winter", y2023);
        _api.AddFile("ski.jpg", winter, "fedcba9876543210fedcba9876543210");
    }

    public void Dispose() => _temp.Dispose();

    private string Md5Of(string relative) => Convert.ToHexStringLower(MD5.HashData(File.ReadAllBytes(_temp.PathOf(relative))));

    private async Task<SortViewModel> OpenAsync(bool pair = true)
    {
        _settings.Values["sort.library"] = _temp.PathOf("Photos");
        var vm = new SortViewModel(new PhotoSorter(_cache, new FakeTrashService()), new NoPicker(), new ThumbnailLoader(), _settings,
            drive: new OrganizeDrive(_session, _cache, new Md5FileHasher(), _ => Task.FromResult(_choice)));
        await vm.InitializeAsync();
        await vm.PhotosTask; // the photos load in the background, as on the UI thread
        await vm.DriveTask;
        if (pair)
        {
            _choice = new DriveFolderChoice(_api.Account.PermissionId, _photosId, "My Drive/Photos");
            await vm.ChangeDriveFolderCommand.ExecuteAsync(null);
            await vm.DriveTask;
        }

        return vm;
    }

    private static IEnumerable<SortFolderViewModel> Tree(SortViewModel vm) => vm.Folders.SelectMany(Walk);

    private static IEnumerable<SortFolderViewModel> Walk(SortFolderViewModel f) => f.Children.SelectMany(Walk).Prepend(f);

    private static SortFolderViewModel Folder(SortViewModel vm, string name) => Tree(vm).Single(f => f.Name == name);

    private static async Task SelectAsync(SortViewModel vm, SortFolderViewModel folder, int expected)
    {
        vm.SelectedFolder = folder;
        for (var i = 0; i < 200 && vm.Photos.Count < expected; i++)
        {
            await Task.Delay(10); // the photos load in the background
        }
    }

    // ---- Core ------------------------------------------------------------------------------

    [Fact]
    public async Task Listing_reads_all_subfolders_and_only_photos_and_videos()
    {
        var listing = await DriveListing.ReadAsync(_api, _photosId);

        Assert.Equal(["", "2023", "2023/Winter", "2024", "2024/Summer"], listing.Folders.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(["root.jpg"], listing.Folders[""].Files.Select(f => f.Name)); // not notes.txt
        Assert.Equal(2, listing.Folders["2024/summer"].Files.Count); // folders match ignoring case
    }

    [Fact]
    public async Task Comparing_matches_by_relative_path_and_contents()
    {
        var listing = await DriveListing.ReadAsync(_api, _photosId);

        var result = await DriveMirror.CompareAsync(_temp.PathOf("Photos"), null, listing, _cache, new Md5FileHasher());

        var summer = result.Get("2024/Summer")!;
        Assert.True(summer.InDrive);
        Assert.Equal(MirrorStatus.OnBoth, summer.Local.Single(f => f.Path.EndsWith("beach.jpg")).Status); // another name, same contents
        Assert.Equal(MirrorStatus.NotInDrive, summer.Local.Single(f => f.Path.EndsWith("new.jpg")).Status);
        Assert.Equal(["old.jpg"], summer.OnlyInDrive.Select(f => f.Name));
        Assert.False(result.Get("2025/Trips")!.InDrive); // created on upload
        Assert.False(result.Get("2023/Winter")!.OnComputer);
        Assert.Equal((1, 2, 2), (result.NotInDriveCount, result.OnBothCount, result.OnlyInDriveCount));
    }

    [Fact]
    public async Task Same_contents_in_another_folder_is_not_on_both()
    {
        _temp.WriteBytes("Photos/2025/Trips/copy.jpg", File.ReadAllBytes(_temp.PathOf("Photos/root.jpg")));
        var listing = await DriveListing.ReadAsync(_api, _photosId);

        var result = await DriveMirror.CompareAsync(_temp.PathOf("Photos"), null, listing, _cache, new Md5FileHasher());

        Assert.Equal(MirrorStatus.NotInDrive, result.Get("2025/Trips")!.Local.Single().Status);
    }

    [Fact]
    public async Task Comparing_again_uses_the_hash_cache_and_leaves_out_the_inbox()
    {
        _temp.WriteImage("Photos/Inbox/phone.jpg", seed: 9);
        var listing = await DriveListing.ReadAsync(_api, _photosId);
        await DriveMirror.CompareAsync(_temp.PathOf("Photos"), _temp.PathOf("Photos/Inbox"), listing, _cache, new Md5FileHasher());
        var hasher = new CountingHasher(new Md5FileHasher());

        var again = await DriveMirror.CompareAsync(_temp.PathOf("Photos"), _temp.PathOf("Photos/Inbox"), listing, _cache, hasher);

        Assert.Equal(0, hasher.Calls);
        Assert.Null(again.Get("Inbox"));
    }

    [Fact]
    public async Task An_unreadable_photo_is_reported_and_counted_as_not_in_drive()
    {
        var listing = await DriveListing.ReadAsync(_api, _photosId);
        var hasher = new FailingHasher(new Md5FileHasher(), _temp.PathOf("Photos/root.jpg"));

        var result = await DriveMirror.CompareAsync(_temp.PathOf("Photos"), null, listing, new NoCache(), hasher);

        Assert.Equal(MirrorStatus.NotInDrive, result.Get("")!.Local.Single().Status);
        Assert.Contains(result.Problems, p => p.Contains("root.jpg"));
    }

    // ---- Organize --------------------------------------------------------------------------

    [Fact]
    public async Task Without_a_paired_folder_nothing_about_drive_is_shown()
    {
        var vm = await OpenAsync(pair: false);

        Assert.True(vm.IsDriveAvailable);
        Assert.Null(vm.DriveFolder);
        Assert.Contains("Not paired", vm.DriveFolderText);
        Assert.False(vm.HasDriveStatus);
        Assert.All(Tree(vm), f => Assert.Null(f.Drive));
        Assert.DoesNotContain(Tree(vm), f => f.IsDriveOnly);
    }

    [Fact]
    public async Task Folders_get_badges_and_folders_only_in_drive_are_added()
    {
        var vm = await OpenAsync();

        Assert.Equal("My Drive/Photos", vm.DriveFolderText);
        Assert.True(vm.HasDriveStatus);
        Assert.Equal("↑ 1", Folder(vm, "Summer").DriveBadge);
        Assert.Equal("Synced", Folder(vm, "Photos").DriveBadge);
        Assert.True(Folder(vm, "Trips").IsMissingInDrive);
        Assert.Null(Folder(vm, "Trips").DriveBadge);
        Assert.Equal("Only in Drive", Folder(vm, "2023").DriveBadge);
        Assert.Equal("Only in Drive", Folder(vm, "Winter").DriveBadge);
        Assert.True(Folder(vm, "Winter").IsDriveOnly);
        Assert.False(Directory.Exists(_temp.PathOf("Photos/2023"))); // nothing is created on this computer
        Assert.Contains("1 not in Drive yet", vm.DriveStatusText);
    }

    [Fact]
    public async Task Folders_only_in_drive_are_read_only()
    {
        var vm = await OpenAsync();
        var winter = Folder(vm, "Winter");

        Assert.DoesNotContain(winter, vm.AllFolders); // not in "Move selected to"
        Assert.False(winter.ShowStar);
        await SelectAsync(vm, Folder(vm, "Summer"), 3);
        Assert.False(vm.CanDropOn(winter));
        Assert.False(vm.CanDropFolderOn(Folder(vm, "Trips"), winter));

        await SelectAsync(vm, winter, 1);

        Assert.False(vm.NewFolderCommand.CanExecute(null));
        Assert.False(vm.RenameFolderCommand.CanExecute(null));
        Assert.False(vm.DeleteFolderCommand.CanExecute(null));
        Assert.False(vm.AddFavoriteCommand.CanExecute(null));
        Assert.False(vm.CanDropFolderOn(winter, Folder(vm, "Trips")));
        Assert.Equal(["ski.jpg"], vm.Photos.Select(p => p.FileName));
    }

    [Fact]
    public async Task Photos_show_where_they_are_and_photos_only_in_drive_cannot_be_selected()
    {
        var vm = await OpenAsync();

        await SelectAsync(vm, Folder(vm, "Summer"), 3);

        Assert.Equal(
            [("beach.jpg", MirrorStatus.OnBoth), ("new.jpg", MirrorStatus.NotInDrive), ("old.jpg", MirrorStatus.OnlyInDrive)],
            vm.Photos.Select(p => (p.FileName, p.Status!.Value)));
        var old = vm.Photos.Single(p => p.IsDriveOnly);
        vm.SelectAllCommand.Execute(null);
        Assert.False(old.IsSelected);
        Assert.Equal(2, vm.SelectedCount);
        vm.ClickPhoto(old, ctrl: false, shift: false);
        Assert.Equal(0, vm.SelectedCount);
        Assert.Empty(vm.StartDrag(old));
        Assert.Equal("1 not in Drive yet · 1 on both · 1 only in Drive", vm.DriveCountsText);
    }

    [Fact]
    public async Task The_filters_show_the_photos_by_where_they_are()
    {
        var vm = await OpenAsync();
        await SelectAsync(vm, Folder(vm, "Summer"), 3);
        vm.SelectAllCommand.Execute(null);

        vm.IsFilterNotInDrive = true;

        Assert.Equal(["new.jpg"], vm.Photos.Select(p => p.FileName));
        Assert.Equal(1, vm.SelectedCount); // beach.jpg is hidden, so no longer selected
        Assert.Equal("Not in Drive yet (1)", vm.FilterNotInDriveText);
        Assert.Equal("All (3)", vm.FilterAllText);

        vm.IsFilterOnlyInDrive = true;
        Assert.Equal(["old.jpg"], vm.Photos.Select(p => p.FileName));

        vm.IsFilterOnBoth = true;
        Assert.Equal(["beach.jpg"], vm.Photos.Select(p => p.FileName));

        vm.IsFilterAll = true;
        Assert.Equal(3, vm.Photos.Count);
    }

    [Fact]
    public async Task Moving_a_photo_updates_the_badges()
    {
        var vm = await OpenAsync();
        await SelectAsync(vm, Folder(vm, "Summer"), 3);
        var photo = vm.Photos.Single(p => p.FileName == "new.jpg");
        vm.ClickPhoto(photo, ctrl: false, shift: false);

        await vm.DropAsync(Folder(vm, "Trips"), [photo]);
        await vm.DriveTask;

        Assert.Equal("Synced", Folder(vm, "Summer").DriveBadge);
        Assert.Equal("↑ 1", Folder(vm, "Trips").DriveBadge);
    }

    [Fact]
    public async Task The_pairing_is_remembered_per_library_and_account()
    {
        await OpenAsync();

        var again = await OpenAsync(pair: false);
        Assert.Equal(_photosId, again.DriveFolder?.FolderId);
        Assert.True(again.HasDriveStatus);

        _api.Account = new DriveAccount("other", "other@example.com");
        var otherAccount = await OpenAsync(pair: false);
        Assert.Null(otherAccount.DriveFolder);
        Assert.False(otherAccount.HasDriveStatus);
    }

    [Fact]
    public async Task Disconnecting_hides_the_drive_status_and_connecting_shows_it_again()
    {
        var vm = await OpenAsync();

        _session.IsConnected = false;
        await vm.OnDriveConnectionChangedAsync();

        Assert.False(vm.HasDriveStatus);
        Assert.DoesNotContain(Tree(vm), f => f.IsDriveOnly);
        Assert.Contains("Not connected", vm.DriveFolderText);
        Assert.False(vm.ChangeDriveFolderCommand.CanExecute(null));

        _session.IsConnected = true;
        await vm.OnDriveConnectionChangedAsync();

        Assert.True(vm.HasDriveStatus);
        Assert.Equal("↑ 1", Folder(vm, "Summer").DriveBadge);
    }

    [Fact]
    public async Task Refresh_reads_google_drive_again()
    {
        var vm = await OpenAsync();
        _api.AddFile("new.jpg", _summerId, Md5Of("Photos/2024/Summer/new.jpg"));

        await vm.RefreshCommand.ExecuteAsync(null);
        await vm.DriveTask;

        Assert.Equal("Synced", Folder(vm, "Summer").DriveBadge);
    }

    [Fact]
    public async Task A_failing_drive_is_reported_without_badges()
    {
        var vm = await OpenAsync();
        _api.FailListingFor.Add(_summerId);

        await vm.RefreshCommand.ExecuteAsync(null);
        await vm.DriveTask;

        Assert.False(vm.HasDriveStatus);
        Assert.Contains("could not be compared", vm.DriveStatusText);
        Assert.All(Tree(vm), f => Assert.Null(f.Drive));
    }

    [Fact]
    public async Task Without_drive_organize_works_as_before()
    {
        _settings.Values["sort.library"] = _temp.PathOf("Photos");
        var vm = new SortViewModel(new PhotoSorter(_cache, new FakeTrashService()), new NoPicker(), new ThumbnailLoader(), _settings);
        await vm.InitializeAsync();
        await vm.PhotosTask; // the photos load in the background, as on the UI thread
        await vm.DriveTask;

        await SelectAsync(vm, Folder(vm, "Summer"), 2);

        Assert.False(vm.IsDriveAvailable);
        Assert.False(vm.HasPhotoFilters);
        Assert.All(vm.Photos, p => Assert.Null(p.Status));
        Assert.Equal(2, vm.Photos.Count);
    }

    [Fact]
    public async Task The_drive_browser_can_choose_a_folder()
    {
        DriveFolderChoice? chosen = null;
        var closed = false;
        var browser = new DriveBrowserViewModel(_api, _api.Account, addFolder: null, close: () => closed = true)
        {
            Choose = c => chosen = c,
            ChooseHint = "Pairs it.",
        };
        await browser.LoadRootAsync();
        browser.SelectedChild = browser.Children.Single(c => c.Name == "Photos");
        await browser.OpenCommand.ExecuteAsync(null);

        browser.UseFolderCommand.Execute(null);

        Assert.True(browser.IsChoosing);
        Assert.Equal(new DriveFolderChoice(_api.Account.PermissionId, _photosId, "My Drive/Photos"), chosen);
        Assert.True(closed);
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

    private sealed class MemoryHashCache : IHashCache
    {
        private readonly ConcurrentDictionary<string, (long, DateTime, string)> _entries = new(StringComparer.OrdinalIgnoreCase);

        public string? TryGet(string path, long size, DateTime lastWriteUtc) =>
            _entries.TryGetValue(path, out var e) && e.Item1 == size && e.Item2 == lastWriteUtc ? e.Item3 : null;

        public void Set(string path, long size, DateTime lastWriteUtc, string hash) => _entries[path] = (size, lastWriteUtc, hash);
    }

    private sealed class NoCache : IHashCache
    {
        public string? TryGet(string path, long size, DateTime lastWriteUtc) => null;

        public void Set(string path, long size, DateTime lastWriteUtc, string hash)
        {
        }
    }
}
