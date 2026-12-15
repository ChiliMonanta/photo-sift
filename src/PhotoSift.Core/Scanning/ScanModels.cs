namespace PhotoSift.Core.Scanning;

/// <summary>A scanned image file and the MD5 hash of its contents at scan time.</summary>
/// <param name="Path">
/// The file's unique location: an absolute path for local files, or a source URI such as
/// <c>gdrive://account/fileId</c> for other sources (see <see cref="Sources.IFileSource"/>).
/// </param>
public sealed record ScannedFile(string Path, long Size, DateTime LastWriteUtc, string Hash)
{
    /// <summary>The <see cref="Sources.IFileSource.Id"/> of the source the file was found in.</summary>
    public string SourceId { get; init; } = Sources.LocalFileSource.SourceId;

    /// <summary>Human-readable path shown to the user. Equal to <see cref="Path"/> for local files.</summary>
    public string DisplayPath { get; init; } = Path;

    public bool IsLocal => SourceId == Sources.LocalFileSource.SourceId;

    /// <summary>
    /// For an iPhone JPEG on this computer: its MD5 with Apple's Live Photo ID left out (see
    /// <see cref="Hashing.AppleContentId"/>). Copies of one photo that an iPhone sent more than once differ only in
    /// that ID, so they have the same value here. Null for every other file.
    /// </summary>
    public string? AppleNeutralHash { get; init; }

    // Display paths of other sources always use '/', on every OS.
    public string FileName => IsLocal
        ? System.IO.Path.GetFileName(DisplayPath)
        : DisplayPath[(DisplayPath.LastIndexOf('/') + 1)..];

    public string DirectoryPath => IsLocal
        ? System.IO.Path.GetDirectoryName(DisplayPath) ?? string.Empty
        : DisplayPath[..Math.Max(0, DisplayPath.LastIndexOf('/'))];
}

/// <summary>
/// Two or more files with identical contents, or iPhone JPEGs whose contents are identical except Apple's Live Photo
/// ID (<see cref="OnlyAppleIdDiffers"/>).
/// </summary>
public sealed class DuplicateGroup
{
    public DuplicateGroup(string hash, long size, IReadOnlyList<ScannedFile> files)
    {
        if (files.Count < 2)
        {
            throw new ArgumentException("A duplicate group must contain at least two files.", nameof(files));
        }

        Hash = hash;
        Size = size;
        Files = files;
    }

    public string Hash { get; }

    public long Size { get; }

    public IReadOnlyList<ScannedFile> Files { get; }

    /// <summary>
    /// The copies are not all byte-for-byte identical: they differ only in Apple's Live Photo ID, which an iPhone
    /// writes anew each time it sends the photo. Image data and all other metadata are identical.
    /// </summary>
    public bool OnlyAppleIdDiffers => Files.Select(f => f.Hash).Distinct(StringComparer.Ordinal).Skip(1).Any();
}

/// <summary>A file or folder that could not be scanned. Any error makes the scan incomplete.</summary>
public sealed record ScanError(string Path, string Reason);

/// <summary>Informational message about an item that was deliberately skipped (does not make the scan incomplete).</summary>
public sealed record ScanNotice(string Path, string Message);

public sealed record ScanProgress(int FilesDiscovered, int FilesProcessed, bool EnumerationComplete);

public sealed class ScanResult
{
    private readonly Dictionary<string, DuplicateGroup> _groupByPath;

    public ScanResult(
        IReadOnlyList<string> rootFolders,
        IReadOnlyList<DuplicateGroup> groups,
        IReadOnlyList<ScanError> errors,
        IReadOnlyList<ScanNotice> notices,
        int filesScanned,
        bool wasCanceled)
    {
        RootFolders = rootFolders;
        Groups = groups;
        Errors = errors;
        Notices = notices;
        FilesScanned = filesScanned;
        WasCanceled = wasCanceled;

        _groupByPath = new Dictionary<string, DuplicateGroup>(Core.PathUtil.Comparer);
        foreach (var group in groups)
        {
            foreach (var file in group.Files)
            {
                _groupByPath[file.Path] = group;
            }
        }
    }

    public IReadOnlyList<string> RootFolders { get; }

    public IReadOnlyList<DuplicateGroup> Groups { get; }

    public IReadOnlyList<ScanError> Errors { get; }

    public IReadOnlyList<ScanNotice> Notices { get; }

    public int FilesScanned { get; }

    /// <summary>The files compared from each source (by <see cref="Sources.IFileSource.Id"/>), also the ones in no group.</summary>
    public IReadOnlyDictionary<string, int> FilesBySource { get; init; } = new Dictionary<string, int>();

    public bool WasCanceled { get; }

    /// <summary>
    /// A scan is complete only if it was not canceled and every file and folder could be read.
    /// Deletion is only allowed from complete scans.
    /// </summary>
    public bool IsComplete => !WasCanceled && Errors.Count == 0;

    public DuplicateGroup? FindGroup(string path) =>
        _groupByPath.GetValueOrDefault(path);
}
