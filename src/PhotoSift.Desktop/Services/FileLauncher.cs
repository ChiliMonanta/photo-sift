using System.Diagnostics;
using PhotoSift.Core.Import;

namespace PhotoSift.Desktop.Services;

/// <summary>Opens a file in the app the operating system uses for it (e.g. the video player).</summary>
public interface IFileLauncher
{
    /// <summary>False when the system could not open it (e.g. no app is set for the file type).</summary>
    Task<bool> OpenAsync(string path);
}

/// <summary>
/// Opens photos and videos the way the system's file manager does. On Windows, File Explorer opens the file
/// (as a double-click there would): starting the app directly fails for Store apps such as Media Player or
/// Photos in some cases ("Server execution failed"), and Avalonia's launcher then gives up without a word.
/// On macOS <c>open</c>, on Linux <c>xdg-open</c>. Only photo and video files are opened, never programs.
/// </summary>
public sealed class FileLauncher : IFileLauncher
{
    public Task<bool> OpenAsync(string path) => Task.Run(() => Open(path));

    private static bool Open(string path)
    {
        var full = Path.GetFullPath(path);
        if (!File.Exists(full) || !MediaFormats.IsSupported(full))
        {
            return false; // only photos and videos: a program or script is never started from here
        }

        var start = new ProcessStartInfo(
            OperatingSystem.IsWindows() ? "explorer.exe" : OperatingSystem.IsMacOS() ? "open" : "xdg-open")
        {
            UseShellExecute = false,
        };
        start.ArgumentList.Add(full);
        using var process = Process.Start(start);
        return process is not null;
    }
}
