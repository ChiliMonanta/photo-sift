using System.Diagnostics;
using PhotoSift.Core;
using PhotoSift.Core.Deletion;
using PhotoSift.Core.Hashing;
using PhotoSift.Core.Scanning;
using PhotoSift.Core.Sorting;
using PhotoSift.Core.Storage;

namespace PhotoSift.Tests;

/// <summary>
/// One file reached by two paths (a folder link: a junction on Windows, a symbolic link on macOS and Linux) is one file,
/// never a "copy" of itself that could be moved to the trash as a duplicate. Runs on every OS in CI.
/// </summary>
public sealed class FileIdentityTests : IDisposable
{
    private readonly TempFolder _temp = new();

    private readonly List<string> _links = [];

    public void Dispose()
    {
        // The links first, by themselves (never through them into the folder they lead to).
        foreach (var link in _links)
        {
            Directory.Delete(link);
        }

        _temp.Dispose();
    }

    /// <summary>Makes <paramref name="link"/> a link to the folder <paramref name="target"/>, as users make them.</summary>
    private void LinkFolder(string link, string target)
    {
        _links.Add(link);
        if (OperatingSystem.IsWindows())
        {
            // A junction (no administrator or developer mode needed, unlike a symbolic link).
            using var mklink = Process.Start(new ProcessStartInfo("cmd.exe", ["/c", "mklink", "/J", link, target])
            {
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            })!;
            mklink.StandardOutput.ReadToEnd();
            mklink.WaitForExit();
            Assert.Equal(0, mklink.ExitCode);
        }
        else
        {
            Directory.CreateSymbolicLink(link, target);
        }

        Assert.True(Directory.Exists(link));
    }

    [Fact]
    public void A_file_through_a_folder_link_is_the_same_file_and_a_copy_is_not()
    {
        var photo = _temp.WriteImage("Pictures/IMG_1.jpg", seed: 1);
        var copy = _temp.WriteImage("Pictures/IMG_1 copy.jpg", seed: 1);
        LinkFolder(_temp.PathOf("Link"), _temp.PathOf("Pictures"));
        var throughLink = _temp.PathOf("Link/IMG_1.jpg");

        Assert.True(FileIdentity.Same(photo, throughLink));
        Assert.True(FileIdentity.Same(photo, photo));
        Assert.False(FileIdentity.Same(photo, copy)); // the same bytes, another file
        Assert.NotNull(FileIdentity.Of(photo));
        Assert.Null(FileIdentity.Of(_temp.PathOf("Pictures/missing.jpg")));
    }

    [Fact]
    public async Task Scanning_a_folder_and_a_link_to_it_finds_real_copies_but_never_a_file_as_a_copy_of_itself()
    {
        var photo = _temp.WriteImage("Pictures/IMG_1.jpg", seed: 1);
        var copy = _temp.WriteImage("Pictures/backup/IMG_1.jpg", seed: 1);
        _temp.WriteImage("Pictures/IMG_2.jpg", seed: 2);
        LinkFolder(_temp.PathOf("Link"), _temp.PathOf("Pictures"));

        var result = await new DuplicateScanner(new Md5FileHasher(), workerCount: 2)
            .ScanAsync([_temp.PathOf("Pictures"), _temp.PathOf("Link")]);

        // IMG_1 and its real copy: two files, not four. IMG_2 is alone, not a "duplicate" of itself through the link.
        var group = Assert.Single(result.Groups);
        Assert.Equal(new[] { copy, photo }.Order(PathUtil.Comparer), group.Files.Select(f => f.Path).Order(PathUtil.Comparer));
        Assert.Equal(3, result.FilesScanned);
        Assert.Contains(result.Notices, n => n.Message.Contains("the same file as", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_file_is_never_deleted_as_a_duplicate_when_the_kept_copy_is_the_file_itself()
    {
        _temp.WriteImage("Pictures/IMG_1.jpg", seed: 1);
        LinkFolder(_temp.PathOf("Link"), _temp.PathOf("Pictures"));
        var hasher = new Md5FileHasher();
        var hash = await hasher.ComputeHashAsync(_temp.PathOf("Pictures/IMG_1.jpg"));
        var size = new FileInfo(_temp.PathOf("Pictures/IMG_1.jpg")).Length;

        // A group as an older or outside scan could make it: one file under two paths.
        var group = new DuplicateGroup(hash, size,
        [
            new ScannedFile(_temp.PathOf("Pictures/IMG_1.jpg"), size, File.GetLastWriteTimeUtc(_temp.PathOf("Pictures/IMG_1.jpg")), hash),
            new ScannedFile(_temp.PathOf("Link/IMG_1.jpg"), size, File.GetLastWriteTimeUtc(_temp.PathOf("Pictures/IMG_1.jpg")), hash),
        ]);
        var scan = new ScanResult([_temp.Root], [group], [], [], filesScanned: 2, wasCanceled: false);
        var trash = new FakeTrashService();

        var report = await new SafeDeleter(hasher, trash).MoveToTrashAsync(scan, [_temp.PathOf("Link/IMG_1.jpg")]);

        Assert.Empty(trash.Trashed);
        Assert.Equal(1, report.SkippedCount);
        Assert.Contains("two paths", report.Outcomes.Single().Reason);
    }

    [Fact]
    public async Task Organize_never_trashes_a_photo_as_the_same_photo_when_the_folder_has_the_photo_itself()
    {
        // The Inbox is a link to a folder in the photo folder: the "file already there" is the photo itself.
        var photo = _temp.WriteImage("Photos/2024/IMG_1.jpg", seed: 1);
        LinkFolder(_temp.PathOf("Inbox"), _temp.PathOf("Photos/2024"));
        var target = new LocalStorageTarget(new PhotoSorter(new FakeTrashService()));

        var plan = await target.PlanAsync(LocalStorageTarget.RootFor(_temp.PathOf("Photos")),
            [new TransferRequest(_temp.PathOf("Inbox/IMG_1.jpg"), "2024", Approved: false)], null, CancellationToken.None);

        Assert.Empty(plan.AlreadyThere);
        Assert.True(File.Exists(photo));
    }
}
