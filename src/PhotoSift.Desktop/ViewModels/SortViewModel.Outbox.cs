using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PhotoSift.Core;
using PhotoSift.Core.Import;
using PhotoSift.Core.Organize;
using PhotoSift.Core.Sorting;
using PhotoSift.Core.Storage;
using PhotoSift.Core.Upload;

namespace PhotoSift.Desktop.ViewModels;

/// <summary>
/// Organize's Outbox: photos dropped on a folder are queued, not moved or uploaded. Dropped on a folder on this computer,
/// they wait to be moved there; dropped on a Google Drive folder, they wait to be uploaded there. They leave the Inbox
/// (a photo is sorted once) and show in their folder as placeholders. Run queue shows a review first, then moves the
/// photos and uploads the others. After upload, the uploaded photos can be moved to the trash (each checked against
/// Drive first) or cleared from the Outbox.
/// </summary>
public sealed partial class SortViewModel
{
    /// <summary>The Outbox row's path: not a folder on disk.</summary>
    internal const string OutboxPath = "\u0001outbox";

    private Outbox? _outbox;
    private string? _outboxLibrary;
    // The targets: the one that moves photos into the photo folder, and how local photos are hashed to compare.
    private readonly IStorageTarget _localTarget;
    private readonly IContentHasher _contentHasher;
    private CancellationTokenSource? _uploadRun;

    // The last queuing, to undo: each photo with how it was queued before (null: it was not queued).
    private List<(string Path, OutboxItem? Before)>? _lastPlacement;

    /// <summary>The Outbox row at the top of the tree, below the Inbox.</summary>
    [ObservableProperty]
    public partial SortFolderViewModel? OutboxFolder { get; private set; }

    /// <summary>"Run queue: move 40, upload 120 (480 MB)…", or "The queue is empty".</summary>
    [ObservableProperty]
    public partial string UploadButtonText { get; private set; } = "Run queue…";

    /// <summary>The Run queue button is shown (with a photo folder).</summary>
    [ObservableProperty]
    public partial bool HasOutbox { get; private set; }

    /// <summary>Why photos cannot be uploaded (e.g. no permission to upload); empty when they can.</summary>
    [ObservableProperty]
    public partial string UploadNote { get; private set; } = string.Empty;

    private void NotifyOutboxCommands()
    {
        ReviewUploadCommand.NotifyCanExecuteChanged();
        BackToInboxCommand.NotifyCanExecuteChanged();
        SelectAlreadyInDriveCommand.NotifyCanExecuteChanged();
        MoveUploadedToTrashCommand.NotifyCanExecuteChanged();
        ClearUploadedCommand.NotifyCanExecuteChanged();
        EmptyOutboxCommand.NotifyCanExecuteChanged();
        ResumeUploadCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(CanEmptyOutboxShown));
        UndoCommand.NotifyCanExecuteChanged();
    }

    partial void OnIsBusyChanged(bool value) => NotifyOutboxCommands();

    partial void OnIsComparingChanged(bool value) => NotifyOutboxCommands();

    /// <summary>The Outbox of the photo folder.</summary>
    private void OpenOutbox(string library)
    {
        if (_outbox is null || !PathUtil.Comparer.Equals(_outboxLibrary ?? string.Empty, library))
        {
            _outbox = new Outbox(_settings, library);
            _outboxLibrary = library;
            _lastPlacement = null;
        }

        UpdateOutboxRow();
    }

    // ---- The Outbox's roots (the photo folder on this computer, and the Drive folder in the tree) ------------

    /// <summary>The photo folder as a storage root: photos dropped on its folders are moved there.</summary>
    private StorageRoot? LocalRoot => LibraryFolder is { } library ? LocalStorageTarget.RootFor(library) : null;

    /// <summary>The Drive folder in the tree as a storage root: photos dropped on its folders are uploaded there.</summary>
    private StorageRoot? DriveStorageRoot =>
        DriveFolder is { } pairing && _drive?.Target is { } target ? new StorageRoot(target.Id, pairing.AccountId, pairing.FolderId, pairing.DisplayPath) : null;

    /// <summary>Photos waiting to be moved on this computer (into the photo folder, or a folder saved by an older version).</summary>
    private IReadOnlyList<OutboxItem> Moves => _outbox?.ItemsForTarget(_localTarget.Id) ?? [];

    /// <summary>Photos waiting to be uploaded to the Drive folder in the tree.</summary>
    private IReadOnlyList<OutboxItem> Uploads => DriveStorageRoot is { } root ? _outbox?.WaitingFor(root) ?? [] : [];

    /// <summary>Photos uploaded to the Drive folder in the tree (✓ Uploaded).</summary>
    private IReadOnlyList<OutboxItem> UploadedItems => DriveStorageRoot is { } root ? _outbox?.DoneFor(root) ?? [] : [];

    /// <summary>Photos queued for another Drive folder than the one in the tree: they wait.</summary>
    private IReadOnlyList<OutboxItem> OtherDrive => _drive?.Target is { } target ? _outbox?.OtherRoots(target.Id, DriveStorageRoot) ?? [] : [];

    /// <summary>Photos of a paused or cut-off upload to the Drive folder in the tree.</summary>
    private IReadOnlyList<OutboxItem> Paused => DriveStorageRoot is { } root ? _outbox?.PausedFor(root) ?? [] : [];

    /// <summary>Folders planned in the Drive folder in the tree.</summary>
    private IReadOnlyCollection<string> PlannedDriveFolders => DriveStorageRoot is { } root ? _outbox?.PlannedFolders(root) ?? [] : [];

    private bool IsMove(OutboxItem item) => item.TargetId == _localTarget.Id;

    /// <summary>Adds or updates the Outbox row, and the Run queue button's text.</summary>
    private void UpdateOutboxRow()
    {
        if (_outbox is not { } outbox)
        {
            HasOutbox = false;
            UpdateUploadButton();
            return;
        }

        var count = Moves.Count + Uploads.Count;
        if (OutboxFolder is null || !Folders.Contains(OutboxFolder))
        {
            OutboxFolder = new SortFolderViewModel(OutboxPath, "Outbox", null, count) { IsOutbox = true };
            Folders.Insert(Inbox is not null && Folders.Contains(Inbox) ? 1 : 0, OutboxFolder);
        }
        else
        {
            OutboxFolder.PhotoCount = count;
        }

        HasOutbox = true;
        UpdateUploadButton();
    }

    partial void OnHasOutboxChanged(bool value) => OnPropertyChanged(nameof(HasUploaded));

    private static long SizeOf(IEnumerable<OutboxItem> items) =>
        items.Sum(i => new FileInfo(i.LocalPath) is { Exists: true } f ? f.Length : 0);

    /// <summary>Whether the uploads in the queue can be sent (Drive connected with permission to upload, a Drive folder chosen).</summary>
    private bool CanSendUploads => _drive?.Target is { } target && DriveStorageRoot is { } root && target.UnavailableReason(root) is null && DriveFolder is not null;

    private void UpdateUploadButton()
    {
        OnPropertyChanged(nameof(HasUploaded));
        var moves = Moves;
        var waiting = Uploads;
        var parts = new List<string>();
        if (moves.Count > 0)
        {
            parts.Add($"move {moves.Count:N0}");
        }

        if (waiting.Count > 0)
        {
            parts.Add($"upload {waiting.Count:N0} ({Formatting.FileSize(SizeOf(waiting))})");
        }

        UploadButtonText = parts.Count == 0 ? "The queue is empty" : $"Run queue: {string.Join(", ", parts)}…";
        var paused = Paused;
        HasPausedUpload = paused.Count > 0;
        ResumeUploadText = $"Resume upload ({paused.Count:N0} photo(s), {Formatting.FileSize(SizeOf(paused))})";
        UploadNote = waiting.Count > 0 && _drive is { } drive && !drive.Session.CanUpload
            ? "To upload, connect Google Drive with permission to upload (top right). Moves run anyway."
            : waiting.Count > 0 && _drive?.Target is null
                ? "Uploading is unavailable: the upload journal could not be opened. Moves run anyway."
                : string.Empty;
        NotifyOutboxCommands();
    }

    /// <summary>After queuing or running: the Outbox row, the folders' counts, and the Drive part of the tree.</summary>
    private void OutboxChanged()
    {
        UpdateOutboxRow();
        UpdateLocalQueueCounts();
        if (DriveRoot is not null)
        {
            // New planned folders are added to the tree; counts follow the Outbox.
            BuildDriveTree();
        }
    }

    /// <summary>Each folder on this computer: how many photos wait to be moved into it ("→ 3").</summary>
    private void UpdateLocalQueueCounts()
    {
        var moves = Moves.GroupBy(Outbox.LocalFolderOf, PathUtil.Comparer).ToDictionary(g => g.Key, g => g.Count(), PathUtil.Comparer);
        foreach (var folder in AllFolders.Where(f => !f.IsDrive))
        {
            folder.WaitingCount = moves.GetValueOrDefault(PathUtil.Normalize(folder.Path));
        }
    }

    /// <summary>The Outbox's photos: the moves, the uploads waiting, the uploaded ones, and ones for another Drive folder.</summary>
    private List<SortPhotoViewModel> OutboxPhotos() =>
        Moves.Concat(Uploads).Concat(UploadedItems).Concat(OtherDrive)
        .Select(PlacedPhoto).ToList();

    /// <summary>The Inbox's photos and videos that are not in the Outbox (sorted already).</summary>
    private List<FileInfo> UnplacedInboxFiles(string inbox, string library, List<string>? problems = null) =>
        ListInboxFiles(inbox, library, problems).Where(f => _outbox?.Contains(f.FullName) != true).ToList();

    /// <summary>A folder on this computer for people: its path in the tree, e.g. "Photos/2024/Summer".</summary>
    private string LocalFolderName(string path) =>
        AllFolders.FirstOrDefault(f => !f.IsDrive && PathUtil.Comparer.Equals(PathUtil.Normalize(f.Path), PathUtil.Normalize(path)))?.DisplayPath
        ?? path;

    // ---- Queuing photos ----------------------------------------------------------------------

    /// <summary>
    /// Queues photos for a folder: to be moved there (a folder on this computer) or uploaded there (a Drive folder).
    /// Nothing moves or is sent until the queue runs. From the Inbox they leave the Inbox; a photo is sorted once, so
    /// queuing it again replaces where it went before.
    /// </summary>
    private void Queue(SortFolderViewModel target, IReadOnlyList<SortPhotoViewModel> photos)
    {
        if (_outbox is not { } outbox || SelectedFolder is not { } source)
        {
            return;
        }

        var queued = photos.Where(p => !p.IsDriveOnly && !PathUtil.Comparer.Equals(Path.GetDirectoryName(p.Path) ?? string.Empty, PathUtil.Normalize(target.Path)))
            .ToList();
        _lastPlacement = queued.Select(p => (p.Path, outbox.Find(p.Path))).ToList();
        _lastMove = null;
        if (target.IsDrive)
        {
            outbox.Place(queued.Select(p => p.Path), DriveStorageRoot!, target.DriveRelative);
        }
        else
        {
            outbox.Place(queued.Select(p => p.Path), LocalRoot!, StoragePaths.RelativeFolderOf(LibraryFolder!, target.Path));
        }

        // Sorted once: the photos leave the folder shown (they show in the folder they go to, and in the Outbox).
        var focusIndex = FocusedPhoto is { } focused ? Photos.IndexOf(focused) : -1;
        if (source.IsOutbox)
        {
            OutboxChanged();
            MergeDrivePhotos();
        }
        else
        {
            RemovePhotos(queued, focusIndex);
            if (!source.IsDrive)
            {
                source.PhotoCount -= queued.Count(p => !p.IsPlaceholder);
            }

            OutboxChanged();
        }

        UpdateSelection();

        StatusText = target.IsDrive
            ? $"Queued {queued.Count:N0} photo(s) for \"{DriveFolderName(target.DriveRelative)}\" in Google Drive. Nothing is uploaded until you run the queue."
            : $"Queued {queued.Count:N0} photo(s) for \"{target.DisplayPath}\". Nothing is moved until you run the queue.";
    }

    /// <summary>
    /// A folder on this computer dropped on a Drive folder: its photos and its subfolders' photos are queued for a
    /// folder with its name inside the Drive folder, keeping the subfolders. New Drive folders are planned.
    /// </summary>
    private async Task PlaceFolderAsync(SortFolderViewModel folder, SortFolderViewModel target)
    {
        if (_outbox is not { } outbox)
        {
            return;
        }

        var files = await Task.Run(() => ListInboxFiles(folder.Path, LibraryFolder ?? folder.Path, problems: null)
            .Where(f => !IsInside(f.FullName, Inbox?.Path, folder.Path))
            .ToList());
        var top = target.DriveRelative.Length == 0 ? folder.Name : $"{target.DriveRelative}/{folder.Name}";
        _lastPlacement = files.Select(f => (f.FullName, outbox.Find(f.FullName))).ToList();
        _lastMove = null;
        foreach (var group in files.GroupBy(f => Path.GetDirectoryName(f.FullName)!, PathUtil.Comparer))
        {
            var relative = Path.GetRelativePath(folder.Path, group.Key).Replace(Path.DirectorySeparatorChar, '/');
            var driveFolder = relative == "." ? top : $"{top}/{relative}";
            if (_listing?.Folders.ContainsKey(driveFolder) != true)
            {
                outbox.AddPlannedFolder(DriveStorageRoot!, driveFolder);
            }

            outbox.Place(group.Select(f => f.FullName), DriveStorageRoot!, driveFolder);
        }

        if (files.Count == 0 && _listing?.Folders.ContainsKey(top) != true)
        {
            outbox.AddPlannedFolder(DriveStorageRoot!, top);
        }

        OutboxChanged();
        if (ReferenceEquals(SelectedFolder, folder) || SelectedFolder is { IsInbox: true })
        {
            PhotosTask = LoadPhotosAsync(SelectedFolder);
        }

        StatusText = $"Queued \"{folder.Name}\" with {files.Count:N0} photo(s) for \"{DriveFolderName(target.DriveRelative)}\" in Google Drive. " +
                     "Nothing is uploaded until you run the queue.";
    }

    /// <summary>
    /// Whether a file is an Inbox photo: in the Inbox folder, and not in the photo folder (which can be inside it). Only
    /// Inbox folders that this empties go to the trash, never photo folder folders.
    /// </summary>
    private bool IsInInboxOnly(string file) =>
        Inbox is { } inbox && PathUtil.IsInFolder(file, inbox.Path) &&
        !(LibraryFolder is { } library && (PathUtil.IsInFolder(file, library) || PathUtil.Comparer.Equals(Path.GetDirectoryName(file) ?? string.Empty, PathUtil.Normalize(library))));

    /// <summary>Whether a file is inside a folder that is not part of <paramref name="root"/> (the Inbox inside it).</summary>
    private static bool IsInside(string file, string? folder, string root) =>
        folder is not null && !PathUtil.Comparer.Equals(PathUtil.Normalize(folder), PathUtil.Normalize(root)) &&
        PathUtil.IsInFolder(file, folder);

    /// <summary>Undoes the last queuing: the photos are queued as before, or out of the Outbox.</summary>
    private void UndoPlacement(List<(string Path, OutboxItem? Before)> last)
    {
        if (_outbox is not { } outbox)
        {
            return;
        }

        outbox.Restore(last);
        OutboxChanged();
        if (Inbox is { } inbox && LibraryFolder is { } library)
        {
            inbox.PhotoCount = UnplacedInboxFiles(inbox.Path, library).Count;
        }

        PhotosTask = LoadPhotosAsync(SelectedFolder);
        StatusText = $"Undid queuing {last.Count:N0} photo(s).";
    }

    /// <summary>
    /// Back to Inbox: queued photos are taken out of the Outbox and are in the Inbox again (or just in their folder);
    /// photos in a folder on this computer that are not queued are moved back to the Inbox folder itself.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanBackToInbox))]
    private async Task BackToInboxAsync()
    {
        var selected = Photos.Where(p => p.IsSelected).ToList();
        var queued = selected.Where(p => p.Placement is { Status: OutboxStatus.Waiting }).ToList();
        if (queued.Count > 0)
        {
            _lastPlacement = queued.Select(p => (p.Path, p.Placement)).ToList();
            _lastMove = null;
            _outbox?.Remove(queued.Select(p => p.Path));
            OutboxChanged();
            if (Inbox is { } inbox && LibraryFolder is { } library)
            {
                inbox.PhotoCount = UnplacedInboxFiles(inbox.Path, library).Count;
            }

            PhotosTask = LoadPhotosAsync(SelectedFolder);
            await PhotosTask;
            StatusText = $"Took {queued.Count:N0} photo(s) out of the Outbox; they are in the Inbox again (or just in their folder).";
            return;
        }

        if (SelectedFolder is { IsDrive: false, IsOutbox: false })
        {
            await MoveFilesAsync(Inbox!, selected);
        }
    }

    private bool CanBackToInbox() =>
        !IsBusy && !IsReviewingUpload && SelectedCount > 0 &&
        (Photos.Any(p => p.IsSelected && p.Placement is { Status: OutboxStatus.Waiting }) ||
         Inbox is not null && SelectedFolder is { IsInbox: false, IsDrive: false, IsOutbox: false });

    // ---- The Inbox: Already in Drive or New ------------------------------------------------

    /// <summary>"Select the 3 already in Drive", for the Inbox.</summary>
    [ObservableProperty]
    public partial string SelectAlreadyInDriveText { get; private set; } = string.Empty;

    /// <summary>The Inbox is shown and some of its photos are already in Drive.</summary>
    [ObservableProperty]
    public partial bool HasAlreadyInDrive { get; private set; }

    /// <summary>Selects the Inbox photos whose contents are already in the Drive folder, e.g. to move them to the trash.</summary>
    [RelayCommand(CanExecute = nameof(CanSelectAlreadyInDrive))]
    private void SelectAlreadyInDrive()
    {
        Select(p => p.InboxMatch is { IsInDrive: true });
        _anchor = null;
    }

    private bool CanSelectAlreadyInDrive() => !IsBusy && HasAlreadyInDrive;

    /// <summary>Gives the Inbox's photos their mark (Already in Drive, with where, or New) once they were looked for.</summary>
    private void MarkInboxPhotos()
    {
        var compared = _inboxMatch?.Files;
        foreach (var photo in _folderPhotos)
        {
            photo.InboxMatch = compared is not null && compared.TryGetValue(photo.Path, out var match) && match.Hash is not null
                ? new InboxDriveMatch(match.Folder is { } folder ? DriveFolderName(folder) : null)
                : null;
        }

        var inDrive = _folderPhotos.Count(p => p.InboxMatch is { IsInDrive: true });
        var isNew = _folderPhotos.Count(p => p.InboxMatch is { IsInDrive: false });
        HasAlreadyInDrive = inDrive > 0;
        SelectAlreadyInDriveText = $"Select the {inDrive:N0} already in Drive";
        DriveCountsText = compared is null ? string.Empty : $"{inDrive:N0} already in Drive · {isNew:N0} new";
        SelectAlreadyInDriveCommand.NotifyCanExecuteChanged();
    }

    // ---- Review and upload -----------------------------------------------------------------

    /// <summary>The review before uploading is open; nothing is sent before Upload in it.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(StartUploadCommand))]
    public partial bool IsReviewingUpload { get; private set; }

    [ObservableProperty]
    public partial string ReviewTitle { get; private set; } = string.Empty;

    /// <summary>Per Drive folder: "2024 / Summer · 3 photos (12 MB)", with "new folder in Drive" for folders created.</summary>
    public ObservableCollection<string> ReviewFolders { get; } = [];

    /// <summary>What is skipped, and that nothing changes on this computer.</summary>
    public ObservableCollection<string> ReviewNotes { get; } = [];

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CancelUploadCommand))]
    public partial bool IsUploading { get; private set; }

    /// <summary>Reading Drive and the photos before the review (Cancel stops it).</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CancelUploadCommand))]
    public partial bool IsPreparingUpload { get; private set; }

    /// <summary>"3 of 12 files left · 20 MB of 48 MB · 2.1 MB/s · about 1 min left".</summary>
    [ObservableProperty]
    public partial string UploadProgressText { get; private set; } = string.Empty;

    [ObservableProperty]
    public partial string UploadCurrentFile { get; private set; } = string.Empty;

    [ObservableProperty]
    public partial double UploadProgressValue { get; private set; }

    [ObservableProperty]
    public partial double UploadProgressMaximum { get; private set; } = 1;

    /// <summary>Preparing or uploading: the progress panel with Cancel is shown.</summary>
    public bool IsUploadRunning => IsUploading || IsPreparingUpload;

    partial void OnIsUploadingChanged(bool value) => OnPropertyChanged(nameof(IsUploadRunning));

    partial void OnIsPreparingUploadChanged(bool value) => OnPropertyChanged(nameof(IsUploadRunning));

    partial void OnIsReviewingUploadChanged(bool value)
    {
        CancelUploadCommand.NotifyCanExecuteChanged();
        NotifyOutboxCommands();
    }

    /// <summary>
    /// Run queue…: works out, per target and root with photos waiting, what running would do (the targets read what
    /// they need, e.g. the Drive folder, and hash the photos they compare), and shows it. Nothing moves and nothing is
    /// sent before Run in the review. A target that cannot be used now is named, with why; the others still run.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanReviewUpload))]
    private async Task ReviewUploadAsync()
    {
        if (_outbox is not { } outbox)
        {
            return;
        }

        var run = new CancellationTokenSource();
        _uploadRun = run;
        _reviewPlans.Clear();
        var unavailable = new List<string>();
        IsBusy = true;
        IsPreparingUpload = true;
        UploadProgressText = "Preparing the queue…";
        var keepBusy = false;
        try
        {
            var status = new Progress<string>(text =>
            {
                if (IsPreparingUpload)
                {
                    UploadProgressText = text;
                }
            });
            foreach (var (target, root) in QueueRoots())
            {
                var waiting = outbox.WaitingFor(root);
                if (waiting.Count == 0)
                {
                    continue;
                }

                if (target.UnavailableReason(root) is { } why)
                {
                    unavailable.Add($"{waiting.Count:N0} photo(s) for {target.DisplayName} are not {Verb(target, past: true)} now: {why}");
                    continue;
                }

                var requests = waiting.Select(i => new TransferRequest(i.LocalPath, i.RelativeFolder, i.Approved)).ToList();
                var plan = await Task.Run(() => target.PlanAsync(root, requests, status, run.Token), run.Token);
                _reviewPlans.Add((target, plan));
            }

            ShowReview(unavailable);
            keepBusy = true; // the photos stay as reviewed until Run or Cancel
        }
        catch (OperationCanceledException) when (run.IsCancellationRequested)
        {
            StatusText = "Canceled. Nothing was moved or sent.";
        }
        catch (Exception ex) when (ex is StorageException or IOException or UnauthorizedAccessException)
        {
            StatusText = $"The queue could not be prepared: {ex.Message}";
        }
        finally
        {
            IsPreparingUpload = false;
            UploadProgressText = string.Empty;
            IsBusy = keepBusy;
        }
    }

    // The plans of the open review, one per target and root.
    private readonly List<(IStorageTarget Target, TransferPlan Plan)> _reviewPlans = [];

    /// <summary>The roots the queue runs to now: the photo folder (and folders saved by older versions) on this computer, and the Drive folder in the tree.</summary>
    private IEnumerable<(IStorageTarget Target, StorageRoot Root)> QueueRoots()
    {
        if (LocalRoot is { } local)
        {
            yield return (_localTarget, local);
            foreach (var rootId in Moves.Select(i => i.RootId).Distinct(PathUtil.Comparer).Where(r => !PathUtil.Comparer.Equals(r, local.RootId)))
            {
                yield return (_localTarget, LocalStorageTarget.RootFor(rootId));
            }
        }

        if (_drive?.Target is { } remote && DriveStorageRoot is { } driveRoot)
        {
            yield return (remote, driveRoot);
        }
    }

    /// <summary>"moved" or "uploaded" (with <paramref name="past"/>), "Move to" or "Upload to": what a target does with photos.</summary>
    private static string Verb(IStorageTarget target, bool past = false) =>
        target.Capabilities.Mode == TransferMode.Move ? past ? "moved" : "Move to" : past ? "uploaded" : "Upload to";

    /// <summary>Where a target is, for people: "this computer", or its name ("Google Drive").</summary>
    private static string Place(IStorageTarget target) =>
        target.Capabilities.Mode == TransferMode.Move ? "this computer" : target.DisplayName;

    /// <summary>A folder below a root, for people: on this computer its path in the tree, elsewhere "2024 / Summer".</summary>
    private string FolderName(IStorageTarget target, StorageRoot root, string relativeFolder) =>
        target.Capabilities.Mode == TransferMode.Move
            ? LocalFolderName(Outbox.LocalFolderOf(new OutboxItem(string.Empty, target.Id, root.RootId, relativeFolder)))
            : DriveFolderName(relativeFolder);

    private bool CanReviewUpload() =>
        !IsBusy && !IsComparing && !IsReviewingUpload && _outbox is not null &&
        (Moves.Count > 0 || Uploads.Count > 0 && CanSendUploads);

    /// <summary>The review: per target, the photos per folder, then what is skipped or cannot go, and what happens on this computer.</summary>
    private void ShowReview(List<string> unavailable)
    {
        ReviewFolders.Clear();
        ReviewNotes.Clear();
        var moves = _reviewPlans.Where(p => p.Target.Capabilities.Mode == TransferMode.Move).ToList();
        var copies = _reviewPlans.Where(p => p.Target.Capabilities.Mode == TransferMode.Copy).ToList();
        foreach (var (target, plan) in moves.Concat(copies))
        {
            var created = plan.FoldersToCreate.ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var folder in plan.ToSend.GroupBy(i => i.Request.RelativeFolder, StringComparer.OrdinalIgnoreCase)
                         .Select(g => (Name: FolderName(target, plan.Root, g.Key), Key: g.Key, Items: g.ToList()))
                         .OrderBy(g => g.Name, StringComparer.CurrentCultureIgnoreCase))
            {
                ReviewFolders.Add($"{Verb(target)} {folder.Name} ({Place(target)}) · {folder.Items.Count:N0} photo(s)" +
                                  (target.Capabilities.Mode == TransferMode.Copy ? $" ({Formatting.FileSize(folder.Items.Sum(i => i.Size))})" : string.Empty) +
                                  (created.Contains(folder.Key) ? $" · new folder in {target.DisplayName}" : string.Empty));
            }

            if (created.Count > 0)
            {
                ReviewNotes.Add($"These folders are created in {target.DisplayName}: {string.Join(", ", created.Order(StringComparer.CurrentCultureIgnoreCase).Select(f => FolderName(target, plan.Root, f)))}.");
            }

            if (plan.AlreadyThere.Count > 0)
            {
                ReviewNotes.Add($"{plan.AlreadyThere.Count:N0} photo(s) are skipped: {target.DisplayName} already has the same photo. " +
                                "If it is in the folder they were placed in, they are marked Uploaded; otherwise they stay in the Outbox.");
            }

            if (plan.Identical.Count > 0)
            {
                ReviewNotes.Add($"{plan.Identical.Count:N0} photo(s) are identical to another waiting photo; only one copy is uploaded.");
            }

            if (plan.ToSend.Count(i => i.Resume is not null) is var resumed and > 0)
            {
                ReviewNotes.Add($"{resumed:N0} interrupted upload(s) continue where they stopped.");
            }

            foreach (var problem in plan.Problems)
            {
                ReviewNotes.Add($"Not {Verb(target, past: true)}: {problem.Request.LocalPath}: {problem.Reason}");
            }
        }

        foreach (var note in unavailable)
        {
            ReviewNotes.Add(note);
        }
        var moveCount = moves.Sum(p => p.Plan.ToSend.Count);
        var sending = copies.Where(p => p.Plan.ToSend.Count > 0).ToList();
        ReviewNotes.Add(moveCount > 0 && sending.Count > 0
            ? "On this computer: the photos to move are moved into their folders first; the uploaded photos stay where they are. Nothing is deleted."
            : moveCount > 0
                ? "On this computer: the photos are moved into their folders. Nothing is deleted."
                : "On this computer: nothing changes. Every photo stays where it is.");

        var uploads = string.Join(", and ", copies.Select(p => p.Plan.ToSend.Count == 0
            ? $"nothing to upload to {p.Plan.Root.DisplayPath}"
            : $"upload {p.Plan.ToSend.Count:N0} photo(s) ({Formatting.FileSize(p.Plan.BytesToSend)}) to {p.Plan.Root.DisplayPath}, each to the folder it was placed in"));
        ReviewTitle = copies.Count == 0
            ? $"Move {moveCount:N0} photo(s) into their folders on this computer?"
            : moveCount > 0
                ? $"Run the queue: move {moveCount:N0} photo(s) on this computer, and {uploads}? Nothing in {string.Join(" or ", copies.Select(c => c.Target.DisplayName))} is changed or deleted."
                : $"Run the queue: {uploads}? Nothing in {string.Join(" or ", copies.Select(c => c.Target.DisplayName))} is changed or deleted.";
        IsReviewingUpload = true;
    }

    /// <summary>Run in the review: the moves on this computer first, then the uploads (with Pause).</summary>
    [RelayCommand(CanExecute = nameof(CanStartUpload))]
    private async Task StartUploadAsync()
    {
        var plans = _reviewPlans.ToList();
        _reviewPlans.Clear();
        IsReviewingUpload = false;
        Problems.Clear();
        OnPropertyChanged(nameof(HasProblems));
        var moved = await RunMovesAsync(plans.Where(p => p.Target.Capabilities.Mode == TransferMode.Move).ToList());
        var copies = plans.Where(p => p.Target.Capabilities.Mode == TransferMode.Copy && p.Plan.ToSend.Count > 0).ToList();
        if (copies.Count == 0)
        {
            IsBusy = false;
            OutboxChanged();
            await LoadTreeAsync(SelectedFolder?.Path, keepStatus: true);
            await PhotosTask;
            await DriveTask;
            return;
        }

        foreach (var (target, plan) in copies)
        {
            await RunCopyAsync(target, plan, moved);
            moved = StatusText;
        }
    }

    /// <summary>Moves the planned photos into their folders on this computer; ones that cannot go stay queued. Returns what was done, for the status.</summary>
    private async Task<string> RunMovesAsync(List<(IStorageTarget Target, TransferPlan Plan)> plans)
    {
        if (_outbox is not { } outbox || plans.Sum(p => p.Plan.ToSend.Count + p.Plan.Problems.Count) == 0)
        {
            return string.Empty;
        }

        IsBusy = true;
        var moved = new List<MovedFile>();
        var problems = new List<MoveProblem>();
        foreach (var (target, plan) in plans)
        {
            problems.AddRange(plan.Problems.Select(p => new MoveProblem(p.Request.LocalPath, p.Reason)));
            var report = await target.RunAsync(plan, null, CancellationToken.None);
            var done = LocalStorageTarget.ToMoveReport(report);
            moved.AddRange(done.Moved);
            problems.AddRange(done.Problems);
        }

        outbox.Remove(moved.Select(m => m.From));
        _lastMove = moved.Count > 0 ? new MoveReport(moved, problems) : null; // Undo last move puts them back
        _lastPlacement = null;
        foreach (var problem in problems)
        {
            AddProblem($"{problem.Path}: {problem.Reason}");
        }

        if (Inbox is { } inbox)
        {
            await TrashEmptiedInboxFoldersAsync(inbox, moved.Select(m => m.From).Where(IsInInboxOnly));
        }

        var text = $"Moved {moved.Count:N0} photo(s) into their folders." +
                   (problems.Count > 0 ? $" {problems.Count:N0} could not be moved and stay in the Outbox; see Problems." : string.Empty);
        StatusText = text;
        return text;
    }

    /// <summary>
    /// Copies (uploads) a plan's photos, with progress and Pause. The photos are remembered as approved first, so a
    /// pause, a closed app or a computer turned off can be resumed later (Resume upload), without a new review.
    /// </summary>
    /// <param name="before">What ran before (the moves), kept at the start of the status.</param>
    private async Task RunCopyAsync(IStorageTarget target, TransferPlan plan, string before = "")
    {
        if (_outbox is not { } outbox)
        {
            IsBusy = false;
            return;
        }

        outbox.MarkApproved(plan.ToSend.Concat(plan.Identical).Select(i => i.Request.LocalPath));
        UpdateUploadButton();
        var run = new CancellationTokenSource();
        _uploadRun = run;
        IsBusy = true;
        IsUploading = true;
        _drive?.SetBusy?.Invoke(true);
        UploadProgressMaximum = Math.Max(1, plan.BytesToSend);
        UploadProgressValue = 0;
        UploadProgressText = $"Uploading {plan.ToSend.Count:N0} photo(s)…";
        try
        {
            var progress = new Progress<TransferProgress>(ShowUploadProgress);
            var report = await Task.Run(() => target.RunAsync(plan, progress, run.Token));
            foreach (var failed in report.Outcomes.Where(o => o.Status == TransferStatus.Failed))
            {
                AddProblem($"{failed.Item.Request.LocalPath}: not {Verb(target, past: true)}: {failed.Reason}");
            }

            // Copied, and identical waiting photos with them: their contents are in the target now.
            var copied = report.Outcomes.Where(o => o is { Status: TransferStatus.Done, Hash: not null }).ToList();
            var hashes = copied.Select(o => o.Hash!.Value).ToHashSet();
            outbox.MarkDone(copied.Select(o => (o.Item.Request.LocalPath, o.Hash!.Value))
                .Concat(plan.Identical.Where(i => i.Hash is { } h && hashes.Contains(h)).Select(i => (i.Request.LocalPath, i.Hash!.Value))));
            if (!report.WasCanceled && report.StopReason is null)
            {
                outbox.ClearApproved(); // ran to its end: nothing to resume
            }

            StatusText = (before.Length > 0 ? before + " " : string.Empty) + $"Uploaded {report.DoneCount:N0} photo(s) to {plan.Root.DisplayPath}." +
                         (report.FailedCount > 0 ? $" {report.FailedCount:N0} could not be uploaded; they stay in the Outbox (see Problems)." : string.Empty) +
                         (report.WasCanceled
                             ? " Paused: click Resume upload to continue, now or after restarting PhotoSift. Photos being sent continue where they stopped."
                             : string.Empty) +
                         (report.StopReason is { } why ? $" {why}" : string.Empty);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            StatusText = $"The upload failed: {ex.Message}";
        }
        finally
        {
            IsUploading = false;
            IsBusy = false;
            _drive?.SetBusy?.Invoke(false);
            UploadProgressText = string.Empty;
            UploadCurrentFile = string.Empty;
        }

        await LoadTreeAsync(SelectedFolder?.Path, keepStatus: true, readDrive: true); // the moved photos, and what the target has now
        await DriveTask;
        MarkAlreadyThere(plan);
        OutboxChanged();
        PhotosTask = LoadPhotosAsync(SelectedFolder);
        await PhotosTask;
    }

    private bool CanStartUpload() => IsReviewingUpload && _reviewPlans.Any(p => p.Plan.ToSend.Count > 0 || p.Plan.Problems.Count > 0);

    /// <summary>Photos skipped because the target has their contents: done when it has them in the very folder they were placed in.</summary>
    private void MarkAlreadyThere(TransferPlan plan)
    {
        if (_outbox is not { } outbox || _listing is not { } listing || listing.Root != plan.Root)
        {
            return;
        }

        outbox.MarkDone(plan.AlreadyThere
            .Where(i => i.Hash is { } hash && string.Equals(listing.FolderOf(hash), i.Request.RelativeFolder, StringComparison.OrdinalIgnoreCase))
            .Select(i => (i.Request.LocalPath, i.Hash!.Value)));
    }

    // ---- Pausing and resuming --------------------------------------------------------------

    /// <summary>An upload was paused or cut off and can be resumed (also after a restart).</summary>
    [ObservableProperty]
    public partial bool HasPausedUpload { get; private set; }

    /// <summary>"Resume upload (120 photo(s), 480 MB)".</summary>
    [ObservableProperty]
    public partial string ResumeUploadText { get; private set; } = string.Empty;

    /// <summary>
    /// Continues a paused or cut-off upload: the photos approved in its review that are not in the target yet, without a
    /// new review. Files that were partly sent continue where they stopped (for targets that can resume).
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanResumeUpload))]
    private async Task ResumeUploadAsync()
    {
        if (_drive?.Target is not { Capabilities.CanResume: true } target || DriveStorageRoot is not { } root || _outbox is not { } outbox)
        {
            return;
        }

        var requests = outbox.PausedFor(root).Select(i => new TransferRequest(i.LocalPath, i.RelativeFolder, Approved: true)).ToList();
        var run = new CancellationTokenSource();
        _uploadRun = run;
        IsBusy = true;
        IsPreparingUpload = true;
        UploadProgressText = "Preparing to resume the upload…";
        TransferPlan plan;
        try
        {
            var status = new Progress<string>(text =>
            {
                if (IsPreparingUpload)
                {
                    UploadProgressText = text;
                }
            });
            plan = await Task.Run(() => target.PlanAsync(root, requests, status, run.Token), run.Token);
            foreach (var problem in plan.Problems)
            {
                AddProblem($"{problem.Request.LocalPath}: {problem.Reason}");
            }
        }
        catch (OperationCanceledException) when (run.IsCancellationRequested)
        {
            StatusText = "The upload is still paused.";
            IsBusy = false;
            return;
        }
        catch (Exception ex) when (ex is StorageException or IOException or UnauthorizedAccessException)
        {
            StatusText = $"The upload could not be resumed: {ex.Message}";
            IsBusy = false;
            return;
        }
        finally
        {
            IsPreparingUpload = false;
            UploadProgressText = string.Empty;
        }

        await RunCopyAsync(target, plan);
    }

    private bool CanResumeUpload() => !IsBusy && !IsComparing && !IsReviewingUpload && HasPausedUpload && CanSendUploads;

    partial void OnHasPausedUploadChanged(bool value) => ResumeUploadCommand.NotifyCanExecuteChanged();

    /// <summary>Cancel: closes the review, or stops preparing. Pause (the same command while uploading) stops uploading; Resume upload continues.</summary>
    [RelayCommand(CanExecute = nameof(CanCancelUpload))]
    private void CancelUpload()
    {
        if (IsReviewingUpload)
        {
            IsReviewingUpload = false;
            _reviewPlans.Clear();
            IsBusy = false;
            StatusText = "Canceled. Nothing was moved or sent.";
            return;
        }

        _uploadRun?.Cancel();
    }

    private bool CanCancelUpload() => IsReviewingUpload || IsUploading || IsPreparingUpload;

    private void ShowUploadProgress(TransferProgress p)
    {
        if (!IsUploading)
        {
            return;
        }

        UploadProgressValue = p.DoneBytes;
        UploadProgressText = $"{p.FilesLeft:N0} of {p.TotalFiles:N0} photo(s) left · " +
                             $"{Formatting.FileSize(p.DoneBytes)} of {Formatting.FileSize(p.TotalBytes)}" +
                             (p.BytesPerSecond > 0
                                 ? $" · {Formatting.FileSize((long)p.BytesPerSecond)}/s · {Formatting.TimeLeft((p.TotalBytes - p.DoneBytes) / p.BytesPerSecond)}"
                                 : string.Empty) +
                             (p.FailedFiles > 0 ? $" · {p.FailedFiles:N0} failed" : string.Empty);
        UploadCurrentFile = p.CurrentFile ?? string.Empty;
    }

    // ---- Uploaded photos -------------------------------------------------------------------

    /// <summary>Asking before moving the uploaded photos to the trash; see <see cref="TrashUploadedQuestion"/>.</summary>
    [ObservableProperty]
    public partial bool IsConfirmingTrashUploaded { get; private set; }

    [ObservableProperty]
    public partial string TrashUploadedQuestion { get; private set; } = string.Empty;

    /// <summary>The Outbox is shown and has uploaded photos.</summary>
    public bool HasUploaded => SelectedFolder is { IsOutbox: true } && UploadedItems.Count > 0;

    /// <summary>Asks before moving the uploaded photos on this computer to the trash.</summary>
    [RelayCommand(CanExecute = nameof(CanHandleUploaded))]
    private void MoveUploadedToTrash()
    {
        var uploaded = UploadedItems;
        var bytes = uploaded.Sum(i => new FileInfo(i.LocalPath) is { Exists: true } f ? f.Length : 0);
        TrashUploadedQuestion = $"Move the {uploaded.Count:N0} uploaded photo(s) ({Formatting.FileSize(bytes)}) on this computer to the trash? " +
                                $"Each is checked first: it must be unchanged since the upload and in {_drive?.Target?.DisplayName ?? "Google Drive"}. Others are kept.";
        IsConfirmingTrashUploaded = true;
    }

    [RelayCommand]
    private void CancelTrashUploaded()
    {
        IsConfirmingTrashUploaded = false;
        StatusText = "Nothing was moved to the trash.";
    }

    /// <summary>
    /// Moves the uploaded photos to the trash: each is hashed again (not from the cache) and must have the contents the
    /// target confirmed, and the target must still have them; others are kept.
    /// </summary>
    [RelayCommand]
    private async Task ConfirmTrashUploadedAsync()
    {
        IsConfirmingTrashUploaded = false;
        if (_outbox is not { } outbox || _drive?.Target is not { } target || DriveStorageRoot is not { } root)
        {
            return;
        }

        IsBusy = true;
        Problems.Clear();
        OnPropertyChanged(nameof(HasProblems));
        try
        {
            var verified = new List<ShownFile>();
            foreach (var item in UploadedItems)
            {
                var file = new FileInfo(item.LocalPath);
                if (!file.Exists)
                {
                    outbox.Remove([item.LocalPath]); // gone already
                    continue;
                }

                ContentHash now;
                try
                {
                    now = await Task.Run(() => _contentHasher.ComputeAsync(file.FullName, CancellationToken.None));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    AddProblem($"{file.FullName}: could not be read ({ex.Message}), so it is kept.");
                    continue;
                }

                if (item.Hash is not { } confirmed || !confirmed.Equals(now))
                {
                    AddProblem($"{file.FullName}: it changed since the upload, so it is kept.");
                    continue;
                }

                if (await target.VerifyStillThereAsync(root, item.RelativeFolder, now, CancellationToken.None) is { } why)
                {
                    AddProblem($"{file.FullName}: {why} It is kept.");
                    continue;
                }

                verified.Add(new ShownFile(file.FullName, file.Length, file.LastWriteTimeUtc));
            }

            var report = await _sorter.MoveFilesToTrashAsync(verified);
            outbox.Remove(report.Trashed);
            foreach (var problem in report.Problems)
            {
                AddProblem($"{problem.Path}: {problem.Reason}");
            }

            if (Inbox is { } inbox)
            {
                await TrashEmptiedInboxFoldersAsync(inbox, report.Trashed.Where(IsInInboxOnly));
            }

            StatusText = $"Moved {report.Trashed.Count:N0} uploaded photo(s) to the trash. You can restore them from the trash." +
                         (Problems.Count > 0 ? $" {Problems.Count:N0} were kept; see Problems." : string.Empty);
        }
        catch (Exception ex) when (ex is StorageException or IOException or UnauthorizedAccessException)
        {
            StatusText = $"The uploaded photos could not be moved to the trash: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }

        OutboxChanged();
        PhotosTask = LoadPhotosAsync(SelectedFolder);
        await PhotosTask;
    }

    /// <summary>Clears the uploaded photos from the Outbox; they stay on this computer (and are in the Inbox again if they are there).</summary>
    [RelayCommand(CanExecute = nameof(CanHandleUploaded))]
    private async Task ClearUploadedAsync()
    {
        if (_outbox is not { } outbox)
        {
            return;
        }

        var uploaded = UploadedItems.Select(i => i.LocalPath).ToList();
        outbox.Remove(uploaded);
        OutboxChanged();
        if (Inbox is { } inbox && LibraryFolder is { } library)
        {
            inbox.PhotoCount = UnplacedInboxFiles(inbox.Path, library).Count;
        }

        StatusText = $"Cleared {uploaded.Count:N0} uploaded photo(s) from the Outbox. They stay on this computer.";
        PhotosTask = LoadPhotosAsync(SelectedFolder);
        await PhotosTask;
    }

    private bool CanHandleUploaded() => !IsBusy && UploadedItems.Count > 0;

    // ---- Starting over ---------------------------------------------------------------------

    /// <summary>Asking before emptying the Outbox; see <see cref="EmptyOutboxQuestion"/>.</summary>
    [ObservableProperty]
    public partial bool IsConfirmingEmptyOutbox { get; private set; }

    [ObservableProperty]
    public partial string EmptyOutboxQuestion { get; private set; } = string.Empty;

    /// <summary>The Outbox is shown and has something to empty.</summary>
    public bool CanEmptyOutboxShown => SelectedFolder is { IsOutbox: true } && HasOutboxContents;

    private bool HasOutboxContents => _outbox is { } outbox && (outbox.Items.Count > 0 || outbox.PlannedFolderCount > 0);

    /// <summary>Asks before emptying the Outbox, saying what is forgotten and that no file is touched.</summary>
    [RelayCommand(CanExecute = nameof(CanEmptyOutbox))]
    private void EmptyOutbox()
    {
        var waiting = Uploads.Count + Moves.Count;
        var uploaded = UploadedItems.Count;
        var planned = _outbox?.PlannedFolderCount ?? 0;
        EmptyOutboxQuestion = $"Empty the Outbox and start over? {waiting:N0} photo(s) waiting and {uploaded:N0} uploaded are taken out, " +
                              $"and {planned:N0} planned Google Drive folder(s) are forgotten. Nothing on this computer or in Google Drive " +
                              "is changed: the photos are in the Inbox again (or just in their folder).";
        IsConfirmingEmptyOutbox = true;
    }

    private bool CanEmptyOutbox() => !IsBusy && !IsReviewingUpload && HasOutboxContents;

    [RelayCommand]
    private void CancelEmptyOutbox()
    {
        IsConfirmingEmptyOutbox = false;
        StatusText = "The Outbox was not changed.";
    }

    [RelayCommand]
    private async Task ConfirmEmptyOutboxAsync()
    {
        IsConfirmingEmptyOutbox = false;
        if (_outbox is not { } outbox)
        {
            return;
        }

        var count = outbox.Items.Count;
        outbox.Clear();
        _lastPlacement = null;
        OutboxChanged();
        if (Inbox is { } inbox && LibraryFolder is { } library)
        {
            inbox.PhotoCount = UnplacedInboxFiles(inbox.Path, library).Count;
        }

        StatusText = $"Emptied the Outbox: {count:N0} photo(s) taken out. Nothing on this computer or in Google Drive was changed.";
        PhotosTask = LoadPhotosAsync(SelectedFolder);
        await PhotosTask;
        await UpdateDriveStatusAsync(); // the Inbox's photos are looked for in Drive again
    }
}

/// <summary>An Inbox photo looked for in Google Drive: the Drive folder with the same contents, or null when it is new.</summary>
public sealed record InboxDriveMatch(string? Folder)
{
    public bool IsInDrive => Folder is not null;
}
