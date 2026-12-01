using Avalonia.Controls;
using Avalonia.Platform.Storage;

namespace PhotoSift.Desktop.Services;

/// <summary>Opens a file in the app the operating system uses for it (e.g. the video player).</summary>
public interface IFileLauncher
{
    /// <summary>False when the system could not open it (e.g. no app is set for the file type).</summary>
    Task<bool> OpenAsync(string path);
}

public sealed class FileLauncher(TopLevel owner) : IFileLauncher
{
    public Task<bool> OpenAsync(string path) => owner.Launcher.LaunchFileInfoAsync(new FileInfo(path));
}
