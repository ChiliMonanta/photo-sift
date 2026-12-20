using PhotoSift.Core.Deletion;
using PhotoSift.Core.Sorting;
using PhotoSift.Desktop.Platform;

namespace PhotoSift.Tests;

/// <summary>
/// Moving photos to the trash in batches (Organize's Delete): the photos that are ready go to the trash in one call,
/// each is checked afterwards, and one still there is tried on its own to report why.
/// </summary>
public sealed class TrashBatchTests : IDisposable
{
    private readonly TempFolder _temp = new();

    public void Dispose() => _temp.Dispose();

    [Fact]
    public async Task The_ready_photos_go_to_the_trash_in_one_call_and_a_changed_one_is_kept()
    {
        var trash = new BatchTrash();
        var files = Write(4);
        _temp.WriteImage("IMG_3.jpg", seed: 99, length: 5000); // changed since it was shown

        var report = await new PhotoSorter(trash: trash).MoveFilesToTrashAsync(files);

        Assert.Equal([[Path(1), Path(2), Path(4)]], trash.Batches);
        Assert.Empty(trash.Singles);
        Assert.Equal([Path(1), Path(2), Path(4)], report.Trashed);
        var kept = Assert.Single(report.Problems);
        Assert.Equal(Path(3), kept.Path);
        Assert.Contains("changed since it was shown", kept.Reason);
        Assert.True(File.Exists(Path(3)));
    }

    [Fact]
    public async Task A_photo_the_batch_left_is_tried_on_its_own_and_its_reason_reported()
    {
        var trash = new BatchTrash();
        trash.LeftByBatch.Add(Path(2));
        trash.LeftByBatch.Add(Path(3));
        trash.FailAlone[Path(3)] = "The file is in use (simulated).";
        var files = Write(3);

        var report = await new PhotoSorter(trash: trash).MoveFilesToTrashAsync(files);

        Assert.Equal([Path(2), Path(3)], trash.Singles);
        Assert.Equal([Path(1), Path(2)], report.Trashed);
        var kept = Assert.Single(report.Problems);
        Assert.Equal((Path(3), "The file is in use (simulated)."), (kept.Path, kept.Reason));
        Assert.True(File.Exists(Path(3)));
    }

    [Fact]
    public async Task When_the_batch_fails_the_photos_still_there_are_tried_one_at_a_time()
    {
        var trash = new BatchTrash { BatchThrowsAfter = 1 }; // takes the first, then fails
        var files = Write(3);

        var report = await new PhotoSorter(trash: trash).MoveFilesToTrashAsync(files);

        Assert.Equal([Path(2), Path(3)], trash.Singles);
        Assert.Equal([Path(1), Path(2), Path(3)], report.Trashed);
        Assert.Empty(report.Problems);
    }

    [Fact]
    public async Task One_photo_is_moved_on_its_own()
    {
        var trash = new BatchTrash();

        var report = await new PhotoSorter(trash: trash).MoveFilesToTrashAsync(Write(1));

        Assert.Empty(trash.Batches);
        Assert.Equal([Path(1)], trash.Singles);
        Assert.Equal([Path(1)], report.Trashed);
    }

    /// <summary>
    /// The real trash of the OS this runs on (Recycle Bin, Finder, gio), with a batch of generated files. Only on the
    /// CI machines, so a developer's own trash does not fill up with test files.
    /// </summary>
    [Fact]
    public async Task The_real_trash_takes_a_batch_on_this_OS()
    {
        if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true")
        {
            return;
        }

        var files = Write(3);

        // The batch call itself (without PhotoSorter, which would try a file left behind on its own) takes them all.
        await TrashServiceFactory.Create().MoveManyToTrashAsync(files.Select(f => f.Path).ToList());

        Assert.All(files, f => Assert.False(File.Exists(f.Path)));
    }

    private string Path(int i) => _temp.PathOf($"IMG_{i}.jpg");

    private List<ShownFile> Write(int count) =>
        Enumerable.Range(1, count).Select(i =>
        {
            var info = new FileInfo(_temp.WriteImage($"IMG_{i}.jpg", seed: i));
            return new ShownFile(info.FullName, info.Length, info.LastWriteTimeUtc);
        }).ToList();

    /// <summary>A trash that takes batches: records each batch and each file moved on its own.</summary>
    private sealed class BatchTrash : ITrashService
    {
        public List<List<string>> Batches { get; } = [];

        public List<string> Singles { get; } = [];

        /// <summary>Files a batch leaves in place (without failing), as an OS trash may.</summary>
        public HashSet<string> LeftByBatch { get; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Files that cannot be moved on their own either, with the reason.</summary>
        public Dictionary<string, string> FailAlone { get; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>The batch throws after moving this many files.</summary>
        public int? BatchThrowsAfter { get; init; }

        public Task MoveToTrashAsync(string path, CancellationToken cancellationToken = default)
        {
            Singles.Add(path);
            if (FailAlone.TryGetValue(path, out var reason))
            {
                throw new IOException(reason);
            }

            File.Delete(path);
            return Task.CompletedTask;
        }

        public Task MoveManyToTrashAsync(IReadOnlyList<string> paths, CancellationToken cancellationToken = default)
        {
            Batches.Add([.. paths]);
            var moved = 0;
            foreach (var path in paths.Where(p => !LeftByBatch.Contains(p)))
            {
                if (moved == BatchThrowsAfter)
                {
                    throw new IOException("The trash failed partway (simulated).");
                }

                File.Delete(path);
                moved++;
            }

            return Task.CompletedTask;
        }
    }
}
