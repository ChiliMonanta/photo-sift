using System.Collections.Concurrent;
using PhotoSift.Core.Caching;
using PhotoSift.Core.Sorting;
using PhotoSift.Core.Storage;

namespace PhotoSift.Tests;

/// <summary>
/// A folder on this computer as a storage target: the shared contract, and what is particular to moving on this
/// computer (moved, not copied; checks before each move; the hash cache; Undo). Generated photos in temp folders.
/// </summary>
public sealed class LocalStorageTargetTests : StorageTargetContractTests
{
    private readonly MemoryHashCache _cache = new();
    private readonly LocalStorageTarget _target;
    private readonly StorageRoot _root;

    public LocalStorageTargetTests()
    {
        _target = new LocalStorageTarget(new PhotoSorter(_cache));
        Directory.CreateDirectory(Temp.PathOf("Photos"));
        _root = LocalStorageTarget.RootFor(Temp.PathOf("Photos"));
    }

    protected override IStorageTarget Target => _target;

    protected override StorageRoot Root => _root;

    protected override Task PutInTargetAsync(string relativeFolder, string name, byte[] contents)
    {
        Temp.WriteBytes(Path.Combine("Photos", relativeFolder, name), contents);
        return Task.CompletedTask;
    }

    protected override Task<byte[]> ContentOfAsync(StorageEntry entry) => File.ReadAllBytesAsync(entry.Id);

    private async Task<(TransferPlan Plan, TransferReport Report)> MoveAsync(params TransferRequest[] requests)
    {
        var plan = await _target.PlanAsync(_root, requests, null, CancellationToken.None);
        return (plan, await _target.RunAsync(plan, null, CancellationToken.None));
    }

    [Fact]
    public void It_moves_photos_and_compares_by_Md5()
    {
        Assert.Equal("local", _target.Id);
        Assert.Equal(TransferMode.Move, _target.Capabilities.Mode);
        Assert.Equal(HashKind.Md5, _target.Capabilities.HashKind);
        Assert.False(_target.Capabilities.FoldersArePlanned);
        Assert.False(_target.Capabilities.ListingIncludesHashes);
    }

    [Fact]
    public async Task A_photo_is_moved_into_the_folder_and_leaves_where_it_was()
    {
        Directory.CreateDirectory(Temp.PathOf("Photos/2024/Summer"));
        var local = LocalPhoto("beach.jpg", seed: 1);

        var (plan, report) = await MoveAsync(new TransferRequest(local, "2024/Summer", Approved: false));

        Assert.Empty(plan.Problems);
        Assert.Empty(plan.AlreadyThere);
        Assert.Empty(plan.FoldersToCreate);
        var outcome = Assert.Single(report.Outcomes);
        Assert.Equal(TransferStatus.Done, outcome.Status);
        Assert.Equal(Temp.PathOf("Photos/2024/Summer/beach.jpg"), outcome.Destination);
        Assert.False(File.Exists(local));
        Assert.True(File.Exists(Temp.PathOf("Photos/2024/Summer/beach.jpg")));
    }

    [Fact]
    public async Task Photos_that_cannot_be_moved_are_problems_with_the_reason()
    {
        Directory.CreateDirectory(Temp.PathOf("Photos/2024"));
        var alreadyThere = Temp.WriteImage("Photos/2024/here.jpg", seed: 2);
        var local = LocalPhoto("a.jpg", seed: 3);

        var plan = await _target.PlanAsync(_root,
        [
            new TransferRequest(alreadyThere, "2024", Approved: false),
            new TransferRequest(local, "gone", Approved: false),
            new TransferRequest(local, "../outside", Approved: false),
        ], null, CancellationToken.None);

        Assert.Empty(plan.ToSend);
        Assert.Equal(
            ["The file is already in that folder.", "The target folder no longer exists.", "\"../outside\" is not a valid folder."],
            plan.Problems.Select(p => p.Reason));
    }

    [Fact]
    public async Task A_photo_that_changed_place_after_planning_is_not_moved()
    {
        Directory.CreateDirectory(Temp.PathOf("Photos/2024"));
        var local = LocalPhoto("a.jpg", seed: 4);
        var plan = await _target.PlanAsync(_root, [new TransferRequest(local, "2024", Approved: false)], null, CancellationToken.None);
        File.Delete(local);

        var report = await _target.RunAsync(plan, null, CancellationToken.None);

        var outcome = Assert.Single(report.Outcomes);
        Assert.Equal(TransferStatus.Failed, outcome.Status);
        Assert.Equal("The file is no longer there.", outcome.Reason);
    }

    [Fact]
    public async Task The_cached_hash_follows_the_photo()
    {
        Directory.CreateDirectory(Temp.PathOf("Photos/2024"));
        var local = LocalPhoto("a.jpg", seed: 5);
        var info = new FileInfo(local);
        _cache.Set(local, info.Length, info.LastWriteTimeUtc, "abcd");

        var (_, report) = await MoveAsync(new TransferRequest(local, "2024", Approved: false));

        var moved = Assert.Single(report.Outcomes).Destination!;
        Assert.Equal(ContentHash.Md5("abcd"), _cache.TryGet(HashKind.Md5, moved, info.Length, info.LastWriteTimeUtc));
    }

    [Fact]
    public async Task A_run_can_be_undone_as_a_move()
    {
        Directory.CreateDirectory(Temp.PathOf("Photos/2024"));
        var local = LocalPhoto("a.jpg", seed: 6);
        var (_, report) = await MoveAsync(new TransferRequest(local, "2024", Approved: false));

        var undone = new PhotoSorter(_cache).Undo(LocalStorageTarget.ToMoveReport(report));

        Assert.Single(undone.Moved);
        Assert.True(File.Exists(local));
        Assert.False(File.Exists(Temp.PathOf("Photos/2024/a.jpg")));
    }

    [Fact]
    public async Task Folders_are_created_at_once_with_the_ones_above_them()
    {
        await _target.CreateFolderAsync(_root, "2025/Trips/Rome", CancellationToken.None);

        Assert.True(Directory.Exists(Temp.PathOf("Photos/2025/Trips/Rome")));
        var invalid = await Assert.ThrowsAsync<StorageException>(() => _target.CreateFolderAsync(_root, "2025/a?b", CancellationToken.None));
        Assert.Contains("cannot contain", invalid.Message);
    }

    [Fact]
    public async Task Reading_skips_hidden_folders_and_a_missing_root_is_an_error()
    {
        await PutInTargetAsync(".thumbnails", "t.jpg", Bytes(7));
        File.SetAttributes(Temp.PathOf("Photos/.thumbnails"), FileAttributes.Directory | FileAttributes.Hidden);

        var listing = await ReadAsync();

        Assert.DoesNotContain(".thumbnails", listing.Folders.Keys);
        var gone = LocalStorageTarget.RootFor(Temp.PathOf("Nowhere"));
        Assert.NotNull(_target.UnavailableReason(gone));
        var error = await Assert.ThrowsAsync<StorageException>(() => _target.ReadAsync(gone, null, [], CancellationToken.None));
        Assert.Equal(StorageErrorKind.NotFound, error.Kind);
    }

    private sealed class MemoryHashCache : IHashCache
    {
        private readonly ConcurrentDictionary<string, (long, DateTime, string)> _entries = new(StringComparer.OrdinalIgnoreCase);

        public string? TryGet(string path, long size, DateTime lastWriteUtc) =>
            _entries.TryGetValue(path, out var e) && e.Item1 == size && e.Item2 == lastWriteUtc ? e.Item3 : null;

        public void Set(string path, long size, DateTime lastWriteUtc, string hash) => _entries[path] = (size, lastWriteUtc, hash);
    }
}
