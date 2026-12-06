using System.Collections.Concurrent;
using System.Security.Cryptography;
using PhotoSift.Core.Caching;
using PhotoSift.Core.Storage;

namespace PhotoSift.Tests;

/// <summary>The storage adapter types (docs/storage-adapters.md §3): content hashes and listings.</summary>
public sealed class StorageTypesTests : IDisposable
{
    private static readonly StorageRoot Root = new("gdrive", "12345", "root-id", "My Drive/Photos");
    private static readonly DateTime Read = new(2026, 12, 6, 10, 0, 0, DateTimeKind.Utc);

    private readonly TempFolder _temp = new();

    public void Dispose() => _temp.Dispose();

    // ---- ContentHash -------------------------------------------------------------------------

    [Fact]
    public void Hashes_of_the_same_kind_are_equal_ignoring_case()
    {
        var lower = new ContentHash(HashKind.Md5, "abc123");
        var upper = new ContentHash(HashKind.Md5, "ABC123");

        Assert.Equal(lower, upper);
        Assert.True(lower == upper);
        Assert.Equal(lower.GetHashCode(), upper.GetHashCode());
        Assert.NotEqual(lower, new ContentHash(HashKind.Md5, "abc124"));
    }

    [Fact]
    public void An_Md5_hash_is_kept_as_lowercase_hex()
    {
        Assert.Equal("abc123", ContentHash.Md5("ABC123").Value);
        Assert.Equal(HashKind.Md5, ContentHash.Md5("abc123").Kind);
    }

    [Fact]
    public async Task The_Md5_hasher_matches_the_file_hasher()
    {
        var path = _temp.WriteImage("a.jpg", seed: 1);
        var expected = Convert.ToHexStringLower(MD5.HashData(File.ReadAllBytes(path)));

        var hash = await new Md5ContentHasher().ComputeAsync(path, CancellationToken.None);

        Assert.Equal(HashKind.Md5, new Md5ContentHasher().Kind);
        Assert.Equal(ContentHash.Md5(expected), hash);
    }

    [Fact]
    public void The_hash_cache_stores_and_finds_Md5_by_kind()
    {
        var cache = new MemoryHashCache();
        var written = new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        cache.Set("C:/a.jpg", 10, written, ContentHash.Md5("ABCDEF"));

        Assert.Equal(ContentHash.Md5("abcdef"), cache.TryGet(HashKind.Md5, "C:/a.jpg", 10, written));
        Assert.Null(cache.TryGet(HashKind.Md5, "C:/a.jpg", 11, written)); // changed since
        Assert.Equal("abcdef", cache.TryGet("C:/a.jpg", 10, written)); // the cache itself is unchanged: MD5 as text
    }

    // ---- StorageListing ----------------------------------------------------------------------

    private static StorageEntry Entry(string folder, string name, string? md5) =>
        new($"{folder}/{name}", folder, name, 100, Read, md5 is null ? null : ContentHash.Md5(md5));

    [Fact]
    public void FolderOf_finds_the_folder_with_these_contents_anywhere_in_the_root()
    {
        var listing = new StorageListing(Root, Read,
        [
            new StorageFolder("", "", [Entry("", "root.jpg", "aaaa")]),
            new StorageFolder("2024/Summer", "Summer", [Entry("2024/Summer", "beach.jpg", "bbbb")]),
        ]);

        Assert.Equal("2024/Summer", listing.FolderOf(ContentHash.Md5("BBBB")));
        Assert.Equal("", listing.FolderOf(ContentHash.Md5("aaaa")));
        Assert.Null(listing.FolderOf(ContentHash.Md5("cccc")));
    }

    [Fact]
    public void FolderOf_takes_the_first_folder_by_path_when_several_have_the_contents()
    {
        var listing = new StorageListing(Root, Read,
        [
            new StorageFolder("b", "b", [Entry("b", "x.jpg", "dddd")]),
            new StorageFolder("A", "A", [Entry("A", "y.jpg", "dddd")]),
        ]);

        Assert.Equal("A", listing.FolderOf(ContentHash.Md5("dddd")));
    }

    [Fact]
    public void Files_listed_without_a_hash_never_match()
    {
        var listing = new StorageListing(Root, Read, [new StorageFolder("", "", [Entry("", "a.jpg", null)])]);

        Assert.Null(listing.FolderOf(ContentHash.Md5("")));
        Assert.Single(listing.Folders[""].Files);
    }

    [Fact]
    public void Folders_are_found_ignoring_case_and_folders_differing_only_by_case_are_one()
    {
        var listing = new StorageListing(Root, Read,
        [
            new StorageFolder("2024/Summer", "Summer", [Entry("2024/Summer", "a.jpg", "1111")]),
            new StorageFolder("2024/summer", "summer", [Entry("2024/summer", "b.jpg", "2222")]),
        ]);

        var folder = Assert.Single(listing.Folders).Value;
        Assert.Same(folder, listing.Folders["2024/SUMMER"]);
        Assert.Equal("Summer", folder.Name);
        Assert.Equal(["a.jpg", "b.jpg"], folder.Files.Select(f => f.Name));
        Assert.Equal("2024/Summer", listing.FolderOf(ContentHash.Md5("2222")));
        Assert.Same(Root, listing.Root);
        Assert.Equal(Read, listing.ReadUtc);
    }

    // ---- Media, plans, errors ----------------------------------------------------------------

    [Theory]
    [InlineData("IMG_1.JPG", null, true)]
    [InlineData("clip.mp4", null, true)]
    [InlineData("notes.txt", null, false)]
    [InlineData("photo", "image/heic", true)]
    [InlineData("movie", "video/quicktime", true)]
    [InlineData("doc", "application/pdf", false)]
    public void Media_is_known_by_name_or_by_type(string name, string? mimeType, bool expected) =>
        Assert.Equal(expected, StorageMedia.IsMedia(name, mimeType));

    [Fact]
    public void A_plan_counts_the_bytes_to_send_and_a_report_counts_outcomes()
    {
        var request = new TransferRequest("C:/a.jpg", "2024", Approved: false);
        var item = new TransferItem(request, 300, ContentHash.Md5("aa"));
        var plan = new TransferPlan
        {
            Root = Root,
            ToSend = [item, item with { Size = 200 }],
            AlreadyThere = [],
            Identical = [],
            FoldersToCreate = ["2024"],
            Problems = [new TransferProblem(request with { LocalPath = "C:/b.jpg" }, "⚠ Missing")],
        };
        var report = new TransferReport(
            [new TransferOutcome(item, TransferStatus.Done, "Photos/2024/a.jpg", item.Hash, null),
             new TransferOutcome(item, TransferStatus.Failed, null, null, "Network")],
            wasCanceled: false, stopReason: null, notStarted: 1);

        Assert.Equal(500, plan.BytesToSend);
        Assert.Equal(1, report.DoneCount);
        Assert.Equal(1, report.FailedCount);
        Assert.Equal(2, new TransferProgress(5, 2, 1, 100, 40, null, 0).FilesLeft);
        Assert.Equal(StorageErrorKind.QuotaExceeded, new StorageException(StorageErrorKind.QuotaExceeded, "Full").Kind);
    }

    private sealed class MemoryHashCache : IHashCache
    {
        private readonly ConcurrentDictionary<string, (long, DateTime, string)> _entries = new(StringComparer.OrdinalIgnoreCase);

        public string? TryGet(string path, long size, DateTime lastWriteUtc) =>
            _entries.TryGetValue(path, out var e) && e.Item1 == size && e.Item2 == lastWriteUtc ? e.Item3 : null;

        public void Set(string path, long size, DateTime lastWriteUtc, string hash) => _entries[path] = (size, lastWriteUtc, hash);
    }
}
