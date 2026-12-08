using PhotoSift.Core.GoogleDrive;
using PhotoSift.Core.Scanning;
using PhotoSift.Desktop.Services;
using PhotoSift.Desktop.ViewModels;

namespace PhotoSift.Tests;

/// <summary>Photos and videos only in Google Drive open on their own page on drive.google.com.</summary>
public sealed class DriveWebPageTests
{
    [Fact]
    public void A_Drive_file_has_a_web_page_with_the_account_to_use()
    {
        var file = DriveLocations.File("perm1", "abc_DEF-123");

        Assert.Equal("https://drive.google.com/file/d/abc_DEF-123/view", DriveLocations.WebPage(file)!.AbsoluteUri);
        Assert.Equal("https://drive.google.com/file/d/abc_DEF-123/view?authuser=me%2Bphotos%40example.com",
            DriveLocations.WebPage(file, "me+photos@example.com")!.AbsoluteUri);
    }

    [Fact]
    public void Folders_and_files_on_this_computer_have_no_Drive_page()
    {
        Assert.Null(DriveLocations.WebPage(DriveLocations.Folder("perm1", "folder1")));
        Assert.Null(DriveLocations.WebPage(@"C:\Photos\a.jpg"));
        Assert.Null(DriveLocations.WebPage("gdrive://perm1/file/")); // no id
    }

    [Fact]
    public void A_video_in_Drive_has_a_play_button_that_opens_it_in_the_web_browser()
    {
        var location = DriveLocations.File("perm1", "video1");
        var video = new SortPhotoViewModel(location, new ThumbnailLoader())
        {
            DriveFile = new ScannedFile(location, 10, DateTime.UnixEpoch, "hash") { DisplayPath = "clip.mov" },
            IsVideo = true,
        };

        Assert.True(video.CanPlay);
        Assert.Equal("Play in Google Drive (opens in your web browser)", video.PlayToolTip);
    }
}
