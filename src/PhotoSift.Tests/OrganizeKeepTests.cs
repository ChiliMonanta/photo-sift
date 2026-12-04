using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using PhotoSift.Core;
using PhotoSift.Core.Caching;
using PhotoSift.Core.GoogleDrive;
using PhotoSift.Core.Hashing;
using PhotoSift.Core.Organize;
using PhotoSift.Core.Sorting;
using PhotoSift.Core.Upload;
using PhotoSift.Desktop.Services;
using PhotoSift.Desktop.ViewModels;

namespace PhotoSift.Tests;

/// <summary>
/// Organize, stage 4: what stays on the computer after upload (full mirror, chosen folders, waiting area), and
/// Download from Drive. Drive is a fake; the photos are generated in a temp folder, and the trash is a fake.
/// </summary>
public sealed class OrganizeKeepTests : IDisposable
{
    private readonly TempFolder _temp = new();
    private readonly FakeDriveApi _api = new();
    private readonly FakeDriveSession _session;
    private readonly Settings _settings = new();
    private readonly MemoryHashCache _cache = new();
    private readonly FakeTrashService _trash = new();
    private readonly UploadJournal _journal;
    private readonly string _photosId;
    private readonly string _summerId;

    public OrganizeKeepTests()
    {
        _session = new FakeDriveSession(_api);
        _journal = new UploadJournal(_temp.PathOf("upload.db"));

        // On this computer: Photos/{root.jpg, 2024/Summer/{beach.jpg, new.jpg}, 2025/Trips/rome.jpg}, and an Inbox.
        _temp.WriteImage("Photos/root.jpg", seed: 1);
        _temp.WriteImage("Photos/2024/Summer/beach.jpg", seed: 2);
        _temp.WriteImage("Photos/2024/Summer/new.jpg", seed: 3);
        _temp.WriteImage("Photos/2025/Trips/rome.jpg", seed: 6);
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

    private async Task<SortViewModel> OpenAsync(bool pair = true)
    {
        _settings.Values["sort.library"] = _temp.PathOf("Photos");
        var choice = new DriveFolderChoice(_api.Account.PermissionId, _photosId, "My Drive/Photos");
        var vm = new SortViewModel(new PhotoSorter(_cache, new FakeTrashService()), new NoPicker(), new ThumbnailLoader(), _settings,
            inboxFolder: () => _temp.PathOf("Inbox"),
            drive: new OrganizeDrive(_session, _cache, new Md5FileHasher(), _ => Task.FromResult<DriveFolderChoice?>(choice),
                new DriveUploader(_journal, hashCache: _cache), null, new UploadedFilesRemover(_trash)));
        await vm.InitializeAsync();
        await vm.PhotosTask;
        await vm.DriveTask;
        if (pair)
        {
            await vm.ChangeDriveFolderCommand.ExecuteAsync(null);
            await vm.DriveTask;
        }

        return vm;
    }

    private static IEnumerable<SortFolderViewModel> Walk(SortFolderViewModel f) => f.Children.SelectMany(Walk).Prepend(f);

    private static SortFolderViewModel Folder(SortViewModel vm, string name) => vm.Folders.SelectMany(Walk).Single(f => f.Name == name);

    private static async Task SelectAsync(SortViewModel vm, SortFolderViewModel folder)
    {
        vm.SelectedFolder = folder;
        await vm.PhotosTask;
    }

    private static async Task UploadAsync(SortViewModel vm)
    {
        await vm.ReviewUploadCommand.ExecuteAsync(null);
        Assert.True(vm.IsReviewingUpload);
        await vm.StartUploadCommand.ExecuteAsync(null);
        await vm.DriveTask;
    }

    // ---- After upload, on this computer ----------------------------------------------------

    [Fact]
    public async Task Full_mirror_is_the_default_and_keeps_everything()
    {
        var vm = await OpenAsync();

        Assert.Equal(AfterUploadMode.KeepEverything, vm.AfterUpload);
        await UploadAsync(vm);

        Assert.Empty(_trash.Trashed);
        Assert.True(File.Exists(_temp.PathOf("Photos/2024/Summer/new.jpg")));
        Assert.True(File.Exists(_temp.PathOf("Photos/2025/Trips/rome.jpg")));
    }

    [Fact]
    public async Task The_setting_is_remembered_per_photo_folder()
    {
        var vm = await OpenAsync();
        vm.IsKeepNothing = true;

        var again = await OpenAsync(pair: false);

        Assert.Equal(AfterUploadMode.KeepNothing, again.AfterUpload);
        Assert.True(again.IsKeepNothing);
    }

    [Fact]
    public async Task Waiting_area_moves_uploaded_photos_and_emptied_folders_to_the_trash_after_upload()
    {
        var vm = await OpenAsync();
        vm.AfterUpload = AfterUploadMode.KeepNothing;

        await vm.ReviewUploadCommand.ExecuteAsync(null);

        Assert.Contains(vm.ReviewNotes, n => n.StartsWith("On this computer: 2 photo(s)") && n.Contains("moved to the trash after upload") &&
                                             n.Contains("2024 / Summer (1)") && n.Contains("2025 / Trips (1)"));
        Assert.Empty(_trash.Trashed); // nothing before Upload

        await vm.StartUploadCommand.ExecuteAsync(null);
        await vm.DriveTask;

        Assert.NotNull(_api.Find("new.jpg"));
        Assert.NotNull(_api.Find("rome.jpg"));
        Assert.False(File.Exists(_temp.PathOf("Photos/2024/Summer/new.jpg")));
        Assert.False(Directory.Exists(_temp.PathOf("Photos/2025"))); // left empty: Trips, then 2025
        Assert.True(File.Exists(_temp.PathOf("Photos/2024/Summer/beach.jpg"))); // on both before: not part of this upload
        Assert.True(File.Exists(_temp.PathOf("Photos/root.jpg")));
        Assert.True(File.Exists(_temp.PathOf("Inbox/Camera/fresh.jpg")));
        Assert.Contains("Moved 2 uploaded photo(s)", vm.StatusText);
        Assert.Contains("2 folder(s) left empty", vm.StatusText);

        // The folders that went are shown as only in Drive.
        Assert.True(Folder(vm, "Trips").IsDriveOnly);
        Assert.True(Folder(vm, "Trips").IsBadgeDriveOnly);
        Assert.Equal(0, vm.UploadQueue!.PhotoCount);
        Assert.False(vm.IsBusy);
    }

    [Fact]
    public async Task Chosen_folders_keep_ticked_folders_and_their_subfolders()
    {
        var vm = await OpenAsync();
        vm.IsKeepChosenFolders = true;
        await SelectAsync(vm, Folder(vm, "2024"));
        Assert.True(vm.CanKeepSelectedFolder);
        vm.KeepSelectedFolder = true;

        await SelectAsync(vm, Folder(vm, "Summer"));
        Assert.True(vm.KeepSelectedFolder); // kept with 2024
        Assert.False(vm.IsKeepSelectedFolderEditable);
        Assert.Equal("Kept on this computer with 2024", vm.KeepSelectedFolderText);
        Assert.True(Folder(vm, "Summer").IsKeptOnComputer);
        Assert.False(Folder(vm, "Trips").IsKeptOnComputer);

        await UploadAsync(vm);

        Assert.True(File.Exists(_temp.PathOf("Photos/2024/Summer/new.jpg")));
        Assert.False(File.Exists(_temp.PathOf("Photos/2025/Trips/rome.jpg")));
        Assert.Contains(_settings.Values, kv => kv.Key.StartsWith("organize.keep:") && kv.Value.Contains("2024"));
    }

    [Fact]
    public async Task Photos_that_failed_to_upload_stay_on_the_computer()
    {
        var vm = await OpenAsync();
        vm.AfterUpload = AfterUploadMode.KeepNothing;
        await vm.ReviewUploadCommand.ExecuteAsync(null);
        _api.FailStartUpload = new DriveApiException(403, "Not allowed.");

        await vm.StartUploadCommand.ExecuteAsync(null);
        await vm.DriveTask;

        Assert.Empty(_trash.Trashed);
        Assert.True(File.Exists(_temp.PathOf("Photos/2024/Summer/new.jpg")));
        Assert.True(File.Exists(_temp.PathOf("Photos/2025/Trips/rome.jpg")));
        Assert.Equal(2, vm.UploadQueue!.PhotoCount);
    }

    [Fact]
    public async Task A_photo_changed_after_it_was_uploaded_is_not_moved_to_the_trash()
    {
        var plan = await new DriveUploader(_journal, hashCache: _cache).PlanFilesAsync(_api, _temp.PathOf("Photos"),
            new DriveFolderTarget(_api.Account.PermissionId, _photosId, "My Drive/Photos"),
            [Item("2024/Summer/new.jpg")]);
        await new DriveUploader(_journal, hashCache: _cache).RunAsync(plan);
        _temp.WriteImage("Photos/2024/Summer/new.jpg", seed: 99); // edited after the upload

        var report = await new UploadedFilesRemover(_trash).MoveAsync(plan, [Item("2024/Summer/new.jpg")],
            keepFolders: [_temp.PathOf("Photos")], reportNonEmpty: false);

        Assert.Equal(0, report.Moved);
        Assert.Contains(report.Kept, k => k.Contains("not in Google Drive"));
        Assert.True(File.Exists(_temp.PathOf("Photos/2024/Summer/new.jpg")));
    }

    private PhotoSift.Core.Import.ImportItem Item(string relative)
    {
        var file = new FileInfo(_temp.PathOf("Photos/" + relative));
        return new PhotoSift.Core.Import.ImportItem(file.FullName, relative, file.Length, file.LastWriteTimeUtc);
    }

    // ---- Download from Drive ---------------------------------------------------------------

    [Fact]
    public async Task Download_copies_a_kept_folders_photos_only_in_drive()
    {
        var bytes = File.ReadAllBytes(_temp.WriteImage("elsewhere/sunset.jpg", seed: 7));
        var modified = new DateTime(2023, 7, 14, 18, 30, 0, DateTimeKind.Utc);
        _api.AddFile("sunset.jpg", _summerId, bytes, modified);
        var vm = await OpenAsync();
        await SelectAsync(vm, Folder(vm, "Summer"));

        Assert.True(vm.CanShowDownload);
        Assert.StartsWith("Download 1 from Drive", vm.DownloadText);
        await vm.DownloadFromDriveCommand.ExecuteAsync(null);
        await vm.DriveTask;

        var local = _temp.PathOf("Photos/2024/Summer/sunset.jpg");
        Assert.Equal(bytes, File.ReadAllBytes(local));
        Assert.Equal(modified, File.GetLastWriteTimeUtc(local));
        Assert.False(vm.CanShowDownload); // on both now
        Assert.Contains(vm.Photos, p => p.Path == local && p.Status == MirrorStatus.OnBoth);
        Assert.StartsWith("Downloaded 1 photo(s)", vm.StatusText);
    }

    [Fact]
    public async Task Download_is_offered_only_for_folders_kept_on_the_computer()
    {
        _api.AddFile("sunset.jpg", _summerId, File.ReadAllBytes(_temp.WriteImage("elsewhere/sunset.jpg", seed: 7)));
        var vm = await OpenAsync();
        await SelectAsync(vm, Folder(vm, "Summer"));
        Assert.True(vm.CanShowDownload);

        vm.AfterUpload = AfterUploadMode.KeepNothing;
        Assert.False(vm.CanShowDownload);

        vm.AfterUpload = AfterUploadMode.ChosenFolders;
        Assert.False(vm.CanShowDownload);
        vm.KeepSelectedFolder = true;
        Assert.True(vm.CanShowDownload);
    }

    [Fact]
    public async Task A_download_never_replaces_a_file_and_skips_a_photo_that_is_here_already()
    {
        var folder = _temp.PathOf("dl");
        Directory.CreateDirectory(folder);
        var other = _temp.WriteImage("dl/a.jpg", seed: 10);
        var same = File.ReadAllBytes(_temp.WriteImage("dl/b.jpg", seed: 11));
        var newA = File.ReadAllBytes(_temp.WriteImage("elsewhere/a.jpg", seed: 12));
        var files = new[] { _api.AddFile("a.jpg", _photosId, newA), _api.AddFile("b.jpg", _photosId, same) }
            .Select(id => _api.Items.Single(i => i.Id == id)).ToList();
        var before = File.ReadAllBytes(other);

        var report = await new DriveDownloader().DownloadAsync(_api, folder, files);

        Assert.Equal([Path.Combine(folder, "a (1).jpg")], report.Downloaded);
        Assert.Equal(1, report.AlreadyHere);
        Assert.Equal(before, File.ReadAllBytes(other));
        Assert.Equal(newA, File.ReadAllBytes(Path.Combine(folder, "a (1).jpg")));
        Assert.Equal(["a (1).jpg", "a.jpg", "b.jpg"], Directory.GetFiles(folder).Select(Path.GetFileName).Order());
    }

    [Fact]
    public async Task A_download_that_fails_or_does_not_match_leaves_nothing_behind()
    {
        var folder = _temp.PathOf("dl");
        Directory.CreateDirectory(folder);
        var broken = _api.AddFile("broken.jpg", _photosId, File.ReadAllBytes(_temp.WriteImage("elsewhere/x.jpg", seed: 13)));
        var good = _api.AddFile("good.jpg", _photosId, File.ReadAllBytes(_temp.WriteImage("elsewhere/y.jpg", seed: 14)));
        _api.FailDownloadFor.Add(broken);
        var items = new[] { broken, good }.Select(id => _api.Items.Single(i => i.Id == id)).ToList();

        var report = await new DriveDownloader().DownloadAsync(_api, folder, items);

        Assert.Single(report.Downloaded);
        Assert.Contains(report.Problems, p => p.StartsWith("broken.jpg: not downloaded"));
        Assert.Equal(["good.jpg"], Directory.GetFiles(folder).Select(Path.GetFileName));

        _api.FailDownloadFor.Clear();
        _api.CorruptDownloads = true;
        var corrupt = await new DriveDownloader().DownloadAsync(_api, folder, [items[0]]);

        Assert.Empty(corrupt.Downloaded);
        Assert.Contains(corrupt.Problems, p => p.Contains("did not match"));
        Assert.Equal(["good.jpg"], Directory.GetFiles(folder).Select(Path.GetFileName));
    }

    [Theory]
    [InlineData("IMG_1.jpg", "IMG_1.jpg")]
    [InlineData("a:b?.jpg", "a_b_.jpg")]
    [InlineData("trip/day 1.jpg", "trip_day 1.jpg")]
    [InlineData("name. ", "name")]
    [InlineData("..", "photo")]
    public void Drive_names_become_safe_file_names(string name, string expected) =>
        Assert.Equal(expected, DriveDownloader.SafeFileName(name));

    [Fact]
    public async Task The_rest_client_downloads_a_files_contents()
    {
        var handler = new FakeHttpHandler((request, _) => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent([1, 2, 3, 4]),
        });
        var client = new DriveRestClient(new HttpClient(handler), new StaticTokens());
        using var stream = new MemoryStream();

        await client.DownloadFileAsync("abc", stream, null, CancellationToken.None);

        Assert.Equal([1, 2, 3, 4], stream.ToArray());
        var request = Assert.Single(handler.Requests).Request;
        Assert.Equal("https://www.googleapis.com/drive/v3/files/abc?alt=media", request.RequestUri!.ToString());
        Assert.Equal("Bearer", request.Headers.Authorization!.Scheme);
    }

    private sealed class StaticTokens : IAccessTokenProvider
    {
        public Task<string> GetAccessTokenAsync(CancellationToken cancellationToken) => Task.FromResult("token-1");

        public void InvalidateAccessToken(string accessToken)
        {
        }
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
