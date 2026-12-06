using System.Diagnostics;
using PhotoSift.Core.Caching;
using PhotoSift.Core.GoogleDrive;
using PhotoSift.Core.Hashing;
using PhotoSift.Core.Import;

namespace PhotoSift.Core.Upload;

/// <summary>
/// Uploads photos and videos from a local folder to a Google Drive folder, safely and resumably.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>Add only: existing Drive files are never changed or deleted, and local files are only read.</item>
/// <item>Files whose contents (MD5) are already anywhere in the Drive folder are skipped, as are
/// files uploaded before. Identical local files are uploaded once.</item>
/// <item>The files keep the local folder structure, in a folder named after the local folder.
/// A different file with the same name gets a new name ("IMG_1 (2).jpg").</item>
/// <item>Uploads use Google's resumable sessions: a file appears in Drive only after all its bytes
/// arrived. The journal records each session, so an interrupted upload continues where it stopped.</item>
/// <item>Each uploaded file is checked: Drive's MD5 must match the local file's. If not, the upload is
/// moved to the Drive trash (it can be restored there) and reported.</item>
/// <item>Several files are sent at the same time (<see cref="DefaultParallelUploads"/>), which hides the
/// round trips each file needs. Creating folders and choosing names happen one at a time, so two files
/// never create the same folder twice or take the same name.</item>
/// </list>
/// </remarks>
public sealed class DriveUploader(
    UploadJournal journal,
    IFileHasher? hasher = null,
    IHashCache? hashCache = null,
    Func<TimeSpan, CancellationToken, Task>? delay = null,
    int chunkSize = DriveUploader.DefaultChunkSize,
    int parallelUploads = DriveUploader.DefaultParallelUploads)
{
    /// <summary>
    /// 16 MiB per request: most photos go in one request. Google requires chunks in multiples of 256 KiB.
    /// </summary>
    public const int DefaultChunkSize = 64 * 256 * 1024;

    /// <summary>Files sent at the same time. More mostly meets Google's limits on how fast files may be created.</summary>
    public const int DefaultParallelUploads = 3;

    /// <summary>After this many failed files in a row, the upload stops: the connection is probably down.</summary>
    public const int MaxFailuresInARow = 3;

    /// <summary>Times a chunk is retried after a network or server error before the file fails.</summary>
    public const int MaxRetriesPerFile = 5;

    internal const char PathSeparator = '\u001f';
    private static readonly TimeSpan ProgressInterval = TimeSpan.FromMilliseconds(250);

    private static readonly Dictionary<string, string> MimeTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        [".jpg"] = "image/jpeg", [".jpeg"] = "image/jpeg", [".png"] = "image/png", [".gif"] = "image/gif",
        [".bmp"] = "image/bmp", [".webp"] = "image/webp", [".heic"] = "image/heic", [".heif"] = "image/heif",
        [".tif"] = "image/tiff", [".tiff"] = "image/tiff", [".mp4"] = "video/mp4", [".m4v"] = "video/x-m4v",
        [".mov"] = "video/quicktime", [".3gp"] = "video/3gpp", [".avi"] = "video/x-msvideo", [".mkv"] = "video/x-matroska",
        [".webm"] = "video/webm", [".wmv"] = "video/x-ms-wmv",
    };

    private readonly IFileHasher _hasher = hasher ?? new Md5FileHasher();
    private readonly Func<TimeSpan, CancellationToken, Task> _delay = delay ?? Task.Delay;
    private readonly int _chunkSize = chunkSize > 0 && chunkSize % (256 * 1024) == 0
        ? chunkSize
        : throw new ArgumentException("The chunk size must be a multiple of 256 KiB.", nameof(chunkSize));

    private readonly int _parallelUploads = parallelUploads is >= 1 and <= 8
        ? parallelUploads
        : throw new ArgumentException("Between 1 and 8 files can be sent at the same time.", nameof(parallelUploads));

    // Guards the plan's picture of the Drive folder (folders, names taken, contents) while files are sent in parallel.
    private readonly SemaphoreSlim _treeLock = new(1, 1);

    /// <summary>
    /// Reads the Drive folder and the local folder, and works out what to upload. Sends nothing.
    /// </summary>
    /// <param name="status">Receives short texts about the current step.</param>
    /// <param name="intoFolder">
    /// True: the local folder's photos and subfolders go straight into the Drive folder (merged with what is
    /// there). False: they go into a folder named after the local folder, inside the Drive folder.
    /// </param>
    public async Task<UploadPlan> PlanAsync(
        IDriveApi api,
        string localFolder,
        DriveFolderTarget target,
        IProgress<string>? status = null,
        CancellationToken cancellationToken = default,
        bool intoFolder = false)
    {
        var source = new FolderImportSource(localFolder);
        var journalKey = string.Join("|", target.AccountId, target.FolderId, source.Folder);
        var entries = journal.GetEntries(journalKey);

        status?.Report("Reading the Google Drive folder…");
        var tree = await ReadTreeAsync(api, target.FolderId, ignoreCase: false, status, cancellationToken).ConfigureAwait(false);

        status?.Report("Reading the local folder…");
        var files = new List<ImportItem>();
        await foreach (var item in source.EnumerateAsync(null, cancellationToken).ConfigureAwait(false))
        {
            files.Add(item);
        }

        return await BuildPlanAsync(api, source.Folder, target, intoFolder ? string.Empty : source.DisplayName, journalKey, entries,
            tree, files, trustJournal: true, status, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Organize: works out uploading the given files of a library into the paired Drive folder, each at its path
    /// below the library (<see cref="ImportItem.RelativePath"/>). Folder names match Drive's ignoring case, as the
    /// library was compared. Files are planned by contents only: one whose contents are anywhere in the Drive folder
    /// is skipped, whatever the journal says (the comparison decides what is missing). Sends nothing.
    /// </summary>
    public async Task<UploadPlan> PlanFilesAsync(
        IDriveApi api,
        string library,
        DriveFolderTarget target,
        IReadOnlyList<ImportItem> files,
        IProgress<string>? status = null,
        CancellationToken cancellationToken = default)
    {
        var folder = PathUtil.Normalize(library);
        var journalKey = string.Join("|", target.AccountId, target.FolderId, folder);
        var entries = journal.GetEntries(journalKey);
        status?.Report("Reading the Google Drive folder…");
        var tree = await ReadTreeAsync(api, target.FolderId, ignoreCase: true, status, cancellationToken).ConfigureAwait(false);
        return await BuildPlanAsync(api, folder, target, string.Empty, journalKey, entries, tree, files, trustJournal: false,
            status, cancellationToken).ConfigureAwait(false);
    }

    /// <param name="trustJournal">Files the journal has as uploaded (and unchanged since) are skipped without reading them.</param>
    private async Task<UploadPlan> BuildPlanAsync(
        IDriveApi api,
        string localFolder,
        DriveFolderTarget target,
        string topFolderName,
        string journalKey,
        IReadOnlyDictionary<string, UploadJournalEntry> entries,
        DriveFolderTree tree,
        IReadOnlyList<ImportItem> files,
        bool trustJournal,
        IProgress<string>? status,
        CancellationToken cancellationToken)
    {
        var toUpload = new List<UploadItem>();
        var identical = new List<UploadItem>();
        var alreadyOnDriveItems = new List<UploadItem>();
        var problemFiles = new List<(ImportItem, string)>();
        var problems = new List<string>();
        var planned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int alreadyOnDrive = 0, uploadedBefore = 0, duplicates = 0, checkedFiles = 0;
        foreach (var file in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            status?.Report($"Checking the local files… {++checkedFiles:N0} of {files.Count:N0}");
            entries.TryGetValue(file.RelativePath, out var entry);
            if (trustJournal && entry is { Status: UploadStatus.Done } && Unchanged(entry, file))
            {
                uploadedBefore++;
                continue;
            }

            if (file.Size == 0)
            {
                problems.Add($"{file.RelativePath}: the file is empty, so it is not uploaded.");
                problemFiles.Add((file, "The file is empty, so it is not uploaded."));
                continue;
            }

            string md5;
            try
            {
                md5 = await HashAsync(file, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                problems.Add($"{file.RelativePath}: could not be read: {ex.Message}");
                problemFiles.Add((file, $"It could not be read: {ex.Message}"));
                continue;
            }

            if (tree.Md5s.Contains(md5))
            {
                alreadyOnDrive++;
                alreadyOnDriveItems.Add(new UploadItem(file, md5));
                continue;
            }

            if (!planned.Add(md5))
            {
                duplicates++;
                identical.Add(new UploadItem(file, md5));
                continue;
            }

            var resume = entry is { Status: UploadStatus.Uploading, Session: { } session, DriveName: { } name, ParentId: { } parent }
                         && Unchanged(entry, file) && string.Equals(entry.Md5, md5, StringComparison.OrdinalIgnoreCase)
                ? new UploadResume(session, name, parent)
                : null;
            toUpload.Add(new UploadItem(file, md5, resume));
        }

        return new UploadPlan
        {
            Api = api,
            LocalFolder = localFolder,
            Target = target,
            TopFolderName = topFolderName,
            JournalKey = journalKey,
            ToUpload = toUpload,
            AlreadyOnDrive = alreadyOnDrive,
            UploadedBefore = uploadedBefore,
            DuplicatesInFolder = duplicates,
            Identical = identical,
            AlreadyOnDriveItems = alreadyOnDriveItems,
            ProblemFiles = problemFiles,
            Problems = problems,
            Tree = tree,
        };
    }

    /// <summary>
    /// Sends the plan's files, <see cref="DefaultParallelUploads"/> at a time. A cancel, a sign-in or storage
    /// problem, or <see cref="MaxFailuresInARow"/> failed files in a row stop the whole run; files being sent
    /// then keep their started session in the journal, so the next run continues them.
    /// </summary>
    public async Task<UploadReport> RunAsync(
        UploadPlan plan, IProgress<UploadProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        var gate = new Lock();
        var outcomes = new List<UploadOutcome>();
        var stopwatch = Stopwatch.StartNew();
        var lastReport = TimeSpan.Zero;
        long finishedBytes = 0;
        var failuresInARow = 0;
        var canceled = false;
        string? stopReason = null;
        var next = -1;
        var workers = Math.Min(_parallelUploads, Math.Max(1, plan.ToUpload.Count));
        var current = new (string? Name, long Bytes)[workers];
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        void Report(bool force)
        {
            UploadProgress snapshot;
            lock (gate)
            {
                if (progress is null || (!force && stopwatch.Elapsed - lastReport < ProgressInterval))
                {
                    return;
                }

                lastReport = stopwatch.Elapsed;
                var sent = finishedBytes + current.Sum(c => c.Bytes);
                var seconds = stopwatch.Elapsed.TotalSeconds;
                var names = current.Where(c => c.Name is not null).Select(c => c.Name!).ToList();
                snapshot = new UploadProgress(
                    plan.ToUpload.Count,
                    outcomes.Count(o => o.Status == UploadOutcomeStatus.Uploaded),
                    outcomes.Count(o => o.Status == UploadOutcomeStatus.Failed),
                    plan.BytesToUpload,
                    sent,
                    names.Count > 0 ? string.Join(" · ", names) : null,
                    seconds > 0.5 ? sent / seconds : 0);
            }

            progress.Report(snapshot);
        }

        void Stop(string reason)
        {
            lock (gate)
            {
                stopReason ??= reason;
            }

            stop.Cancel();
        }

        async Task WorkAsync(int worker)
        {
            while (!stop.IsCancellationRequested)
            {
                var index = Interlocked.Increment(ref next);
                if (index >= plan.ToUpload.Count)
                {
                    return;
                }

                var item = plan.ToUpload[index];
                lock (gate)
                {
                    current[worker] = (item.File.RelativePath, 0);
                }

                Report(force: true);
                UploadOutcome outcome;
                try
                {
                    outcome = await UploadOneAsync(plan, item, bytes =>
                    {
                        lock (gate)
                        {
                            current[worker].Bytes = bytes;
                        }

                        Report(force: false);
                    }, stop.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested)
                {
                    // Canceled by the user, or stopped because of another file: its session stays in the journal.
                    return;
                }
                catch (DriveSignInRequiredException ex)
                {
                    Stop(ex.Message);
                    return;
                }
                catch (DriveApiException ex) when (ex.IsStorageFull)
                {
                    lock (gate)
                    {
                        outcomes.Add(new UploadOutcome(item, UploadOutcomeStatus.Failed, null, "Your Google storage is full."));
                    }

                    Stop("Your Google storage is full. Free up space in Google Drive and continue the upload.");
                    return;
                }
                finally
                {
                    lock (gate)
                    {
                        current[worker] = (null, 0);
                    }
                }

                var tooManyFailures = false;
                lock (gate)
                {
                    outcomes.Add(outcome);
                    finishedBytes += item.File.Size;
                    failuresInARow = outcome.Status == UploadOutcomeStatus.Uploaded ? 0 : failuresInARow + 1;
                    tooManyFailures = failuresInARow >= MaxFailuresInARow;
                }

                if (tooManyFailures)
                {
                    Stop($"{MaxFailuresInARow} files in a row could not be uploaded, so the upload stopped. " +
                         "Check your internet connection, then continue the upload.");
                    return;
                }
            }
        }

        await Task.WhenAll(Enumerable.Range(0, workers).Select(WorkAsync)).ConfigureAwait(false);
        lock (gate)
        {
            canceled = cancellationToken.IsCancellationRequested && stopReason is null;
        }

        Report(force: true);
        return new UploadReport(outcomes, canceled, stopReason, plan.ToUpload.Count - outcomes.Count);
    }

    /// <summary>A name not yet used in the folder: "IMG_1.jpg", else "IMG_1 (2).jpg", and so on.</summary>
    public static string UniqueName(string name, IReadOnlySet<string> taken)
    {
        if (!taken.Contains(name))
        {
            return name;
        }

        var stem = Path.GetFileNameWithoutExtension(name);
        var extension = Path.GetExtension(name);
        for (var n = 2; ; n++)
        {
            var candidate = $"{stem} ({n}){extension}";
            if (!taken.Contains(candidate))
            {
                return candidate;
            }
        }
    }

    private async Task<UploadOutcome> UploadOneAsync(
        UploadPlan plan, UploadItem item, Action<long> onBytes, CancellationToken cancellationToken)
    {
        var api = plan.Api;
        var file = item.File;
        var segments = file.RelativePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var folderSegments = new[] { plan.TopFolderName }.Where(s => s.Length > 0).Concat(segments[..^1]).ToArray();
        var drivePath = string.Join("/", [plan.Target.DisplayPath, .. folderSegments, segments[^1]]);

        try
        {
            var local = new FileInfo(file.Key);
            if (!local.Exists || local.Length != file.Size || local.LastWriteTimeUtc != file.ModifiedUtc)
            {
                return Failed("The file changed or was removed after it was checked. Run the upload again.");
            }

            // One file at a time finds or creates its folder and takes its name (reserved now, before sending,
            // so a file sent at the same time with the same name gets another one).
            DriveFolderNodeInfo folder;
            UploadResume? resume;
            string name;
            await _treeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                folder = await EnsureFolderAsync(api, plan.Tree, folderSegments, cancellationToken).ConfigureAwait(false);
                resume = item.Resume is { } r && r.ParentId == folder.Id ? r : null;
                name = resume?.DriveName ?? UniqueName(segments[^1], folder.FileNames);
                folder.FileNames.Add(name);
            }
            finally
            {
                _treeLock.Release();
            }

            drivePath = string.Join("/", [plan.Target.DisplayPath, .. folderSegments, name]);

            var uploaded = await SendAsync(plan, item, resume, name, folder.Id, onBytes, cancellationToken).ConfigureAwait(false);
            if (uploaded.Md5Checksum is { } driveMd5
                    ? !string.Equals(driveMd5, item.Md5, StringComparison.OrdinalIgnoreCase)
                    : uploaded.Size != file.Size)
            {
                journal.Remove(plan.JournalKey, file.RelativePath);
                return Failed(await TrashMismatchAsync(api, uploaded, cancellationToken).ConfigureAwait(false));
            }

            journal.MarkDone(plan.JournalKey, item, uploaded.Id);
            await _treeLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                folder.FileNames.Add(uploaded.Name);
                if (uploaded.Md5Checksum is not null)
                {
                    // Only contents Drive confirmed by MD5 count as in Drive (e.g. for removing local files).
                    plan.Tree.Md5s.Add(item.Md5);
                }
            }
            finally
            {
                _treeLock.Release();
            }
            return new UploadOutcome(item, UploadOutcomeStatus.Uploaded, drivePath, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or HttpRequestException
                                       or DriveApiException { IsStorageFull: false }
                                   || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            // The journal keeps a started session, so the next upload continues it.
            return Failed(ex is OperationCanceledException ? "The connection to Google Drive timed out." : ex.Message);
        }

        UploadOutcome Failed(string reason) => new(item, UploadOutcomeStatus.Failed, drivePath, reason);
    }

    /// <summary>Sends the file in chunks, continuing a started session when possible. Returns the new Drive file.</summary>
    private async Task<DriveItem> SendAsync(
        UploadPlan plan,
        UploadItem item,
        UploadResume? resume,
        string name,
        string parentId,
        Action<long> onBytes,
        CancellationToken cancellationToken)
    {
        var api = plan.Api;
        var file = item.File;
        var session = resume?.Session;
        var askStatus = session is not null;
        var restarted = false;
        var retries = 0;
        long offset = 0;
        var buffer = new byte[(int)Math.Min(_chunkSize, file.Size)];

        await using var stream = new FileStream(
            file.Key, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.Asynchronous);
        while (true)
        {
            try
            {
                if (session is null)
                {
                    session = await api.StartUploadAsync(
                        new DriveNewFile(name, parentId, file.Size, MimeTypes.GetValueOrDefault(Path.GetExtension(name)), file.ModifiedUtc),
                        cancellationToken).ConfigureAwait(false);
                    journal.MarkUploading(plan.JournalKey, item, session, name, parentId);
                    offset = 0;
                    askStatus = false;
                }

                DriveUploadStatus result;
                if (askStatus)
                {
                    result = await api.GetUploadStatusAsync(session, file.Size, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    stream.Position = offset;
                    var read = await stream.ReadAtLeastAsync(
                        buffer.AsMemory(0, (int)Math.Min(buffer.Length, file.Size - offset)), 1, throwOnEndOfStream: false,
                        cancellationToken).ConfigureAwait(false);
                    if (read == 0)
                    {
                        throw new IOException("The file became shorter during the upload.");
                    }

                    result = await api.UploadChunkAsync(session, buffer.AsMemory(0, read), offset, file.Size, cancellationToken)
                        .ConfigureAwait(false);
                }

                askStatus = false;
                retries = 0;
                if (result.File is { } done)
                {
                    onBytes(file.Size);
                    return done;
                }

                offset = result.ReceivedBytes;
                onBytes(offset);
            }
            catch (DriveApiException ex) when (ex.IsUploadSessionGone && session is not null && !restarted)
            {
                // The session expired (they last about a week); start over with a new one.
                restarted = true;
                session = null;
            }
            catch (Exception ex) when (IsTransient(ex, cancellationToken) && retries < MaxRetriesPerFile)
            {
                retries++;
                await _delay(TimeSpan.FromSeconds(Math.Pow(2, retries - 1)), cancellationToken).ConfigureAwait(false);

                // Some bytes may have arrived before the error; ask Google where to continue.
                askStatus = session is not null;
            }
        }
    }

    private static bool IsTransient(Exception ex, CancellationToken cancellationToken) => ex switch
    {
        HttpRequestException => true,
        DriveApiException api => api.IsTransient,
        OperationCanceledException => !cancellationToken.IsCancellationRequested, // HTTP timeout
        _ => false,
    };

    private static async Task<string> TrashMismatchAsync(IDriveApi api, DriveItem uploaded, CancellationToken cancellationToken)
    {
        const string mismatch = "The file in Google Drive does not match the file on this computer (it may have changed during the upload).";
        try
        {
            await api.TrashAsync(uploaded.Id, cancellationToken).ConfigureAwait(false);
            return $"{mismatch} The uploaded copy was moved to the Google Drive trash. Run the upload again.";
        }
        catch (Exception ex) when (ex is DriveApiException or HttpRequestException)
        {
            return $"{mismatch} The uploaded copy \"{uploaded.Name}\" could not be moved to the Google Drive trash ({ex.Message}); remove it there.";
        }
    }

    /// <summary>Finds or creates the folders for a file, below the Drive folder.</summary>
    private static async Task<DriveFolderNodeInfo> EnsureFolderAsync(
        IDriveApi api, DriveFolderTree tree, IReadOnlyList<string> segments, CancellationToken cancellationToken)
    {
        var node = tree.Folders[string.Empty];
        var path = string.Empty;
        foreach (var segment in segments)
        {
            path = path.Length == 0 ? segment : path + PathSeparator + segment;
            if (!tree.Folders.TryGetValue(path, out var child))
            {
                var created = await api.CreateFolderAsync(segment, node.Id, cancellationToken).ConfigureAwait(false);
                child = new DriveFolderNodeInfo(created.Id);
                tree.Folders[path] = child;
            }

            node = child;
        }

        return node;
    }

    /// <param name="ignoreCase">Folder names match ignoring case (Organize, which compared the library that way).</param>
    private static async Task<DriveFolderTree> ReadTreeAsync(
        IDriveApi api, string folderId, bool ignoreCase, IProgress<string>? status, CancellationToken cancellationToken)
    {
        var tree = new DriveFolderTree(ignoreCase ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var root = new DriveFolderNodeInfo(folderId);
        tree.Folders[string.Empty] = root;
        var pending = new Queue<(string Path, DriveFolderNodeInfo Node)>([(string.Empty, root)]);
        var visited = new HashSet<string>(StringComparer.Ordinal) { folderId };
        var files = 0;
        while (pending.TryDequeue(out var current))
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var child in await api.ListChildrenAsync(current.Node.Id, foldersOnly: false, cancellationToken).ConfigureAwait(false))
            {
                if (child.IsFolder)
                {
                    if (!visited.Add(child.Id))
                    {
                        continue;
                    }

                    // Drive allows two folders with the same name; uploads go into the first one, but
                    // the others are still searched for identical files.
                    var path = current.Path.Length == 0 ? child.Name : current.Path + PathSeparator + child.Name;
                    var node = new DriveFolderNodeInfo(child.Id);
                    if (!tree.Folders.TryAdd(path, node))
                    {
                        path += PathSeparator + child.Id;
                        tree.Folders[path] = node;
                    }

                    pending.Enqueue((path, node));
                }
                else if (!child.IsShortcut)
                {
                    current.Node.FileNames.Add(child.Name);
                    if (child.Md5Checksum is { } md5)
                    {
                        tree.Md5s.Add(md5);
                    }

                    status?.Report($"Reading the Google Drive folder… {++files:N0} files");
                }
            }
        }

        return tree;
    }

    private async Task<string> HashAsync(ImportItem file, CancellationToken cancellationToken)
    {
        var modified = file.ModifiedUtc ?? DateTime.UnixEpoch;
        if (hashCache?.TryGet(file.Key, file.Size, modified) is { } cached)
        {
            return cached;
        }

        var md5 = await _hasher.ComputeHashAsync(file.Key, cancellationToken).ConfigureAwait(false);
        try
        {
            hashCache?.Set(file.Key, file.Size, modified, md5);
        }
        catch (Exception)
        {
            // The cache is only an optimization.
        }

        return md5;
    }

    private static bool Unchanged(UploadJournalEntry entry, ImportItem file) =>
        entry.Size == file.Size && entry.ModifiedUtc == (file.ModifiedUtc ?? DateTime.UnixEpoch);
}
