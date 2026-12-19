namespace PhotoSift.Core.Storage;

/// <summary>How a target takes a photo: moved there (it leaves its folder), or copied there (it stays on this computer).</summary>
public enum TransferMode
{
    Move,

    Copy,
}

/// <summary>What a target can do. Organize branches on these, never on the target's id.</summary>
/// <param name="HashKind">The one kind of hash the target compares contents by.</param>
/// <param name="Mode">Local: Move. Drive: Copy (the photo stays on this computer, marked ✓ Uploaded).</param>
/// <param name="ListingIncludesHashes">Drive: true (md5Checksum). Local: false, read and hashed when needed.</param>
/// <param name="SkipsContentAlreadyThere">Drive: true (SPEC §10). Local: false (moves do not check contents).</param>
/// <param name="FoldersArePlanned">Drive: true (created when the queue runs). Local: false (created at once).</param>
/// <param name="CanRenameOrMoveFolders">Local: true. Drive: false (SPEC §12).</param>
/// <param name="CanBrowseFiles">Whether its photos can be selected in the grid (Local); Drive's grid is read-only.</param>
/// <param name="ProvidesThumbnails">Drive: true. Local: false (the file itself is decoded).</param>
/// <param name="CanResume">Drive: true (upload journal). Local: false.</param>
public sealed record StorageCapabilities(
    HashKind HashKind,
    TransferMode Mode,
    bool ListingIncludesHashes,
    bool SkipsContentAlreadyThere,
    bool FoldersArePlanned,
    bool CanRenameOrMoveFolders,
    bool CanBrowseFiles,
    bool ProvidesThumbnails,
    bool CanResume);

/// <summary>
/// A place Organize puts photos: a folder on this computer, Google Drive, later other services. The write side; the
/// read and delete side used by Find duplicates is <see cref="PhotoSift.Core.Sources.IFileSource"/>.
/// See docs/storage-adapters.md.
/// </summary>
public interface IStorageTarget
{
    /// <summary>"local", "gdrive". Stored in the Outbox; never changes.</summary>
    string Id { get; }

    /// <summary>"This computer", "Google Drive".</summary>
    string DisplayName { get; }

    StorageCapabilities Capabilities { get; }

    /// <summary>
    /// Null when the root can be used now; otherwise why not (not connected, read-only sign-in, platform not supported,
    /// folder gone), shown in the review.
    /// </summary>
    string? UnavailableReason(StorageRoot root);

    /// <summary>
    /// Reads the root and all its subfolders (metadata only for remote targets). Subfolders that cannot be read are
    /// added to <paramref name="problems"/> and reading goes on; a root that cannot be read throws <see cref="StorageException"/>.
    /// </summary>
    Task<StorageListing> ReadAsync(StorageRoot root, IProgress<int>? filesRead, IList<string> problems, CancellationToken cancellationToken);

    /// <summary>
    /// Reads the root's folder structure only (no files where the target can tell them apart cheaply, as Drive can):
    /// for showing the folders. A folder's files are read with <see cref="ReadFilesAsync"/> when it is opened.
    /// <paramref name="found"/> may get the folders found so far while it reads (a folder after its parent), to show them.
    /// </summary>
    Task<StorageListing> ReadFoldersAsync(
        StorageRoot root, IList<string> problems, CancellationToken cancellationToken, IProgress<IReadOnlyList<StorageFolder>>? found = null) =>
        ReadAsync(root, null, problems, cancellationToken);

    /// <summary>Reads one folder's photos and videos now (not its subfolders'), from a listing made by <see cref="ReadFoldersAsync"/>.</summary>
    Task<IReadOnlyList<StorageEntry>> ReadFilesAsync(StorageRoot root, StorageFolder folder, CancellationToken cancellationToken) =>
        Task.FromResult(folder.Files);

    /// <summary>Creates a folder now; only when folders are not planned (planned ones are created by <see cref="RunAsync"/>).</summary>
    Task CreateFolderAsync(StorageRoot root, string relativeFolder, CancellationToken cancellationToken);

    /// <summary>Works out what <see cref="RunAsync"/> would do. Changes nothing and sends nothing.</summary>
    Task<TransferPlan> PlanAsync(
        StorageRoot root, IReadOnlyList<TransferRequest> requests, IProgress<string>? status, CancellationToken cancellationToken);

    /// <summary>
    /// Carries out the plan. Never overwrites and never deletes the source: with <see cref="TransferMode.Move"/>, the
    /// source is gone only because the file was moved.
    /// </summary>
    Task<TransferReport> RunAsync(TransferPlan plan, IProgress<TransferProgress>? progress, CancellationToken cancellationToken);

    /// <summary>
    /// Right before a copied photo (✓ Uploaded) is moved to the trash on this computer: null when the target still has
    /// a file with these contents, otherwise why not.
    /// </summary>
    Task<string?> VerifyStillThereAsync(StorageRoot root, string relativeFolder, ContentHash hash, CancellationToken cancellationToken);
}
