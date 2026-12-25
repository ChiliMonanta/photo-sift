using PhotoSift.Core.Import;

namespace PhotoSift.Tests;

/// <summary>
/// A phone's storage is imported as its gallery shows it: also apps' folders (WhatsApp under Android/media, Download,
/// Messenger under Movies), but not hidden folders, folders with .nomedia, Android/data and obb, or WhatsApp's Sent.
/// </summary>
public sealed class PhoneFoldersTests
{
    /// <summary>A folder or file in a fake phone storage, built from paths.</summary>
    private sealed class Node(string name)
    {
        public string Name { get; } = name;

        public SortedDictionary<string, Node> Folders { get; } = new(StringComparer.Ordinal);

        public List<string> Files { get; } = [];
    }

    private static Node Storage(params string[] files)
    {
        var root = new Node("Internal shared storage");
        foreach (var path in files)
        {
            var parts = path.Split('/');
            var folder = root;
            foreach (var part in parts[..^1])
            {
                if (!folder.Folders.TryGetValue(part, out var next))
                {
                    folder.Folders[part] = next = new Node(part);
                }

                folder = next;
            }

            folder.Files.Add(parts[^1]);
        }

        return root;
    }

    private static List<string> Imported(Node storage)
    {
        var found = new List<string>();
        PhoneFolders.Walk<Node, string>(
            storage,
            n => (n.Folders.Values.Select(f => (f.Name, f)).ToList(), n.Files.Select(f => (f, f)).ToList()),
            (_, path) => found.Add(path),
            CancellationToken.None);
        found.Sort(StringComparer.Ordinal);
        return found;
    }

    [Fact]
    public void Apps_folders_are_imported_like_the_camera_roll()
    {
        var storage = Storage(
            "DCIM/Camera/20250612_140301.jpg",
            "Pictures/Screenshots/Screenshot_1.png",
            "Movies/Messenger/received_1.mp4",
            "Download/receipt.jpg",
            "Android/media/com.whatsapp/WhatsApp/Media/WhatsApp Images/IMG-20250612-WA0001.jpg",
            "Android/media/com.whatsapp/WhatsApp/Media/WhatsApp Video/VID-20250612-WA0002.mp4",
            "Documents/notes.txt");

        Assert.Equal(
            [
                "Android/media/com.whatsapp/WhatsApp/Media/WhatsApp Images/IMG-20250612-WA0001.jpg",
                "Android/media/com.whatsapp/WhatsApp/Media/WhatsApp Video/VID-20250612-WA0002.mp4",
                "DCIM/Camera/20250612_140301.jpg",
                "Download/receipt.jpg",
                "Movies/Messenger/received_1.mp4",
                "Pictures/Screenshots/Screenshot_1.png",
            ],
            Imported(storage));
    }

    [Fact]
    public void What_the_gallery_leaves_out_is_not_imported()
    {
        var storage = Storage(
            "DCIM/Camera/IMG_1.jpg",
            "DCIM/Camera/.trashed-1735000000-IMG_2.jpg",
            "DCIM/.thumbnails/1000071150.jpg",
            "Pictures/AppCache/.nomedia",
            "Pictures/AppCache/cached.jpg",
            "Pictures/AppCache/Deeper/cached2.jpg",
            "Android/data/com.example/files/photo.jpg",
            "Android/obb/com.example/texture.png",
            "Android/media/com.whatsapp/WhatsApp/Media/WhatsApp Images/IMG-1.jpg",
            "Android/media/com.whatsapp/WhatsApp/Media/WhatsApp Images/Sent/IMG-2.jpg",
            "Android/media/com.whatsapp/WhatsApp/Media/WhatsApp Video/Sent/VID-3.mp4",
            "Android/media/com.whatsapp/WhatsApp/Media/.Statuses/status.jpg",
            "Android/media/com.whatsapp.w4b/WhatsApp Business/Media/WhatsApp Business Images/Sent/IMG-4.jpg",
            "WhatsApp/Media/WhatsApp Images/Sent/IMG-5.jpg",
            "Pictures/Sent/mine.jpg");

        Assert.Equal(
            [
                "Android/media/com.whatsapp/WhatsApp/Media/WhatsApp Images/IMG-1.jpg",
                "DCIM/Camera/IMG_1.jpg",
                "Pictures/Sent/mine.jpg", // only WhatsApp's Sent folders are left out
            ],
            Imported(storage));
    }

    [Theory]
    [InlineData("Android/data", true)]
    [InlineData("android/OBB", true)]
    [InlineData("Android/media", false)]
    [InlineData("Android", false)]
    [InlineData("Pictures/Android/data", false)]
    [InlineData("Android/media/com.whatsapp/WhatsApp/Media/WhatsApp Images/Sent", true)]
    [InlineData("Android/media/com.whatsapp/WhatsApp/Media/WhatsApp Images/Private", false)]
    [InlineData("DCIM/.thumbnails", true)]
    public void Folders_skipped_without_reading_them(string path, bool skipped) =>
        Assert.Equal(skipped, PhoneFolders.IsSkipped(path.Split('/')));

    [Fact]
    public void An_iPhones_month_folders_are_all_imported()
    {
        var storage = Storage("202505_a/IMG_0001.HEIC", "202505_a/IMG_0002.MOV", "202506__/IMG_0003.JPG");

        Assert.Equal(["202505_a/IMG_0001.HEIC", "202505_a/IMG_0002.MOV", "202506__/IMG_0003.JPG"], Imported(storage));
    }
}
