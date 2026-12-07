using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using PhotoSift.Core.Import;
using PhotoSift.Desktop.Services;

namespace PhotoSift.Desktop.Platform;

public static class SystemThumbnailsFactory
{
    /// <summary>The operating system's own previews (videos, and formats PhotoSift cannot decode), or null where there are none.</summary>
    public static ISystemThumbnails? Create()
    {
        // Videos the system's previews cannot show (e.g. iPhone HDR video on Windows 10) get a frame another way: from
        // Windows' own video system on Windows; elsewhere from FFmpeg, when the user installed it and turned it on.
        if (OperatingSystem.IsWindows())
        {
            return new VideoFallbackThumbnails(new WindowsShellThumbnails(), new MediaFoundationVideoThumbnails()); // never FFmpeg
        }

        if (OperatingSystem.IsMacOS())
        {
            return new VideoFallbackThumbnails(new MacQuickLookThumbnails(), new FfmpegVideoThumbnails());
        }

        if (OperatingSystem.IsLinux())
        {
            return new VideoFallbackThumbnails(new LinuxVideoThumbnails(), new FfmpegVideoThumbnails());
        }

        return null;
    }
}

/// <summary>
/// The thumbnails File Explorer shows, from the Windows shell (IShellItemImageFactory). Videos get a
/// frame from the video, using the codecs Windows has (MP4 and MOV out of the box); HEIC works when the
/// HEIF extension is installed. Only real thumbnails are returned, never the file type's icon.
/// </summary>
/// <remarks>Shell thumbnail handlers expect a single-threaded apartment, so the work runs on two STA threads of our own.</remarks>
[SupportedOSPlatform("windows")]
public sealed class WindowsShellThumbnails : ISystemThumbnails
{
    private const int SIIGBF_THUMBNAILONLY = 0x08;
    private const int BI_RGB = 0;
    private const uint DIB_RGB_COLORS = 0;

    private readonly BlockingCollection<Action> _work = new();

    public WindowsShellThumbnails(int threads = 2)
    {
        for (var i = 0; i < threads; i++)
        {
            var thread = new Thread(() =>
            {
                foreach (var work in _work.GetConsumingEnumerable())
                {
                    work();
                }
            })
            {
                IsBackground = true,
                Name = "PhotoSift shell thumbnails",
            };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
        }
    }

    /// <summary>A stuck thumbnail handler gives no preview after this, instead of "Loading…" for ever.</summary>
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    public async Task<Bitmap?> GetAsync(string path, int size, CancellationToken cancellationToken = default)
    {
        try
        {
            return await Queue(path, size, cancellationToken).WaitAsync(Timeout, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            throw new IOException("Windows took too long to make a preview");
        }
    }


    private Task<Bitmap?> Queue(string path, int size, CancellationToken cancellationToken)
    {
        var result = new TaskCompletionSource<Bitmap?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _work.Add(() =>
        {
            if (cancellationToken.IsCancellationRequested)
            {
                result.TrySetCanceled(cancellationToken);
                return;
            }

            try
            {
                result.TrySetResult(Extract(Path.GetFullPath(path), size));
            }
            catch (Exception ex)
            {
                result.TrySetException(ex);
            }
        }, cancellationToken);
        return result.Task;
    }

    private static Bitmap? Extract(string path, int size)
    {
        var iid = typeof(IShellItemImageFactory).GUID;
        var created = SHCreateItemFromParsingName(path, IntPtr.Zero, ref iid, out var factory);
        if (created != 0 || factory is null)
        {
            throw new IOException(WindowsPreviewErrors.Reason(created));
        }

        try
        {
            var got = factory.GetImage(new NativeSize(size, size), SIIGBF_THUMBNAILONLY, out var hbitmap);
            if (got != 0 || hbitmap == IntPtr.Zero)
            {
                // No thumbnail (no handler for the format, or it failed): say why, so the tile can show it.
                throw new IOException(WindowsPreviewErrors.Reason(got != 0 ? got : unchecked((int)0x80004005)));
            }

            try
            {
                return ToBitmap(hbitmap);
            }
            finally
            {
                DeleteObject(hbitmap);
            }
        }
        finally
        {
            Marshal.ReleaseComObject(factory);
        }
    }

    /// <summary>Copies the pixels of a GDI bitmap into an Avalonia bitmap.</summary>
    private static Bitmap? ToBitmap(IntPtr hbitmap)
    {
        if (GetObject(hbitmap, Marshal.SizeOf<NativeBitmap>(), out var info) == 0 || info.Width <= 0 || info.Height == 0)
        {
            return null;
        }

        var width = info.Width;
        var height = Math.Abs(info.Height);
        var header = new BitmapInfoHeader
        {
            Size = Marshal.SizeOf<BitmapInfoHeader>(),
            Width = width,
            Height = -height, // top-down rows
            Planes = 1,
            BitCount = 32,
            Compression = BI_RGB,
        };
        var pixels = new byte[width * height * 4];
        var dc = GetDC(IntPtr.Zero);
        try
        {
            if (GetDIBits(dc, hbitmap, 0, (uint)height, pixels, ref header, DIB_RGB_COLORS) == 0)
            {
                return null;
            }
        }
        finally
        {
            ReleaseDC(IntPtr.Zero, dc);
        }

        // Thumbnails of photos and videos often leave the alpha channel empty: they are opaque.
        var hasAlpha = false;
        for (var i = 3; i < pixels.Length; i += 4)
        {
            if (pixels[i] != 0)
            {
                hasAlpha = true;
                break;
            }
        }

        if (!hasAlpha)
        {
            for (var i = 3; i < pixels.Length; i += 4)
            {
                pixels[i] = 255;
            }
        }

        var bitmap = new WriteableBitmap(new PixelSize(width, height), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
        using (var buffer = bitmap.Lock())
        {
            for (var row = 0; row < height; row++)
            {
                Marshal.Copy(pixels, row * width * 4, buffer.Address + row * buffer.RowBytes, width * 4);
            }
        }

        return bitmap;
    }

    [ComImport]
    [Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItemImageFactory
    {
        [PreserveSig]
        int GetImage(NativeSize size, int flags, out IntPtr hbitmap);
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct NativeSize(int Width, int Height);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeBitmap
    {
        public int Type;
        public int Width;
        public int Height;
        public int WidthBytes;
        public ushort Planes;
        public ushort BitsPixel;
        public IntPtr Bits;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfoHeader
    {
        public int Size;
        public int Width;
        public int Height;
        public ushort Planes;
        public ushort BitCount;
        public int Compression;
        public int SizeImage;
        public int XPelsPerMeter;
        public int YPelsPerMeter;
        public int ClrUsed;
        public int ClrImportant;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHCreateItemFromParsingName(
        string path, IntPtr bindContext, ref Guid iid, [MarshalAs(UnmanagedType.Interface)] out IShellItemImageFactory? factory);

    [DllImport("gdi32.dll")]
    private static extern int GetObject(IntPtr handle, int size, out NativeBitmap bitmap);

    [DllImport("gdi32.dll")]
    private static extern int GetDIBits(IntPtr dc, IntPtr hbitmap, uint start, uint lines, [Out] byte[] bits, ref BitmapInfoHeader info, uint usage);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr handle);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr window);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr window, IntPtr dc);
}

/// <summary>Runs a command that writes a PNG preview, then reads it. Shared by the macOS and Linux previews.</summary>
public abstract class CommandThumbnails : ISystemThumbnails
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);
    private readonly SemaphoreSlim _gate = new(2);

    public abstract Task<Bitmap?> GetAsync(string path, int size, CancellationToken cancellationToken = default);

    /// <summary>Runs <paramref name="command"/> in a new empty folder and returns the first PNG it wrote there, or null.</summary>
    protected async Task<Bitmap?> RunAsync(string command, Func<string, IEnumerable<string>> arguments, int size, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        var folder = Directory.CreateTempSubdirectory("photosift-thumb-").FullName;
        try
        {
            var start = new ProcessStartInfo(command)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            foreach (var argument in arguments(folder))
            {
                start.ArgumentList.Add(argument);
            }

            Process? process;
            try
            {
                process = Process.Start(start);
            }
            catch (System.ComponentModel.Win32Exception)
            {
                return null; // the tool is not installed
            }

            if (process is null)
            {
                return null;
            }

            using (process)
            {
                _ = process.StandardOutput.ReadToEndAsync(cancellationToken);
                _ = process.StandardError.ReadToEndAsync(cancellationToken);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(Timeout);
                try
                {
                    await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    process.Kill(entireProcessTree: true);
                    cancellationToken.ThrowIfCancellationRequested();
                    return null;
                }
            }

            var png = Directory.EnumerateFiles(folder, "*.png").FirstOrDefault();
            if (png is null)
            {
                return null;
            }

            await using var stream = File.OpenRead(png);
            return Bitmap.DecodeToWidth(stream, size, BitmapInterpolationMode.MediumQuality);
        }
        finally
        {
            _gate.Release();
            try
            {
                Directory.Delete(folder, recursive: true);
            }
            catch (IOException)
            {
                // A leftover preview in the temp folder is harmless.
            }
        }
    }
}

/// <summary>The previews Finder shows, from Quick Look (<c>qlmanage</c>, part of macOS).</summary>
public sealed class MacQuickLookThumbnails : CommandThumbnails
{
    public override Task<Bitmap?> GetAsync(string path, int size, CancellationToken cancellationToken = default) =>
        RunAsync("qlmanage", folder => ["-t", "-s", size.ToString(System.Globalization.CultureInfo.InvariantCulture), "-o", folder, Path.GetFullPath(path)],
            size, cancellationToken);
}

/// <summary>A frame from a video with ffmpegthumbnailer, when installed (Linux); FFmpeg is tried after it.</summary>
public sealed class LinuxVideoThumbnails : CommandThumbnails
{
    public override async Task<Bitmap?> GetAsync(string path, int size, CancellationToken cancellationToken = default)
    {
        if (!MediaFormats.IsVideo(path))
        {
            return null;
        }

        var full = Path.GetFullPath(path);
        var pixels = size.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return await RunAsync("ffmpegthumbnailer", folder => ["-i", full, "-o", Path.Combine(folder, "thumb.png"), "-s", pixels],
            size, cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>
/// A frame from a video with FFmpeg (https://ffmpeg.org), when the user installed it. Only used to make previews: it
/// reads the video and writes a small picture to a temporary folder; the video is never changed.
/// </summary>
/// <param name="find">Finds FFmpeg; by default <see cref="FfmpegLocator.Find()"/>.</param>
/// <param name="enabled">Whether the user turned FFmpeg on (off at first); by default <see cref="VideoPreviewSettings.UseFfmpeg"/>.</param>
public sealed class FfmpegVideoThumbnails(Func<string?>? find = null, Func<bool>? enabled = null) : CommandThumbnails, IVideoFallback
{
    /// <summary>The installed FFmpeg, or null.</summary>
    public string? Find() => (find ?? FfmpegLocator.Find)();

    /// <summary>Not used: the user has not turned it on, or it is not installed.</summary>
    public bool IsMissing => !(enabled ?? (() => VideoPreviewSettings.UseFfmpeg))() || Find() is null;

    public override async Task<Bitmap?> GetAsync(string path, int size, CancellationToken cancellationToken = default)
    {
        if (!MediaFormats.IsVideo(path) || IsMissing || Find() is not { } ffmpeg)
        {
            return null;
        }

        var full = Path.GetFullPath(path);
        var pixels = size.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return await RunAsync(ffmpeg, folder =>
            [
                "-nostdin", "-loglevel", "error", "-i", full, "-frames:v", "1",
                "-vf", $"thumbnail=10,scale={pixels}:-2", Path.Combine(folder, "thumb.png"), // the best of the first 10 frames: quick also for 4K
            ], size, cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>A second way to get a frame from a video the system's previews cannot show.</summary>
public interface IVideoFallback : ISystemThumbnails
{
    /// <summary>It cannot be used now (e.g. FFmpeg not installed or not turned on): the app then says how to get it.</summary>
    bool IsMissing { get; }
}

/// <summary>
/// A frame from a video with Windows' own video system (Media Foundation, <see cref="MediaFoundationFrames"/>): no
/// tool from anyone else is needed, so it is never missing.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class MediaFoundationVideoThumbnails : IVideoFallback
{
    private readonly SemaphoreSlim _gate = new(2);

    public bool IsMissing => false;

    public async Task<Bitmap?> GetAsync(string path, int size, CancellationToken cancellationToken = default)
    {
        if (!MediaFormats.IsVideo(path))
        {
            return null;
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var frame = await Task.Run(() => MediaFoundationFrames.ReadFrame(path, size), cancellationToken).ConfigureAwait(false);
            var bitmap = new WriteableBitmap(new PixelSize(frame.Width, frame.Height), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
            using (var buffer = bitmap.Lock())
            {
                for (var row = 0; row < frame.Height; row++)
                {
                    Marshal.Copy(frame.Pixels, row * frame.Width * 4, buffer.Address + row * buffer.RowBytes, frame.Width * 4);
                }
            }

            return bitmap;
        }
        finally
        {
            _gate.Release();
        }
    }
}

/// <summary>
/// The system's previews, and for videos it cannot show, a frame from a second way (<see cref="IVideoFallback"/>):
/// Windows' own video system on Windows, FFmpeg elsewhere when the user installed it and turned it on. When that way
/// is missing, such videos have no preview and <see cref="LacksVideoTool"/> tells the app to say how to get it.
/// </summary>
public sealed class VideoFallbackThumbnails(ISystemThumbnails system, IVideoFallback fallback) : ISystemThumbnails
{
    private volatile bool _lacksVideoTool;

    public bool LacksVideoTool => _lacksVideoTool;

    public async Task<Bitmap?> GetAsync(string path, int size, CancellationToken cancellationToken = default)
    {
        Exception? systemError = null;
        try
        {
            if (await system.GetAsync(path, size, cancellationToken).ConfigureAwait(false) is { } bitmap)
            {
                return bitmap;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException && MediaFormats.IsVideo(path))
        {
            systemError = ex; // e.g. Windows 10's thumbnails cannot read HDR video: try the second way
        }

        if (!MediaFormats.IsVideo(path))
        {
            return null;
        }

        if (fallback.IsMissing)
        {
            _lacksVideoTool = true;
            return systemError is null ? null : throw systemError;
        }

        // The second way's reason (e.g. "no decoder for this video's format") says more than the first's.
        return await fallback.GetAsync(path, size, cancellationToken).ConfigureAwait(false)
               ?? (systemError is null ? null : throw systemError);
    }
}

/// <summary>
/// Finds an installed FFmpeg: only in the folders on PATH (absolute ones) and the usual install places (winget's links
/// folder, Homebrew, /usr/bin), never in the current folder, so a file named ffmpeg elsewhere is never run.
/// Looked up each time, so FFmpeg installed while PhotoSift runs is found.
/// </summary>
public static class FfmpegLocator
{
    public static string? Find() => Find(
        Environment.GetEnvironmentVariable("PATH"),
        OperatingSystem.IsWindows()
            ? [Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WinGet", "Links")]
            : ["/opt/homebrew/bin", "/usr/local/bin", "/usr/bin"]);

    /// <summary>FFmpeg in the folders of <paramref name="pathVariable"/> or <paramref name="installFolders"/>; relative folders are skipped.</summary>
    public static string? Find(string? pathVariable, IEnumerable<string> installFolders)
    {
        var name = OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg";
        var folders = (pathVariable ?? string.Empty)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(f => f.Trim('"'))
            .Concat(installFolders);
        foreach (var folder in folders.Where(Path.IsPathFullyQualified))
        {
            var candidate = Path.Combine(folder, name);
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return null;
    }
}

/// <summary>Explains the errors Windows' preview (thumbnail) service returns; plain text, usable on every platform.</summary>
public static class WindowsPreviewErrors
{
    /// <summary>Why Windows made no preview, from the error it returned (WTS_E_* and common COM errors).</summary>
    public static string Reason(int hresult) => unchecked((uint)hresult) switch
    {
        0x8004B200 => "Windows could not read a picture from the file",
        0x8004B201 => "Windows took too long to make a preview",
        0x8004B202 => "Windows' preview service is not responding (restarting the computer often helps)",
        0x8004B203 => "Windows has no quick preview for this file",
        0x8004B204 => "the file is only in the cloud, not on this computer",
        0x8004B205 => "Windows could not make a preview of this file",
        0x8000000A => "Windows is still making the preview",
        0x80004005 => "Windows could not make a preview of this file",
        0x80040154 or 0x80004002 => "no preview app for this format is installed",
        0x80070002 or 0x80070003 => "the file was not found",
        0x80070005 => "access to the file was denied",
        0x80070020 => "the file is in use by another program",
        var code => $"Windows could not make a preview (0x{code:X8})",
    };
}
