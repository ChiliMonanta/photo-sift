using Avalonia.Media.Imaging;
using PhotoSift.Desktop.Platform;
using PhotoSift.Desktop.Services;

namespace PhotoSift.Tests;

/// <summary>Videos the system cannot show get a frame from FFmpeg when installed; otherwise the app says how to install it.</summary>
public sealed class VideoPreviewTests : IDisposable
{
    private readonly TempFolder _temp = new();

    public void Dispose() => _temp.Dispose();

    private static string FfmpegName => OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg";

    [Fact]
    public void FFmpeg_is_found_in_the_PATH_or_an_install_folder_but_never_in_a_relative_folder()
    {
        var bin = _temp.PathOf("bin");
        var tool = _temp.WriteBytes($"bin/{FfmpegName}", [1]);
        _temp.WriteBytes($"here/{FfmpegName}", [1]);

        Assert.Equal(tool, FfmpegLocator.Find($"{_temp.PathOf("empty")}{Path.PathSeparator}\"{bin}\"", []));
        Assert.Equal(tool, FfmpegLocator.Find(null, [bin]));
        Assert.Null(FfmpegLocator.Find($".{Path.PathSeparator}here{Path.PathSeparator}bin", [])); // relative: never
        Assert.Null(FfmpegLocator.Find(_temp.PathOf("empty"), []));
    }

    [Fact]
    public async Task A_video_the_system_cannot_show_says_FFmpeg_is_missing()
    {
        var video = _temp.WriteBytes("clip.MOV", [1, 2, 3]);
        var thumbnails = new VideoFallbackThumbnails(new FailingSystem(), new FfmpegVideoThumbnails(find: () => null));

        var error = await Assert.ThrowsAsync<IOException>(() => thumbnails.GetAsync(video, 96));

        Assert.Contains("could not read a picture", error.Message); // the system's own reason is kept
        Assert.True(thumbnails.LacksVideoTool);
    }

    [Fact]
    public async Task A_photo_the_system_cannot_show_does_not_ask_for_FFmpeg()
    {
        var photo = _temp.WriteBytes("photo.heic", [1, 2, 3]);
        var thumbnails = new VideoFallbackThumbnails(new NoPreviewSystem(), new FfmpegVideoThumbnails(find: () => null));

        Assert.Null(await thumbnails.GetAsync(photo, 96));
        Assert.False(thumbnails.LacksVideoTool);
    }

    [Fact]
    public async Task The_loader_tells_the_app_once_a_video_lacks_a_preview_for_want_of_FFmpeg()
    {
        var video = _temp.WriteBytes("clip.mov", [1, 2, 3]);
        var loader = new ThumbnailLoader(system: new VideoFallbackThumbnails(new FailingSystem(), new FfmpegVideoThumbnails(find: () => null)));
        var told = 0;
        loader.VideoToolMissing += () => told++;

        var result = await loader.LoadFileAsync(video);

        Assert.Null(result.Bitmap);
        Assert.Contains("install FFmpeg", result.Problem);
        Assert.Equal(1, told);
    }

    [Fact]
    public void The_help_says_FFmpeg_is_only_for_previews_and_points_to_the_official_page()
    {
        Assert.Equal("https://ffmpeg.org/download.html", VideoPreviewHelp.DownloadPage.ToString());
        Assert.Contains("only used to make previews of videos", VideoPreviewHelp.Text);
        Assert.Contains("never changes, moves or sends your videos", VideoPreviewHelp.Text);
        Assert.Contains("ffmpeg", VideoPreviewHelp.HowToInstall);
    }

    private sealed class FailingSystem : ISystemThumbnails
    {
        public Task<Bitmap?> GetAsync(string path, int size, CancellationToken cancellationToken = default) =>
            throw new IOException("Windows could not read a picture from the file");
    }

    private sealed class NoPreviewSystem : ISystemThumbnails
    {
        public Task<Bitmap?> GetAsync(string path, int size, CancellationToken cancellationToken = default) => Task.FromResult<Bitmap?>(null);
    }
}
