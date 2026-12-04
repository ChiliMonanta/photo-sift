using PhotoSift.Core.Caching;
using PhotoSift.Core.GoogleDrive;
using PhotoSift.Core.Hashing;
using PhotoSift.Core.Import;

namespace PhotoSift.Core.Organize;

/// <summary>The Google Drive folder Organize shows and uploads to (its Drive part of the tree).</summary>
/// <param name="DisplayPath">E.g. "My Drive/Photos".</param>
public sealed record DrivePairing(string AccountId, string FolderId, string DisplayPath);

/// <summary>
/// The paired Drive folder and all its subfolders, read once (metadata only, no photo contents). Folders are
/// keyed by their path below the paired folder, with <c>/</c> between names ("" is the paired folder itself),
/// ignoring case, as on Windows; Drive folders whose names differ only by case are read as one.
/// </summary>
public sealed class DriveListing
{
    private DriveListing(string folderId) => FolderId = folderId;

    public string FolderId { get; }

    public Dictionary<string, DriveListedFolder> Folders { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>When it was read.</summary>
    public DateTime ReadUtc { get; private init; }

    /// <param name="filesRead">Receives how many files were read so far.</param>
    public static async Task<DriveListing> ReadAsync(
        IDriveApi api, string folderId, IProgress<int>? filesRead = null, CancellationToken cancellationToken = default)
    {
        var listing = new DriveListing(folderId) { ReadUtc = DateTime.UtcNow };
        listing.Folders[string.Empty] = new DriveListedFolder(string.Empty, string.Empty);
        var pending = new Queue<(string Id, DriveListedFolder Folder)>([(folderId, listing.Folders[string.Empty])]);
        var visited = new HashSet<string>(StringComparer.Ordinal) { folderId };
        var files = 0;
        while (pending.TryDequeue(out var current))
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var child in await api.ListChildrenAsync(current.Id, foldersOnly: false, cancellationToken).ConfigureAwait(false))
            {
                if (child.IsFolder)
                {
                    if (!visited.Add(child.Id))
                    {
                        continue;
                    }

                    var path = current.Folder.RelativePath.Length == 0 ? child.Name : $"{current.Folder.RelativePath}/{child.Name}";
                    if (!listing.Folders.TryGetValue(path, out var folder))
                    {
                        folder = new DriveListedFolder(path, child.Name);
                        listing.Folders[path] = folder;
                    }

                    pending.Enqueue((child.Id, folder));
                }
                else if (!child.IsShortcut && IsMedia(child))
                {
                    current.Folder.Files.Add(child);
                    filesRead?.Report(++files);
                }
            }
        }

        return listing;
    }

    /// <summary>
    /// The folder (path below the paired folder) of a Drive file with these contents, anywhere in the paired
    /// folder; null when Drive has none. With several, the first by path.
    /// </summary>
    public string? FolderOf(string md5)
    {
        _folderByMd5 ??= Folders.Values.OrderBy(f => f.RelativePath, StringComparer.OrdinalIgnoreCase)
            .SelectMany(f => f.Files.Select(file => (file.Md5Checksum, f.RelativePath)))
            .Where(x => x.Md5Checksum is not null)
            .GroupBy(x => x.Md5Checksum!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().RelativePath, StringComparer.OrdinalIgnoreCase);
        return _folderByMd5.GetValueOrDefault(md5);
    }

    private Dictionary<string, string>? _folderByMd5;

    /// <summary>Photos and videos: by name, as on this computer, or by Drive's type when the name has no known extension.</summary>
    public static bool IsMedia(DriveItem item) =>
        MediaFormats.IsSupported(item.Name) ||
        item.MimeType.StartsWith("image/", StringComparison.Ordinal) ||
        item.MimeType.StartsWith("video/", StringComparison.Ordinal);
}

/// <summary>A folder in the paired Drive folder, with its photos and videos.</summary>
public sealed class DriveListedFolder(string relativePath, string name)
{
    public string RelativePath { get; } = relativePath;

    public string Name { get; } = name;

    public List<DriveItem> Files { get; } = [];
}

/// <summary>A photo on this computer looked for in the paired Drive folder by contents.</summary>
/// <param name="Md5">Null when the file could not be read.</param>
/// <param name="DriveFolder">The Drive folder with the same contents ("2024/Summer"), or null when Drive has none.</param>
public sealed record InboxMirrorFile(string Path, string? Md5, string? DriveFolder)
{
    public bool IsInDrive => DriveFolder is not null;
}

/// <summary>Photos on this computer looked for in Google Drive, with the ones that could not be read.</summary>
public sealed class DriveMatch
{
    public Dictionary<string, InboxMirrorFile> Files { get; } = new(PathUtil.Comparer);

    public List<string> Problems { get; } = [];
}

/// <summary>
/// Looks for photos on this computer in the paired Drive folder, by contents (MD5; local hashes from the hash
/// cache). Drive's photos are known from a <see cref="DriveListing"/> (metadata only).
/// </summary>
public static class DriveMirror
{
    /// <param name="hashed">Receives (photos checked, photos in all) while the photos are hashed.</param>
    public static async Task<DriveMatch> MatchAsync(
        IReadOnlyList<FileInfo> files,
        DriveListing drive,
        IHashCache cache,
        IFileHasher hasher,
        IProgress<(int Done, int Total)>? hashed = null,
        CancellationToken cancellationToken = default)
    {
        var match = new DriveMatch();
        var done = 0;
        foreach (var file in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var md5 = await HashAsync(file, cache, hasher, match.Problems, cancellationToken).ConfigureAwait(false);
            hashed?.Report((++done, files.Count));
            match.Files[file.FullName] = new InboxMirrorFile(file.FullName, md5, md5 is null ? null : drive.FolderOf(md5));
        }

        return match;
    }

    /// <summary>The path of a folder below the library, with <c>/</c> between names ("" for the library itself).</summary>
    public static string RelativePathOf(string library, string folder)
    {
        var relative = Path.GetRelativePath(PathUtil.Normalize(library), PathUtil.Normalize(folder));
        return relative == "." ? string.Empty : relative.Replace(Path.DirectorySeparatorChar, '/');
    }

    private static async Task<string?> HashAsync(
        FileInfo file, IHashCache cache, IFileHasher hasher, List<string> problems, CancellationToken cancellationToken)
    {
        try
        {
            if (cache.TryGet(file.FullName, file.Length, file.LastWriteTimeUtc) is { } cached)
            {
                return cached;
            }

            var md5 = await hasher.ComputeHashAsync(file.FullName, cancellationToken).ConfigureAwait(false);
            try
            {
                cache.Set(file.FullName, file.Length, file.LastWriteTimeUtc, md5);
            }
            catch (Exception)
            {
                // The cache is only an optimization.
            }

            return md5;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            problems.Add($"{file.FullName}: could not be read, so it is not known whether it is in Google Drive: {ex.Message}");
            return null;
        }
    }
}
