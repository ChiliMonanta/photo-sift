using Avalonia.Media.Imaging;
using PhotoSift.Desktop.Platform;
using PhotoSift.Desktop.Services;

namespace PhotoSift.Tests;

/// <summary>
/// Videos the system's previews cannot show get a frame another way: Windows' own video system on Windows, and on
/// macOS and Linux FFmpeg, only when the user installed it and turned it on; otherwise the app says how.
/// </summary>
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
    public void FFmpeg_is_only_used_when_installed_and_turned_on()
    {
        Assert.True(new FfmpegVideoThumbnails(find: () => null, enabled: () => true).IsMissing);
        Assert.True(new FfmpegVideoThumbnails(find: () => "/usr/bin/ffmpeg", enabled: () => false).IsMissing); // installed, not turned on
        Assert.False(new FfmpegVideoThumbnails(find: () => "/usr/bin/ffmpeg", enabled: () => true).IsMissing);
    }

    [Fact]
    public async Task FFmpeg_installed_but_not_turned_on_is_never_run()
    {
        var video = _temp.WriteBytes("clip.mov", [1, 2, 3]);
        var notAProgram = _temp.WriteBytes($"bin/{FfmpegName}", [1]); // would fail if it were started

        Assert.Null(await new FfmpegVideoThumbnails(find: () => notAProgram, enabled: () => false).GetAsync(video, 96));
    }

    [Fact]
    public async Task A_video_the_system_cannot_show_says_the_second_way_is_missing()
    {
        var video = _temp.WriteBytes("clip.MOV", [1, 2, 3]);
        var thumbnails = new VideoFallbackThumbnails(new FailingSystem(), new MissingFallback());

        var error = await Assert.ThrowsAsync<IOException>(() => thumbnails.GetAsync(video, 96));

        Assert.Contains("could not read a picture", error.Message); // the system's own reason is kept
        Assert.True(thumbnails.LacksVideoTool);
    }

    [Fact]
    public async Task The_second_way_is_asked_and_its_reason_is_given()
    {
        var video = _temp.WriteBytes("clip.MOV", [1, 2, 3]);
        var thumbnails = new VideoFallbackThumbnails(new FailingSystem(), new ExplainingFallback());

        var error = await Assert.ThrowsAsync<IOException>(() => thumbnails.GetAsync(video, 96));

        Assert.Contains("HEVC Video Extensions", error.Message);
        Assert.False(thumbnails.LacksVideoTool); // nothing to install from anyone else
    }

    [Fact]
    public async Task A_photo_the_system_cannot_show_does_not_ask_for_a_video_tool()
    {
        var photo = _temp.WriteBytes("photo.heic", [1, 2, 3]);
        var thumbnails = new VideoFallbackThumbnails(new NoPreviewSystem(), new MissingFallback());

        Assert.Null(await thumbnails.GetAsync(photo, 96));
        Assert.False(thumbnails.LacksVideoTool);
    }

    [Fact]
    public async Task The_loader_tells_the_app_when_a_video_lacks_a_preview_for_want_of_FFmpeg()
    {
        var video = _temp.WriteBytes("clip.mov", [1, 2, 3]);
        var loader = new ThumbnailLoader(system: new VideoFallbackThumbnails(new FailingSystem(), new MissingFallback()));
        var told = 0;
        loader.VideoToolMissing += () => told++;

        var result = await loader.LoadFileAsync(video);

        Assert.Null(result.Bitmap);
        Assert.Contains("FFmpeg", result.Problem);
        Assert.Equal(1, told);
    }

    [Fact]
    public void A_video_frame_turned_a_quarter_swaps_its_sides()
    {
        // 2 × 1 pixels: a red one, then a blue one (BGRA).
        var frame = new VideoFrame([0, 0, 255, 255, 255, 0, 0, 255], 2, 1);

        var turned = frame.Turn(90);

        Assert.Equal((1, 2), (turned.Width, turned.Height));
        Assert.Equal<byte>([0, 0, 255, 255, 255, 0, 0, 255], turned.Pixels); // red on top, blue below
        Assert.Same(frame, frame.Turn(0));
    }

    [Fact]
    public void Windows_video_system_says_why_when_a_file_is_not_a_video_it_can_read()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var notAVideo = _temp.WriteBytes("broken.mp4", [1, 2, 3, 4, 5, 6, 7, 8]); // generated, not a real video

        IOException? error = null;
        try
        {
            MediaFoundationFrames.ReadFrame(notAVideo, 96);
        }
        catch (IOException ex)
        {
            error = ex;
        }

        Assert.Contains("Windows", error?.Message);
        Assert.True(File.Exists(notAVideo)); // only read
    }

    [Fact]
    public void The_help_says_previews_only_who_builds_FFmpeg_and_points_to_its_own_page()
    {
        Assert.Equal("https://ffmpeg.org/download.html", VideoPreviewHelp.DownloadPage.ToString());
        Assert.Contains("only used to make previews of videos", VideoPreviewHelp.Explanation);
        Assert.Contains("never changes, moves or sends your videos", VideoPreviewHelp.Explanation);
        Assert.Contains("only publishes the source code", VideoPreviewHelp.HowToInstall);
        Assert.DoesNotContain("winget", VideoPreviewHelp.HowToInstall); // never recommended on Windows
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

    private sealed class MissingFallback : IVideoFallback
    {
        public bool IsMissing => true;

        public Task<Bitmap?> GetAsync(string path, int size, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("A missing way is never asked.");
    }

    private sealed class ExplainingFallback : IVideoFallback
    {
        public bool IsMissing => false;

        public Task<Bitmap?> GetAsync(string path, int size, CancellationToken cancellationToken = default) =>
            throw new IOException("Windows has no decoder for this video's format (for iPhone videos: HEVC Video Extensions from the Microsoft Store)");
    }
}
