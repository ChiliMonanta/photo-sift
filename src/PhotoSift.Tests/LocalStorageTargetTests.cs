using System.Collections.Concurrent;
using PhotoSift.Core.Sorting;
using PhotoSift.Core.Storage;

namespace PhotoSift.Tests;

/// <summary>
/// A folder on this computer as a storage target: the shared contract, and what is particular to moving on this
/// computer (moved, not copied; checks before each move; Undo). Generated photos in temp folders.
/// </summary>
public sealed class LocalStorageTargetTests : StorageTargetContractTests
{
    private readonly LocalStorageTarget _target;
    private readonly StorageRoot _root;

    public LocalStorageTargetTests()
    {
        _target = new LocalStorageTarget(new PhotoSorter());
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
    public async Task A_run_can_be_undone_as_a_move()
    {
        Directory.CreateDirectory(Temp.PathOf("Photos/2024"));
        var local = LocalPhoto("a.jpg", seed: 6);
        var (_, report) = await MoveAsync(new TransferRequest(local, "2024", Approved: false));

        var undone = new PhotoSorter().Undo(LocalStorageTarget.ToMoveReport(report));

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

    // ---- The same photo in the folder already ----------------------------------------------------

    [Fact]
    public async Task A_photo_whose_folder_has_it_already_with_its_name_is_planned_as_already_there_not_moved()
    {
        Temp.WriteBytes("Photos/2024/same.jpg", Bytes(1));
        Temp.WriteBytes("Photos/2024/other.jpg", Bytes(2)); // same size, other contents
        Temp.WriteBytes("Photos/2024/bigger.jpg", Bytes(3, length: 8192));
        var same = Temp.WriteBytes("Inbox/same.jpg", Bytes(1));
        var other = Temp.WriteBytes("Inbox/other.jpg", Bytes(4));
        var bigger = Temp.WriteBytes("Inbox/bigger.jpg", Bytes(3));

        var plan = await _target.PlanAsync(_root,
        [
            new TransferRequest(same, "2024", Approved: false),
            new TransferRequest(other, "2024", Approved: false),
            new TransferRequest(bigger, "2024", Approved: false),
        ], null, CancellationToken.None);

        var there = Assert.Single(plan.AlreadyThere);
        Assert.Equal(same, there.Request.LocalPath);
        Assert.Equal("2024", there.FoundIn);
        Assert.Equal([other, bigger], plan.ToSend.Select(i => i.Request.LocalPath)); // moved as "(2)", as before
    }

    [Fact]
    public async Task A_photo_already_there_goes_to_the_trash_only_when_both_files_are_still_the_same()
    {
        var trash = new FakeTrashService();
        var target = new LocalStorageTarget(new PhotoSorter(trash));
        Temp.WriteBytes("Photos/2024/a.jpg", Bytes(1));
        Temp.WriteBytes("Photos/2024/b.jpg", Bytes(2));
        var a = Temp.WriteBytes("Inbox/a.jpg", Bytes(1));
        var b = Temp.WriteBytes("Inbox/b.jpg", Bytes(2));
        var plan = await target.PlanAsync(_root,
            [new TransferRequest(a, "2024", Approved: false), new TransferRequest(b, "2024", Approved: false)], null, CancellationToken.None);
        Assert.Equal(2, plan.AlreadyThere.Count);
        Temp.WriteBytes("Photos/2024/b.jpg", Bytes(5)); // the one in the folder changed after the review

        var report = await target.TrashAlreadyThereAsync(plan, CancellationToken.None);

        Assert.Equal([a], report.Trashed);
        Assert.Equal([a], trash.Trashed);
        Assert.True(File.Exists(b)); // kept
        Assert.Contains("no longer the same photo", Assert.Single(report.Problems).Reason);
        Assert.True(File.Exists(Temp.PathOf("Photos/2024/a.jpg"))); // the one in the folder is never touched
    }
}
