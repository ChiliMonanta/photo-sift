using PhotoSift.Core.GoogleDrive;
using PhotoSift.Core.Import;

namespace PhotoSift.Core.Upload;

/// <summary>The Drive folder files are uploaded to.</summary>
/// <param name="AccountId">The account's permission id; a folder chosen in another account is not used.</param>
/// <param name="DisplayPath">E.g. "My Drive/Photos".</param>
public sealed record DriveFolderTarget(string AccountId, string FolderId, string DisplayPath);

/// <summary>A local file to upload.</summary>
/// <param name="File">Key is the full local path; RelativePath is below the chosen local folder.</param>
/// <param name="Md5">The file's MD5 when it was checked; Drive's MD5 of the upload must match it.</param>
/// <param name="Resume">An upload of this file that was interrupted last time, if any.</param>
/// <param name="FoundIn">For a photo Drive has already: the folder (below the Drive folder) with its contents.</param>
public sealed record UploadItem(ImportItem File, string Md5, UploadResume? Resume = null, string? FoundIn = null);

/// <summary>An interrupted upload that can continue where it stopped.</summary>
public sealed record UploadResume(Uri Session, string DriveName, string ParentId);

/// <summary>What an upload will do, worked out before anything is sent.</summary>
public sealed class UploadPlan
{
    public required IDriveApi Api { get; init; }

    public required DriveFolderTarget Target { get; init; }

    /// <summary>Keys the upload journal: the account, the Drive folder, and the local folder.</summary>
    public required string JournalKey { get; init; }

    public required IReadOnlyList<UploadItem> ToUpload { get; init; }

    /// <summary>Files identical to a file in <see cref="ToUpload"/>: only one copy is uploaded.</summary>
    public IReadOnlyList<UploadItem> Identical { get; init; } = [];

    /// <summary>Files whose contents (MD5) are already somewhere in the Drive folder: not sent.</summary>
    public IReadOnlyList<UploadItem> AlreadyOnDriveItems { get; init; } = [];

    /// <summary>Files that cannot be uploaded (e.g. unreadable or empty), each with the reason.</summary>
    public IReadOnlyList<(ImportItem File, string Reason)> ProblemFiles { get; init; } = [];

    public long BytesToUpload => ToUpload.Sum(i => i.File.Size);

    public int Resumed => ToUpload.Count(i => i.Resume is not null);

    internal DriveFolderTree Tree { get; init; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The Drive folders the upload creates, e.g. "2024/Summer" (below the Drive folder), parents first.</summary>
    public IReadOnlyList<string> FoldersToCreate()
    {
        var result = new List<string>();
        var seen = new HashSet<string>(Tree.Folders.Comparer);
        foreach (var item in ToUpload)
        {
            var segments = item.File.RelativePath.Split('/', StringSplitOptions.RemoveEmptyEntries)[..^1];
            for (var i = 1; i <= segments.Length; i++)
            {
                var key = string.Join(DriveUploader.PathSeparator, segments[..i]);
                if (!Tree.Folders.ContainsKey(key) && seen.Add(key))
                {
                    result.Add(string.Join("/", segments[..i]));
                }
            }
        }

        return result;
    }

    /// <summary>
    /// Whether Drive has a file with these contents in one of the folders the plan uploads to: read
    /// before uploading, plus the uploads of this plan that Drive confirmed by MD5.
    /// </summary>
    public bool IsInDrive(string md5) => Tree.Md5s.Contains(md5);
}

public sealed record UploadProgress(
    int TotalFiles,
    int UploadedFiles,
    int FailedFiles,
    long TotalBytes,
    long UploadedBytes,
    string? CurrentFile,
    double BytesPerSecond)
{
    public int FilesLeft => TotalFiles - UploadedFiles - FailedFiles;
}

public enum UploadOutcomeStatus
{
    Uploaded,

    Failed,
}

/// <param name="DrivePath">Where the file is in Drive, e.g. "My Drive/Photos/Pixel 8/DCIM/IMG_1.jpg".</param>
public sealed record UploadOutcome(UploadItem Item, UploadOutcomeStatus Status, string? DrivePath, string? Reason);

public sealed class UploadReport(IReadOnlyList<UploadOutcome> outcomes, bool wasCanceled, string? stopReason, int notStarted)
{
    public IReadOnlyList<UploadOutcome> Outcomes { get; } = outcomes;

    public bool WasCanceled { get; } = wasCanceled;

    /// <summary>Why the upload stopped early without being canceled (e.g. no connection), or null.</summary>
    public string? StopReason { get; } = stopReason;

    /// <summary>Files that were not attempted because the upload stopped; they are uploaded next time.</summary>
    public int NotStarted { get; } = notStarted;

    public int UploadedCount => Outcomes.Count(o => o.Status == UploadOutcomeStatus.Uploaded);

    public int FailedCount => Outcomes.Count(o => o.Status == UploadOutcomeStatus.Failed);
}

/// <summary>The folders the files go to (and the folders on the way), and the contents (MD5) of the files in them, read before uploading.</summary>
internal sealed class DriveFolderTree(StringComparer folderNames)
{
    /// <summary>Folders by their path below the Drive folder ("" is the Drive folder itself, "a/b" below it).</summary>
    public Dictionary<string, DriveFolderNodeInfo> Folders { get; } = new(folderNames);

    public HashSet<string> Md5s { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The folder (path below the Drive folder) each MD5 was first found in, in reading order.</summary>
    public Dictionary<string, string> FolderByMd5 { get; } = new(StringComparer.OrdinalIgnoreCase);
}

internal sealed class DriveFolderNodeInfo(string id)
{
    public string Id { get; } = id;

    /// <summary>Names of the files in the folder (Drive names are case-sensitive and need not be unique).</summary>
    public HashSet<string> FileNames { get; } = new(StringComparer.Ordinal);
}
