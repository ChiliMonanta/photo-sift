using System.Runtime.CompilerServices;
using PhotoSift.Core.Deletion;

namespace PhotoSift.Core.Import;

/// <summary>
/// Imports from a folder, e.g. a camera's memory card, or a phone that the OS shows as a folder
/// (such as Android on Linux through gvfs). Symbolic links are not followed.
/// </summary>
public sealed class FolderImportSource : IRemovableImportSource
{
    private readonly ITrashService? _trash;

    /// <param name="trash">Where removed files go; without it, files cannot be removed.</param>
    public FolderImportSource(string folder, ITrashService? trash = null)
    {
        _trash = trash;
        Folder = PathUtil.Normalize(folder);
        var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(Folder));
        DisplayName = string.IsNullOrEmpty(name) ? Folder.TrimEnd(Path.DirectorySeparatorChar, ':') : name;
    }

    public string Folder { get; }

    public string Id => "folder:" + Folder;

    public string DisplayName { get; }

    public async IAsyncEnumerable<ImportItem> EnumerateAsync(IProgress<int>? found, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (!Directory.Exists(Folder))
        {
            throw new DirectoryNotFoundException($"The folder {Folder} does not exist or is not accessible.");
        }

        var count = 0;
        var pending = new Stack<string>([Folder]);
        while (pending.TryPop(out var directory))
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var entry in new DirectoryInfo(directory).EnumerateFileSystemInfos().OrderBy(e => e.Name, StringComparer.Ordinal))
            {
                if (entry.LinkTarget is not null || ImportHints.IsHidden(entry.Name) ||
                    (entry.Attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0)
                {
                    continue; // links are not followed; hidden folders and files are caches and the like
                }

                if (entry is DirectoryInfo subdirectory)
                {
                    pending.Push(subdirectory.FullName);
                }
                else if (entry is FileInfo file && MediaFormats.IsSupported(file.Name))
                {
                    found?.Report(++count);
                    yield return new ImportItem(
                        file.FullName,
                        Path.GetRelativePath(Folder, file.FullName).Replace(Path.DirectorySeparatorChar, '/'),
                        file.Length,
                        file.LastWriteTimeUtc);
                }
            }
        }

        await Task.CompletedTask.ConfigureAwait(false);
    }

    public Task<Stream> OpenReadAsync(ImportItem item, CancellationToken cancellationToken) =>
        Task.FromResult<Stream>(new FileStream(item.Key, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.Asynchronous));

    public string? RemoveUnavailableReason => _trash is null ? "Moving files to the trash is not available." : null;

    /// <summary>Files go to the OS trash, where they can be restored.</summary>
    public bool RemovesPermanently => false;

    public async Task RemoveAsync(ImportItem item, CancellationToken cancellationToken)
    {
        if (_trash is null)
        {
            throw new InvalidOperationException(RemoveUnavailableReason);
        }

        // Only files of this folder (keys are full paths) are ever removed.
        if (!PathUtil.IsInFolder(item.Key, Folder))
        {
            throw new InvalidOperationException($"{item.Key} is not in {Folder}.");
        }

        await _trash.MoveToTrashAsync(item.Key, cancellationToken).ConfigureAwait(false);
        if (File.Exists(item.Key))
        {
            throw new IOException("The file is still there; it could not be moved to the trash.");
        }
    }

    public void Dispose()
    {
    }
}
