using System.Collections.Concurrent;
using System.Security.Cryptography;
using PhotoSift.Core.GoogleDrive;
using PhotoSift.Core.Storage;
using PhotoSift.Core.Upload;

namespace PhotoSift.Tests;

/// <summary>
/// A Google Drive folder as a storage target: the shared contract against a fake Drive, and what is particular to
/// uploading (copied, contents already in Drive skipped, planned folders, resuming, availability, errors).
/// </summary>
public sealed class GoogleDriveStorageTargetTests : StorageTargetContractTests
{
    private const int Chunk = 256 * 1024;

    private readonly FakeDriveApi _api = new();
    private readonly FakeDriveSession _session;
    private readonly UploadJournal _journal;
    private readonly GoogleDriveStorageTarget _target;
    private readonly StorageRoot _root;
    private readonly string _photosId;

    public GoogleDriveStorageTargetTests()
    {
        _session = new FakeDriveSession(_api);
        _journal = new UploadJournal(Temp.PathOf("upload.db"));
        _photosId = _api.AddFolder("Photos");
        // One file at a time, so a cancel after the first photo always finds the others not done.
        _target = new GoogleDriveStorageTarget(_session,
            new DriveUploader(_journal, chunkSize: Chunk, parallelUploads: 1), () => Temp.PathOf("Library"), folderRetryWait: TimeSpan.Zero);
        _root = GoogleDriveStorageTarget.RootFor(_api.Account.PermissionId, _photosId, "My Drive/Photos");
    }

    public override void Dispose()
    {
        _journal.Dispose();
        base.Dispose();
    }

    protected override IStorageTarget Target => _target;

    protected override StorageRoot Root => _root;

    protected override Task PutInTargetAsync(string relativeFolder, string name, byte[] contents)
    {
        var parent = _photosId;
        foreach (var segment in relativeFolder.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            parent = _api.Items.FirstOrDefault(i => i.IsFolder && i.Name == segment && i.Parents.Contains(parent))?.Id
                     ?? _api.AddFolder(segment, parent);
        }

        _api.AddFile(name, parent, contents, mimeType: name.EndsWith(".txt", StringComparison.Ordinal) ? "text/plain" : "image/jpeg");
        return Task.CompletedTask;
    }

    protected override Task<byte[]> ContentOfAsync(StorageEntry entry) => Task.FromResult(_api.ContentOf(entry.Id));

    private static string Md5Of(string path) => Convert.ToHexStringLower(MD5.HashData(File.ReadAllBytes(path)));

    [Fact]
    public void It_copies_photos_into_planned_folders_and_compares_by_Md5()
    {
        Assert.Equal("gdrive", _target.Id);
        Assert.Equal(TransferMode.Copy, _target.Capabilities.Mode);
        Assert.True(_target.Capabilities.ListingIncludesHashes);
        Assert.True(_target.Capabilities.SkipsContentAlreadyThere);
        Assert.True(_target.Capabilities.FoldersArePlanned);
        Assert.True(_target.Capabilities.CanResume);
    }

    [Fact]
    public async Task A_photo_is_uploaded_into_its_folder_and_stays_on_this_computer()
    {
        var local = LocalPhoto("beach.jpg", seed: 1);

        var plan = await _target.PlanAsync(_root, [new TransferRequest(local, "2024/Summer", Approved: false)], null, CancellationToken.None);
        var report = await _target.RunAsync(plan, null, CancellationToken.None);

        Assert.Equal(["2024", "2024/Summer"], plan.FoldersToCreate);
        var outcome = Assert.Single(report.Outcomes);
        Assert.Equal(TransferStatus.Done, outcome.Status);
        Assert.Equal("My Drive/Photos/2024/Summer/beach.jpg", outcome.Destination);
        Assert.Equal(ContentHash.Md5(Md5Of(local)), outcome.Hash);
        Assert.True(File.Exists(local));
        Assert.Equal("My Drive/Photos/2024/Summer/beach.jpg", _api.PathOf(_api.Find("beach.jpg")!.Id));
    }

    [Fact]
    public async Task Contents_already_in_the_folder_they_go_to_are_not_sent_and_identical_photos_go_once()
    {
        await PutInTargetAsync("2023", "old.jpg", Bytes(5));
        var same = Temp.WriteBytes("Inbox/copy-of-old.jpg", Bytes(5));
        var twin1 = LocalPhoto("twin.jpg", seed: 6);
        var twin2 = Temp.WriteBytes("Inbox/sub/twin.jpg", File.ReadAllBytes(twin1));

        var plan = await _target.PlanAsync(_root,
        [
            new TransferRequest(same, "2023", Approved: false),
            new TransferRequest(twin1, "2024", Approved: false),
            new TransferRequest(twin2, "2025", Approved: false),
        ], null, CancellationToken.None);

        Assert.Equal(same, Assert.Single(plan.AlreadyThere).Request.LocalPath);
        Assert.Equal(twin1, Assert.Single(plan.ToSend).Request.LocalPath);
        Assert.Equal(twin2, Assert.Single(plan.Identical).Request.LocalPath);
        Assert.Equal("2023", (await ReadAsync()).FolderOf(Assert.Single(plan.AlreadyThere).Hash!.Value));
    }

    [Fact]
    public async Task An_empty_photo_is_a_problem()
    {
        var empty = Temp.WriteBytes("Inbox/empty.jpg", []);

        var plan = await _target.PlanAsync(_root, [new TransferRequest(empty, "", Approved: false)], null, CancellationToken.None);

        Assert.Empty(plan.ToSend);
        Assert.Contains("empty", Assert.Single(plan.Problems).Reason);
    }

    [Fact]
    public async Task A_paused_upload_continues_its_session()
    {
        var big = LocalPhoto("big.jpg", seed: 7, length: 3 * Chunk);
        var request = new TransferRequest(big, "", Approved: true);
        using var cancel = new CancellationTokenSource();
        _api.FailChunk = n =>
        {
            if (n == 1)
            {
                cancel.Cancel(); // paused during the first request
            }

            return null;
        };

        var first = await _target.RunAsync(await _target.PlanAsync(_root, [request], null, CancellationToken.None), null, cancel.Token);
        _api.FailChunk = null;
        var started = _api.StartedUploads.Count;
        var plan = await _target.PlanAsync(_root, [request], null, CancellationToken.None);
        var second = await _target.RunAsync(plan, null, CancellationToken.None);

        Assert.True(first.WasCanceled);
        Assert.NotNull(Assert.Single(plan.ToSend).Resume); // the session from the journal
        Assert.Equal(TransferStatus.Done, Assert.Single(second.Outcomes).Status);
        Assert.Equal(started, _api.StartedUploads.Count); // no new session
        Assert.Equal(File.ReadAllBytes(big), _api.ContentOf(_api.Find("big.jpg")!.Id));
    }

    [Fact]
    public async Task Drive_still_having_a_photo_is_checked_before_it_is_trashed_on_this_computer()
    {
        await PutInTargetAsync("2024", "a.jpg", Bytes(8));
        var md5 = ContentHash.Md5(Convert.ToHexStringLower(MD5.HashData(Bytes(8))));

        Assert.Null(await _target.VerifyStillThereAsync(_root, "2024", md5, CancellationToken.None));
        Assert.Equal("Google Drive no longer has this photo in My Drive/Photos.",
            await _target.VerifyStillThereAsync(_root, "2024", ContentHash.Md5("00"), CancellationToken.None));
    }

    [Fact]
    public async Task Drive_is_asked_again_each_time_before_a_photo_is_trashed_on_this_computer()
    {
        await PutInTargetAsync("2024", "a.jpg", Bytes(8));
        var md5 = ContentHash.Md5(Convert.ToHexStringLower(MD5.HashData(Bytes(8))));
        Assert.Null(await _target.VerifyStillThereAsync(_root, "2024", md5, CancellationToken.None));

        _api.Remove(_api.Find("a.jpg")!.Id); // gone in Drive a moment later

        Assert.NotNull(await _target.VerifyStillThereAsync(_root, "2024", md5, CancellationToken.None));
    }

    [Fact]
    public async Task A_photo_moved_to_another_folder_in_Drive_is_still_found()
    {
        await PutInTargetAsync("2024", "a.jpg", Bytes(8));
        var md5 = ContentHash.Md5(Convert.ToHexStringLower(MD5.HashData(Bytes(8))));
        var other = _api.AddFolder("Other", _photosId);
        _api.Update(_api.Find("a.jpg")!.Id, item => item with { Parents = [other] });

        Assert.Null(await _target.VerifyStillThereAsync(_root, "2024", md5, CancellationToken.None));
    }

    [Fact]
    public async Task The_folders_are_read_without_files_and_a_folders_files_when_asked()
    {
        await PutInTargetAsync("2024", "a.jpg", Bytes(8));
        await PutInTargetAsync("2024/Summer", "b.jpg", Bytes(9));
        var listings = _api.FileListings;

        var folders = await _target.ReadFoldersAsync(_root, new List<string>(), CancellationToken.None);

        Assert.Equal(["", "2024", "2024/Summer"], folders.Folders.Keys.Order());
        Assert.All(folders.Folders.Values, f => Assert.Empty(f.Files));
        Assert.Equal(listings, _api.FileListings); // no file was listed

        var files = await _target.ReadFilesAsync(_root, folders.Folders["2024"], CancellationToken.None);

        var a = Assert.Single(files);
        Assert.Equal(("a.jpg", "2024"), (a.Name, a.RelativeFolder));
        Assert.NotNull(a.Hash);
    }

    /// <summary>Photos/A1…A4, each with B1…B4 inside, each with C1 inside: 4 + 16 + 16 folders.</summary>
    private void AddManyFolders()
    {
        for (var a = 1; a <= 4; a++)
        {
            var aId = _api.AddFolder($"A{a}", _photosId);
            for (var b = 1; b <= 4; b++)
            {
                _api.AddFolder("C1", _api.AddFolder($"B{b}", aId));
            }
        }
    }

    [Fact]
    public async Task Several_folders_are_listed_at_a_time_and_the_ones_found_are_reported_parents_first()
    {
        AddManyFolders();
        var atOnce = 0;
        var most = 0;
        _api.DuringListing = async _ =>
        {
            var now = Interlocked.Increment(ref atOnce);
            InterlockedMax(ref most, now);
            await Task.Delay(20);
            Interlocked.Decrement(ref atOnce);
        };
        var reported = new ConcurrentQueue<string>();
        var found = new SyncProgress<IReadOnlyList<StorageFolder>>(batch =>
        {
            foreach (var folder in batch)
            {
                reported.Enqueue(folder.RelativePath);
            }
        });

        var folders = await _target.ReadFoldersAsync(_root, new List<string>(), CancellationToken.None, found);

        Assert.Equal(37, folders.Folders.Count);
        Assert.Equal(GoogleDriveStorageTarget.ParallelFolderRequests, most);
        Assert.Equal(folders.Folders.Keys.Where(k => k.Length > 0).Order(), reported.Order());
        var order = reported.ToList();
        Assert.All(order.Where(p => p.Contains('/')), p => Assert.True(order.IndexOf(p[..p.LastIndexOf('/')]) < order.IndexOf(p), p));
    }

    [Fact]
    public async Task A_folder_Drive_asks_to_slow_down_for_is_listed_again_later_and_the_reading_goes_on()
    {
        AddManyFolders();
        var a2 = _api.Items.Single(i => i.Name == "A2").Id;
        _api.FailListingOnceFor.Add(a2);

        var folders = await _target.ReadFoldersAsync(_root, new List<string>(), CancellationToken.None);

        Assert.Equal(37, folders.Folders.Count);
        Assert.Contains("A2/B3/C1", folders.Folders.Keys);
    }

    [Fact]
    public async Task A_folder_that_keeps_failing_fails_the_reading()
    {
        AddManyFolders();
        _api.FailListingFor.Add(_api.Items.Single(i => i.Name == "A3").Id);

        var error = await Assert.ThrowsAsync<StorageException>(() => _target.ReadFoldersAsync(_root, new List<string>(), CancellationToken.None));

        Assert.Equal(StorageErrorKind.Transient, error.Kind);
    }

    private static void InterlockedMax(ref int target, int value)
    {
        for (var current = target; value > current; current = target)
        {
            if (Interlocked.CompareExchange(ref target, value, current) == current)
            {
                return;
            }
        }
    }

    /// <summary>Reports at once, on the reading's own thread (Progress&lt;T&gt; would post them later).</summary>
    private sealed class SyncProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }

    [Fact]
    public void The_root_is_unavailable_when_not_connected_read_only_or_of_another_account()
    {
        Assert.Null(_target.UnavailableReason(_root));
        Assert.Equal("This folder belongs to another Google account.", _target.UnavailableReason(_root with { AccountId = "other" }));

        _session.AllowsChanges = false;
        Assert.Contains("read-only", _target.UnavailableReason(_root));

        _session.IsConnected = false;
        Assert.Equal("Google Drive is not connected.", _target.UnavailableReason(_root));
    }

    [Fact]
    public async Task Drive_errors_are_storage_errors()
    {
        _api.FailListingFor.Add(_photosId);

        var error = await Assert.ThrowsAsync<StorageException>(() => _target.ReadAsync(_root, null, new List<string>(), CancellationToken.None));

        Assert.Equal(StorageErrorKind.Transient, error.Kind); // a server error (500): worth trying again later
        Assert.IsType<DriveApiException>(error.InnerException);
    }

    [Fact]
    public async Task Files_without_a_checksum_are_listed_without_a_hash_and_reported_once()
    {
        _api.AddFile("doc.jpg", _photosId, md5: null);
        var problems = new List<string>();

        var listing = await _target.ReadAsync(_root, null, problems, CancellationToken.None);

        Assert.Null(Assert.Single(listing.Folders[""].Files).Hash);
        Assert.Contains("no checksum", Assert.Single(problems));
    }
}
