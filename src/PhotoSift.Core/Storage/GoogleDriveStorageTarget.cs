using PhotoSift.Core.GoogleDrive;
using PhotoSift.Core.Import;
using PhotoSift.Core.Upload;

namespace PhotoSift.Core.Storage;

/// <summary>
/// A Google Drive folder as an Organize target (docs/storage-adapters.md §5): photos are uploaded (copied) into its
/// folders and stay on this computer. It reads Drive's folders itself and uploads with <see cref="DriveUploader"/>, so
/// reading and uploading behave as they always have (SPEC §10): contents anywhere in the root are not sent again,
/// identical photos are sent once, folders are created on upload, names never overwrite, uploads resume and are
/// checked against Drive's MD5.
/// </summary>
/// <param name="journalScope">
/// The folder the upload journal keys this target's uploads by, with the account and the root (the photo folder in
/// Organize), so a paused upload resumes. Null uses the root alone.
/// </param>
/// <param name="folderRetryWait">
/// While reading the folder structure: how long to wait before listing a folder again after it failed, times the
/// tries so far (2, 4, 6 seconds by default).
/// </param>
public sealed class GoogleDriveStorageTarget(
    IDriveSession session, DriveUploader uploader, Func<string?>? journalScope = null, TimeSpan? folderRetryWait = null)
    : IStorageTarget
{
    public const string TargetId = "gdrive";

    public string Id => TargetId;

    public string DisplayName => "Google Drive";

    public StorageCapabilities Capabilities { get; } = new(
        HashKind.Md5,
        TransferMode.Copy,
        ListingIncludesHashes: true,
        SkipsContentAlreadyThere: true,
        FoldersArePlanned: true,
        CanRenameOrMoveFolders: false,
        CanBrowseFiles: false,
        ProvidesThumbnails: true,
        CanResume: true);

    /// <summary>A root for a Drive folder chosen by the user.</summary>
    public static StorageRoot RootFor(string accountId, string folderId, string displayPath) => new(TargetId, accountId, folderId, displayPath);

    public string? UnavailableReason(StorageRoot root) => session switch
    {
        { Account: null } or { Api: null } => "Google Drive is not connected.",
        { Account: { } account } when account.PermissionId != root.AccountId => "This folder belongs to another Google account.",
        { CanUpload: false } => "Google Drive is connected read-only. Click \"Allow uploads…\" (top right) to upload.",
        _ => null,
    };

    private IDriveApi Api => session.Api ?? throw new StorageException(StorageErrorKind.SignInRequired, "Google Drive is not connected.");

    /// <summary>
    /// The root and all its subfolders, metadata only (names, sizes, Drive's MD5 and preview link). Folders are keyed
    /// by their path below the root, ignoring case; Drive folders whose names differ only by case are read as one.
    /// Shortcuts and files that are not photos or videos are left out.
    /// </summary>
    public async Task<StorageListing> ReadAsync(
        StorageRoot root, IProgress<int>? filesRead, IList<string> problems, CancellationToken cancellationToken)
    {
        var readUtc = DateTime.UtcNow;
        var folders = new Dictionary<string, (string Name, List<StorageEntry> Files, string Id)>(StringComparer.OrdinalIgnoreCase)
        {
            [string.Empty] = (string.Empty, [], root.RootId),
        };
        var pending = new Queue<(string Id, string Path)>([(root.RootId, string.Empty)]);
        var visited = new HashSet<string>(StringComparer.Ordinal) { root.RootId };
        int files = 0, withoutChecksum = 0;
        try
        {
            while (pending.TryDequeue(out var current))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var folder = folders[current.Path];
                foreach (var child in await Api.ListChildrenAsync(current.Id, foldersOnly: false, cancellationToken).ConfigureAwait(false))
                {
                    if (child.IsFolder)
                    {
                        if (!visited.Add(child.Id))
                        {
                            continue;
                        }

                        var path = current.Path.Length == 0 ? child.Name : $"{current.Path}/{child.Name}";
                        if (!folders.ContainsKey(path))
                        {
                            folders[path] = (child.Name, [], child.Id);
                        }
                        else
                        {
                            path = folders.Keys.First(k => string.Equals(k, path, StringComparison.OrdinalIgnoreCase)); // as first read
                        }

                        pending.Enqueue((child.Id, path));
                    }
                    else if (!child.IsShortcut && StorageMedia.IsMedia(child.Name, child.MimeType))
                    {
                        if (child.Md5Checksum is null)
                        {
                            withoutChecksum++;
                        }

                        folder.Files.Add(EntryOf(child, current.Path));
                        filesRead?.Report(++files);
                    }
                }
            }
        }
        catch (Exception ex) when (Translate(ex) is { } error)
        {
            throw error;
        }

        if (withoutChecksum > 0)
        {
            problems.Add($"{withoutChecksum:N0} file(s) in {root.DisplayPath} have no checksum in Google Drive, so they are never found by their contents.");
        }

        return new StorageListing(root, readUtc, folders.Select(f => new StorageFolder(f.Key, f.Value.Name, f.Value.Files, f.Value.Id)).ToList());
    }

    /// <summary>How many folders are listed at the same time while reading the folder structure.</summary>
    /// <remarks>
    /// Each request takes a few hundred milliseconds, so one at a time makes a Drive folder with thousands of folders
    /// take minutes. Six at a time is far below Drive's limit for one user (about 12,000 requests a minute), and
    /// fewer are used when Drive asks to slow down (see <see cref="ReadFoldersAsync"/>).
    /// </remarks>
    public const int ParallelFolderRequests = 6;

    /// <summary>How often one folder is listed again after Drive or the network failed for it (after the client's own retries).</summary>
    private const int FolderRetries = 3;

    /// <summary>How often the folders found so far are reported while reading.</summary>
    private static readonly TimeSpan FoundInterval = TimeSpan.FromMilliseconds(250);

    /// <summary>
    /// Reads the folder structure only: one request per folder, asking Drive for folders alone, so no file is listed;
    /// <see cref="ParallelFolderRequests"/> folders at a time. When Drive asks to slow down (or a request fails on the
    /// way), that folder is listed again later and fewer are listed at a time, down to one. Folders whose names differ
    /// only by case are one, as in <see cref="ReadAsync"/>. <paramref name="found"/> gets the folders found so far, a
    /// few times a second, in an order where a folder comes after its parent.
    /// </summary>
    public async Task<StorageListing> ReadFoldersAsync(
        StorageRoot root, IList<string> problems, CancellationToken cancellationToken, IProgress<IReadOnlyList<StorageFolder>>? found = null)
    {
        var readUtc = DateTime.UtcNow;
        var folders = new Dictionary<string, (string Name, string Id)>(StringComparer.OrdinalIgnoreCase)
        {
            [string.Empty] = (string.Empty, root.RootId),
        };
        var pending = new Queue<(string Id, string Path, int Tries)>([(root.RootId, string.Empty, 0)]);
        var visited = new HashSet<string>(StringComparer.Ordinal) { root.RootId };
        var parallel = ParallelFolderRequests;
        var unreported = new List<StorageFolder>();
        var lastReport = new System.Diagnostics.Stopwatch(); // the first ones at once
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var running = new List<Task<((string Id, string Path, int Tries) Folder, IReadOnlyList<DriveItem>? Children, Exception? Error)>>();
        try
        {
            while (pending.Count > 0 || running.Count > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                while (running.Count < parallel && pending.TryDequeue(out var next))
                {
                    running.Add(ListAsync(next, stop.Token));
                }

                var done = await Task.WhenAny(running).ConfigureAwait(false);
                running.Remove(done);
                var (current, children, error) = await done.ConfigureAwait(false);
                if (error is not null)
                {
                    // Drive asked to slow down, or the network failed: fewer at a time, and this folder again later.
                    if (current.Tries >= FolderRetries)
                    {
                        throw error;
                    }

                    parallel = Math.Max(1, parallel / 2);
                    running.Add(ListAsync(current with { Tries = current.Tries + 1 }, stop.Token));
                    continue;
                }

                foreach (var child in children!)
                {
                    if (!child.IsFolder || !visited.Add(child.Id))
                    {
                        continue;
                    }

                    var path = current.Path.Length == 0 ? child.Name : $"{current.Path}/{child.Name}";
                    if (folders.ContainsKey(path))
                    {
                        // Same name as one read before (also by case): its files are read with the first one's id only.
                        continue;
                    }

                    folders[path] = (child.Name, child.Id);
                    unreported.Add(new StorageFolder(path, child.Name, [], child.Id));
                    pending.Enqueue((child.Id, path, 0));
                }

                if (found is not null && unreported.Count > 0 && (!lastReport.IsRunning || lastReport.Elapsed >= FoundInterval))
                {
                    found.Report(unreported);
                    unreported = [];
                    lastReport.Restart();
                }
            }
        }
        catch (Exception ex) when (Translate(ex) is { } error)
        {
            throw error;
        }
        finally
        {
            await stop.CancelAsync().ConfigureAwait(false); // the requests still running when one failed
        }

        if (found is not null && unreported.Count > 0)
        {
            found.Report(unreported);
        }

        return new StorageListing(root, readUtc, folders.Select(f => new StorageFolder(f.Key, f.Value.Name, [], f.Value.Id)).ToList());

        async Task<((string Id, string Path, int Tries), IReadOnlyList<DriveItem>?, Exception?)> ListAsync(
            (string Id, string Path, int Tries) folder, CancellationToken token)
        {
            try
            {
                if (folder.Tries > 0)
                {
                    await Task.Delay((folderRetryWait ?? TimeSpan.FromSeconds(2)) * folder.Tries, token).ConfigureAwait(false);
                }

                return (folder, await Api.ListChildrenAsync(folder.Id, foldersOnly: true, token).ConfigureAwait(false), null);
            }
            catch (Exception ex) when (IsWorthRetrying(ex, token))
            {
                return (folder, null, ex);
            }
        }
    }

    /// <summary>Drive asked to slow down or failed for a moment, or the network did (also a request that timed out).</summary>
    private static bool IsWorthRetrying(Exception ex, CancellationToken token) => ex switch
    {
        DriveApiException api => api.IsTransient,
        HttpRequestException => true,
        OperationCanceledException => !token.IsCancellationRequested, // HttpClient's timeout
        _ => false,
    };

    /// <summary>Reads one Drive folder's photos and videos now (metadata only), with Google's checksums.</summary>
    public async Task<IReadOnlyList<StorageEntry>> ReadFilesAsync(StorageRoot root, StorageFolder folder, CancellationToken cancellationToken)
    {
        if (folder.Id is not { } id)
        {
            return folder.Files;
        }

        try
        {
            return (await Api.ListChildrenAsync(id, foldersOnly: false, cancellationToken).ConfigureAwait(false))
                .Where(child => !child.IsFolder && !child.IsShortcut && StorageMedia.IsMedia(child.Name, child.MimeType))
                .Select(child => EntryOf(child, folder.RelativePath))
                .ToList();
        }
        catch (Exception ex) when (Translate(ex) is { } error)
        {
            throw error;
        }
    }

    private static StorageEntry EntryOf(DriveItem child, string relativeFolder) =>
        new(child.Id, relativeFolder, child.Name, child.Size ?? 0, child.ModifiedUtc,
            child.Md5Checksum is { } md5 ? ContentHash.Md5(md5) : null, child.ThumbnailLink);

    /// <summary>Not used: Drive folders are planned and created when photos are uploaded into them.</summary>
    public Task CreateFolderAsync(StorageRoot root, string relativeFolder, CancellationToken cancellationToken) =>
        Task.FromException(new NotSupportedException("Google Drive folders are created when photos are uploaded into them."));

    /// <summary>
    /// Reads the Drive folder and reads and hashes the photos (every time) to see what would be sent: contents
    /// anywhere in the root are not sent again, identical photos are sent once, and folders Drive lacks are created.
    /// </summary>
    public async Task<TransferPlan> PlanAsync(
        StorageRoot root, IReadOnlyList<TransferRequest> requests, IProgress<string>? status, CancellationToken cancellationToken)
    {
        var problems = new List<TransferProblem>();
        var files = new List<ImportItem>();
        var byKey = new Dictionary<string, TransferRequest>(PathUtil.Comparer);
        foreach (var request in requests)
        {
            var file = new FileInfo(request.LocalPath);
            if (!file.Exists)
            {
                problems.Add(new TransferProblem(request, "The file is no longer there."));
                continue;
            }

            var relative = request.RelativeFolder.Length == 0 ? file.Name : $"{request.RelativeFolder}/{file.Name}";
            files.Add(new ImportItem(file.FullName, relative, file.Length, file.LastWriteTimeUtc));
            byKey[file.FullName] = request;
        }

        UploadPlan plan;
        try
        {
            plan = await uploader.PlanFilesAsync(Api, journalScope?.Invoke() ?? Path.GetTempPath(),
                new DriveFolderTarget(root.AccountId ?? string.Empty, root.RootId, root.DisplayPath), files, status, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (Translate(ex) is { } error)
        {
            throw error;
        }

        var items = new Dictionary<UploadItem, TransferItem>();
        TransferItem ItemOf(UploadItem upload)
        {
            var item = new TransferItem(byKey[upload.File.Key], upload.File.Size, ContentHash.Md5(upload.Md5), upload.Resume, upload.FoundIn);
            items[upload] = item;
            return item;
        }

        problems.AddRange(plan.ProblemFiles.Select(p => new TransferProblem(byKey[p.File.Key], p.Reason)));
        return new TransferPlan
        {
            Root = root,
            ToSend = plan.ToUpload.Select(ItemOf).ToList(),
            AlreadyThere = plan.AlreadyOnDriveItems.Select(ItemOf).ToList(),
            Identical = plan.Identical.Select(ItemOf).ToList(),
            FoldersToCreate = plan.FoldersToCreate(),
            Problems = problems,
            State = new PlanState(plan, items),
        };
    }

    /// <summary>
    /// Uploads the planned photos with the upload engine: three at a time, resumable, each checked against Drive's MD5;
    /// a cancel keeps the sessions of photos being sent, so they continue next time.
    /// </summary>
    public async Task<TransferReport> RunAsync(TransferPlan plan, IProgress<TransferProgress>? progress, CancellationToken cancellationToken)
    {
        if (plan.State is not PlanState state)
        {
            throw new ArgumentException("The plan was not made by this target.", nameof(plan));
        }

        var uploadProgress = progress is null
            ? null
            : new ProgressAdapter(p => progress.Report(new TransferProgress(
                p.TotalFiles, p.UploadedFiles, p.FailedFiles, p.TotalBytes, p.UploadedBytes, p.CurrentFile, p.BytesPerSecond)));
        UploadReport report;
        try
        {
            report = await uploader.RunAsync(state.Plan, uploadProgress, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (Translate(ex) is { } error)
        {
            throw error;
        }

        var outcomes = report.Outcomes.Select(o => new TransferOutcome(
            state.Items[o.Item],
            o.Status == UploadOutcomeStatus.Uploaded ? TransferStatus.Done : TransferStatus.Failed,
            o.DrivePath,
            o.Status == UploadOutcomeStatus.Uploaded ? ContentHash.Md5(o.Item.Md5) : null, // Drive confirmed this MD5
            o.Reason)).ToList();
        return new TransferReport(outcomes, report.WasCanceled, report.StopReason, report.NotStarted);
    }

    /// <summary>
    /// Null when Drive has a file with these contents now, otherwise why not. Used before a copied photo is moved to
    /// the trash on this computer, so Drive is always asked again (nothing read earlier is used): first the folder the
    /// photo was placed in, then, when it is not there (moved in Drive), the whole root.
    /// </summary>
    public async Task<string?> VerifyStillThereAsync(
        StorageRoot root, string relativeFolder, ContentHash hash, CancellationToken cancellationToken)
    {
        try
        {
            string? folderId = root.RootId;
            foreach (var name in relativeFolder.Split('/', StringSplitOptions.RemoveEmptyEntries))
            {
                var next = (await Api.ListChildrenAsync(folderId, foldersOnly: true, cancellationToken).ConfigureAwait(false))
                    .FirstOrDefault(c => c.IsFolder && string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase));
                if (next is null)
                {
                    folderId = null;
                    break;
                }

                folderId = next.Id;
            }

            if (folderId is not null &&
                (await Api.ListChildrenAsync(folderId, foldersOnly: false, cancellationToken).ConfigureAwait(false))
                .Any(c => !c.IsFolder && c.Md5Checksum is { } md5 && ContentHash.Md5(md5).Equals(hash)))
            {
                return null;
            }
        }
        catch (Exception ex) when (Translate(ex) is { } error)
        {
            throw error;
        }

        var listing = await ReadAsync(root, null, new List<string>(), cancellationToken).ConfigureAwait(false);
        return listing.FolderOf(hash) is not null ? null : $"Google Drive no longer has this photo in {root.DisplayPath}.";
    }

    /// <summary>Drive's and the network's errors as storage errors; null for errors to pass on as they are (cancels, bugs).</summary>
    private static StorageException? Translate(Exception ex) => ex switch
    {
        DriveSignInRequiredException => new StorageException(StorageErrorKind.SignInRequired, ex.Message, ex),
        DriveApiException { IsStorageFull: true } => new StorageException(StorageErrorKind.QuotaExceeded, ex.Message, ex),
        DriveApiException { IsTransient: true } => new StorageException(StorageErrorKind.Transient, ex.Message, ex),
        DriveApiException { StatusCode: 401 } => new StorageException(StorageErrorKind.SignInRequired, ex.Message, ex),
        DriveApiException { StatusCode: 403 } => new StorageException(StorageErrorKind.Forbidden, ex.Message, ex),
        DriveApiException { IsNotFound: true } => new StorageException(StorageErrorKind.NotFound, ex.Message, ex),
        DriveApiException => new StorageException(StorageErrorKind.Other, ex.Message, ex),
        HttpRequestException => new StorageException(StorageErrorKind.Transient, ex.Message, ex),
        _ => null,
    };

    /// <summary>The upload plan behind a transfer plan, and which transfer item each upload item is.</summary>
    private sealed record PlanState(UploadPlan Plan, Dictionary<UploadItem, TransferItem> Items);

    /// <summary>Passes progress on as it comes (on the uploader's thread), as the uploader reports it.</summary>
    private sealed class ProgressAdapter(Action<UploadProgress> report) : IProgress<UploadProgress>
    {
        public void Report(UploadProgress value) => report(value);
    }
}
