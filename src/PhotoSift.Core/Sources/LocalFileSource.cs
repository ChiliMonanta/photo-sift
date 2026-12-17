using System.Runtime.CompilerServices;
using PhotoSift.Core.Deletion;
using PhotoSift.Core.Hashing;
using PhotoSift.Core.Import;
using PhotoSift.Core.Scanning;

namespace PhotoSift.Core.Sources;

/// <summary>
/// Photo and video files on the local file system. Locations are absolute paths. Every file is read and hashed on every scan:
/// no hash is cached or taken from an earlier scan.
/// </summary>
/// <param name="trash">Moves files to the OS trash; without it, files from this source cannot be deleted.</param>
public sealed class LocalFileSource(IFileHasher hasher, ITrashService? trash = null) : IFileSource
{
    public const string SourceId = "local";

    public string Id => SourceId;

    public bool Owns(string location) => PathUtil.IsLocal(location);

    public string? TrashUnavailableReason =>
        trash is null ? "Moving local files to the trash is not available." : null;

    public async IAsyncEnumerable<SourceFile> EnumerateAsync(
        IReadOnlyList<string> folders,
        IScanSink sink,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var visitedDirectories = new HashSet<string>(PathUtil.Comparer);
        // Each physical file once, by its identity: the same file reached by another path (a junction, symbolic link
        // or subst drive above it, e.g. two scanned folders that are one) would be a "duplicate" of itself.
        var seenFiles = new Dictionary<string, string>(PathUtil.Comparer);

        foreach (var folder in folders)
        {
            var root = TryNormalizeRoot(folder, sink);
            if (root is null)
            {
                continue;
            }

            var pending = new Stack<string>();
            pending.Push(root);

            while (pending.TryPop(out var directory))
            {
                cancellationToken.ThrowIfCancellationRequested();

                // Overlapping root folders must not make a file appear twice, or it would
                // be grouped as a duplicate of itself.
                if (!visitedDirectories.Add(directory))
                {
                    continue;
                }

                var entries = TryListDirectory(directory, sink);
                foreach (var entry in entries.OrderBy(e => e.Name, PathUtil.Comparer))
                {
                    // Symbolic links and junctions are not followed: a linked file is the same
                    // physical file as its target, so deleting one "copy" would delete both.
                    if (entry.LinkTarget is not null)
                    {
                        if (entry is DirectoryInfo || MediaFormats.IsSupported(entry.Name))
                        {
                            sink.AddNotice(new ScanNotice(entry.FullName, "Skipped symbolic link or junction."));
                        }

                        continue;
                    }

                    switch (entry)
                    {
                        case DirectoryInfo subdirectory:
                            pending.Push(subdirectory.FullName);
                            break;

                        case FileInfo file when MediaFormats.IsSupported(file.Name):
                        {
                            var key = FileIdentity.KeyOf(file.FullName);
                            if (seenFiles.TryAdd(key, file.FullName))
                            {
                                yield return new SourceFile(file.FullName, file.FullName, file.Length, file.LastWriteTimeUtc);
                            }
                            else if (!PathUtil.Comparer.Equals(PathUtil.Normalize(seenFiles[key]), PathUtil.Normalize(file.FullName)))
                            {
                                sink.AddNotice(new ScanNotice(file.FullName, $"Skipped: the same file as {seenFiles[key]}, reached by another path."));
                            }

                            break;
                        }
                    }
                }
            }
        }

        await Task.CompletedTask.ConfigureAwait(false);
    }

    /// <summary>Reads the whole file and hashes it, every time.</summary>
    public Task<string> GetHashAsync(SourceFile file, IScanSink sink, CancellationToken cancellationToken) =>
        hasher.ComputeHashAsync(file.Location, cancellationToken);

    public Task<ContentHashes> GetHashesAsync(SourceFile file, IScanSink sink, CancellationToken cancellationToken) =>
        hasher.ComputeHashesAsync(file.Location, cancellationToken);

    public bool IsInFolder(ScannedFile file, string folder) => PathUtil.IsInFolder(file.Path, folder);

    /// <summary>
    /// After duplicates were moved to the trash: moves the folders inside <paramref name="top"/> this left empty to the
    /// trash too, never <paramref name="top"/> itself or a folder in <paramref name="keepFolders"/>. Returns how many.
    /// </summary>
    public Task<int> MoveEmptiedFoldersToTrashAsync(
        string top, IEnumerable<string> foldersOfTrashedFiles, IEnumerable<string> keepFolders, List<string> problems, CancellationToken cancellationToken) =>
        trash is null
            ? Task.FromResult(0)
            : EmptiedFolders.MoveToTrashAsync(trash, top, foldersOfTrashedFiles, includeTop: false, keepFolders, problems,
                reportNonEmpty: false, cancellationToken);

    public IReadOnlyList<SourceFolder> ContainingFolders(ScannedFile file)
    {
        var folders = new List<SourceFolder>();
        for (var folder = Path.GetDirectoryName(PathUtil.Normalize(file.Path)); !string.IsNullOrEmpty(folder); folder = Path.GetDirectoryName(folder))
        {
            var location = PathUtil.Normalize(folder);
            folders.Add(new SourceFolder(location, location));
        }

        return folders;
    }

    public async Task<string?> VerifyAsync(ScannedFile file, CancellationToken cancellationToken)
    {
        var info = new FileInfo(file.Path);
        if (!info.Exists)
        {
            return "File no longer exists.";
        }

        if (info.Length != file.Size)
        {
            return "File size has changed since the scan.";
        }

        var hash = await hasher.ComputeHashAsync(file.Path, cancellationToken).ConfigureAwait(false);
        return string.Equals(hash, file.Hash, StringComparison.OrdinalIgnoreCase)
            ? null
            : "File contents have changed since the scan.";
    }

    public Task MoveToTrashAsync(ScannedFile file, CancellationToken cancellationToken) =>
        trash is null
            ? throw new InvalidOperationException(TrashUnavailableReason)
            : trash.MoveToTrashAsync(file.Path, cancellationToken);

    private static string? TryNormalizeRoot(string folder, IScanSink sink)
    {
        string root;
        try
        {
            root = PathUtil.Normalize(folder);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException or System.Security.SecurityException)
        {
            sink.AddError(new ScanError(folder, $"Invalid folder path: {ex.Message}"));
            return null;
        }

        if (!Directory.Exists(root))
        {
            sink.AddError(new ScanError(root, "Folder does not exist or is not accessible."));
            return null;
        }

        return root;
    }

    private static List<FileSystemInfo> TryListDirectory(string directory, IScanSink sink)
    {
        try
        {
            return new DirectoryInfo(directory).EnumerateFileSystemInfos().ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            sink.AddError(new ScanError(directory, $"Folder could not be read: {ex.Message}"));
            return [];
        }
    }
}
