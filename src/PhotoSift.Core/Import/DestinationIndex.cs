using PhotoSift.Core.Hashing;

namespace PhotoSift.Core.Import;

/// <summary>
/// The photos and videos in an import's destination folder, including all its subfolders, by size and by name. Listing
/// reads no file contents; a file is read and hashed only when a file of its size is compared with it, and its hashes
/// are kept in memory for this one index (one Check, one copy or one removal), never on disk or between runs.
/// </summary>
/// <remarks>
/// Partial files, hidden and system folders and files (also names starting with a dot) and symbolic links are left
/// out. A folder being imported from that lies inside the destination is left out too, so a file can never count as
/// its own copy.
/// </remarks>
public sealed class DestinationIndex
{
    private readonly Dictionary<long, List<string>> _bySize = [];
    private readonly Dictionary<(string Name, long Size), List<string>> _byName = [];
    private readonly Dictionary<string, ContentHashes?> _hashes = new(PathUtil.Comparer);
    private readonly HashSet<string> _paths = new(PathUtil.Comparer);
    private readonly IFileHasher _hasher;
    private readonly List<string> _problems = [];

    private DestinationIndex(IFileHasher hasher) => _hasher = hasher;

    /// <summary>Folders or files that could not be listed or read; they count as having no match.</summary>
    public IReadOnlyList<string> Problems => _problems;

    /// <summary>The number of files listed (and added).</summary>
    public int Count => _paths.Count;

    /// <param name="exclude">A folder left out, e.g. the folder being imported from when it is inside the destination.</param>
    public static DestinationIndex Build(
        string destinationRoot, string? exclude = null, IFileHasher? hasher = null, CancellationToken cancellationToken = default)
    {
        var index = new DestinationIndex(hasher ?? new Md5FileHasher());
        if (!Directory.Exists(destinationRoot))
        {
            return index;
        }

        var pending = new Stack<string>([destinationRoot]);
        while (pending.TryPop(out var directory))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (exclude is not null && PathUtil.IsInFolder(directory, exclude))
            {
                continue;
            }

            List<FileSystemInfo> entries;
            try
            {
                entries = new DirectoryInfo(directory).EnumerateFileSystemInfos().ToList();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                index._problems.Add($"The folder {directory} in the destination could not be read, so its files were not compared: {ex.Message}");
                continue;
            }

            foreach (var entry in entries)
            {
                if (entry.LinkTarget is not null || ImportHints.IsHidden(entry.Name) ||
                    (entry.Attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0)
                {
                    continue;
                }

                if (entry is DirectoryInfo subdirectory)
                {
                    pending.Push(subdirectory.FullName);
                }
                else if (entry is FileInfo file && MediaFormats.IsSupported(file.Name) &&
                         !file.Name.EndsWith(PhotoImporter.PartialSuffix, StringComparison.OrdinalIgnoreCase))
                {
                    index.Add(file.FullName, file.Length);
                }
            }
        }

        return index;
    }

    /// <summary>Adds a file, e.g. a copy just made, with its hashes when they are known.</summary>
    public void Add(string path, long size, ContentHashes? hashes = null)
    {
        if (hashes is not null)
        {
            _hashes[path] = hashes;
        }

        if (!_paths.Add(path))
        {
            return;
        }

        Bucket(_bySize, size).Add(path);
        Bucket(_byName, (Path.GetFileName(path).ToUpperInvariant(), size)).Add(path);
    }

    /// <summary>Whether a listed file has this size (a candidate for a comparison of its contents).</summary>
    public bool HasSize(long size) => _bySize.ContainsKey(size);

    /// <summary>
    /// A listed file with the same name (ignoring case) and size: probably the same photo, but its contents are not
    /// compared here. Null when there is none.
    /// </summary>
    public string? FindByNameAndSize(string fileName, long size) =>
        _byName.TryGetValue((PhotoImporter.SafeName(fileName).ToUpperInvariant(), size), out var paths)
            ? paths.OrderBy(p => p, PathUtil.Comparer).First()
            : null;

    /// <summary>
    /// A file in the destination with the same contents (for an iPhone JPEG also one that differs only in Apple's Live
    /// Photo ID, see <see cref="AppleContentId"/>), whatever its name or folder; null when there is none. Every listed
    /// file of exactly that size is compared, <paramref name="first"/> before the others. A file is read and hashed
    /// once, and only when it still has that size; a file that cannot be read is no match.
    /// </summary>
    /// <param name="first">Paths to compare first, e.g. where the copy would go and its numbered names.</param>
    public async Task<string?> FindSameAsync(
        ContentHashes hashes, long size, IEnumerable<string>? first = null, CancellationToken cancellationToken = default)
    {
        var listed = _bySize.TryGetValue(size, out var paths) ? paths : [];
        var candidates = (first ?? [])
            .Concat(listed.OrderBy(p => p, PathUtil.Comparer))
            .Distinct(PathUtil.Comparer);
        foreach (var candidate in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var file = new FileInfo(candidate);
            if (!file.Exists || file.Length != size)
            {
                continue;
            }

            if (await HashesOfAsync(candidate, cancellationToken).ConfigureAwait(false) is { } existing &&
                AppleContentId.SamePhoto(hashes, existing))
            {
                return candidate;
            }
        }

        return null;
    }

    /// <summary>Whether the file was to be compared but could not be read.</summary>
    public bool CouldNotRead(string path) => _hashes.TryGetValue(path, out var hashes) && hashes is null;

    private async Task<ContentHashes?> HashesOfAsync(string path, CancellationToken cancellationToken)
    {
        if (_hashes.TryGetValue(path, out var known))
        {
            return known;
        }

        ContentHashes? hashes;
        try
        {
            hashes = await _hasher.ComputeHashesAsync(path, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _problems.Add($"{path} in the destination could not be read, so it was not compared: {ex.Message}");
            hashes = null;
        }

        _hashes[path] = hashes;
        return hashes;
    }

    private static List<string> Bucket<TKey>(Dictionary<TKey, List<string>> map, TKey key)
        where TKey : notnull
    {
        if (!map.TryGetValue(key, out var list))
        {
            list = [];
            map[key] = list;
        }

        return list;
    }
}
