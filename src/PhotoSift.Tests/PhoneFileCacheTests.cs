using PhotoSift.Core.Import;

namespace PhotoSift.Tests;

public class PhoneFileCacheTests
{
    private readonly List<string> _listed = [];

    private PhoneFileCache<string> Cache(params string[] paths) => new(folder =>
    {
        _listed.Add(folder);
        return paths.Where(p => p[..p.LastIndexOf('\\')] == folder).Select(p => (p, p));
    });

    [Fact]
    public void FindsAnAddedFileWithoutListing()
    {
        var cache = Cache();
        cache.Add(@"\Phone\DCIM\a.jpg", "a");

        Assert.Equal("a", cache.Find(@"\Phone\DCIM\a.jpg"));
        Assert.Empty(_listed);
    }

    [Fact]
    public void ListsAFolderOnceAfterClear()
    {
        var cache = Cache(@"\Phone\DCIM\a.jpg", @"\Phone\DCIM\b.jpg");
        cache.Add(@"\Phone\DCIM\a.jpg", "old");
        cache.Clear();

        Assert.Equal(@"\Phone\DCIM\a.jpg", cache.Find(@"\Phone\DCIM\a.jpg"));
        Assert.Equal(@"\Phone\DCIM\b.jpg", cache.Find(@"\Phone\DCIM\b.jpg"));
        Assert.Equal([@"\Phone\DCIM"], _listed);
    }

    [Fact]
    public void ReturnsNullForAMissingFile() =>
        Assert.Null(Cache().Find(@"\Phone\DCIM\gone.jpg"));

    [Fact]
    public void MissingFilesListTheirFolderOnlyOnce()
    {
        var cache = Cache(@"\Phone\DCIM\photo.jpg");

        Assert.Null(cache.Find(@"\Phone\DCIM\gone1.jpg"));
        Assert.Null(cache.Find(@"\Phone\DCIM\gone2.jpg"));
        Assert.Equal(@"\Phone\DCIM\photo.jpg", cache.Find(@"\Phone\DCIM\photo.jpg"));
        Assert.Equal([@"\Phone\DCIM"], _listed);
    }

    [Fact]
    public void ClearListsTheFolderAgain()
    {
        var cache = Cache(@"\Phone\DCIM\photo.jpg");
        cache.Find(@"\Phone\DCIM\photo.jpg");
        cache.Clear();
        cache.Find(@"\Phone\DCIM\photo.jpg");

        Assert.Equal([@"\Phone\DCIM", @"\Phone\DCIM"], _listed);
    }
}
