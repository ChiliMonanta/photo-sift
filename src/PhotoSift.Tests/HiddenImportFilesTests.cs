using PhotoSift.Core.Import;

namespace PhotoSift.Tests;

/// <summary>
/// Hidden folders and files (a name starting with a dot) are not imported: on Android they hold the phone's caches
/// and trash, such as Pictures/.thumbnails, not the user's photos.
/// </summary>
public sealed class HiddenImportFilesTests : IDisposable
{
    private readonly TempFolder _temp = new();

    public void Dispose() => _temp.Dispose();

    [Theory]
    [InlineData(".thumbnails", true)]
    [InlineData(".trashed-1735000000-IMG_1.jpg", true)]
    [InlineData(".pending-1735000000-VID_1.mp4", true)]
    [InlineData("DCIM", false)]
    [InlineData("IMG_1.jpg", false)]
    [InlineData("202505_a", false)]
    public void Names_starting_with_a_dot_are_hidden(string name, bool hidden) =>
        Assert.Equal(hidden, ImportHints.IsHidden(name));

    [Fact]
    public async Task A_folder_import_skips_hidden_folders_and_files()
    {
        _temp.WriteImage("Phone/DCIM/Camera/IMG_1.jpg", seed: 1);
        _temp.WriteImage("Phone/DCIM/Camera/.trashed-1735000000-IMG_2.jpg", seed: 2);
        _temp.WriteImage("Phone/Pictures/.thumbnails/1000071150.jpg", seed: 3);
        _temp.WriteImage("Phone/Pictures/Screenshots/Screenshot_1.png", seed: 4);
        using var source = new FolderImportSource(_temp.PathOf("Phone"));

        var plan = await new PhotoImporter(_ => null).PlanAsync(source, _temp.PathOf("Copies"));

        Assert.Equal(
            ["DCIM/Camera/IMG_1.jpg", "Pictures/Screenshots/Screenshot_1.png"],
            plan.Files.Select(i => i.RelativePath).Order(StringComparer.Ordinal));
    }

#if WINDOWS
    /// <summary>
    /// Removing a file from a phone deletes its own object through MediaDevices' internal Item.Delete; without it,
    /// each removal searches the file's folder by name (seconds in a folder of thousands of files). A new version of
    /// MediaDevices that renames it must not go unnoticed.
    /// </summary>
    [Fact]
    public void Phones_can_delete_a_file_by_its_own_object() =>
        Assert.True(PhotoSift.Desktop.Platform.PhoneFileDelete.IsAvailable);
#endif
}
