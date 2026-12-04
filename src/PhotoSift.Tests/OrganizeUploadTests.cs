using System.Collections.Concurrent;
using System.Security.Cryptography;
using PhotoSift.Core;
using PhotoSift.Core.Caching;
using PhotoSift.Core.GoogleDrive;
using PhotoSift.Core.Hashing;
using PhotoSift.Core.Import;
using PhotoSift.Core.Sorting;
using PhotoSift.Core.Upload;
using PhotoSift.Desktop.Services;
using PhotoSift.Desktop.ViewModels;

namespace PhotoSift.Tests;

/// <summary>
/// Organize, stage 3: the Upload queue, Inbox photos marked Already in Drive or New, and uploading after a review.
/// Drive is a fake; the photos are generated in a temp folder.
/// </summary>
public sealed class OrganizeUploadTests : IDisposable
{
    private readonly TempFolder _temp = new();
    private readonly FakeDriveApi _api = new();
    private readonly FakeDriveSession _session;
    private readonly Settings _settings = new();
    private readonly MemoryHashCache _cache = new();
    private readonly UploadJournal _journal;
    private readonly string _photosId;
    private readonly string _summerId;
    private readonly List<bool> _busy = [];

    public OrganizeUploadTests()
    {
        _session = new FakeDriveSession(_api);
        _journal = new UploadJournal(_temp.PathOf("upload.db"));

        // On this computer: Photos/{root.jpg, 2024/Summer/{beach.jpg, new.jpg}, 2025/Trips (empty)}, and an Inbox.
        _temp.WriteImage("Photos/root.jpg", seed: 1);
        _temp.WriteImage("Photos/2024/Summer/beach.jpg", seed: 2);
        _temp.WriteImage("Photos/2024/Summer/new.jpg", seed: 3);
        Directory.CreateDirectory(_temp.PathOf("Photos/2025/Trips"));
        _temp.WriteBytes("Inbox/Camera/same-as-beach.jpg", File.ReadAllBytes(_temp.PathOf("Photos/2024/Summer/beach.jpg")));
        _temp.WriteImage("Inbox/Camera/fresh.jpg", seed: 4);

        // In Drive: My Drive/Photos/{root.jpg, 2024/Summer/beach.jpg}.
        _photosId = _api.AddFolder("Photos");
        _api.AddFile("root.jpg", _photosId, Md5Of("Photos/root.jpg"));
        var y2024 = _api.AddFolder("2024", _photosId);
        _summerId = _api.AddFolder("Summer", y2024);
        _api.AddFile("beach.jpg", _summerId, Md5Of("Photos/2024/Summer/beach.jpg"));
    }

    public void Dispose()
    {
        _journal.Dispose();
        _temp.Dispose();
    }

    private string Md5Of(string relative) => Convert.ToHexStringLower(MD5.HashData(File.ReadAllBytes(_temp.PathOf(relative))));

    private async Task<SortViewModel> OpenAsync(bool withInbox = true)
    {
        _settings.Values["sort.library"] = _temp.PathOf("Photos");
        var choice = new DriveFolderChoice(_api.Account.PermissionId, _photosId, "My Drive/Photos");
        var vm = new SortViewModel(new PhotoSorter(_cache, new FakeTrashService()), new NoPicker(), new ThumbnailLoader(), _settings,
            inboxFolder: () => withInbox ? _temp.PathOf("Inbox") : null,
            drive: new OrganizeDrive(_session, _cache, new Md5FileHasher(), _ => Task.FromResult<DriveFolderChoice?>(choice),
                new DriveUploader(_journal, hashCache: _cache), _busy.Add));
        await vm.InitializeAsync();
        await vm.PhotosTask; // the photos load in the background, as on the UI thread
        await vm.DriveTask;
        await vm.ChangeDriveFolderCommand.ExecuteAsync(null);
        await vm.DriveTask;
        return vm;
    }

    private static IEnumerable<SortFolderViewModel> Walk(SortFolderViewModel f) => f.Children.SelectMany(Walk).Prepend(f);

    private static SortFolderViewModel Folder(SortViewModel vm, string name) => vm.Folders.SelectMany(Walk).Single(f => f.Name == name);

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
    public async Task Planning_files_keeps_their_paths_matches_folders_ignoring_case_and_skips_contents_in_drive()
    {
        _temp.WriteImage("Photos/2024/summer/later.jpg", seed: 5); // Windows: the same folder as "Summer"
        _temp.WriteImage("Photos/2025/Trips/rome.jpg", seed: 6);
        var uploader = new DriveUploader(_journal, hashCache: _cache);
        var library = _temp.PathOf("Photos");
        ImportItem Item(string relative)
        {
            var file = new FileInfo(_temp.PathOf("Photos/" + relative));
            return new ImportItem(file.FullName, relative, file.Length, file.LastWriteTimeUtc);
        }

        var plan = await uploader.PlanFilesAsync(_api, library, new DriveFolderTarget(_api.Account.PermissionId, _photosId, "My Drive/Photos"),
            [Item("2024/summer/later.jpg"), Item("2025/Trips/rome.jpg"), Item("root.jpg")]);

        Assert.Equal(["2024/summer/later.jpg", "2025/Trips/rome.jpg"], plan.ToUpload.Select(i => i.File.RelativePath));
        Assert.Equal(1, plan.AlreadyOnDrive);
        Assert.Equal(["2025", "2025/Trips"], plan.FoldersToCreate()); // not "2024/summer": Drive has "2024/Summer"

        await uploader.RunAsync(plan);

        Assert.Equal(_summerId, _api.Find("later.jpg")!.Parents.Single());
        Assert.Equal("My Drive/Photos/2025/Trips/rome.jpg", _api.PathOf(_api.Find("rome.jpg")!.Id));
    }

    [Fact]
    public async Task Planning_files_ignores_a_journal_entry_for_contents_drive_no_longer_has()
    {
        var uploader = new DriveUploader(_journal, hashCache: _cache);
        var file = new FileInfo(_temp.PathOf("Photos/2024/Summer/new.jpg"));
        var item = new ImportItem(file.FullName, "2024/Summer/new.jpg", file.Length, file.LastWriteTimeUtc);
        var target = new DriveFolderTarget(_api.Account.PermissionId, _photosId, "My Drive/Photos");
        await uploader.RunAsync(await uploader.PlanFilesAsync(_api, _temp.PathOf("Photos"), target, [item]));
        _api.Remove(_api.Find("new.jpg")!.Id); // deleted in Drive since

        var again = await uploader.PlanFilesAsync(_api, _temp.PathOf("Photos"), target, [item]);

        Assert.Single(again.ToUpload);
        Assert.Equal(0, again.UploadedBefore);
    }

    // ---- The Upload queue ------------------------------------------------------------------

    [Fact]
    public async Task The_upload_queue_lists_photos_not_in_drive_with_the_folder_they_go_to()
    {
        var vm = await OpenAsync();

        var queue = vm.UploadQueue!;
        Assert.Equal(1, queue.PhotoCount);
        Assert.Equal([vm.Inbox!, queue, Folder(vm, "Photos")], vm.Folders);
        Assert.True(queue.IsUploadQueue);
        Assert.False(queue.ShowStar);
        Assert.DoesNotContain(queue, vm.AllFolders);
        await SelectAsync(vm, queue, 1);
        var photo = Assert.Single(vm.Photos);
        Assert.Equal("new.jpg", photo.FileName);
        Assert.Equal("2024 / Summer", photo.Destination);
        Assert.StartsWith("Upload 1 photo(s) (", vm.UploadButtonText);
        Assert.False(vm.CanDropOn(queue));
        Assert.False(vm.NewFolderCommand.CanExecute(null));
    }

    [Fact]
    public async Task Sorting_a_photo_into_the_library_puts_it_in_the_queue()
    {
        var vm = await OpenAsync();
        await SelectAsync(vm, vm.Inbox!, 2);
        vm.Photos.Single(p => p.FileName == "fresh.jpg").IsSelected = true;
        vm.MoveTarget = Folder(vm, "Trips");

        await vm.MoveCommand.ExecuteAsync(null);
        await vm.DriveTask;

        Assert.Equal(2, vm.UploadQueue!.PhotoCount);
        Assert.True(Folder(vm, "Trips").IsBadgeUpload);
    }

    [Fact]
    public async Task Back_to_inbox_takes_photos_out_of_the_queue()
    {
        var vm = await OpenAsync();
        await SelectAsync(vm, vm.UploadQueue!, 1);
        vm.SelectAllCommand.Execute(null);

        await vm.BackToInboxCommand.ExecuteAsync(null);
        await vm.DriveTask;

        Assert.True(File.Exists(_temp.PathOf("Inbox/new.jpg")));
        Assert.Equal(0, vm.UploadQueue!.PhotoCount);
        Assert.Empty(vm.Photos);
        Assert.Equal("Everything is in Google Drive.", vm.SelectionText);
        Assert.Equal("Everything is in Google Drive", vm.UploadButtonText);
        Assert.Equal(1, Folder(vm, "Summer").PhotoCount); // only beach.jpg is left there
        Assert.Equal(3, vm.Inbox!.PhotoCount);
        Assert.False(vm.ReviewUploadCommand.CanExecute(null));
    }

    [Fact]
    public async Task Moving_to_trash_from_the_queue_updates_the_folder_it_was_in()
    {
        var vm = await OpenAsync();
        await SelectAsync(vm, vm.UploadQueue!, 1);
        vm.SelectAllCommand.Execute(null);

        await vm.DeletePhotosCommand.ExecuteAsync(null);
        await vm.DriveTask;

        Assert.False(File.Exists(_temp.PathOf("Photos/2024/Summer/new.jpg")));
        Assert.Equal(1, Folder(vm, "Summer").PhotoCount);
        Assert.Equal(0, vm.UploadQueue!.PhotoCount);
    }

    [Fact]
    public async Task Without_drive_there_is_no_queue()
    {
        var vm = await OpenAsync();
        _session.IsConnected = false;

        await vm.OnDriveConnectionChangedAsync();

        Assert.Null(vm.UploadQueue);
        Assert.False(vm.HasUploadQueue);
        Assert.Equal(2, vm.Folders.Count);
    }

    [Fact]
    public async Task The_queue_stays_selected_after_refresh()
    {
        var vm = await OpenAsync();
        await SelectAsync(vm, vm.UploadQueue!, 1);

        await vm.RefreshCommand.ExecuteAsync(null);
        await vm.DriveTask;

        Assert.Same(vm.UploadQueue, vm.SelectedFolder);
        Assert.Single(vm.Photos);
    }

    // ---- The Inbox -------------------------------------------------------------------------

    [Fact]
    public async Task Inbox_photos_are_marked_already_in_drive_with_where_or_new()
    {
        var vm = await OpenAsync();

        await SelectAsync(vm, vm.Inbox!, 2);

        var same = vm.Photos.Single(p => p.FileName == "same-as-beach.jpg");
        var fresh = vm.Photos.Single(p => p.FileName == "fresh.jpg");
        Assert.Equal("✓ In Drive", same.StatusMark);
        Assert.Equal("Already in Google Drive: same photo in 2024 / Summer", same.StatusToolTip);
        Assert.Equal("New", fresh.StatusMark);
        Assert.Equal("1 already in Drive · 1 new", vm.DriveCountsText);
        Assert.Equal("Select the 1 already in Drive", vm.SelectAlreadyInDriveText);
        Assert.False(vm.HasPhotoFilters);

        vm.SelectAlreadyInDriveCommand.Execute(null);

        Assert.True(same.IsSelected);
        Assert.False(fresh.IsSelected);
    }

    // ---- Review and upload -----------------------------------------------------------------

    [Fact]
    public async Task Upload_shows_a_review_first_and_sends_nothing_before_upload()
    {
        _temp.WriteImage("Photos/2025/Trips/rome.jpg", seed: 6);
        _temp.WriteBytes("Photos/2025/Trips/copy-of-root.jpg", File.ReadAllBytes(_temp.PathOf("Photos/root.jpg")));
        var vm = await OpenAsync();

        await vm.ReviewUploadCommand.ExecuteAsync(null);

        Assert.True(vm.IsReviewingUpload);
        Assert.Empty(_api.StartedUploads);
        Assert.StartsWith("Upload 2 photo(s)", vm.ReviewTitle);
        Assert.Contains(vm.ReviewFolders, f => f.StartsWith("2024 / Summer · 1 photo(s)") && !f.Contains("new folder"));
        Assert.Contains(vm.ReviewFolders, f => f.StartsWith("2025 / Trips · 1 photo(s)") && f.EndsWith("new folder in Drive"));
        Assert.Contains(vm.ReviewNotes, n => n.Contains("2025, 2025 / Trips"));
        Assert.Contains(vm.ReviewNotes, n => n.StartsWith("1 photo(s) are skipped"));
        Assert.Contains(vm.ReviewNotes, n => n.StartsWith("On this computer: nothing changes"));
        Assert.False(vm.MoveCommand.CanExecute(null)); // the photos stay as reviewed

        vm.CancelUploadCommand.Execute(null);

        Assert.False(vm.IsReviewingUpload);
        Assert.False(vm.IsBusy);
        Assert.Empty(_api.StartedUploads);
    }

    [Fact]
    public async Task Upload_in_the_review_sends_the_queue_to_the_same_folders_and_compares_again()
    {
        _temp.WriteImage("Photos/2025/Trips/rome.jpg", seed: 6);
        var vm = await OpenAsync();
        await vm.ReviewUploadCommand.ExecuteAsync(null);

        await vm.StartUploadCommand.ExecuteAsync(null);
        await vm.DriveTask;

        Assert.Equal("My Drive/Photos/2024/Summer/new.jpg", _api.PathOf(_api.Find("new.jpg")!.Id));
        Assert.Equal("My Drive/Photos/2025/Trips/rome.jpg", _api.PathOf(_api.Find("rome.jpg")!.Id));
        Assert.Equal(0, vm.UploadQueue!.PhotoCount);
        Assert.Equal("Everything is in Google Drive", vm.UploadButtonText);
        Assert.True(Folder(vm, "Trips").IsBadgeSynced);
        Assert.StartsWith("Uploaded 2 photo(s) to My Drive/Photos.", vm.StatusText);
        Assert.Equal([true, false], _busy);
        Assert.False(vm.IsBusy);
        Assert.True(File.Exists(_temp.PathOf("Photos/2024/Summer/new.jpg"))); // nothing changes on this computer
    }

    [Fact]
    public async Task Failed_uploads_are_listed_under_problems_and_stay_in_the_queue()
    {
        var vm = await OpenAsync();
        await vm.ReviewUploadCommand.ExecuteAsync(null);
        _api.FailStartUpload = new DriveApiException(403, "Not allowed.");

        await vm.StartUploadCommand.ExecuteAsync(null);
        await vm.DriveTask;

        Assert.Contains(vm.Problems, p => p.Contains("new.jpg") && p.Contains("not uploaded"));
        Assert.Contains("could not be uploaded", vm.StatusText);
        Assert.Equal(1, vm.UploadQueue!.PhotoCount);
    }

    [Fact]
    public async Task Upload_needs_permission_to_upload()
    {
        _session.AllowsChanges = false;
        var vm = await OpenAsync();

        Assert.False(vm.ReviewUploadCommand.CanExecute(null));
        Assert.Contains("permission to upload", vm.UploadNote);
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
}
