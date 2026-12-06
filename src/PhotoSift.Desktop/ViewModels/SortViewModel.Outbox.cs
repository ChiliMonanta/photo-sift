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
    private UploadPlan? _uploadPlan;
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
        DriveFolder is { } pairing ? GoogleDriveStorageTarget.RootFor(pairing.AccountId, pairing.FolderId, pairing.DisplayPath) : null;

    /// <summary>Photos waiting to be moved on this computer (into the photo folder, or a folder saved by an older version).</summary>
    private IReadOnlyList<OutboxItem> Moves => _outbox?.ItemsForTarget(LocalStorageTarget.TargetId) ?? [];

    /// <summary>Photos waiting to be uploaded to the Drive folder in the tree.</summary>
    private IReadOnlyList<OutboxItem> Uploads => DriveStorageRoot is { } root ? _outbox?.WaitingFor(root) ?? [] : [];

    /// <summary>Photos uploaded to the Drive folder in the tree (✓ Uploaded).</summary>
    private IReadOnlyList<OutboxItem> UploadedItems => DriveStorageRoot is { } root ? _outbox?.DoneFor(root) ?? [] : [];

    /// <summary>Photos queued for another Drive folder than the one in the tree: they wait.</summary>
    private IReadOnlyList<OutboxItem> OtherDrive => _outbox?.OtherRoots(GoogleDriveStorageTarget.TargetId, DriveStorageRoot) ?? [];

    /// <summary>Photos of a paused or cut-off upload to the Drive folder in the tree.</summary>
    private IReadOnlyList<OutboxItem> Paused => DriveStorageRoot is { } root ? _outbox?.PausedFor(root) ?? [] : [];

    /// <summary>Folders planned in the Drive folder in the tree.</summary>
    private IReadOnlyCollection<string> PlannedDriveFolders => DriveStorageRoot is { } root ? _outbox?.PlannedFolders(root) ?? [] : [];

    private static bool IsMove(OutboxItem item) => item.TargetId == LocalStorageTarget.TargetId;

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
    private bool CanSendUploads => _drive is { Uploader: not null } drive && drive.Session.CanUpload && DriveFolder is not null;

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
            : waiting.Count > 0 && _drive?.Uploader is null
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
            outbox.Place(queued.Select(p => p.Path), LocalRoot!, DriveMirror.RelativePathOf(LibraryFolder!, target.Path));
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
            photo.InboxMatch = compared is not null && compared.TryGetValue(photo.Path, out var match) && match.Md5 is not null
                ? new InboxDriveMatch(match.DriveFolder is { } folder ? DriveFolderName(folder) : null)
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
    /// Run queue…: shows what would happen: the moves on this computer, and (with Drive) the Drive folder and the
    /// photos to upload read first. Nothing moves and nothing is sent before Run in the review.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanReviewUpload))]
    private async Task ReviewUploadAsync()
    {
        if (_outbox is not { } outbox || LibraryFolder is not { } library)
        {
            return;
        }

        var missing = new List<string>();
        var waiting = CanSendUploads ? Uploads : [];
        if (waiting.Count == 0 || _drive is not { Uploader: { } uploader } drive || drive.Session.Api is not { } api || DriveFolder is not { } pairing)
        {
            _uploadPlan = null;
            ShowReview(null, missing);
            IsBusy = true; // the photos stay as reviewed until Run or Cancel
            return;
        }

        var files = UploadFiles(waiting, missing);
        var run = new CancellationTokenSource();
        _uploadRun = run;
        IsBusy = true;
        IsPreparingUpload = true;
        UploadProgressText = "Preparing the upload…";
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
            var plan = await Task.Run(() => uploader.PlanFilesAsync(api, library,
                new DriveFolderTarget(pairing.AccountId, pairing.FolderId, pairing.DisplayPath), files, status, run.Token), run.Token);
            _uploadPlan = plan;
            ShowReview(plan, missing);
            keepBusy = true; // the photos stay as reviewed until Run or Cancel
        }
        catch (OperationCanceledException) when (run.IsCancellationRequested)
        {
            StatusText = "Canceled. Nothing was moved or sent.";
        }
        catch (Exception ex)
        {
            StatusText = $"The upload could not be prepared: {ex.Message}";
        }
        finally
        {
            IsPreparingUpload = false;
            UploadProgressText = string.Empty;
            IsBusy = keepBusy;
        }
    }

    /// <summary>The placed photos to upload, each at its Drive folder ("2024/Summer/IMG_1.jpg"); missing ones are listed apart.</summary>
    private static List<ImportItem> UploadFiles(IEnumerable<OutboxItem> items, List<string> missing)
    {
        var files = new List<ImportItem>();
        foreach (var item in items)
        {
            var file = new FileInfo(item.LocalPath);
            if (!file.Exists)
            {
                missing.Add(item.LocalPath);
                continue;
            }

            files.Add(new ImportItem(file.FullName, item.RelativeFolder.Length == 0 ? file.Name : $"{item.RelativeFolder}/{file.Name}",
                file.Length, file.LastWriteTimeUtc));
        }

        return files;
    }

    private bool CanReviewUpload() =>
        !IsBusy && !IsComparing && !IsReviewingUpload && _outbox is { } outbox &&
        (Moves.Count > 0 || Uploads.Count > 0 && CanSendUploads);

    /// <summary>The review: the moves per folder on this computer, then the uploads per Drive folder (without Drive: moves only).</summary>
    private void ShowReview(UploadPlan? plan, List<string> missing)
    {
        var moves = Moves;
        ReviewFolders.Clear();
        foreach (var folder in moves.GroupBy(Outbox.LocalFolderOf, PathUtil.Comparer).OrderBy(g => LocalFolderName(g.Key), StringComparer.CurrentCultureIgnoreCase))
        {
            ReviewFolders.Add($"Move to {LocalFolderName(folder.Key)} (this computer) · {folder.Count():N0} photo(s)");
        }

        ReviewNotes.Clear();
        if (plan is null)
        {
            if (Uploads.Count > 0)
            {
                ReviewNotes.Add($"{Uploads.Count:N0} photo(s) for Google Drive are not uploaded now: {(UploadNote.Length > 0 ? UploadNote : "Google Drive is not available.")}");
            }

            ReviewNotes.Add("On this computer: the photos are moved into their folders. Nothing is deleted.");
            ReviewTitle = $"Move {moves.Count:N0} photo(s) into their folders on this computer?";
            IsReviewingUpload = true;
            return;
        }

        var pairing = DriveFolder!;
        var created = plan.FoldersToCreate().ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var folder in plan.ToUpload
                     .GroupBy(i => i.File.RelativePath.LastIndexOf('/') is var slash and >= 0 ? i.File.RelativePath[..slash] : string.Empty,
                         StringComparer.OrdinalIgnoreCase)
                     .OrderBy(g => g.Key, StringComparer.CurrentCultureIgnoreCase))
        {
            ReviewFolders.Add($"Upload to {DriveFolderName(folder.Key)} (Google Drive) · {folder.Count():N0} photo(s) ({Formatting.FileSize(folder.Sum(i => i.File.Size))})" +
                              (created.Contains(folder.Key) ? " · new folder in Drive" : string.Empty));
        }

        if (created.Count > 0)
        {
            ReviewNotes.Add($"These folders are created in Google Drive: {string.Join(", ", created.Order(StringComparer.CurrentCultureIgnoreCase).Select(DriveFolderName))}.");
        }

        if (plan.AlreadyOnDrive > 0)
        {
            ReviewNotes.Add($"{plan.AlreadyOnDrive:N0} photo(s) are skipped: Google Drive already has the same photo. " +
                            "If it is in the folder they were placed in, they are marked Uploaded; otherwise they stay in the Outbox.");
        }

        if (plan.DuplicatesInFolder > 0)
        {
            ReviewNotes.Add($"{plan.DuplicatesInFolder:N0} photo(s) are identical to another waiting photo; only one copy is uploaded.");
        }

        if (plan.Resumed > 0)
        {
            ReviewNotes.Add($"{plan.Resumed:N0} interrupted upload(s) continue where they stopped.");
        }

        foreach (var path in missing)
        {
            ReviewNotes.Add($"Not uploaded: {path} is no longer on this computer.");
        }

        foreach (var problem in plan.Problems)
        {
            ReviewNotes.Add($"Not uploaded: {problem}");
        }

        ReviewNotes.Add(moves.Count > 0
            ? "On this computer: the photos to move are moved into their folders first; the uploaded photos stay where they are. Nothing is deleted."
            : "On this computer: nothing changes. Every photo stays where it is.");
        var upload = plan.ToUpload.Count == 0
            ? $"nothing to upload to {pairing.DisplayPath}"
            : $"upload {plan.ToUpload.Count:N0} photo(s) ({Formatting.FileSize(plan.BytesToUpload)}) to {pairing.DisplayPath}, each to the Drive folder it was placed in";
        ReviewTitle = moves.Count > 0
            ? $"Run the queue: move {moves.Count:N0} photo(s) on this computer, and {upload}? Nothing in Drive is changed or deleted."
            : $"Run the queue: {upload}? Nothing in Drive is changed or deleted.";
        IsReviewingUpload = true;
    }

    /// <summary>Run in the review: moves the queued photos on this computer, then uploads the reviewed ones (with Pause).</summary>
    [RelayCommand(CanExecute = nameof(CanStartUpload))]
    private async Task StartUploadAsync()
    {
        var plan = _uploadPlan;
        IsReviewingUpload = false;
        _uploadPlan = null;
        Problems.Clear();
        OnPropertyChanged(nameof(HasProblems));
        var moved = await RunMovesAsync();
        if (plan is { ToUpload.Count: > 0 })
        {
            await RunUploadAsync(plan, moved);
        }
        else
        {
            IsBusy = false;
            OutboxChanged();
            await LoadTreeAsync(SelectedFolder?.Path, keepStatus: true);
            await PhotosTask;
            await DriveTask;
        }
    }

    /// <summary>Moves the queued photos into their folders on this computer; failed ones stay queued. Returns what was done, for the status.</summary>
    private async Task<string> RunMovesAsync()
    {
        if (_outbox is not { } outbox || Moves.Count == 0)
        {
            return string.Empty;
        }

        IsBusy = true;
        var moved = new List<MovedFile>();
        var problems = new List<MoveProblem>();
        foreach (var group in Moves.GroupBy(Outbox.LocalFolderOf, PathUtil.Comparer))
        {
            if (!Directory.Exists(group.Key))
            {
                problems.AddRange(group.Select(i => new MoveProblem(i.LocalPath, $"its folder {group.Key} is gone, so it stays in the Outbox.")));
                continue;
            }

            var paths = group.Select(i => i.LocalPath).ToList();
            var report = await Task.Run(() => _sorter.Move(paths, group.Key));
            moved.AddRange(report.Moved);
            problems.AddRange(report.Problems);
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
    /// Uploads a plan's photos, three at a time, with progress and Pause. The photos are remembered as approved first,
    /// so a pause, a closed app or a computer turned off can be resumed later (Resume upload), without a new review.
    /// </summary>
    /// <param name="before">What ran before (the moves), kept at the start of the status.</param>
    private async Task RunUploadAsync(UploadPlan plan, string before = "")
    {
        if (_drive is not { Uploader: { } uploader } drive || _outbox is not { } outbox)
        {
            IsBusy = false;
            return;
        }

        outbox.MarkApproved(plan.ToUpload.Concat(plan.Identical).Select(i => i.File.Key));
        UpdateUploadButton();
        var run = new CancellationTokenSource();
        _uploadRun = run;
        IsBusy = true;
        IsUploading = true;
        drive.SetBusy?.Invoke(true);
        UploadProgressMaximum = Math.Max(1, plan.BytesToUpload);
        UploadProgressValue = 0;
        UploadProgressText = $"Uploading {plan.ToUpload.Count:N0} photo(s)…";
        try
        {
            var progress = new Progress<UploadProgress>(ShowUploadProgress);
            var report = await Task.Run(() => uploader.RunAsync(plan, progress, run.Token));
            foreach (var failed in report.Outcomes.Where(o => o.Status == UploadOutcomeStatus.Failed))
            {
                AddProblem($"{failed.Item.File.Key}: not uploaded: {failed.Reason}");
            }

            // Uploaded, and identical waiting photos with them: their contents are in Drive now.
            var uploaded = report.Outcomes.Where(o => o.Status == UploadOutcomeStatus.Uploaded).Select(o => o.Item).ToList();
            var md5s = uploaded.Select(i => i.Md5).ToHashSet(StringComparer.OrdinalIgnoreCase);
            outbox.MarkDone(uploaded.Concat(plan.Identical.Where(i => md5s.Contains(i.Md5))).Select(i => (i.File.Key, ContentHash.Md5(i.Md5))));
            if (!report.WasCanceled && report.StopReason is null)
            {
                outbox.ClearApproved(); // ran to its end: nothing to resume
            }

            StatusText = (before.Length > 0 ? before + " " : string.Empty) + $"Uploaded {report.UploadedCount:N0} photo(s) to {plan.Target.DisplayPath}." +
                         (report.FailedCount > 0 ? $" {report.FailedCount:N0} could not be uploaded; they stay in the Outbox (see Problems)." : string.Empty) +
                         (report.WasCanceled
                             ? " Paused: click Resume upload to continue, now or after restarting PhotoSift. Photos being sent continue where they stopped."
                             : string.Empty) +
                         (report.StopReason is { } why ? $" {why}" : string.Empty);
        }
        catch (Exception ex)
        {
            StatusText = $"The upload failed: {ex.Message}";
        }
        finally
        {
            IsUploading = false;
            IsBusy = false;
            drive.SetBusy?.Invoke(false);
            UploadProgressText = string.Empty;
            UploadCurrentFile = string.Empty;
        }

        await LoadTreeAsync(SelectedFolder?.Path, keepStatus: true, readDrive: true); // the moved photos, and what is in Drive now
        await DriveTask;
        await MarkAlreadyThereAsync();
        OutboxChanged();
        PhotosTask = LoadPhotosAsync(SelectedFolder);
        await PhotosTask;
    }

    private bool CanStartUpload() => IsReviewingUpload && (_uploadPlan is { ToUpload.Count: > 0 } || Moves.Count > 0);

    // ---- Pausing and resuming --------------------------------------------------------------

    /// <summary>An upload was paused or cut off and can be resumed (also after a restart).</summary>
    [ObservableProperty]
    public partial bool HasPausedUpload { get; private set; }

    /// <summary>"Resume upload (120 photo(s), 480 MB)".</summary>
    [ObservableProperty]
    public partial string ResumeUploadText { get; private set; } = string.Empty;

    /// <summary>
    /// Continues a paused or cut-off upload: the photos approved in its review that are not in Drive yet, without a new
    /// review. Files that were partly sent continue where they stopped (the upload journal keeps their sessions).
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanResumeUpload))]
    private async Task ResumeUploadAsync()
    {
        if (_drive is not { Uploader: { } uploader } drive || drive.Session.Api is not { } api || DriveFolder is not { } pairing ||
            LibraryFolder is not { } library || _outbox is not { } outbox)
        {
            return;
        }

        var missing = new List<string>();
        var files = UploadFiles(Paused, missing);
        foreach (var path in missing)
        {
            AddProblem($"{path}: no longer on this computer, so it is not uploaded.");
        }

        var run = new CancellationTokenSource();
        _uploadRun = run;
        IsBusy = true;
        IsPreparingUpload = true;
        UploadProgressText = "Preparing to resume the upload…";
        UploadPlan plan;
        try
        {
            var status = new Progress<string>(text =>
            {
                if (IsPreparingUpload)
                {
                    UploadProgressText = text;
                }
            });
            plan = await Task.Run(() => uploader.PlanFilesAsync(api, library,
                new DriveFolderTarget(pairing.AccountId, pairing.FolderId, pairing.DisplayPath), files, status, run.Token), run.Token);
        }
        catch (OperationCanceledException) when (run.IsCancellationRequested)
        {
            StatusText = "The upload is still paused.";
            IsBusy = false;
            return;
        }
        catch (Exception ex)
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

        await RunUploadAsync(plan);
    }

    private bool CanResumeUpload() => !IsBusy && !IsComparing && !IsReviewingUpload && HasPausedUpload && CanSendUploads;

    partial void OnHasPausedUploadChanged(bool value) => ResumeUploadCommand.NotifyCanExecuteChanged();

    /// <summary>Waiting photos whose contents Drive has in the very folder they were placed in count as uploaded.</summary>
    private async Task MarkAlreadyThereAsync()
    {
        if (_outbox is not { } outbox || _listing is not { } listing || _drive is not { } drive)
        {
            return;
        }

        var there = new List<(string, string)>();
        foreach (var item in Uploads)
        {
            var file = new FileInfo(item.LocalPath);
            if (!file.Exists || listing.Folders.GetValueOrDefault(item.RelativeFolder) is not { } folder)
            {
                continue;
            }

            try
            {
                var md5 = drive.Cache.TryGet(file.FullName, file.Length, file.LastWriteTimeUtc)
                          ?? await drive.Hasher.ComputeHashAsync(file.FullName, CancellationToken.None);
                if (folder.Files.Any(f => string.Equals(f.Md5Checksum, md5, StringComparison.OrdinalIgnoreCase)))
                {
                    there.Add((file.FullName, md5));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                AddProblem($"{file.FullName}: could not be read: {ex.Message}");
            }
        }

        if (there.Count > 0)
        {
            outbox.MarkDone(there.Select(t => (t.Item1, ContentHash.Md5(t.Item2))));
        }
    }

    /// <summary>Cancel: closes the review, or stops preparing. Pause (the same command while uploading) stops uploading; Resume upload continues.</summary>
    [RelayCommand(CanExecute = nameof(CanCancelUpload))]
    private void CancelUpload()
    {
        if (IsReviewingUpload)
        {
            IsReviewingUpload = false;
            _uploadPlan = null;
            IsBusy = false;
            StatusText = "Canceled. Nothing was moved or sent.";
            return;
        }

        _uploadRun?.Cancel();
    }

    private bool CanCancelUpload() => IsReviewingUpload || IsUploading || IsPreparingUpload;

    private void ShowUploadProgress(UploadProgress p)
    {
        if (!IsUploading)
        {
            return;
        }

        UploadProgressValue = p.UploadedBytes;
        UploadProgressText = $"{p.FilesLeft:N0} of {p.TotalFiles:N0} photo(s) left · " +
                             $"{Formatting.FileSize(p.UploadedBytes)} of {Formatting.FileSize(p.TotalBytes)}" +
                             (p.BytesPerSecond > 0
                                 ? $" · {Formatting.FileSize((long)p.BytesPerSecond)}/s · {Formatting.TimeLeft((p.TotalBytes - p.UploadedBytes) / p.BytesPerSecond)}"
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
                                "Each is checked first: it must be unchanged since the upload and in Google Drive. Others are kept.";
        IsConfirmingTrashUploaded = true;
    }

    [RelayCommand]
    private void CancelTrashUploaded()
    {
        IsConfirmingTrashUploaded = false;
        StatusText = "Nothing was moved to the trash.";
    }

    /// <summary>Moves the uploaded photos to the trash: each hashed again and found in Drive first; others are kept.</summary>
    [RelayCommand]
    private async Task ConfirmTrashUploadedAsync()
    {
        IsConfirmingTrashUploaded = false;
        if (_outbox is not { } outbox || _drive is not { } drive)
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

                string md5;
                try
                {
                    md5 = await Task.Run(() => drive.Hasher.ComputeHashAsync(file.FullName, CancellationToken.None));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    AddProblem($"{file.FullName}: could not be read ({ex.Message}), so it is kept.");
                    continue;
                }

                if (item.Hash is not { } confirmed || !confirmed.Equals(ContentHash.Md5(md5)) || _listing?.FolderOf(md5) is null)
                {
                    AddProblem($"{file.FullName}: it changed since the upload, or Google Drive no longer has it, so it is kept.");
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
        catch (Exception ex)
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
