using PhotoSift.Core;

namespace PhotoSift.Desktop.Services;

/// <summary>
/// Whether the user turned on FFmpeg for previews of videos the system cannot show (macOS and Linux; off at first,
/// remembered). Windows never uses FFmpeg: it reads such videos with its own video system.
/// </summary>
public static class VideoPreviewSettings
{
    private const string UseFfmpegSetting = "videos.useFfmpeg";

    private static ISettingsStore? _settings;
    private static volatile bool _useFfmpeg;

    /// <summary>Raised when <see cref="UseFfmpeg"/> changes.</summary>
    public static event Action? Changed;

    /// <summary>Reads the choice, and saves it when it changes.</summary>
    public static void Remember(ISettingsStore? settings)
    {
        _settings = settings;
        _useFfmpeg = settings?.GetSetting(UseFfmpegSetting) == "1";
    }

    /// <summary>The user chose to use FFmpeg (installed by them) for video previews.</summary>
    public static bool UseFfmpeg
    {
        get => _useFfmpeg;
        set
        {
            if (_useFfmpeg == value)
            {
                return;
            }

            _useFfmpeg = value;
            _settings?.SetSetting(UseFfmpegSetting, value ? "1" : string.Empty);
            Changed?.Invoke();
        }
    }
}

/// <summary>
/// What the app says on macOS and Linux when videos have no preview and FFmpeg is not in use: what FFmpeg is used for
/// (previews only), who builds it, how to install it (only when needed), and the switch to turn it on. Never shown on
/// Windows, which reads such videos with its own video system.
/// </summary>
public static class VideoPreviewHelp
{
    /// <summary>FFmpeg's own download page: it lists the builds for each system and who makes them.</summary>
    public static Uri DownloadPage { get; } = new("https://ffmpeg.org/download.html");

    public const string Heading = "Some videos have no preview";

    public const string Explanation =
        "This system cannot make a picture of them. PhotoSift can use FFmpeg, a free, open-source video tool, if you want: " +
        "it is only used to make previews of videos. PhotoSift reads one frame and never changes, moves or sends your videos, " +
        "and everything else works without it. Videos still play in your usual player.";

    /// <summary>Who builds FFmpeg and how to install it on this system (macOS or Linux).</summary>
    public static string HowToInstall =>
        OperatingSystem.IsMacOS()
            ? "FFmpeg's own site (ffmpeg.org) only publishes the source code; the programs are built by others. On a Mac, " +
              "install it with Homebrew, which builds it from that source code itself: brew install ffmpeg. Avoid downloads " +
              "from other places."
            : "FFmpeg's own site (ffmpeg.org) only publishes the source code. Install it from your distribution, which builds " +
              "and signs it: e.g. sudo apt install ffmpeg (Ubuntu, Debian) or sudo dnf install ffmpeg (Fedora). Avoid downloads " +
              "from other places.";

    /// <summary>Said when FFmpeg is installed but not turned on.</summary>
    public const string Installed = "FFmpeg is installed on this computer. Turn it on below to use it for previews of these videos.";

    public const string Switch = "Use FFmpeg for video previews";

    public const string AfterTurningOn = "Previews appear when the folder is shown again (Refresh).";

    /// <summary>
    /// Calls <paramref name="show"/> on the thread that called this (the UI thread) whenever <paramref name="loader"/>
    /// finds a video without a preview because FFmpeg is not in use.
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
