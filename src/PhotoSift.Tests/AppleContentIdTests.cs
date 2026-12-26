using System.Security.Cryptography;
using PhotoSift.Core.Hashing;
using PhotoSift.Core.Import;
using PhotoSift.Core.Scanning;
using PhotoSift.Core.Sorting;
using PhotoSift.Core.Storage;

namespace PhotoSift.Tests;

/// <summary>
/// iPhone JPEGs that differ only in Apple's Live Photo ID (written anew each time the iPhone sends a photo) count as the
/// same photo, everywhere PhotoSift compares files; every other file is compared by its MD5 alone. Generated files only.
/// </summary>
public sealed class AppleContentIdTests : IDisposable
{
    private readonly TempFolder _temp = new();

    public void Dispose() => _temp.Dispose();

    private static string Md5(byte[] bytes) => Convert.ToHexStringLower(MD5.HashData(bytes));

    private static async Task<ContentHashes> HashAsync(byte[] bytes) =>
        (await AppleContentId.HashAsync(new MemoryStream(bytes))).Hashes;

    [Fact]
    public async Task Copies_that_differ_only_in_Apples_ID_have_the_same_second_hash()
    {
        var a = AppleJpeg.Bytes(1, AppleJpeg.IdA);
        var b = AppleJpeg.Bytes(1, AppleJpeg.IdB);
        Assert.Equal(a.Length, b.Length);

        var ha = await HashAsync(a);
        var hb = await HashAsync(b);

        Assert.Equal(Md5(a), ha.Md5); // the MD5 is still the MD5 of every byte
        Assert.NotEqual(ha.Md5, hb.Md5);
        Assert.NotNull(ha.AppleNeutral);
        Assert.Equal(ha.AppleNeutral, hb.AppleNeutral);
        Assert.True(AppleContentId.SamePhoto(ha, hb));
        Assert.Equal(System.Text.Encoding.ASCII.GetBytes(AppleJpeg.IdA), a.AsSpan(AppleContentId.Find(a)!.Value, 36).ToArray());
    }

    [Fact]
    public async Task One_other_byte_anywhere_else_makes_them_different_photos()
    {
        var a = AppleJpeg.Bytes(1, AppleJpeg.IdA);
        var b = AppleJpeg.Bytes(1, AppleJpeg.IdB);
        b[^1] ^= 1; // the image data
        var c = AppleJpeg.Bytes(1, AppleJpeg.IdB);
        c[AppleContentId.Find(c)!.Value + 37] ^= 1; // right after the ID

        var ha = await HashAsync(a);

        Assert.False(AppleContentId.SamePhoto(ha, await HashAsync(b)));
        Assert.False(AppleContentId.SamePhoto(ha, await HashAsync(c)));
    }

    [Fact]
    public async Task Files_without_Apples_ID_get_only_their_MD5()
    {
        var android = new byte[4096];
        new Random(1).NextBytes(android);
        android[0] = 0xFF;
        android[1] = 0xD8;
        var otherMaker = AppleJpeg.Bytes(1, AppleJpeg.IdA, maker: "Nikon\0");
        var lowerCase = AppleJpeg.Bytes(1, AppleJpeg.IdA.ToLowerInvariant());
        var notJpeg = AppleJpeg.Bytes(1, AppleJpeg.IdA);
        notJpeg[1] = 0x00;

        foreach (var bytes in new[] { android, otherMaker, lowerCase, notJpeg, AppleJpeg.Bytes(1, AppleJpeg.IdA)[..40], Array.Empty<byte>() })
        {
            var hashes = await HashAsync(bytes);
            Assert.Equal(Md5(bytes), hashes.Md5);
            Assert.Null(hashes.AppleNeutral);
        }

        // Two Android files that differ in the same place are different photos.
        var android2 = (byte[])android.Clone();
        android2[2000] ^= 1;
        Assert.False(AppleContentId.SamePhoto(await HashAsync(android), await HashAsync(android2)));
    }

    [Fact]
    public async Task Hashing_passes_on_every_byte_in_order()
    {
        var bytes = AppleJpeg.Bytes(1, AppleJpeg.IdA, length: (AppleContentId.HeadSize * 3) + 123);
        var seen = new MemoryStream();

        var (hashes, length) = await AppleContentId.HashAsync(new MemoryStream(bytes),
            async (block, ct) => await seen.WriteAsync(block, ct));

        Assert.Equal(bytes.Length, length);
        Assert.Equal(bytes, seen.ToArray());
        Assert.Equal(Md5(bytes), hashes.Md5);
        Assert.NotNull(hashes.AppleNeutral);
    }

    [Fact]
    public async Task Find_duplicates_groups_them_and_says_only_Apples_ID_differs()
    {
        var original = _temp.WriteBytes("2019/IMG_0001.JPG", AppleJpeg.Bytes(1, AppleJpeg.IdA));
        var second = _temp.WriteBytes("2019/IMG_0001 (2).JPG", AppleJpeg.Bytes(1, AppleJpeg.IdB));
        var backup = _temp.WriteBytes("backup/IMG_0001.JPG", AppleJpeg.Bytes(1, AppleJpeg.IdA)); // byte-identical
        _temp.WriteBytes("2019/IMG_0002.JPG", AppleJpeg.Bytes(2, AppleJpeg.IdA)); // another photo
        var android = _temp.WriteImage("android/a.jpg", seed: 3);
        var androidCopy = _temp.WriteImage("android/b.jpg", seed: 3);

        var result = await new DuplicateScanner(new Md5FileHasher(), workerCount: 2).ScanAsync([_temp.Root]);

        Assert.Equal(2, result.Groups.Count);
        var apple = result.Groups.Single(g => g.Files.Count == 3);
        Assert.Equal(new[] { original, second, backup }.Order(), apple.Files.Select(f => f.Path).Order());
        Assert.True(apple.OnlyAppleIdDiffers);
        var exact = result.Groups.Single(g => g.Files.Count == 2);
        Assert.Equal([android, androidCopy], exact.Files.Select(f => f.Path).Order());
        Assert.False(exact.OnlyAppleIdDiffers);
        Assert.All(exact.Files, f => Assert.Null(f.AppleNeutralHash));
    }

    [Fact]
    public async Task Identical_iPhone_copies_are_still_a_plain_identical_group()
    {
        _temp.WriteBytes("a/IMG_1.JPG", AppleJpeg.Bytes(1, AppleJpeg.IdA));
        _temp.WriteBytes("b/IMG_1.JPG", AppleJpeg.Bytes(1, AppleJpeg.IdA));

        var result = await new DuplicateScanner(new Md5FileHasher(), workerCount: 2).ScanAsync([_temp.Root]);

        Assert.False(Assert.Single(result.Groups).OnlyAppleIdDiffers);
    }

    [Fact]
    public async Task Import_counts_the_copy_as_already_there_instead_of_making_a_numbered_copy()
    {
        // The photo was imported before; the iPhone now sends it with a new ID, and the user copies it again.
        var phone = new FolderImportSource(_temp.PathOf("iPhone"));
        var destination = _temp.PathOf("Pictures");
        var copy = _temp.WriteBytes("Pictures/iPhone/DCIM/IMG_1.JPG", AppleJpeg.Bytes(1, AppleJpeg.IdA));
        _temp.WriteBytes("iPhone/DCIM/IMG_1.JPG", AppleJpeg.Bytes(1, AppleJpeg.IdB));
        _temp.WriteBytes("iPhone/DCIM/IMG_2.JPG", AppleJpeg.Bytes(2, AppleJpeg.IdB));
        var changed = AppleJpeg.Bytes(2, AppleJpeg.IdA);
        changed[^1] ^= 1; // the image data differs too: another photo
        _temp.WriteBytes("Pictures/iPhone/DCIM/IMG_2.JPG", changed);
        var importer = new PhotoImporter(freeSpaceOf: _ => null);
        var plan = await importer.PlanAsync(phone, destination);

        var report = await importer.RunAsync(importer.Narrow(plan, plan.Files));

        var same = report.Outcomes.Single(o => o.Item.FileName == "IMG_1.JPG");
        Assert.Equal(ImportStatus.AlreadyThere, same.Status);
        Assert.Equal(copy, same.DestinationPath);
        Assert.NotNull(same.Md5); // a verified copy: it can be removed from the phone
        Assert.Equal(ImportStatus.Copied, report.Outcomes.Single(o => o.Item.FileName == "IMG_2.JPG").Status);
        Assert.Equal(["IMG_1.JPG", "IMG_2 (2).JPG", "IMG_2.JPG"],
            Directory.GetFiles(_temp.PathOf("Pictures/iPhone/DCIM")).Select(Path.GetFileName).Order());
    }

    [Fact]
    public async Task Import_finds_the_photo_with_another_ID_in_another_folder_under_another_name()
    {
        var phone = new FolderImportSource(_temp.PathOf("iPhone"));
        var sorted = _temp.WriteBytes("Pictures/2025/Summer/Beach.JPG", AppleJpeg.Bytes(1, AppleJpeg.IdA));
        _temp.WriteBytes("iPhone/DCIM/IMG_1.JPG", AppleJpeg.Bytes(1, AppleJpeg.IdB));
        var importer = new PhotoImporter(freeSpaceOf: _ => null);
        var plan = await importer.PlanAsync(phone, _temp.PathOf("Pictures"));

        var report = await importer.RunAsync(plan);

        var same = Assert.Single(report.Outcomes);
        Assert.Equal(ImportStatus.AlreadyThere, same.Status);
        Assert.Equal(sorted, same.DestinationPath);
        Assert.False(Directory.Exists(_temp.PathOf("Pictures/iPhone")) &&
                     Directory.EnumerateFiles(_temp.PathOf("Pictures/iPhone"), "*", SearchOption.AllDirectories).Any());
    }

    [Fact]
    public async Task Remove_selected_accepts_the_copy_when_only_Apples_ID_differs_and_keeps_others()
    {
        var phone = new FolderImportSource(_temp.PathOf("iPhone"));
        var destination = _temp.PathOf("Pictures");
        _temp.WriteBytes("iPhone/DCIM/IMG_1.JPG", AppleJpeg.Bytes(1, AppleJpeg.IdB));
        _temp.WriteBytes("iPhone/DCIM/IMG_2.JPG", AppleJpeg.Bytes(2, AppleJpeg.IdB));
        _temp.WriteBytes("Pictures/iPhone/DCIM/IMG_1.JPG", AppleJpeg.Bytes(1, AppleJpeg.IdA));
        var changed = AppleJpeg.Bytes(2, AppleJpeg.IdA);
        changed[^1] ^= 1; // the image data differs too
        _temp.WriteBytes("Pictures/iPhone/DCIM/IMG_2.JPG", changed);

        var plan = await new CopiedFilesRemover().PlanAsync(phone, destination);

        Assert.Equal(["IMG_1.JPG"], plan.ToRemove.Select(f => f.Item.FileName));
        Assert.Contains("other contents", Assert.Single(plan.Kept));
    }

    [Fact]
    public async Task Organize_trashes_a_photo_whose_folder_has_it_with_another_Apple_ID_instead_of_making_a_numbered_copy()
    {
        Directory.CreateDirectory(_temp.PathOf("Photos/2019"));
        var target = new LocalStorageTarget(new PhotoSorter(new FakeTrashService()));
        var root = LocalStorageTarget.RootFor(_temp.PathOf("Photos"));
        _temp.WriteBytes("Photos/2019/IMG_1.JPG", AppleJpeg.Bytes(1, AppleJpeg.IdA));
        _temp.WriteBytes("Photos/2019/IMG_2.JPG", AppleJpeg.Bytes(2, AppleJpeg.IdA));
        var same = _temp.WriteBytes("Inbox/IMG_1.JPG", AppleJpeg.Bytes(1, AppleJpeg.IdB));
        var other = AppleJpeg.Bytes(2, AppleJpeg.IdB);
        other[^1] ^= 1;
        var changed = _temp.WriteBytes("Inbox/IMG_2.JPG", other);

        var plan = await target.PlanAsync(root,
            [new TransferRequest(same, "2019", Approved: false), new TransferRequest(changed, "2019", Approved: false)], null, CancellationToken.None);

        Assert.Equal([same], plan.AlreadyThere.Select(i => i.Request.LocalPath));
        Assert.Equal([changed], plan.ToSend.Select(i => i.Request.LocalPath)); // moved as "IMG_2 (2).JPG", as before
    }
}
