using System.Runtime.CompilerServices;
using PhotoSift.Core.Hashing;
using PhotoSift.Core.Import;

namespace PhotoSift.Tests;

public sealed class PhotoImportTests : IDisposable
{
    private readonly TempFolder _temp = new();
    private readonly FakePhone _phone = new();

    public void Dispose() => _temp.Dispose();

    private string Destination => _temp.PathOf("Pictures");

    private string CopyOf(string relativePath) =>
        Path.Combine(Destination, "Pixel 8", Path.Combine(relativePath.Split('/')));

    private PhotoImporter Importer(long? freeSpace = null) =>
        new(_ => freeSpace) { RetryDelay = TimeSpan.Zero };

    private async Task<(ImportPlan Plan, ImportReport Report)> ImportAsync(
        PhotoImporter? importer = null, IProgress<ImportProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        importer ??= Importer();
        var plan = await importer.PlanAsync(_phone, Destination, cancellationToken: CancellationToken.None);
        var report = await importer.RunAsync(plan, progress, cancellationToken);
        return (plan, report);
    }

    private static string[] PartialFiles(string folder) =>
        Directory.Exists(folder)
            ? Directory.GetFiles(folder, "*" + PhotoImporter.PartialSuffix, SearchOption.AllDirectories)
            : [];

    [Fact]
    public async Task Photos_and_videos_are_copied_with_the_phones_folders_and_dates()
    {
        var photo = _phone.Add("Internal shared storage/DCIM/Camera/IMG_1.jpg", seed: 1, modified: new DateTime(2024, 6, 1, 12, 0, 0, DateTimeKind.Utc));
        var video = _phone.Add("Internal shared storage/DCIM/Camera/VID_1.mp4", seed: 2);
        _phone.Add("Internal shared storage/DCIM/.thumbnails/notes.txt", seed: 3);

        var (plan, report) = await ImportAsync();

        Assert.Equal(2, plan.ToCopy.Count);
        Assert.Equal(2, report.CopiedCount);
        Assert.Equal(_phone.Bytes(photo), File.ReadAllBytes(CopyOf(photo)));
        Assert.Equal(_phone.Bytes(video), File.ReadAllBytes(CopyOf(video)));
        Assert.Equal(new DateTime(2024, 6, 1, 12, 0, 0, DateTimeKind.Utc), File.GetLastWriteTimeUtc(CopyOf(photo)));
        Assert.False(File.Exists(CopyOf("Internal shared storage/DCIM/.thumbnails/notes.txt")));
        Assert.Empty(PartialFiles(Destination));
    }

    [Fact]
    public async Task Files_already_in_the_destination_are_skipped_without_reading_them_again()
    {
        _phone.Add("DCIM/IMG_1.jpg", seed: 1);
        _phone.Add("DCIM/IMG_2.jpg", seed: 2);
        await ImportAsync();
        _phone.Add("DCIM/IMG_3.jpg", seed: 3);
        _phone.Opened.Clear();

        var (plan, report) = await ImportAsync();

        Assert.Equal(2, plan.AlreadyCopied);
        Assert.Equal(["DCIM/IMG_3.jpg"], plan.ToCopy.Select(i => i.RelativePath));
        Assert.Equal(["DCIM/IMG_3.jpg"], _phone.Opened);
        Assert.Equal(1, report.CopiedCount);
    }

    [Fact]
    public async Task Photos_moved_away_from_the_destination_are_copied_again()
    {
        var photo = _phone.Add("DCIM/IMG_1.jpg", seed: 1);
        await ImportAsync();
        File.Delete(CopyOf(photo)); // e.g. sorted into the library, or an earlier test import that was emptied

        var (plan, report) = await ImportAsync();

        Assert.Equal(0, plan.AlreadyCopied);
        Assert.Equal(1, report.CopiedCount);
        Assert.Equal(_phone.Bytes(photo), File.ReadAllBytes(CopyOf(photo)));
    }

    [Fact]
    public async Task A_file_with_the_same_name_but_another_size_in_the_destination_does_not_count_as_copied()
    {
        var photo = _phone.Add("DCIM/IMG_1.jpg", seed: 1);
        _temp.WriteBytes(Path.GetRelativePath(_temp.Root, CopyOf(photo)), [1, 2, 3]);

        var (plan, _) = await ImportAsync();

        Assert.Equal(0, plan.AlreadyCopied);
        Assert.Single(plan.ToCopy);
    }

    [Fact]
    public async Task A_canceled_copy_leaves_no_broken_file_and_continues_where_it_stopped()
    {
        var first = _phone.Add("DCIM/IMG_1.jpg", seed: 1);
        var second = _phone.Add("DCIM/IMG_2.jpg", seed: 2, length: 3 * 1024 * 1024);
        var third = _phone.Add("DCIM/IMG_3.jpg", seed: 3);
        using var cts = new CancellationTokenSource();
        _phone.CancelAfterBytes(second, 1024 * 1024, cts);

        var (_, report) = await ImportAsync(cancellationToken: cts.Token);

        Assert.True(report.WasCanceled);
        Assert.Equal(1, report.CopiedCount);
        Assert.Equal(2, report.NotStarted);
        Assert.True(File.Exists(CopyOf(first)));
        Assert.False(File.Exists(CopyOf(second)));
        Assert.Empty(PartialFiles(Destination));

        _phone.Opened.Clear();
        var (plan, resumed) = await ImportAsync();

        Assert.Equal(1, plan.AlreadyCopied);
        Assert.Equal([second, third], _phone.Opened);
        Assert.Equal(2, resumed.CopiedCount);
        Assert.Equal(_phone.Bytes(second), File.ReadAllBytes(CopyOf(second)));
    }

    [Fact]
    public async Task After_a_crash_the_partial_copy_is_removed_and_the_file_copied_again()
    {
        var photo = _phone.Add("DCIM/IMG_1.jpg", seed: 1);
        // What a crash in the middle of a copy leaves behind: a partial file next to where the copy goes.
        var partial = CopyOf(photo) + PhotoImporter.PartialSuffix;
        Directory.CreateDirectory(Path.GetDirectoryName(partial)!);
        File.WriteAllBytes(partial, _phone.Bytes(photo)[..100]);

        var (plan, report) = await ImportAsync();

        Assert.Equal([photo], plan.Interrupted);
        Assert.Equal(1, report.CopiedCount);
        Assert.Equal(_phone.Bytes(photo), File.ReadAllBytes(CopyOf(photo)));
        Assert.Empty(PartialFiles(Destination));
    }

    [Fact]
    public async Task A_file_that_arrives_shorter_than_reported_is_discarded_and_reported()
    {
        var photo = _phone.Add("DCIM/IMG_1.jpg", seed: 1);
        _phone.Truncate(photo, 1000);

        var (_, report) = await ImportAsync();

        var outcome = Assert.Single(report.Outcomes);
        Assert.Equal(ImportStatus.Failed, outcome.Status);
        Assert.Contains("Keep Originals", outcome.Reason);
        Assert.False(File.Exists(CopyOf(photo)));
        Assert.Empty(PartialFiles(Destination));

        var (plan, _) = await ImportAsync();
        Assert.Single(plan.ToCopy); // tried again next time
    }

    [Fact]
    public async Task A_phone_that_stops_responding_stops_the_import_and_the_rest_is_copied_next_time()
    {
        var paths = Enumerable.Range(1, 6).Select(i => _phone.Add($"DCIM/IMG_{i}.jpg", seed: i)).ToList();
        _phone.FailFrom(paths[1]); // disconnected after the first file

        var (_, report) = await ImportAsync();

        Assert.Equal(1, report.CopiedCount);
        Assert.Equal(PhotoImporter.MaxFailuresInARow, report.FailedCount);
        Assert.Equal(2, report.NotStarted);
        Assert.Contains("connected and unlocked", report.StopReason);

        _phone.FailFrom(null);
        var (plan, resumed) = await ImportAsync();
        Assert.Equal(5, plan.ToCopy.Count);
        Assert.Equal(5, resumed.CopiedCount);
    }

    [Fact]
    public async Task Unreadable_files_in_a_row_are_skipped_while_the_phone_still_responds()
    {
        var paths = Enumerable.Range(1, 8).Select(i => _phone.Add($"DCIM/IMG_{i}.jpg", seed: i)).ToList();
        _phone.Unreadable(paths[1..6].ToArray()); // 5 bad files in a row, like iPhone photos kept only in iCloud

        var (_, report) = await ImportAsync();

        Assert.Null(report.StopReason);
        Assert.Equal(3, report.CopiedCount); // IMG_1, IMG_7 and IMG_8
        Assert.Equal(5, report.FailedCount);
        Assert.Equal(0, report.NotStarted);
        Assert.True(File.Exists(CopyOf(paths[7])));
    }

    [Fact]
    public async Task A_phone_stuck_after_a_read_error_is_connected_again_and_the_rest_is_copied()
    {
        var paths = Enumerable.Range(1, 6).Select(i => _phone.Add($"DCIM/IMG_{i}.jpg", seed: i)).ToList();
        _phone.Unreadable(paths[2]);
        _phone.StuckAfterAFailure = true;

        var (_, report) = await ImportAsync();

        Assert.Null(report.StopReason);
        Assert.Equal(5, report.CopiedCount);
        Assert.Equal(2, _phone.Reconnects); // after the file failed, and after it failed again when tried again
    }

    [Fact]
    public async Task Files_that_fail_are_tried_again_after_the_others_and_copied_when_they_can_be()
    {
        var paths = Enumerable.Range(1, 4).Select(i => _phone.Add($"DCIM/IMG_{i}.jpg", seed: i)).ToList();
        _phone.FailTimes(paths[0], 1); // fine the second time
        _phone.FailTimes(paths[2], 2); // fine the third time

        var (_, report) = await ImportAsync();

        Assert.Equal(4, report.CopiedCount);
        Assert.Equal(0, report.FailedCount);
        Assert.Equal(4, report.Outcomes.Count); // one outcome per file
        Assert.Equal(
            ["DCIM/IMG_1.jpg", "DCIM/IMG_2.jpg", "DCIM/IMG_3.jpg", "DCIM/IMG_4.jpg", "DCIM/IMG_1.jpg", "DCIM/IMG_3.jpg", "DCIM/IMG_3.jpg"],
            _phone.Opened);
        Assert.All(paths, p => Assert.Equal(_phone.Bytes(p), File.ReadAllBytes(CopyOf(p))));
    }

    [Fact]
    public async Task A_file_that_never_opens_is_tried_again_once_and_reported()
    {
        var bad = _phone.Add("DCIM/IMG_1.jpg", seed: 1);
        _phone.Add("DCIM/IMG_2.jpg", seed: 2);
        _phone.Unreadable(bad);

        var (_, report) = await ImportAsync();

        Assert.Equal(2, _phone.Opened.Count(p => p == bad)); // the retry round copied none of them, so no more rounds
        Assert.Equal(1, report.FailedCount);
        Assert.Equal(1, report.CopiedCount);
    }

    [Fact]
    public async Task Only_the_first_line_of_an_error_is_shown()
    {
        var photo = _phone.Add("DCIM/IMG_1.jpg", seed: 1);
        _phone.Unreadable(photo);
        _phone.FailureMessage = "The system cannot read from the specified device. (0x8007001E)\r\n   at MediaDevices.Item.OpenRead() in D:\\Item.cs:line 645";

        var (_, report) = await ImportAsync();

        Assert.Equal("Could not copy: The system cannot read from the specified device. (0x8007001E)", Assert.Single(report.Outcomes).Reason);
    }

    [Fact]
    public async Task Unreadable_files_do_not_block_the_import_when_the_rest_is_already_copied()
    {
        var copied = _phone.Add("DCIM/IMG_0.jpg", seed: 9);
        await ImportAsync();
        var bad = Enumerable.Range(1, 4).Select(i => _phone.Add($"DCIM/IMG_{i}.jpg", seed: i)).ToArray();
        var good = _phone.Add("DCIM/IMG_5.jpg", seed: 5);
        _phone.Unreadable(bad);

        var (_, report) = await ImportAsync(); // no file is copied before the bad ones: IMG_0 shows the phone responds

        Assert.Null(report.StopReason);
        Assert.Equal(1, report.CopiedCount);
        Assert.True(File.Exists(CopyOf(good)));
        Assert.True(File.Exists(CopyOf(copied)));
    }

    [Fact]
    public async Task A_different_file_with_the_same_name_gets_a_new_name_and_counts_as_copied_next_time()
    {
        var different = _phone.Add("DCIM/IMG_1.jpg", seed: 1);
        var identical = _phone.Add("DCIM/IMG_2.jpg", seed: 2);
        _temp.WriteBytes(Path.GetRelativePath(_temp.Root, CopyOf(different)), [1, 2, 3]);
        _temp.WriteBytes(Path.GetRelativePath(_temp.Root, CopyOf(identical)), _phone.Bytes(identical));

        var (plan, report) = await ImportAsync();

        Assert.Equal(1, plan.AlreadyCopied); // IMG_2.jpg: same path and size
        Assert.Equal([1, 2, 3], File.ReadAllBytes(CopyOf(different)));
        var renamed = Path.Combine(Path.GetDirectoryName(CopyOf(different))!, "IMG_1 (2).jpg");
        Assert.Equal(_phone.Bytes(different), File.ReadAllBytes(renamed));
        Assert.Equal(1, report.CopiedCount);

        var (again, _) = await ImportAsync();

        Assert.Equal(2, again.AlreadyCopied); // the numbered copy counts
        Assert.Empty(again.ToCopy);
    }

    [Fact]
    public async Task The_import_does_not_start_without_enough_free_space()
    {
        _phone.Add("DCIM/IMG_1.jpg", seed: 1);

        var plan = await Importer(freeSpace: 10_000).PlanAsync(_phone, Destination);

        Assert.Contains("Not enough free space", plan.Problem);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Importer().RunAsync(plan));
    }

    [Fact]
    public async Task Progress_counts_down_the_files_left()
    {
        for (var i = 1; i <= 3; i++)
        {
            _phone.Add($"DCIM/IMG_{i}.jpg", seed: i);
        }

        var reports = new List<ImportProgress>();
        await ImportAsync(progress: new SynchronousProgress<ImportProgress>(reports.Add));

        Assert.Equal(3, reports[0].FilesLeft);
        Assert.Equal("DCIM/IMG_1.jpg", reports[0].CurrentFile);
        Assert.Equal(0, reports[^1].FilesLeft);
        Assert.Equal(reports[^1].TotalBytes, reports[^1].CopiedBytes);
        Assert.Equal(reports.Select(r => r.FilesLeft).OrderByDescending(n => n), reports.Select(r => r.FilesLeft));
    }

    [Theory]
    [InlineData("DCIM/../../Windows/evil.jpg", new[] { "DCIM", "_", "_", "Windows", "evil.jpg" })]
    [InlineData("DCIM/a<b>:c.jpg", new[] { "DCIM", "a_b__c.jpg" })]
    [InlineData("DCIM/name. ", new[] { "DCIM", "name" })]
    public void Destination_paths_are_safe_and_stay_inside_the_destination(string relativePath, string[] expected)
    {
        var root = _temp.PathOf("dest");
        var path = PhotoImporter.DestinationPathFor(root, relativePath);

        Assert.Equal(Path.Combine([root, .. expected]), path);
        Assert.StartsWith(root + Path.DirectorySeparatorChar, Path.GetFullPath(path));
    }

    [Fact]
    public async Task Folders_can_be_imported_but_not_into_themselves()
    {
        var card = _temp.PathOf("Card");
        _temp.WriteImage("Card/DCIM/100CANON/IMG_1.jpg", seed: 1);
        _temp.WriteBytes("Card/DCIM/100CANON/MVI_1.mov", [1, 2, 3]);
        _temp.WriteBytes("Card/MISC/settings.dat", [4]);
        using var source = new FolderImportSource(card);

        var plan = await Importer().PlanAsync(source, Destination);
        var inside = await Importer().PlanAsync(source, Path.Combine(card, "Copies"));

        Assert.Equal(["DCIM/100CANON/IMG_1.jpg", "DCIM/100CANON/MVI_1.mov"], plan.ToCopy.Select(i => i.RelativePath).Order());
        Assert.Null(plan.Problem);
        Assert.Contains("outside the folder", inside.Problem);
    }

    // ---- Test doubles -----------------------------------------------------------------

    private sealed class SynchronousProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }

    /// <summary>An in-memory phone that can cancel, truncate, or stop responding at chosen files.</summary>
    private sealed class FakePhone : IImportSource
    {
        private readonly Dictionary<string, (byte[] Bytes, DateTime? Modified)> _files = new(StringComparer.Ordinal);
        private readonly Dictionary<string, int> _truncateTo = new(StringComparer.Ordinal);
        private (string Path, int Bytes, CancellationTokenSource Cts)? _cancel;
        private readonly HashSet<string> _unreadable = new(StringComparer.Ordinal);
        private string? _failFrom;
        private bool _disconnected;
        private bool _stuck;
        private readonly Dictionary<string, int> _failTimes = new(StringComparer.Ordinal);

        public string Id => "phone:Google|Pixel 8|ABC123";

        public string DisplayName => "Pixel 8";

        public List<string> Opened { get; } = [];

        public string Add(string relativePath, int seed, int length = 4096, DateTime? modified = null)
        {
            var bytes = new byte[length];
            new Random(seed).NextBytes(bytes);
            _files[relativePath] = (bytes, modified);
            return relativePath;
        }

        public byte[] Bytes(string path) => _files[path].Bytes;

        public void Move(string from, string to)
        {
            _files[to] = _files[from];
            _files.Remove(from);
        }

        public void Truncate(string path, int bytes) => _truncateTo[path] = bytes;

        public void CancelAfterBytes(string path, int bytes, CancellationTokenSource cts) => _cancel = (path, bytes, cts);

        /// <summary>
        /// The phone stops responding when <paramref name="path"/> is opened: from then on no file opens (also ones
        /// it sent before); null to connect it again.
        /// </summary>
        public void FailFrom(string? path)
        {
            _failFrom = path;
            _disconnected = false;
        }

        /// <summary>These files never open (like an iPhone photo kept only in iCloud); the phone keeps responding.</summary>
        public void Unreadable(params string[] paths) => _unreadable.UnionWith(paths);

        /// <summary>After a file fails, no file opens until <see cref="ReadFailed"/> connects again (like an iPhone after a read error).</summary>
        public bool StuckAfterAFailure { get; set; }

        /// <summary>The error message of a file that does not open.</summary>
        public string FailureMessage { get; set; } = "A device attached to the system is not functioning (simulated).";

        public int Reconnects { get; private set; }

        /// <summary>The file fails the first <paramref name="times"/> times it is opened, then opens fine (like a photo the iPhone is still converting).</summary>
        public void FailTimes(string path, int times) => _failTimes[path] = times;

        public void ReadFailed()
        {
            Reconnects++;
            _stuck = false;
        }

        public async IAsyncEnumerable<ImportItem> EnumerateAsync(IProgress<int>? found, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.Yield();
            var count = 0;
            foreach (var (path, file) in _files)
            {
                found?.Report(++count);
                yield return new ImportItem(path, path, file.Bytes.Length, file.Modified);
            }
        }

        public Task<Stream> OpenReadAsync(ImportItem item, CancellationToken cancellationToken)
        {
            Opened.Add(item.RelativePath);
            if (_disconnected || item.RelativePath == _failFrom)
            {
                _disconnected = true;
                throw new IOException("The device is not responding (simulated).");
            }

            if (_stuck)
            {
                throw new IOException("The phone is stuck (simulated).");
            }

            if (_failTimes.TryGetValue(item.RelativePath, out var times) && times > 0)
            {
                _failTimes[item.RelativePath] = times - 1;
                throw new IOException("The system cannot read from the specified device (simulated).");
            }

            if (_unreadable.Contains(item.RelativePath))
            {
                _stuck = StuckAfterAFailure;
                throw new IOException(FailureMessage);
            }

            var bytes = _files[item.Key].Bytes;
            if (_truncateTo.TryGetValue(item.Key, out var length))
            {
                bytes = bytes[..length];
            }

            Stream stream = new MemoryStream(bytes);
            if (_cancel is { } cancel && cancel.Path == item.Key)
            {
                stream = new CancelingStream(stream, cancel.Bytes, cancel.Cts);
            }

            return Task.FromResult(stream);
        }

        public void Dispose()
        {
        }
    }

    /// <summary>Requests cancellation once <c>limit</c> bytes were read, like a user clicking Cancel mid-file.</summary>
    private sealed class CancelingStream(Stream inner, int limit, CancellationTokenSource cts) : Stream
    {
        private int _read;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => inner.Length;

        public override long Position { get => _read; set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_read >= limit)
            {
                await cts.CancelAsync();
                cancellationToken.ThrowIfCancellationRequested();
            }

            var n = await inner.ReadAsync(buffer[..Math.Min(buffer.Length, 64 * 1024)], cancellationToken);
            _read += n;
            return n;
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
