namespace PhotoSift.Core.Import;

/// <summary>A photo or video on a phone (or in a folder) that can be imported.</summary>
/// <param name="Key">How the source finds the file again, e.g. the device path.</param>
/// <param name="RelativePath">Path below the source, with '/' separators, e.g. "Internal shared storage/DCIM/Camera/IMG_1.jpg".
/// The copy keeps this structure, and it identifies the file in the import journal.</param>
/// <param name="Size">Size in bytes as reported by the source.</param>
/// <param name="ModifiedUtc">When the file was last changed, if the source knows; the copy gets this date.</param>
public sealed record ImportItem(string Key, string RelativePath, long Size, DateTime? ModifiedUtc)
{
    public string FileName => RelativePath[(RelativePath.LastIndexOf('/') + 1)..];
}

/// <summary>
/// A phone or folder to import from. Importing only reads; files are removed only through
/// <see cref="IRemovableImportSource"/>, after their copies are verified.
/// </summary>
public interface IImportSource : IDisposable
{
    /// <summary>Stable identity of the source (e.g. manufacturer, model and serial number); keys the import journal.</summary>
    string Id { get; }

    /// <summary>Name shown to the user and used as the top folder of the copies, e.g. "Pixel 8".</summary>
    string DisplayName { get; }

    /// <summary>
    /// Lists the photos and videos to import. Reports the number of files found so far to
    /// <paramref name="found"/>; may be slow on phones.
    /// </summary>
    IAsyncEnumerable<ImportItem> EnumerateAsync(IProgress<int>? found, CancellationToken cancellationToken);

    /// <summary>Opens the file's contents for reading. Throws if the source no longer has it or stopped responding.</summary>
    Task<Stream> OpenReadAsync(ImportItem item, CancellationToken cancellationToken);

    /// <summary>
    /// The source is an Apple device (an iPhone or iPad). An iPhone set to convert while copying (Settings > Photos >
    /// Transfer to Mac or PC: Automatic) fails some videos and then stops sending files; see <see cref="ImportHints"/>.
    /// </summary>
    bool IsApple => false;

    /// <summary>
    /// Called when reading a file failed. A phone that was unplugged and plugged in again needs a new connection, so a
    /// phone connects again before the next file is opened.
    /// </summary>
    void ReadFailed()
    {
    }
}

/// <summary>What PhotoSift tells iPhone users about the iPhone's conversion while copying.</summary>
public static class ImportHints
{
    /// <summary>
    /// A hidden folder or file, which is not imported: its name starts with a dot. On Android these hold the phone's
    /// own caches and trash, e.g. <c>Pictures/.thumbnails</c> (small previews it makes again), <c>.trashed-…</c>
    /// (photos in its trash) and <c>.pending-…</c> (files still being written), not the user's photos.
    /// </summary>
    public static bool IsHidden(string name) => name.StartsWith('.');

    /// <summary>
    /// The first line of the notice shown after Check when an iPhone seems to convert while copying
    /// (<see cref="SeemsToConvert"/>); always shown. <see cref="ConvertingIPhoneDetails"/> can be folded away.
    /// </summary>
    public const string ConvertingIPhoneTitle =
        "This iPhone seems to convert photos and videos while they are copied (Transfer to Mac or PC: Automatic), so videos often fail.";

    /// <summary>What happens then and what to do: the rest of the notice.</summary>
    public const string ConvertingIPhoneDetails =
        "When a video fails, the iPhone stops sending files until it is unplugged and plugged in again. " +
        "Recommended: import Photos only now. For the videos in their original format, set Settings > Photos > Transfer to Mac or PC " +
        "to \"Keep Originals\" on the iPhone, unplug it and plug it in again, click Check and import Videos only " +
        "(importing the photos again then would add each one a second time, as HEIC).";

    /// <summary>The whole notice.</summary>
    public const string ConvertingIPhone = ConvertingIPhoneTitle + " " + ConvertingIPhoneDetails;

    /// <summary>Why an import from an iPhone stopped: it stopped sending files after one failed.</summary>
    public const string StoppedIPhone =
        "The iPhone stopped sending files, so the import stopped. This happens when the iPhone fails to convert a file while it is " +
        "copied, mostly videos (Settings > Photos > Transfer to Mac or PC: Automatic). Unplug the iPhone and plug it in again, then " +
        "either import Photos only, or set Transfer to Mac or PC to \"Keep Originals\" (unplug and plug in again after changing it) " +
        "and click Check.";

    /// <summary>After files of an iPhone failed while it kept sending the others.</summary>
    public const string IPhoneFailed =
        "On an iPhone, files fail most often when it converts them while they are copied. On the iPhone, set Settings > Photos > " +
        "Transfer to Mac or PC to \"Keep Originals\", unplug it and plug it in again, then click Check and Start copy.";

    /// <summary>Whether a device's manufacturer is Apple (an iPhone or iPad).</summary>
    public static bool IsApple(string? manufacturer) =>
        manufacturer?.Contains("Apple", StringComparison.OrdinalIgnoreCase) == true;

    /// <summary>
    /// Whether an Apple device seems to convert while copying: it lists photos but no HEIC/HEIF photo. With Keep
    /// Originals an iPhone lists its camera photos as HEIC; with Automatic it lists them as JPG. (A camera set to Most
    /// Compatible takes JPG photos, so no HEIC is listed either; the advice is harmless then.)
    /// </summary>
    public static bool SeemsToConvert(IImportSource source, IEnumerable<ImportItem> files)
    {
        if (!source.IsApple)
        {
            return false;
        }

        var photos = false;
        foreach (var file in files)
        {
            var extension = Path.GetExtension(file.FileName);
            if (extension.Equals(".heic", StringComparison.OrdinalIgnoreCase) || extension.Equals(".heif", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            photos |= !MediaFormats.IsVideo(file.FileName);
        }

        return photos;
    }
}

/// <summary>
/// A source that files can be removed from after they were copied. Only <see cref="PhotoImporter"/> (each selected
/// file right after its copy is verified) and <see cref="CopiedFilesRemover"/> (Remove selected) use it, and only for
/// files with a verified copy.
/// </summary>
public interface IRemovableImportSource : IImportSource
{
    /// <summary>Null when files can be removed; otherwise why not.</summary>
    string? RemoveUnavailableReason { get; }

    /// <summary>True when removed files are gone for good (a phone has no trash over USB); false when they go to the OS trash.</summary>
    bool RemovesPermanently { get; }

    /// <summary>Removes one file. Throws if it could not be removed or is still there afterwards.</summary>
    Task RemoveAsync(ImportItem item, CancellationToken cancellationToken);
}

/// <summary>A phone that is connected right now.</summary>
/// <param name="DeviceId">Identifies the device to the platform when opening it.</param>
public sealed record PhoneInfo(string DeviceId, string Name, string Description);

/// <summary>Finds connected phones and opens them as import sources.</summary>
public interface IPhoneProvider
{
    /// <summary>Null when phones can be imported from on this computer; otherwise why not.</summary>
    string? UnavailableReason { get; }

    Task<IReadOnlyList<PhoneInfo>> GetPhonesAsync(CancellationToken cancellationToken);

    Task<IImportSource> OpenAsync(PhoneInfo phone, CancellationToken cancellationToken);
}

/// <summary>The file types copied from phones: the images PhotoSift scans, plus videos.</summary>
public static class MediaFormats
{
    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".m4v", ".mov", ".3gp", ".3g2", ".avi", ".mkv", ".mts", ".m2ts", ".webm", ".wmv",
    };

    public static bool IsVideo(string path) => VideoExtensions.Contains(Path.GetExtension(path));

    public static bool IsSupported(string path) => ImageFormats.IsSupported(path) || IsVideo(path);
}

/// <summary>What an import will do, worked out before anything is copied.</summary>
public sealed class ImportPlan
{
    public required IImportSource Source { get; init; }

    /// <summary>The folder the copies go in; each source gets its own subfolder.</summary>
    public required string DestinationRoot { get; init; }

    /// <summary>Every photo and video on the source, whether or not the destination has it.</summary>
    public required IReadOnlyList<ImportItem> Files { get; init; }

    /// <summary>The files copied (the ones not in the destination, unless chosen otherwise with <see cref="PhotoImporter.Narrow"/>).</summary>
    public required IReadOnlyList<ImportItem> ToCopy { get; init; }

    /// <summary>The paths on the source of the files the destination has already (same path and size).</summary>
    public required IReadOnlySet<string> InDestination { get; init; }

    /// <summary>
    /// The files probably in the destination already: not at their path, but a file with the same name (ignoring case)
    /// and size is elsewhere in the destination folder (the value: its path). They are still in <see cref="ToCopy"/>:
    /// copying them compares their contents, and an identical file is not copied twice. Their size is not counted as
    /// room needed.
    /// </summary>
    public IReadOnlyDictionary<string, string> ProbablyInDestination { get; init; } = new Dictionary<string, string>();

    /// <summary>Folders in the destination that could not be listed, so their files were not compared.</summary>
    public IReadOnlyList<string> DestinationProblems { get; init; } = [];

    /// <summary>Files the destination has already (same path and size, see <see cref="PhotoImporter.FindCopy"/>); they are not read again.</summary>
    public required int AlreadyCopied { get; init; }

    /// <summary>
    /// Files whose copy was interrupted last time (e.g. the app closed or the cable was pulled).
    /// Their incomplete copies were removed, and they are copied again.
    /// </summary>
    public required IReadOnlyList<string> Interrupted { get; init; }

    public long BytesToCopy => ToCopy.Sum(i => i.Size);

    /// <summary>Null when the import can start; otherwise why it cannot (e.g. not enough disk space).</summary>
    public string? Problem { get; init; }
}

public sealed record ImportProgress(
    int TotalFiles,
    int CopiedFiles,
    int FailedFiles,
    long TotalBytes,
    long CopiedBytes,
    string? CurrentFile,
    double BytesPerSecond,
    int RemovedFiles = 0)
{
    public int FilesLeft => TotalFiles - CopiedFiles - FailedFiles;
}

public enum ImportStatus
{
    Copied,

    /// <summary>
    /// A file with the same contents was already in the destination folder (in any subfolder, under any name), so
    /// nothing was copied; <see cref="ImportOutcome.DestinationPath"/> is that file.
    /// </summary>
    AlreadyThere,

    Failed,
}

public sealed record ImportOutcome(ImportItem Item, ImportStatus Status, string? DestinationPath, string? Reason)
{
    /// <summary>The destination drive ran out of space; the import cannot continue.</summary>
    public bool DiskFull { get; init; }

    /// <summary>The MD5 of the data read from the source, which the copy on disk matched; null when it failed.</summary>
    public string? Md5 { get; init; }

    /// <summary>Removed from the source right after its copy was verified (when the import removes files).</summary>
    public bool RemovedFromSource { get; init; }

    /// <summary>Copied, but could not be removed from the source: why (it is still there); null otherwise.</summary>
    public string? RemoveProblem { get; init; }
}

public sealed class ImportReport(IReadOnlyList<ImportOutcome> outcomes, bool wasCanceled, string? stopReason, int notStarted)
{
    public IReadOnlyList<ImportOutcome> Outcomes { get; } = outcomes;

    public bool WasCanceled { get; } = wasCanceled;

    /// <summary>Why the import stopped early without being canceled (e.g. the phone stopped responding), or null.</summary>
    public string? StopReason { get; } = stopReason;

    /// <summary>Files that were not attempted because the import stopped; they are copied next time.</summary>
    public int NotStarted { get; } = notStarted;

    /// <summary>Folders or files in the destination that could not be listed or read, so they were not compared.</summary>
    public IReadOnlyList<string> DestinationProblems { get; init; } = [];

    public int CopiedCount => Outcomes.Count(o => o.Status == ImportStatus.Copied);

    public int AlreadyThereCount => Outcomes.Count(o => o.Status == ImportStatus.AlreadyThere);

    public int FailedCount => Outcomes.Count(o => o.Status == ImportStatus.Failed);

    /// <summary>Files removed from the source right after their copies were verified.</summary>
    public int RemovedCount => Outcomes.Count(o => o.RemovedFromSource);
}
