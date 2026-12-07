namespace PhotoSift.Desktop.Services;

/// <summary>
/// What the app says when videos have no preview because FFmpeg is not installed: what FFmpeg is used for (previews
/// only), how to install it on this system, and the official download page.
/// </summary>
public static class VideoPreviewHelp
{
    /// <summary>FFmpeg's own download page; the builds for each system are linked from there.</summary>
    public static Uri DownloadPage { get; } = new("https://ffmpeg.org/download.html");

    public const string Heading = "Some videos have no preview";

    /// <summary>Why, what FFmpeg is used for, and how to install it on this system.</summary>
    public static string Text => Explanation + " " + HowToInstall;

    public const string Explanation =
        "This system cannot make a picture of them (iPhone HDR video, for example, on Windows 10). PhotoSift can use FFmpeg, " +
        "a free, open-source video tool, for that. It is only used to make previews of videos: PhotoSift reads a frame and " +
        "never changes, moves or sends your videos. Everything else works without it, and videos still play in your usual player.";

    public static string HowToInstall =>
        OperatingSystem.IsWindows()
            ? "To install it, open a terminal and run: winget install --exact --id Gyan.FFmpeg (the Windows build linked from " +
              "ffmpeg.org), or download it from the official page below. Only download FFmpeg from ffmpeg.org or the pages it links to."
            : OperatingSystem.IsMacOS()
                ? "To install it with Homebrew, run: brew install ffmpeg, or download it from the official page below. " +
                  "Only download FFmpeg from ffmpeg.org or the pages it links to."
                : "To install it, use your distribution's package manager, e.g. sudo apt install ffmpeg (Ubuntu, Debian) or " +
                  "sudo dnf install ffmpeg (Fedora). Only download FFmpeg from your distribution or ffmpeg.org.";

    public const string AfterInstall = "Previews appear when the folder is shown again (Refresh) after FFmpeg is installed.";

    /// <summary>
    /// Calls <paramref name="show"/> on the thread that called this (the UI thread) whenever <paramref name="loader"/>
    /// finds a video without a preview because FFmpeg is missing.
    /// </summary>
    public static void Watch(ThumbnailLoader loader, Action show)
    {
        var context = SynchronizationContext.Current;
        loader.VideoToolMissing += () =>
        {
            if (context is null)
            {
                show();
            }
            else
            {
                context.Post(_ => show(), null);
            }
        };
    }
}
