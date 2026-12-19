using System.Security.Cryptography;
using System.Text.Json;
using PhotoSift.Core;
using PhotoSift.Core.GoogleDrive;
using PhotoSift.Core.Hashing;
using PhotoSift.Core.Sorting;
using PhotoSift.Core.Storage;
using PhotoSift.Core.Upload;
using PhotoSift.Desktop.Services;
using PhotoSift.Desktop.ViewModels;

namespace PhotoSift.Tests;

/// <summary>
/// Keep photos in this folder, on a photo folder's ⋯ menu: nothing Organize does takes a photo out of it. Moves inside
/// it still move; moves to another photo folder and uploads are copies, and the original stays (never to the trash).
/// The photos are generated in a temp folder; Drive and the trash are fakes.
/// </summary>
public sealed class OrganizeKeepPhotosTests : IDisposable
{
    private readonly TempFolder _temp = new();
    private readonly FakeDriveApi _api = new();
    private readonly FakeDriveSession _session;
    private readonly Settings _settings = new();
    private readonly FakeTrashService _trash = new();
    private readonly UploadJournal _journal;
    private readonly string _photosId;

    public OrganizeKeepPhotosTests()
    {
        _session = new FakeDriveSession(_api);
        _journal = new UploadJournal(_temp.PathOf("upload.db"));

        // Two photo folders: Photos/2024/Summer, and Archive/{a.jpg, Old/b.jpg}; and an Inbox.
        _temp.WriteImage("Photos/2024/Summer/beach.jpg", seed: 1);
        _temp.WriteImage("Archive/a.jpg", seed: 2);
        _temp.WriteImage("Archive/Old/b.jpg", seed: 3);
        _temp.WriteImage("Inbox/fresh.jpg", seed: 4);
        _photosId = _api.AddFolder("Photos");
    }

    public void Dispose()
    {
        _journal.Dispose();
        _temp.Dispose();
    }

    private string A => _temp.PathOf("Archive/a.jpg");

    private async Task<SortViewModel> OpenAsync(bool drive = false)
    {
        _settings.Values["sort.library"] = _temp.PathOf("Photos");
        _settings.Values["organize.photoFolders"] = JsonSerializer.Serialize(new[] { _temp.PathOf("Photos"), _temp.PathOf("Archive") });
        var choice = new DriveFolderChoice(_api.Account.PermissionId, _photosId, "My Drive/Photos");
        var vm = new SortViewModel(new PhotoSorter(_trash), new Picker(), new ThumbnailLoader(), _settings,
            inboxFolder: () => _temp.PathOf("Inbox"),
            drive: new OrganizeDrive(_session, new Md5FileHasher(), _ => Task.FromResult<DriveFolderChoice?>(choice),
                new GoogleDriveStorageTarget(_session, new DriveUploader(_journal), () => _temp.PathOf("Photos"), TimeSpan.Zero)));
        await vm.InitializeAsync();
        await vm.PhotosTask;
        await vm.DriveTask;
        if (drive)
        {
            await vm.ChangeDriveFolderCommand.ExecuteAsync(null);
            await vm.DriveTask;
            await vm.PhotosTask;
        }

        return vm;
    }

    private static IEnumerable<SortFolderViewModel> Walk(SortFolderViewModel f) => f.Children.SelectMany(Walk).Prepend(f);

    private static SortFolderViewModel Local(SortViewModel vm, string name) =>
        vm.Folders.SelectMany(Walk).Single(f => !f.IsDrive && !f.IsSpecial && f.Name == name);

    private static SortFolderViewModel Archive(SortViewModel vm) => vm.Folders.Single(f => f is { Parent: null, Name: "Archive" });

    private static async Task SelectAsync(SortViewModel vm, SortFolderViewModel folder)
    {
        vm.SelectedFolder = folder;
        await vm.PhotosTask;
    }

    /// <summary>Opens Organize with Archive set to keep its photos.</summary>
    private async Task<SortViewModel> OpenKeepingAsync(bool drive = false)
    {
        var vm = await OpenAsync(drive);
        vm.ToggleKeepPhotosCommand.Execute(Archive(vm));
        return vm;
    }

    private static string Md5(string path) => Convert.ToHexStringLower(MD5.HashData(File.ReadAllBytes(path)));

    [UiFact]
    public async Task The_setting_is_off_by_default_remembered_per_photo_folder_and_marks_its_row()
    {
        var vm = await OpenAsync();
        Assert.False(Archive(vm).KeepsPhotos);
        Assert.False(vm.KeepsPhotos(_temp.PathOf("Archive")));

        vm.SelectedFolder = Archive(vm);
        Assert.True(vm.IsSelectedPhotoFolder);
        Assert.True(vm.ToggleKeepPhotosCommand.CanExecute(Archive(vm)));
        Assert.False(vm.ToggleKeepPhotosCommand.CanExecute(vm.Inbox)); // the Inbox always moves
        vm.ToggleKeepPhotosCommand.Execute(Archive(vm));
        Assert.True(Archive(vm).KeepsPhotos);
        Assert.True(vm.SelectedFolderKeepsPhotos);
        Assert.StartsWith("Archive keeps its photos now", vm.StatusText);
        Assert.False(vm.Folders.Single(f => f is { Parent: null, Name: "Photos" }).KeepsPhotos);

        var again = await OpenAsync();
        Assert.True(Archive(again).KeepsPhotos);
        again.ToggleKeepPhotosCommand.Execute(Archive(again));
        Assert.False((await OpenAsync()).Folders.Single(f => f is { Parent: null, Name: "Archive" }).KeepsPhotos);
    }

    [UiFact]
    public async Task A_photo_moved_to_another_photo_folder_is_copied_and_stays()
    {
        var vm = await OpenKeepingAsync();
        await SelectAsync(vm, Archive(vm));
        await vm.DropAsync(Local(vm, "Summer"), [vm.Photos.Single(p => p.Path == A)]);
        Assert.StartsWith("Run queue: copy 1…", vm.UploadButtonText);

        await SelectAsync(vm, Local(vm, "Summer"));
        Assert.Equal("→ Waiting to copy", vm.Photos.Single(p => p.FileName == "a.jpg").StatusMark);

        await vm.ReviewUploadCommand.ExecuteAsync(null);
        Assert.Equal("Copy 1 photo(s) on this computer?", vm.ReviewTitle);
        Assert.Contains(vm.ReviewFolders, f => f.StartsWith("Copy to Photos/2024/Summer (this computer) · 1 photo(s)"));
        Assert.Contains(vm.ReviewNotes, n => n.StartsWith("1 photo(s) are copied into their folders on this computer, and also stay where they are: Archive keeps its photos."));
        await vm.StartUploadCommand.ExecuteAsync(null);
        await vm.PhotosTask;

        var copy = _temp.PathOf("Photos/2024/Summer/a.jpg");
        Assert.True(File.Exists(A));
        Assert.True(File.Exists(copy));
        Assert.Equal(Md5(A), Md5(copy));
        Assert.Equal(File.GetLastWriteTimeUtc(A), File.GetLastWriteTimeUtc(copy));
        Assert.Empty(_trash.Trashed);
        Assert.Equal("The queue is empty", vm.UploadButtonText);
        Assert.StartsWith("Copied 1 photo(s) into their folders; the originals stay where they are.", vm.StatusText);
        Assert.StartsWith("Copy 1 photo(s)", vm.RunSteps.Single(s => s.Kind == RunStepKind.Move).Title);
        Assert.StartsWith("1 copied", vm.RunSteps.Single(s => s.Kind == RunStepKind.Move).Detail);
        Assert.Empty(Directory.GetFiles(_temp.PathOf("Photos/2024/Summer"), "*" + PhotoSorter.PartialCopySuffix));
    }

    [UiFact]
    public async Task A_photo_moved_inside_the_photo_folder_is_still_moved()
    {
        var vm = await OpenKeepingAsync();
        await SelectAsync(vm, Archive(vm));
        await vm.DropAsync(Local(vm, "Old"), [vm.Photos.Single(p => p.Path == A)]);
        Assert.StartsWith("Run queue: move 1…", vm.UploadButtonText);

        await vm.RunQueueAsync();

        Assert.False(File.Exists(A));
        Assert.True(File.Exists(_temp.PathOf("Archive/Old/a.jpg")));
    }

    [UiFact]
    public async Task Photos_moved_into_it_from_the_Inbox_or_another_photo_folder_are_moved()
    {
        var vm = await OpenKeepingAsync();
        await SelectAsync(vm, vm.Inbox!);
        await vm.DropAsync(Archive(vm), [vm.Photos.Single(p => p.FileName == "fresh.jpg")]);
        await SelectAsync(vm, Local(vm, "Summer"));
        await vm.DropAsync(Local(vm, "Old"), [vm.Photos.Single(p => p.FileName == "beach.jpg")]);
        Assert.StartsWith("Run queue: move 2…", vm.UploadButtonText);

        await vm.RunQueueAsync();

        Assert.False(File.Exists(_temp.PathOf("Inbox/fresh.jpg")));
        Assert.True(File.Exists(_temp.PathOf("Archive/fresh.jpg")));
        Assert.False(File.Exists(_temp.PathOf("Photos/2024/Summer/beach.jpg")));
        Assert.True(File.Exists(_temp.PathOf("Archive/Old/beach.jpg")));
    }

    [UiFact]
    public async Task A_photo_its_target_folder_has_already_is_not_copied_and_never_trashed()
    {
        _temp.WriteBytes("Photos/2024/Summer/a.jpg", File.ReadAllBytes(A));
        var vm = await OpenKeepingAsync();
        await SelectAsync(vm, Archive(vm));
        await vm.DropAsync(Local(vm, "Summer"), [vm.Photos.Single(p => p.Path == A)]);

        await vm.RunQueueAsync();

        Assert.True(File.Exists(A));
        Assert.False(File.Exists(_temp.PathOf("Photos/2024/Summer/a (2).jpg")));
        Assert.Empty(_trash.Trashed);
        Assert.Equal("The queue is empty", vm.UploadButtonText);
        Assert.Contains("1 were already in their folder and were not copied.", vm.StatusText);
    }

    [UiFact]
    public async Task An_uploaded_photo_stays_on_this_computer_and_leaves_the_Outbox()
    {
        var vm = await OpenKeepingAsync(drive: true);
        await SelectAsync(vm, Archive(vm));
        await vm.DropAsync(vm.Folders.Single(f => f.IsDrive), [vm.Photos.Single(p => p.Path == A)]);
        await SelectAsync(vm, vm.OutboxFolder!);
        var queued = vm.Photos.Single(p => p.Path == A);
        Assert.Equal("↑ Not uploaded", queued.StatusMark);
        Assert.Contains("stays on this computer", queued.StatusToolTip);

        await vm.ReviewUploadCommand.ExecuteAsync(null);
        Assert.DoesNotContain(vm.ReviewNotes, n => n.Contains("go to the trash on this computer"));
        Assert.Contains(vm.ReviewNotes, n => n == "1 uploaded photo(s) stay on this computer: Archive keeps its photos.");
        await vm.StartUploadCommand.ExecuteAsync(null);
        await vm.PhotosTask;
        await vm.DriveTask;

        Assert.NotNull(_api.Find("a.jpg"));
        Assert.True(File.Exists(A));
        Assert.Empty(_trash.Trashed);
        Assert.DoesNotContain(vm.RunSteps, s => s.Kind == RunStepKind.Trash);
        Assert.Contains("1 uploaded photo(s) stay on this computer: Archive keeps its photos.", vm.StatusText);
        Assert.Equal("The queue is empty", vm.UploadButtonText);
        Assert.False(vm.HasUploaded);
    }

    [UiFact]
    public async Task Turned_off_its_photos_move_again_and_uploaded_ones_go_to_the_trash()
    {
        var vm = await OpenKeepingAsync(drive: true);
        vm.ToggleKeepPhotosCommand.Execute(Archive(vm));
        await SelectAsync(vm, Archive(vm));
        await vm.DropAsync(vm.Folders.Single(f => f.IsDrive), [vm.Photos.Single(p => p.Path == A)]);

        await vm.RunQueueAsync();

        Assert.False(File.Exists(A));
        Assert.Contains(A, _trash.Trashed);
    }

    [UiFact]
    public async Task Moves_at_once_out_of_it_are_refused()
    {
        var vm = await OpenKeepingAsync();

        // Back to Inbox, for a photo that is not queued: it would move it to the Inbox folder now.
        await SelectAsync(vm, Archive(vm));
        vm.Photos.Single(p => p.Path == A).IsSelected = true;
        await vm.BackToInboxCommand.ExecuteAsync(null);
        Assert.True(File.Exists(A));
        Assert.StartsWith("Nothing was moved: Archive keeps its photos", vm.StatusText);

        // A folder dragged out of it to another photo folder; inside it, it may move.
        var old = Local(vm, "Old");
        Assert.False(vm.CanDropFolderOn(old, Local(vm, "Summer")));
        await vm.DropFolderAsync(old, Local(vm, "Summer"));
        Assert.True(Directory.Exists(_temp.PathOf("Archive/Old")));
        Assert.Contains("Archive keeps its photos", vm.StatusText);

        Directory.CreateDirectory(_temp.PathOf("Archive/New"));
        await vm.RefreshCommand.ExecuteAsync(null);
        await vm.PhotosTask;
        Assert.True(vm.CanDropFolderOn(Local(vm, "Old"), Local(vm, "New")));
        await vm.DropFolderAsync(Local(vm, "Old"), Local(vm, "New"));
        Assert.True(File.Exists(_temp.PathOf("Archive/New/Old/b.jpg")));
    }

    [UiFact]
    public async Task Removing_the_photo_folder_forgets_the_setting()
    {
        var vm = await OpenKeepingAsync();
        await vm.RemoveSourceCommand.ExecuteAsync(Archive(vm));
        Assert.False(vm.KeepsPhotos(_temp.PathOf("Archive")));
    }

    [Fact]
    public async Task The_local_target_copies_a_photo_kept_where_it_is_with_a_numbered_name_when_taken()
    {
        var target = new LocalStorageTarget(new PhotoSorter(_trash));
        var root = LocalStorageTarget.RootFor(_temp.PathOf("Photos"));
        _temp.WriteImage("Photos/2024/Summer/a.jpg", seed: 9); // another photo with its name
        var plan = await target.PlanAsync(root, [new TransferRequest(A, "2024/Summer", Approved: false, KeepOriginal: true)], null, CancellationToken.None);
        Assert.Single(plan.ToSend);

        var report = await target.RunAsync(plan, null, CancellationToken.None);

        Assert.Equal(TransferStatus.Done, report.Outcomes.Single().Status);
        Assert.Equal(_temp.PathOf("Photos/2024/Summer/a (2).jpg"), report.Outcomes.Single().Destination);
        Assert.True(File.Exists(A));
        Assert.Equal(Md5(A), Md5(_temp.PathOf("Photos/2024/Summer/a (2).jpg")));
    }

    [Fact]
    public async Task The_same_photo_rule_never_trashes_a_photo_kept_where_it_is()
    {
        _temp.WriteBytes("Photos/2024/Summer/a.jpg", File.ReadAllBytes(A));
        var target = new LocalStorageTarget(new PhotoSorter(_trash));
        var root = LocalStorageTarget.RootFor(_temp.PathOf("Photos"));
        var plan = await target.PlanAsync(root, [new TransferRequest(A, "2024/Summer", Approved: false, KeepOriginal: true)], null, CancellationToken.None);
        Assert.Single(plan.AlreadyThere);

        var report = await target.TrashAlreadyThereAsync(plan, CancellationToken.None);

        Assert.Empty(report.Trashed);
        Assert.True(File.Exists(A));
        Assert.Empty(_trash.Trashed);
    }

    [Fact]
    public void A_copy_into_its_own_folder_or_of_a_missing_file_is_refused()
    {
        Assert.Equal("The file is already in that folder.", PhotoSorter.CopyOne(A, _temp.PathOf("Archive"), out _));
        Assert.Equal("The file is no longer there.", PhotoSorter.CopyOne(_temp.PathOf("Archive/gone.jpg"), _temp.PathOf("Photos"), out _));
    }

    private sealed class Picker : IFolderPicker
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
