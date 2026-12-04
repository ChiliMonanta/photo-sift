using PhotoSift.Core.Caching;
using PhotoSift.Core.GoogleDrive;
using PhotoSift.Core.Hashing;
using PhotoSift.Core.Import;

namespace PhotoSift.Core.Organize;

/// <summary>The Drive folder a library is paired with.</summary>
/// <param name="DisplayPath">E.g. "My Drive/Photos".</param>
public sealed record DrivePairing(string AccountId, string FolderId, string DisplayPath);

/// <summary>Where a photo is: on this computer and in the paired Drive folder, only on this computer, or only in Drive.</summary>
public enum MirrorStatus
{
    NotInDrive,
    OnBoth,
    OnlyInDrive,
}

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

/// <summary>A photo or video on this computer, with its MD5 (null when it could not be read) and where it is.</summary>
public sealed record LocalMirrorFile(string Path, long Size, DateTime LastWriteUtc, string? Md5, MirrorStatus Status);

/// <summary>A photo or video in the Inbox: its MD5 (null when it could not be read), and the Drive folder with the same contents, if any.</summary>
/// <param name="DriveFolder">The folder's path below the paired folder ("" for the paired folder itself); null when Drive does not have it.</param>
public sealed record InboxMirrorFile(string Path, string? Md5, string? DriveFolder)
{
    public bool IsInDrive => DriveFolder is not null;
}

/// <summary>One folder of the library compared with the matching Drive folder.</summary>
public sealed class FolderComparison(string relativePath)
{
    /// <summary>The folder's path below the library, with <c>/</c> between names ("" is the library itself).</summary>
    public string RelativePath { get; } = relativePath;

    public bool OnComputer { get; set; }

    public bool InDrive { get; set; }

    public List<LocalMirrorFile> Local { get; } = [];

    /// <summary>Drive files whose contents are not in the local folder.</summary>
    public List<DriveItem> OnlyInDrive { get; } = [];

    public int NotInDriveCount => Local.Count(f => f.Status == MirrorStatus.NotInDrive);

    public int OnBothCount => Local.Count(f => f.Status == MirrorStatus.OnBoth);
}

/// <summary>The library compared with its paired Drive folder, folder by folder.</summary>
public sealed class LibraryComparison
{
    public Dictionary<string, FolderComparison> Folders { get; } = new(StringComparer.OrdinalIgnoreCase);

    public List<string> Problems { get; } = [];

    /// <summary>The Inbox's photos by path, when the Inbox was compared too.</summary>
    public Dictionary<string, InboxMirrorFile> Inbox { get; } = new(PathUtil.Comparer);

    /// <summary>The Upload queue: every photo in the library whose contents are not in the matching Drive folder.</summary>
    public IEnumerable<(FolderComparison Folder, LocalMirrorFile File)> NotInDrive =>
        Folders.Values.Where(f => f.OnComputer)
            .OrderBy(f => f.RelativePath, StringComparer.CurrentCultureIgnoreCase)
            .SelectMany(f => f.Local.Where(l => l.Status == MirrorStatus.NotInDrive).Select(l => (f, l)));

    public int NotInDriveCount => Folders.Values.Sum(f => f.NotInDriveCount);

    public int OnBothCount => Folders.Values.Sum(f => f.OnBothCount);

    public int OnlyInDriveCount => Folders.Values.Sum(f => f.OnlyInDrive.Count);

    public FolderComparison? Get(string relativePath) => Folders.GetValueOrDefault(relativePath);
}

/// <summary>
/// Compares a library with its paired Drive folder by relative path and MD5: a local photo is on both when the
/// matching Drive folder has a file with the same contents; a Drive file is only in Drive when the matching local
/// folder has no file with its contents. Local hashes come from the hash cache when the file is unchanged.
/// </summary>
public static class DriveMirror
{
    /// <param name="exclude">A folder in the library that is not part of it (the Inbox, when it is inside the library).</param>
    /// <param name="hashed">Receives (photos checked, photos in all) while the local photos are hashed.</param>
    /// <param name="inbox">The Inbox's photos: each is looked for anywhere in the paired folder, by contents.</param>
    public static async Task<LibraryComparison> CompareAsync(
        string library,
        string? exclude,
        DriveListing drive,
        IHashCache cache,
        IFileHasher hasher,
        IProgress<(int Done, int Total)>? hashed = null,
        CancellationToken cancellationToken = default,
        IReadOnlyList<FileInfo>? inbox = null)
    {
        var comparison = new LibraryComparison();
        var local = ListLocal(PathUtil.Normalize(library), exclude is null ? null : PathUtil.Normalize(exclude), comparison.Problems);
        var total = local.Sum(f => f.Files.Count) + (inbox?.Count ?? 0);
        var done = 0;
        foreach (var file in inbox ?? [])
        {
            cancellationToken.ThrowIfCancellationRequested();
            var md5 = await HashAsync(file, cache, hasher, comparison.Problems, cancellationToken).ConfigureAwait(false);
            hashed?.Report((++done, total));
            comparison.Inbox[file.FullName] = new InboxMirrorFile(file.FullName, md5, md5 is null ? null : drive.FolderOf(md5));
        }

        foreach (var (relative, files) in local)
        {
            var folder = new FolderComparison(relative) { OnComputer = true };
            comparison.Folders[relative] = folder;
            var driveFolder = drive.Folders.GetValueOrDefault(relative);
            folder.InDrive = driveFolder is not null;
            var driveMd5s = (driveFolder?.Files ?? []).Select(f => f.Md5Checksum).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
            var localMd5s = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var file in files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var md5 = await HashAsync(file, cache, hasher, comparison.Problems, cancellationToken).ConfigureAwait(false);
                hashed?.Report((++done, total));
                if (md5 is not null)
                {
                    localMd5s.Add(md5);
                }

                folder.Local.Add(new LocalMirrorFile(file.FullName, file.Length, file.LastWriteTimeUtc, md5,
                    md5 is not null && driveMd5s.Contains(md5) ? MirrorStatus.OnBoth : MirrorStatus.NotInDrive));
            }

            if (driveFolder is not null)
            {
                folder.OnlyInDrive.AddRange(driveFolder.Files.Where(f => f.Md5Checksum is not { } md5 || !localMd5s.Contains(md5)));
            }
        }

        foreach (var driveFolder in drive.Folders.Values.Where(f => !comparison.Folders.ContainsKey(f.RelativePath)))
        {
            var folder = new FolderComparison(driveFolder.RelativePath) { InDrive = true };
            folder.OnlyInDrive.AddRange(driveFolder.Files);
            comparison.Folders[driveFolder.RelativePath] = folder;
        }

        return comparison;
    }

    /// <summary>The path of a folder below the library, with <c>/</c> between names ("" for the library itself).</summary>
    public static string RelativePathOf(string library, string folder)
    {
        var relative = Path.GetRelativePath(PathUtil.Normalize(library), PathUtil.Normalize(folder));
        return relative == "." ? string.Empty : relative.Replace(Path.DirectorySeparatorChar, '/');
    }

    /// <summary>The library's folders and their photos and videos; hidden and system entries and links are skipped, as in the tree.</summary>
    private static List<(string Relative, List<FileInfo> Files)> ListLocal(string library, string? exclude, List<string> problems)
    {
        var result = new List<(string, List<FileInfo>)>();
        var pending = new Stack<DirectoryInfo>([new DirectoryInfo(library)]);
        while (pending.TryPop(out var folder))
        {
            var files = new List<FileInfo>();
            try
            {
                foreach (var entry in folder.EnumerateFileSystemInfos())
                {
                    if (entry.LinkTarget is not null || entry.Attributes.HasFlag(FileAttributes.Hidden) ||
                        entry.Attributes.HasFlag(FileAttributes.System))
                    {
                        continue;
                    }

                    if (entry is DirectoryInfo subfolder)
                    {
                        if (exclude is null || !PathUtil.Comparer.Equals(PathUtil.Normalize(subfolder.FullName), exclude))
                        {
                            pending.Push(subfolder);
                        }
                    }
                    else if (entry is FileInfo file && MediaFormats.IsSupported(file.Name))
                    {
                        files.Add(file);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (result.Count == 0)
                {
                    throw; // the library itself
                }

                problems.Add($"{folder.FullName}: could not be read: {ex.Message}");
            }

            result.Add((RelativePathOf(library, folder.FullName), files));
        }

        return result;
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
