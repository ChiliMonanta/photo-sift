using PhotoSift.Core.Storage;

namespace PhotoSift.Tests;

/// <summary>
/// What every storage target must do (docs/storage-adapters.md §7). Each adapter runs these with its own root: a temp
/// folder for this computer, a fake Drive for Google Drive. The photos are generated.
/// </summary>
public abstract class StorageTargetContractTests : IDisposable
{
    protected TempFolder Temp { get; } = new();

    protected abstract IStorageTarget Target { get; }

    protected abstract StorageRoot Root { get; }

    /// <summary>Puts a file in the target as if it was there before (creating its folders).</summary>
    protected abstract Task PutInTargetAsync(string relativeFolder, string name, byte[] contents);

    /// <summary>A listed file's contents, read from the target.</summary>
    protected abstract Task<byte[]> ContentOfAsync(StorageEntry entry);

    public virtual void Dispose() => Temp.Dispose();

    /// <summary>A photo on this computer to put in the target (outside the target's root).</summary>
    protected string LocalPhoto(string name, int seed, int length = 4096) => Temp.WriteImage($"Inbox/{name}", seed, length);

    protected static byte[] Bytes(int seed, int length = 4096)
    {
        var bytes = new byte[length];
        new Random(seed).NextBytes(bytes);
        bytes[0] = 0xFF; // a JPEG-like start, as generated photos have
        bytes[1] = 0xD8;
        return bytes;
    }

    protected Task<StorageListing> ReadAsync() => Target.ReadAsync(Root, null, new List<string>(), CancellationToken.None);

    private async Task<TransferReport> SendAsync(IReadOnlyList<TransferRequest> requests, CancellationToken cancellationToken = default,
        IProgress<TransferProgress>? progress = null)
    {
        var plan = await Target.PlanAsync(Root, requests, null, CancellationToken.None);
        return await Target.RunAsync(plan, progress, cancellationToken);
    }

    private static IEnumerable<string> Names(StorageListing listing, string folder) =>
        listing.Folders.TryGetValue(folder, out var f) ? f.Files.Select(e => e.Name).Order(StringComparer.Ordinal) : [];

    [Fact]
    public async Task Reading_sees_nested_folders_and_only_photos_and_videos()
    {
        await PutInTargetAsync("", "root.jpg", Bytes(1));
        await PutInTargetAsync("2024/Summer", "beach.jpg", Bytes(2));
        await PutInTargetAsync("2024/Summer", "notes.txt", [1, 2, 3]);

        var listing = await ReadAsync();

        Assert.Equal(["root.jpg"], Names(listing, ""));
        Assert.Contains("2024", listing.Folders.Keys, StringComparer.OrdinalIgnoreCase);
        Assert.Equal(["beach.jpg"], Names(listing, "2024/SUMMER")); // folder names ignore case
        Assert.Equal("Summer", listing.Folders["2024/Summer"].Name);
        Assert.Equal(4096, listing.Folders["2024/Summer"].Files.Single().Size);
    }

    [Fact]
    public async Task A_name_that_is_taken_gets_a_numbered_name_and_nothing_is_overwritten()
    {
        await PutInTargetAsync("2024", "IMG_1.jpg", Bytes(10));
        var local = LocalPhoto("IMG_1.jpg", seed: 11);
        var mine = await File.ReadAllBytesAsync(local);

        var report = await SendAsync([new TransferRequest(local, "2024", Approved: false)]);

        Assert.Equal(TransferStatus.Done, Assert.Single(report.Outcomes).Status);
        var listing = await ReadAsync();
        Assert.Equal(["IMG_1 (2).jpg", "IMG_1.jpg"], Names(listing, "2024"));
        var files = listing.Folders["2024"].Files.ToDictionary(f => f.Name);
        Assert.Equal(Bytes(10), await ContentOfAsync(files["IMG_1.jpg"]));
        Assert.Equal(mine, await ContentOfAsync(files["IMG_1 (2).jpg"]));
    }

    [Fact]
    public async Task Planning_changes_nothing()
    {
        await PutInTargetAsync("2024", "old.jpg", Bytes(20));
        var local = LocalPhoto("new.jpg", seed: 21);
        var before = await ReadAsync();

        var plan = await Target.PlanAsync(Root, [new TransferRequest(local, "2024", Approved: false)], null, CancellationToken.None);

        Assert.Single(plan.ToSend);
        Assert.True(File.Exists(local));
        var after = await ReadAsync();
        Assert.Equal(before.Folders.Keys.Order(StringComparer.Ordinal), after.Folders.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(Names(before, "2024"), Names(after, "2024"));
    }

    [Fact]
    public async Task A_cancel_stops_the_run_and_leaves_no_partial_file()
    {
        await PutInTargetAsync("2024", "old.jpg", Bytes(30));
        var requests = Enumerable.Range(1, 3)
            .Select(i => new TransferRequest(LocalPhoto($"IMG_{i}.jpg", seed: 30 + i), "2024", Approved: false)).ToList();
        using var cancel = new CancellationTokenSource();

        // Canceled once the first photo is done.
        var report = await SendAsync(requests, cancel.Token, new SyncProgress(p =>
        {
            if (p.DoneFiles >= 1)
            {
                cancel.Cancel();
            }
        }));

        Assert.True(report.WasCanceled);
        Assert.True(report.DoneCount < 3);
        Assert.Equal(3, report.Outcomes.Count + report.NotStarted);
        var listing = await ReadAsync();
        Assert.All(listing.Folders["2024"].Files, f => Assert.Equal(4096, f.Size)); // whole files only
        Assert.Equal(1 + report.DoneCount, listing.Folders["2024"].Files.Count);
    }

    [Fact]
    public async Task A_missing_photo_is_a_problem_and_the_others_still_go()
    {
        await PutInTargetAsync("2024", "old.jpg", Bytes(40));
        var present = LocalPhoto("here.jpg", seed: 41);
        var missing = Temp.PathOf("Inbox/gone.jpg");

        var plan = await Target.PlanAsync(Root,
            [new TransferRequest(missing, "2024", Approved: false), new TransferRequest(present, "2024", Approved: false)],
            null, CancellationToken.None);
        var report = await Target.RunAsync(plan, null, CancellationToken.None);

        Assert.Equal(missing, Assert.Single(plan.Problems).Request.LocalPath);
        Assert.Equal(TransferStatus.Done, Assert.Single(report.Outcomes).Status);
        Assert.Contains("here.jpg", Names(await ReadAsync(), "2024"));
    }

    [Fact]
    public async Task The_capabilities_say_which_calls_are_not_supported()
    {
        var create = Target.CreateFolderAsync(Root, "2025", CancellationToken.None);
        if (Target.Capabilities.FoldersArePlanned)
        {
            await Assert.ThrowsAsync<NotSupportedException>(() => create);
        }
        else
        {
            await create;
            Assert.Contains("2025", (await ReadAsync()).Folders.Keys, StringComparer.OrdinalIgnoreCase);
        }

        if (Target.Capabilities.Mode == TransferMode.Move)
        {
            await Assert.ThrowsAsync<NotSupportedException>(() =>
                Target.VerifyStillThereAsync(Root, "", ContentHash.Md5("00"), CancellationToken.None));
        }
        else
        {
            Assert.NotNull(await Target.VerifyStillThereAsync(Root, "", ContentHash.Md5("00"), CancellationToken.None));
        }

        Assert.Null(Target.UnavailableReason(Root));
    }

    /// <summary>Reports on the calling thread right away, so a test can act on a report before the run goes on.</summary>
    private sealed class SyncProgress(Action<TransferProgress> report) : IProgress<TransferProgress>
    {
        public void Report(TransferProgress value) => report(value);
    }
}
