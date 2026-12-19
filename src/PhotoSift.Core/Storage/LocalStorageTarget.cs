using PhotoSift.Core.Hashing;
using PhotoSift.Core.Sorting;

namespace PhotoSift.Core.Storage;

/// <summary>
/// A folder on this computer as an Organize target (docs/storage-adapters.md §4): photos are moved into its folders.
/// It works through <see cref="PhotoSorter"/>, so moving behaves as it always has: files are only renamed, never
/// copied and deleted (moves to another drive are refused); a taken name gets a numbered one ("IMG_1 (2).jpg");
/// a request to keep the original (<see cref="TransferRequest.KeepOriginal"/>, from a photo folder that keeps its
/// photos) is copied instead, checked against the original, also to another drive;
/// nothing is overwritten; and cached hashes follow the files. A NAS mounted as a drive or folder is simply a local root.
/// A photo whose folder has a file with its name and the same contents already is not moved (it would only become
/// "IMG_1 (2).jpg", a duplicate): it is planned as <see cref="TransferPlan.AlreadyThere"/>, and
/// <see cref="TrashAlreadyThereAsync"/> moves it to the trash after checking both files again.
/// </summary>
public sealed class LocalStorageTarget(PhotoSorter sorter, IFileHasher? hasher = null) : IStorageTarget
{
    private readonly IFileHasher _hasher = hasher ?? new Md5FileHasher();

    public const string TargetId = "local";

    public string Id => TargetId;

    public string DisplayName => "This computer";

    public StorageCapabilities Capabilities { get; } = new(
        HashKind.Md5,
        TransferMode.Move,
        ListingIncludesHashes: false,
        SkipsContentAlreadyThere: false,
        FoldersArePlanned: false,
        CanRenameOrMoveFolders: true,
        CanBrowseFiles: true,
        ProvidesThumbnails: false,
        CanResume: false);

    /// <summary>A root for a folder on this computer.</summary>
    public static StorageRoot RootFor(string folder) => new(TargetId, null, PathUtil.Normalize(folder), PathUtil.Normalize(folder));

    public string? UnavailableReason(StorageRoot root) =>
        Directory.Exists(root.RootId) ? null : "The folder no longer exists or is not accessible.";

    /// <summary>
    /// The root and its subfolders, as the folder tree shows them: hidden and system folders and files and symbolic
    /// links are skipped, and only photos and videos are listed (without hashes).
    /// </summary>
    public Task<StorageListing> ReadAsync(
        StorageRoot root, IProgress<int>? filesRead, IList<string> problems, CancellationToken cancellationToken) =>
        Task.Run(() => Read(root, filesRead, problems, cancellationToken), cancellationToken);

    private static StorageListing Read(StorageRoot root, IProgress<int>? filesRead, IList<string> problems, CancellationToken cancellationToken)
    {
        if (!Directory.Exists(root.RootId))
        {
            throw new StorageException(StorageErrorKind.NotFound, $"{root.DisplayPath} no longer exists or is not accessible.");
        }

        var readUtc = DateTime.UtcNow;
        var folders = new List<StorageFolder>();
        var pending = new Stack<(DirectoryInfo Folder, string Relative)>([(new DirectoryInfo(root.RootId), string.Empty)]);
        var count = 0;
        while (pending.TryPop(out var current))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var files = new List<StorageEntry>();
            try
            {
                foreach (var entry in current.Folder.EnumerateFileSystemInfos())
                {
                    if (entry.LinkTarget is not null || entry.Attributes.HasFlag(FileAttributes.Hidden) ||
                        entry.Attributes.HasFlag(FileAttributes.System))
                    {
                        continue;
                    }

                    if (entry is DirectoryInfo subfolder)
                    {
                        pending.Push((subfolder, current.Relative.Length == 0 ? subfolder.Name : $"{current.Relative}/{subfolder.Name}"));
                    }
                    else if (entry is FileInfo file && StorageMedia.IsMedia(file.Name))
                    {
                        files.Add(new StorageEntry(file.FullName, current.Relative, file.Name, file.Length, file.LastWriteTimeUtc, Hash: null));
                        filesRead?.Report(++count);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (current.Relative.Length == 0)
                {
                    throw Translate(ex, $"{root.DisplayPath} could not be read");
                }

                problems.Add($"{current.Folder.FullName}: could not be read: {ex.Message}");
            }

            folders.Add(new StorageFolder(current.Relative, current.Relative.Length == 0 ? string.Empty : current.Folder.Name, files));
        }

        return new StorageListing(root, readUtc, folders);
    }

    /// <summary>Creates the folder (and the folders above it that are missing) now.</summary>
    public Task CreateFolderAsync(StorageRoot root, string relativeFolder, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            var path = root.RootId;
            foreach (var name in Segments(relativeFolder))
            {
                var next = Path.Combine(path, name);
                if (!Directory.Exists(next))
                {
                    sorter.CreateFolder(path, name);
                }

                path = next;
            }
        }
        catch (ArgumentException ex)
        {
            throw new StorageException(StorageErrorKind.Other, ex.Message, ex);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw Translate(ex, $"The folder {relativeFolder} could not be created");
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// Checks each photo as a move would, without moving anything: the file must be there, its folder must exist, it
    /// must not be in that folder already, and the folder must be on the same drive. When the folder has a file with
    /// the photo's name, their contents are compared (size, then MD5): the same photo is planned as already there.
    /// </summary>
    public Task<TransferPlan> PlanAsync(
        StorageRoot root, IReadOnlyList<TransferRequest> requests, IProgress<string>? status, CancellationToken cancellationToken) =>
        Task.Run(async () =>
        {
            var toSend = new List<TransferItem>();
            var alreadyThere = new List<TransferItem>();
            var problems = new List<TransferProblem>();
            foreach (var request in requests)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (WhyNot(root, request) is { } reason)
                {
                    problems.Add(new TransferProblem(request, reason));
                    continue;
                }

                var size = new FileInfo(request.LocalPath).Length;
                try
                {
                    if (await SameAsInFolderAsync(root, request, cancellationToken).ConfigureAwait(false) is { } hash)
                    {
                        alreadyThere.Add(new TransferItem(request, size, hash, FoundIn: request.RelativeFolder));
                        continue;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Not compared: it is moved as usual and gets a numbered name ("IMG_1 (2).jpg"); nothing is lost.
                }

                toSend.Add(new TransferItem(request, size, Hash: null));
            }

            return new TransferPlan
            {
                Root = root,
                ToSend = toSend,
                AlreadyThere = alreadyThere,
                Identical = [],
                FoldersToCreate = [],
                Problems = problems,
            };
        }, cancellationToken);

    /// <summary>
    /// The MD5 of the photo when its folder has a file with its name and the same contents (another file); null when
    /// not (no such file, another size, or other contents). For an iPhone JPEG, the same contents except Apple's Live
    /// Photo ID count as the same (the iPhone writes that ID anew each time it sends the photo, so a photo imported
    /// twice differs only there; see <see cref="AppleContentId"/>).
    /// </summary>
    private async Task<ContentHash?> SameAsInFolderAsync(StorageRoot root, TransferRequest request, CancellationToken cancellationToken)
    {
        if (FolderPath(root, request.RelativeFolder) is not { } folder)
        {
            return null;
        }

        var existing = new FileInfo(Path.Combine(folder, Path.GetFileName(request.LocalPath)));
        var photo = new FileInfo(request.LocalPath);
        // Not the photo itself, also not through another path to it (a junction, symbolic link or subst drive).
        if (!existing.Exists || existing.Length != photo.Length || FileIdentity.Same(existing.FullName, photo.FullName))
        {
            return null;
        }

        var there = await _hasher.ComputeHashesAsync(existing.FullName, cancellationToken).ConfigureAwait(false);
        var hashes = await _hasher.ComputeHashesAsync(photo.FullName, cancellationToken).ConfigureAwait(false);
        return AppleContentId.SamePhoto(there, hashes) ? ContentHash.Md5(hashes.Md5) : null;
    }

    /// <summary>
    /// The photos of a plan whose folder has the same photo already (<see cref="TransferPlan.AlreadyThere"/>) go to the
    /// trash: each only when both files are read again right before and still have the same contents; others are kept
    /// and reported. Never deletes anything permanently, and never a photo whose original is kept.
    /// </summary>
    public async Task<TrashReport> TrashAlreadyThereAsync(TransferPlan plan, CancellationToken cancellationToken)
    {
        var trashed = new List<string>();
        var problems = new List<MoveProblem>();
        // A photo whose original is kept (its photo folder keeps its photos) is never moved to the trash: nothing is copied.
        foreach (var item in plan.AlreadyThere.Where(i => !i.Request.KeepOriginal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var path = item.Request.LocalPath;
            try
            {
                if (await SameAsInFolderAsync(plan.Root, item.Request, cancellationToken).ConfigureAwait(false) is null)
                {
                    problems.Add(new MoveProblem(path, "The file in the folder with its name is no longer the same photo, so it is kept. Run the queue again to move it."));
                    continue;
                }

                var info = new FileInfo(path);
                var report = await sorter.MoveFilesToTrashAsync([new ShownFile(path, info.Length, info.LastWriteTimeUtc)], cancellationToken).ConfigureAwait(false);
                trashed.AddRange(report.Trashed);
                problems.AddRange(report.Problems);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                problems.Add(new MoveProblem(path, $"It could not be checked or moved to the trash, so it is kept: {ex.Message}"));
            }
        }

        return new TrashReport(trashed, problems);
    }

    private static string? WhyNot(StorageRoot root, TransferRequest request)
    {
        if (FolderPath(root, request.RelativeFolder) is not { } folder)
        {
            return $"\"{request.RelativeFolder}\" is not a valid folder.";
        }

        if (!File.Exists(request.LocalPath))
        {
            return "The file is no longer there.";
        }

        return !Directory.Exists(folder) ? "The target folder no longer exists."
            : request.KeepOriginal ? PhotoSorter.WhyFileCannotCopy(request.LocalPath, folder)
            : PhotoSorter.WhyFileCannotMove(request.LocalPath, folder);
    }

    /// <summary>
    /// Moves the planned photos (or copies the ones whose original is kept), one at a time; each is checked again right
    /// before. A cancel stops between photos: the ones moved stay moved, and the report says so.
    /// </summary>
    public Task<TransferReport> RunAsync(TransferPlan plan, IProgress<TransferProgress>? progress, CancellationToken cancellationToken) =>
        Task.Run(() => Run(plan, progress, cancellationToken), CancellationToken.None);

    private TransferReport Run(TransferPlan plan, IProgress<TransferProgress>? progress, CancellationToken cancellationToken)
    {
        var outcomes = new List<TransferOutcome>();
        var total = plan.BytesToSend;
        long done = 0;
        int moved = 0, failed = 0;
        foreach (var item in plan.ToSend)
        {
            progress?.Report(new TransferProgress(plan.ToSend.Count, moved, failed, total, done, item.Request.LocalPath, 0));
            if (cancellationToken.IsCancellationRequested)
            {
                return new TransferReport(outcomes, wasCanceled: true, stopReason: null, notStarted: plan.ToSend.Count - outcomes.Count);
            }

            var folder = FolderPath(plan.Root, item.Request.RelativeFolder);
            var report = folder is null
                ? new MoveReport([], [new MoveProblem(item.Request.LocalPath, $"\"{item.Request.RelativeFolder}\" is not a valid folder.")])
                : item.Request.KeepOriginal ? Copy(item.Request.LocalPath, folder)
                : sorter.Move([item.Request.LocalPath], folder, CancellationToken.None);
            if (report.Moved is [var file])
            {
                outcomes.Add(new TransferOutcome(item, TransferStatus.Done, file.To, Hash: null, Reason: null));
                moved++;
            }
            else
            {
                outcomes.Add(new TransferOutcome(item, TransferStatus.Failed, null, null, report.Problems.FirstOrDefault()?.Reason ?? "It was not moved."));
                failed++;
            }

            done += item.Size;
        }

        progress?.Report(new TransferProgress(plan.ToSend.Count, moved, failed, total, done, null, 0));
        return new TransferReport(outcomes, wasCanceled: false, stopReason: null, notStarted: 0);
    }

    private static MoveReport Copy(string file, string folder) =>
        PhotoSorter.CopyOne(file, folder, out var copy) is { } why
            ? new MoveReport([], [new MoveProblem(file, why)])
            : new MoveReport([new MovedFile(file, copy!)], []);

    /// <summary>Not used: photos are moved, so the original is not kept to check against.</summary>
    public Task<string?> VerifyStillThereAsync(StorageRoot root, string relativeFolder, ContentHash hash, CancellationToken cancellationToken) =>
        Task.FromException<string?>(new NotSupportedException("Photos moved on this computer are not checked against a copy: there is no copy."));

    /// <summary>A run as a move: the photos moved (from, to) and the ones that could not be moved.</summary>
    public static MoveReport ToMoveReport(TransferReport report) =>
        new(report.Outcomes.Where(o => o is { Status: TransferStatus.Done, Destination: not null })
                .Select(o => new MovedFile(o.Item.Request.LocalPath, o.Destination!)).ToList(),
            report.Outcomes.Where(o => o.Status == TransferStatus.Failed)
                .Select(o => new MoveProblem(o.Item.Request.LocalPath, o.Reason ?? "It was not moved.")).ToList());

    /// <summary>The folder's path, or null when a name in it is not a valid folder name (e.g. ".."), so it never leaves the root.</summary>
    private static string? FolderPath(StorageRoot root, string relativeFolder)
    {
        var path = root.RootId;
        foreach (var name in Segments(relativeFolder))
        {
            if (PhotoSorter.ValidateFolderName(name) is not null)
            {
                return null;
            }

            path = Path.Combine(path, name);
        }

        return path;
    }

    private static string[] Segments(string relativeFolder) => relativeFolder.Split('/', StringSplitOptions.RemoveEmptyEntries);

    private static StorageException Translate(Exception ex, string what) => ex switch
    {
        UnauthorizedAccessException => new StorageException(StorageErrorKind.Forbidden, $"{what}: {ex.Message}", ex),
        DirectoryNotFoundException => new StorageException(StorageErrorKind.NotFound, $"{what}: {ex.Message}", ex),
        _ => new StorageException(StorageErrorKind.Other, $"{what}: {ex.Message}", ex),
    };
}
