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
    // The targets: the one that moves photos into the photo folder, and how local photos are hashed to compare.
    private readonly IStorageTarget _localTarget;
    private readonly IContentHasher _contentHasher;
    private CancellationTokenSource? _uploadRun;

    /// <summary>The Outbox row at the top of the tree, below the Inbox.</summary>
    [ObservableProperty]
    public partial SortFolderViewModel? OutboxFolder { get; private set; }

    /// <summary>"Run queue: move 40, upload 120 (480 MB)…", or "The queue is empty".</summary>
    [ObservableProperty]
    public partial string UploadButtonText { get; private set; } = "Run queue…";

    /// <summary>The Run queue button is shown (with a photo folder).</summary>
    [ObservableProperty]
    public partial bool HasOutbox { get; private set; }

    /// <summary>Photos sorted into the queue and not moved or uploaded yet: the notice at the top of the tab is shown.</summary>
    [ObservableProperty]
    public partial bool HasQueued { get; private set; }

    /// <summary>"160 photos are sorted but not moved yet. …": the notice at the top of the tab.</summary>
    [ObservableProperty]
    public partial string QueueNotice { get; private set; } = string.Empty;

    /// <summary>Asking, when PhotoSift is closed with photos in the queue, whether to run it first.</summary>
    [ObservableProperty]
    public partial bool IsAskingToClose { get; private set; }

    [ObservableProperty]
    public partial string CloseQuestionText { get; private set; } = string.Empty;

    /// <summary>Close PhotoSift in the question: the window closes without asking again.</summary>
    public event Action? CloseConfirmed;

    /// <summary>
    /// Called when PhotoSift is about to close: true, and the question is shown, when photos are in the queue and
    /// nothing runs; the window then stays open until the user answers.
    /// </summary>
    public bool AskBeforeClosing()
    {
        if (!HasQueued || IsBusy || IsRunDialogVisible || IsConfirmingEmptyOutbox)
        {
            return false;
        }

        CloseQuestionText = QueueNotice + " If you close now, they stay in the Outbox until you run the queue next time.";
        IsAskingToClose = true;
        return true;
    }

    /// <summary>Run the queue now: closes the question and opens the queue's review (PhotoSift stays open).</summary>
    [RelayCommand]
    private void RunQueueBeforeClosing()
    {
        IsAskingToClose = false;
        if (ReviewUploadCommand.CanExecute(null))
        {
            ReviewUploadCommand.Execute(null);
        }
    }

    [RelayCommand]
    private void CloseAnyway()
    {
        IsAskingToClose = false;
        CloseConfirmed?.Invoke();
    }

    [RelayCommand]
    private void CancelClose() => IsAskingToClose = false;

    /// <summary>Why photos cannot be uploaded (e.g. no permission to upload); empty when they can.</summary>
    [ObservableProperty]
    public partial string UploadNote { get; private set; } = string.Empty;

    private void NotifyOutboxCommands()
    {
        ReviewUploadCommand.NotifyCanExecuteChanged();
        BackToInboxCommand.NotifyCanExecuteChanged();
        ClearUploadedCommand.NotifyCanExecuteChanged();
        EmptyOutboxCommand.NotifyCanExecuteChanged();
        ResumeUploadCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(CanEmptyOutboxShown));
    }

    partial void OnIsBusyChanged(bool value) => NotifyOutboxCommands();

    partial void OnIsReadingDriveChanged(bool value) => NotifyOutboxCommands();

    /// <summary>The Outbox: one queue for every folder in Organize.</summary>
    private void OpenOutbox()
    {
        _outbox ??= new Outbox(_settings, Scope);
        UpdateOutboxRow();
    }

    // ---- The Outbox's roots (the photo folder on this computer, and the Drive folder in the tree) ------------

    /// <summary>The photo folder as a storage root: photos dropped on its folders are moved there.</summary>


    /// <summary>The Drive folder in the tree as a storage root: photos dropped on its folders are uploaded there.</summary>
    private StorageRoot? DriveStorageRoot => DriveFolder;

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
        var queued = moves.Count + waiting.Count;
        HasQueued = HasOutbox && queued > 0;
        var notYet = moves.Count == 0 ? "uploaded" : waiting.Count == 0 ? "moved" : "moved or uploaded";
        QueueNotice = queued == 1
            ? $"1 photo is sorted but not {notYet} yet. Nothing happens until you run the queue."
            : $"{queued:N0} photos are sorted but not {notYet} yet. Nothing happens until you run the queue.";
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
    private List<FileInfo> UnplacedInboxFiles(string inbox, List<string>? problems = null) =>
        ListInboxFiles(inbox, PhotoFolders.ToList(), problems).Where(f => _outbox?.Contains(f.FullName) != true).ToList();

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
        if (target.IsDrive)
        {
            outbox.Place(queued.Select(p => p.Path), DriveStorageRoot!, target.DriveRelative);
        }
        else
        {
            var root = LocalRootFor(target.Path);
            outbox.Place(queued.Select(p => p.Path), root, StoragePaths.RelativeFolderOf(root.RootId, target.Path));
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

        Report(target.IsDrive
                ? $"Queued {queued.Count:N0} photo(s) for \"{DriveFolderName(target.DriveRelative)}\" in Google Drive. Nothing is uploaded until you run the queue."
                : $"Queued {queued.Count:N0} photo(s) for \"{target.DisplayPath}\". Nothing is moved until you run the queue.",
            queued.Select(p => target.IsDrive ? QueuedLine(p.Path, target.DriveRelative, null) : QueuedLine(p.Path, null, target.Path)));
    }

    /// <summary>
    /// A folder on this computer dropped on a Drive folder: its photos and its subfolders' photos are queued for a
    /// folder with its name inside the Drive folder, keeping the subfolders. New Drive folders are planned. A photo
    /// in it that was queued on its own before (for another folder) keeps its place; one queued with the folder
    /// before (a Drive folder of the same name and subfolder) goes along with the folder again.
    /// </summary>
    private async Task PlaceFolderAsync(SortFolderViewModel folder, SortFolderViewModel target)
    {
        if (_outbox is not { } outbox)
        {
            return;
        }

        var all = await Task.Run(() => ListInboxFiles(folder.Path, PhotoFolders.ToList(), problems: null)
            .Where(f => !IsInside(f.FullName, Inbox?.Path, folder.Path))
            .ToList());
        var kept = all.Where(f => outbox.Find(f.FullName) is { } item && !IsQueuedWithFolder(item, folder)).ToList();
        var files = all.Except(kept).ToList();
        var top = target.DriveRelative.Length == 0 ? folder.Name : $"{target.DriveRelative}/{folder.Name}";
        var queuedLines = new List<string>();
        foreach (var group in files.GroupBy(f => Path.GetDirectoryName(f.FullName)!, PathUtil.Comparer))
        {
            var relative = Path.GetRelativePath(folder.Path, group.Key).Replace(Path.DirectorySeparatorChar, '/');
            var driveFolder = relative == "." ? top : $"{top}/{relative}";
            if (_listing?.Folders.ContainsKey(driveFolder) != true)
            {
                outbox.AddPlannedFolder(DriveStorageRoot!, driveFolder);
            }

            outbox.Place(group.Select(f => f.FullName), DriveStorageRoot!, driveFolder);
            queuedLines.AddRange(group.Select(f => QueuedLine(f.FullName, driveFolder, null)));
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

        Report($"Queued \"{folder.Name}\" with {files.Count:N0} photo(s) for \"{DriveFolderName(target.DriveRelative)}\" in Google Drive. " +
               (kept.Count > 0 ? $"{kept.Count:N0} photo(s) in it already queued elsewhere keep their place. " : string.Empty) +
               "Nothing is uploaded until you run the queue.",
            [.. queuedLines, .. kept.Select(f => $"Keeps its place: {QueuedLine(outbox.Find(f.FullName)!)}")]);
    }

    /// <summary>
    /// Whether a queued photo in <paramref name="folder"/> went there with the folder (dropped on a Drive folder
    /// before): it waits for a Drive folder that ends with the folder's name and the photo's subfolder in it.
    /// </summary>
    private bool IsQueuedWithFolder(OutboxItem item, SortFolderViewModel folder)
    {
        if (DriveStorageRoot is not { } root || !item.IsFor(root) || item.Status != OutboxStatus.Waiting)
        {
            return false;
        }

        var relative = Path.GetRelativePath(folder.Path, Path.GetDirectoryName(item.LocalPath)!).Replace(Path.DirectorySeparatorChar, '/');
        var tail = relative == "." ? folder.Name : $"{folder.Name}/{relative}";
        return string.Equals(item.RelativeFolder, tail, StringComparison.OrdinalIgnoreCase) ||
               item.RelativeFolder.EndsWith("/" + tail, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>A History detail line for a photo in the Outbox: where it is queued for.</summary>
    private string QueuedLine(OutboxItem item) =>
        DriveStorageRoot is { } root && item.IsFor(root) ? QueuedLine(item.LocalPath, item.RelativeFolder, null)
        : item.TargetId == _localTarget.Id ? QueuedLine(item.LocalPath, null, Path.Combine(item.RootId, item.RelativeFolder))
        : item.LocalPath;

    /// <summary>
    /// Whether a file is an Inbox photo: in the Inbox folder, and not in a photo folder (one can be inside it). Only
    /// Inbox folders that this empties go to the trash, never photo folder folders.
    /// </summary>
    private bool IsInInboxOnly(string file) =>
        Inbox is { } inbox && PathUtil.IsInFolder(file, inbox.Path) && PhotoFolderOf(Path.GetDirectoryName(file) ?? file) is null;

    /// <summary>Whether a file is inside a folder that is not part of <paramref name="root"/> (the Inbox inside it).</summary>
    private static bool IsInside(string file, string? folder, string root) =>
        folder is not null && !PathUtil.Comparer.Equals(PathUtil.Normalize(folder), PathUtil.Normalize(root)) &&
        PathUtil.IsInFolder(file, folder);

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
            _outbox?.Remove(queued.Select(p => p.Path));
            OutboxChanged();
            if (Inbox is { } inbox)
            {
                inbox.PhotoCount = UnplacedInboxFiles(inbox.Path).Count;
            }

            PhotosTask = LoadPhotosAsync(SelectedFolder);
            await PhotosTask;
            Report($"Took {queued.Count:N0} photo(s) out of the Outbox; they are in the Inbox again (or just in their folder).", queued.Select(p => p.Path));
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

    partial void OnIsPreparingUploadChanged(bool value)
    {
        OnPropertyChanged(nameof(IsUploadRunning));
        OnPropertyChanged(nameof(IsRunDialogVisible));
    }

    partial void OnIsReviewingUploadChanged(bool value)
    {
        CancelUploadCommand.NotifyCanExecuteChanged();
        NotifyOutboxCommands();
        OnPropertyChanged(nameof(IsRunDialogVisible));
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
            var failed = new ResultLog();
            failed.Note(StatusText);
            ShowRunReport(failed);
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

    /// <summary>The roots the queue runs to now: the folders on this computer photos wait to move into (the photo folders, and folders saved by older versions), and the Drive folder in the tree.</summary>
    private IEnumerable<(IStorageTarget Target, StorageRoot Root)> QueueRoots()
    {
        foreach (var rootId in Moves.Select(i => i.RootId).Distinct(PathUtil.Comparer))
        {
            yield return (_localTarget, LocalStorageTarget.RootFor(rootId));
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
        !IsBusy && !IsReadingDrive && !IsReviewingUpload && _outbox is not null &&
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

            if (plan.AlreadyThere.Count > 0 && target.Capabilities.Mode == TransferMode.Move)
            {
                ReviewNotes.Add($"{plan.AlreadyThere.Count:N0} photo(s) are not moved: their folder on this computer has a file with the same name and the same contents. " +
                                "Each goes to the trash instead (it can be restored from there), after both files are checked again right before.");
            }
            else if (plan.AlreadyThere.Count > 0)
            {
                ReviewNotes.Add($"{plan.AlreadyThere.Count:N0} photo(s) are skipped: {target.DisplayName} already has the same photo in the folder they were placed in. " +
                                "They are marked Uploaded.");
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
        var leaving = copies.Sum(p => p.Plan.ToSend.Count + p.Plan.Identical.Count +
                                      p.Plan.AlreadyThere.Count(i => string.Equals(i.FoundIn, i.Request.RelativeFolder, StringComparison.OrdinalIgnoreCase)));
        var afterwards = leaving > 0
            ? $"after the upload, each of the {leaving:N0} photo(s) {string.Join(" or ", copies.Select(c => c.Target.DisplayName))} confirms is moved to the trash " +
              "(not deleted: it can be restored from the trash), together with Inbox folders this leaves empty. A photo that changed since, " +
              "or that cannot be confirmed, is kept."
            : moves.Sum(p => p.Plan.AlreadyThere.Count) > 0 ? "only the photos already in their folder go to the trash (see above); nothing is deleted."
            : moveCount > 0 ? "nothing is deleted." : "nothing changes.";
        ReviewNotes.Add(moveCount > 0
            ? "On this computer: the photos to move are moved into their folders first. " + char.ToUpperInvariant(afterwards[0]) + afterwards[1..] // a new sentence
            : "On this computer: " + afterwards);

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
        Problems.Clear();
        OnPropertyChanged(nameof(HasProblems));
        StartRun();
        IsReviewingUpload = false; // after StartRun: the dialog stays open, now with the progress
        foreach (var (target, plan) in plans.Where(p => p.Target.Capabilities.Mode == TransferMode.Copy))
        {
            foreach (var problem in plan.Problems) // shown in the review; in the result too
            {
                ReportProblem(NotUploaded, problem.Request.LocalPath, problem.Reason,
                    $"{problem.Request.LocalPath}: not {Verb(target, past: true)}: {problem.Reason}");
            }
        }

        try
        {
            var moved = await RunMovesAsync(plans.Where(p => p.Target.Capabilities.Mode == TransferMode.Move).ToList());
            var copies = plans.Where(p => p.Target.Capabilities.Mode == TransferMode.Copy && p.Plan.ToSend.Count > 0).ToList();
            if (_runStopped)
            {
                // Stopped while moving: nothing is uploaded and nothing more leaves this computer.
                if (copies.Count > 0)
                {
                    StatusText = moved + " Nothing was uploaded.";
                    _run?.Note($"Stopped: {copies.Sum(c => c.Plan.ToSend.Count):N0} photo(s) were not uploaded; they are still waiting in the Outbox.");
                }

                OutboxChanged();
                ShowRunStep("Reading the folders again", stoppable: false);
                await LoadTreeAsync(SelectedFolder?.Path, keepStatus: true);
                await PhotosTask;
                await DriveTask;
                return;
            }

            if (copies.Count == 0)
            {
                // Nothing to send: photos Drive has already (in the folder they were placed in) are done, and leave this computer.
                foreach (var (_, plan) in plans.Where(p => p.Target.Capabilities.Mode == TransferMode.Copy))
                {
                    MarkAlreadyThere(plan);
                }

                IsBusy = true;
                if (await TrashUploadedAsync() is { Length: > 0 } trashed)
                {
                    StatusText = (moved.Length > 0 ? moved + " " : string.Empty) + trashed;
                }

                IsBusy = false;
                OutboxChanged();
                ShowRunStep("Reading the folders again", stoppable: false);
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
        finally
        {
            FinishRun("Ran the queue");
        }
    }

    /// <summary>Moves the planned photos into their folders on this computer; ones that cannot go stay queued. Returns what was done, for the status.</summary>
    private async Task<string> RunMovesAsync(List<(IStorageTarget Target, TransferPlan Plan)> plans)
    {
        if (_outbox is not { } outbox || plans.Sum(p => p.Plan.ToSend.Count + p.Plan.Problems.Count + p.Plan.AlreadyThere.Count) == 0)
        {
            return string.Empty;
        }

        IsBusy = true;
        var run = new CancellationTokenSource();
        _uploadRun = run;
        var total = plans.Sum(p => p.Plan.ToSend.Count);
        ShowRunStep($"Moving {total:N0} photo(s) into their folders on this computer", stoppable: true, total: total);
        var moved = new List<MovedFile>();
        var problems = new List<MoveProblem>();
        var notMoved = 0;
        var before = 0;
        var moving = true;
        foreach (var (target, plan) in plans)
        {
            problems.AddRange(plan.Problems.Select(p => new MoveProblem(p.Request.LocalPath, p.Reason)));
            var offset = before;
            var progress = new Progress<TransferProgress>(p =>
            {
                if (moving)
                {
                    ShowRunProgress(offset + p.DoneFiles + p.FailedFiles, total, p.CurrentFile);
                }
            });
            var report = await target.RunAsync(plan, progress, run.Token);
            var done = LocalStorageTarget.ToMoveReport(report);
            moved.AddRange(done.Moved);
            problems.AddRange(done.Problems);
            notMoved += report.NotStarted;
            before += plan.ToSend.Count;
            foreach (var file in done.Moved)
            {
                _run?.Count("Moved", $"Moved: {file.From} → {file.To}");
            }
        }

        moving = false;
        if (run.IsCancellationRequested)
        {
            _run?.Note($"Stopped: {notMoved:N0} photo(s) were not moved; they are still waiting in the Outbox.");
        }

        // Photos whose folder has the same photo already (same name and contents): to the trash, not moved.
        var duplicates = new List<string>();
        if (!run.IsCancellationRequested && plans.Sum(p => p.Plan.AlreadyThere.Count) is var same and > 0)
        {
            ShowRunStep($"Moving {same:N0} photo(s) already in their folder to the trash", stoppable: false);
            foreach (var (target, plan) in plans.Where(p => p.Plan.AlreadyThere.Count > 0))
            {
                if (target is not LocalStorageTarget local)
                {
                    continue;
                }

                var report = await local.TrashAlreadyThereAsync(plan, CancellationToken.None);
                duplicates.AddRange(report.Trashed);
                problems.AddRange(report.Problems);
                foreach (var file in report.Trashed)
                {
                    _run?.Count("Already in their folder", $"Already in its folder (same name and contents), moved to the trash: {file}");
                }
            }
        }

        outbox.Remove(moved.Select(m => m.From).Concat(duplicates));
        foreach (var problem in problems)
        {
            ReportProblem(NotMoved, problem.Path, problem.Reason, $"{problem.Path}: {problem.Reason}");
        }

        if (Inbox is { } inbox)
        {
            await TrashEmptiedInboxFoldersAsync(inbox, moved.Select(m => m.From).Concat(duplicates).Where(IsInInboxOnly));
        }

        var text = $"Moved {moved.Count:N0} photo(s) into their folders." +
                   (duplicates.Count > 0 ? $" {duplicates.Count:N0} were already in their folder (same name and contents) and went to the trash." : string.Empty) +
                   (problems.Count > 0 ? $" {problems.Count:N0} could not be moved and stay in the Outbox; see Problems." : string.Empty) +
                   (notMoved > 0 ? $" Stopped: {notMoved:N0} were not moved and stay in the Outbox." : string.Empty);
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
        ShowRunStep($"Uploading {plan.ToSend.Count:N0} photo(s) to {plan.Root.DisplayPath}", stoppable: true, pause: true);
        UploadProgressMaximum = Math.Max(1, plan.BytesToSend);
        UploadProgressValue = 0;
        UploadProgressText = $"Uploading {plan.ToSend.Count:N0} photo(s)…";
        try
        {
            var progress = new Progress<TransferProgress>(ShowUploadProgress);
            var report = await Task.Run(() => target.RunAsync(plan, progress, run.Token));
            foreach (var failed in report.Outcomes.Where(o => o.Status == TransferStatus.Failed))
            {
                ReportProblem(NotUploaded, failed.Item.Request.LocalPath, failed.Reason ?? "Unknown reason",
                    $"{failed.Item.Request.LocalPath}: not {Verb(target, past: true)}: {failed.Reason}");
            }

            // Copied, and identical waiting photos with them: their contents are in the target now.
            var copied = report.Outcomes.Where(o => o is { Status: TransferStatus.Done, Hash: not null }).ToList();
            var hashes = copied.Select(o => o.Hash!.Value).ToHashSet();
            var identical = plan.Identical.Where(i => i.Hash is { } h && hashes.Contains(h)).ToList();
            outbox.MarkDone(copied.Select(o => (o.Item.Request.LocalPath, o.Hash!.Value))
                .Concat(identical.Select(i => (i.Request.LocalPath, i.Hash!.Value))));
            foreach (var outcome in copied)
            {
                _run?.Count("Uploaded", $"Uploaded: {outcome.Item.Request.LocalPath} → {outcome.Destination ?? DriveFolderName(outcome.Item.Request.RelativeFolder)}");
            }

            foreach (var item in identical)
            {
                _run?.Count("Already in Google Drive", $"Not uploaded again (identical to an uploaded photo): {item.Request.LocalPath}");
            }

            if (report.WasCanceled)
            {
                _run?.Note($"Paused: {report.NotStarted:N0} photo(s) are not uploaded yet. Resume upload continues them, also after restarting PhotoSift.");
            }
            else if (report.StopReason is { } stopped)
            {
                _run?.Note($"The upload stopped: {stopped}");
            }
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
            _run?.Note($"{StatusText} The photos not uploaded are still waiting in the Outbox.");
        }
        finally
        {
            IsUploading = false;
            IsBusy = false;
            _drive?.SetBusy?.Invoke(false);
            UploadProgressText = string.Empty;
            UploadCurrentFile = string.Empty;
        }

        MarkAlreadyThere(plan);
        IsBusy = true; // the uploaded photos leave this computer: nothing else meanwhile
        try
        {
            if (await TrashUploadedAsync() is { Length: > 0 } trashed)
            {
                StatusText += " " + trashed;
            }
        }
        finally
        {
            IsBusy = false;
        }

        ShowRunStep("Reading the folders again", stoppable: false);
        await LoadTreeAsync(SelectedFolder?.Path, keepStatus: true, readDrive: true); // the moved photos, and what the target has now
        await DriveTask;
        OutboxChanged();
        PhotosTask = LoadPhotosAsync(SelectedFolder);
        await PhotosTask;
    }

    private bool CanStartUpload() => IsReviewingUpload && _reviewPlans.Any(p => p.Plan.ToSend.Count > 0 || p.Plan.Problems.Count > 0 ||
        p.Plan.AlreadyThere.Any(i => string.Equals(i.FoundIn, i.Request.RelativeFolder, StringComparison.OrdinalIgnoreCase)));

    /// <summary>
    /// Photos skipped because the target has their contents: done when it has them in the very folder they were placed
    /// in (as read from the target for the plan, right before the run).
    /// </summary>
    private void MarkAlreadyThere(TransferPlan plan)
    {
        var there = plan.AlreadyThere
            .Where(i => i.Hash is not null && string.Equals(i.FoundIn, i.Request.RelativeFolder, StringComparison.OrdinalIgnoreCase))
            .ToList();
        _outbox?.MarkDone(there.Select(i => (i.Request.LocalPath, i.Hash!.Value)));
        foreach (var item in there)
        {
            _run?.Count("Already in Google Drive", $"Already in {plan.Root.DisplayPath}, in its folder (not uploaded again): {item.Request.LocalPath}");
        }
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
        Problems.Clear();
        OnPropertyChanged(nameof(HasProblems));
        _run = new ResultLog(); // problems found while preparing are in the result too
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
                ReportProblem(NotUploaded, problem.Request.LocalPath, problem.Reason, $"{problem.Request.LocalPath}: {problem.Reason}");
            }
        }
        catch (OperationCanceledException) when (run.IsCancellationRequested)
        {
            StatusText = "The upload is still paused.";
            _run = null;
            IsBusy = false;
            IsPreparingUpload = false;
            return;
        }
        catch (Exception ex) when (ex is StorageException or IOException or UnauthorizedAccessException)
        {
            StatusText = $"The upload could not be resumed: {ex.Message}";
            var failed = _run ?? new ResultLog();
            _run = null;
            failed.Note($"{StatusText} The upload is still paused.");
            IsBusy = false;
            RecordRun("Resumed the upload", failed);
            ShowRunReport(failed); // before the preparing ends, so the dialog stays open
            IsPreparingUpload = false;
            return;
        }
        finally
        {
            UploadProgressText = string.Empty;
        }

        StartRun();
        IsPreparingUpload = false;
        try
        {
            await RunCopyAsync(target, plan);
        }
        finally
        {
            FinishRun("Resumed the upload");
        }
    }

    private bool CanResumeUpload() => !IsBusy && !IsReadingDrive && !IsReviewingUpload && HasPausedUpload && CanSendUploads;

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
        if (IsRunningQueue)
        {
            _runStopped |= !IsUploading; // Stop ends the run; Pause only pauses the upload
            IsRunStoppable = false;
            RunStepText += IsUploading ? " · pausing…" : " · stopping after the current photo…";
        }
    }

    private bool CanCancelUpload() => IsReviewingUpload || IsUploading || IsPreparingUpload || IsRunningQueue && IsRunStoppable;

    // ---- The run dialog --------------------------------------------------------------------

    /// <summary>
    /// The queue runs after Run in the review (or Resume upload): the moves on this computer, the uploads, then the
    /// uploaded photos to the trash. The dialog shows each step with its progress and Stop (Pause while uploading).
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsRunDialogVisible))]
    [NotifyCanExecuteChangedFor(nameof(CancelUploadCommand))]
    public partial bool IsRunningQueue { get; private set; }

    /// <summary>"Uploading 12 photo(s) to Google Drive / Photos".</summary>
    [ObservableProperty]
    public partial string RunStepText { get; private set; } = string.Empty;

    /// <summary>The step can be stopped now (Stop, or Pause while uploading).</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CancelUploadCommand))]
    public partial bool IsRunStoppable { get; private set; }

    /// <summary>"Stop", or "Pause" while uploading (Resume upload continues).</summary>
    [ObservableProperty]
    public partial string RunStopText { get; private set; } = "Stop";

    /// <summary>The step's progress, in photos (bytes while uploading: see <see cref="UploadProgressValue"/>).</summary>
    [ObservableProperty]
    public partial bool IsRunProgressIndeterminate { get; private set; }

    /// <summary>The result of the run: the summary and the log; Close closes it.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsRunDialogVisible))]
    public partial bool IsShowingRunReport { get; private set; }

    /// <summary>The key results: "Moved 12 · Uploaded 40 · Moved to the trash 38 · Problems 2".</summary>
    [ObservableProperty]
    public partial string RunReportSummary { get; private set; } = string.Empty;

    /// <summary>What the window says as it is: paused, stopped, failed.</summary>
    public ObservableCollection<string> RunReportNotes { get; } = [];

    /// <summary>The problems by kind (not file by file): how many, why, where they are now.</summary>
    public ObservableCollection<ProblemGroup> RunReportProblems { get; } = [];

    /// <summary>The run file by file, with full paths: what Copy log copies.</summary>
    [ObservableProperty]
    public partial string RunReportLog { get; private set; } = string.Empty;

    /// <summary>The result names photos still in the Outbox (problems, or a stop): Show the Outbox goes there.</summary>
    [ObservableProperty]
    public partial bool CanShowOutboxFromReport { get; private set; }

    // ---- The kinds of problem a run reports (the same text for 1 photo or 3,000) ----------

    private static readonly ProblemKind NotMoved = new(n => $"{n:N0} photo(s) could not be moved",
        "They are still waiting in the Outbox. Run the queue again to try again.");

    private static readonly ProblemKind NotUploaded = new(n => $"{n:N0} photo(s) could not be uploaded",
        "They are still waiting in the Outbox. Run the queue again to try again.");

    private static readonly ProblemKind KeptOnComputer = new(n => $"{n:N0} uploaded photo(s) were kept on this computer",
        "They are in the Outbox as ✓ Uploaded. The next run checks them again; Clear uploaded keeps them on this computer.");

    private static readonly ProblemKind EmptyFoldersKept = new(n => $"{n:N0} folder(s) left empty were not moved to the trash",
        "They are still there, empty. No photo is affected.");

    /// <summary>A problem in the Problems list, and in the run's result by its kind.</summary>
    private void ReportProblem(ProblemKind kind, string? path, string reason, string problemsText)
    {
        AddProblem(problemsText);
        _run?.Problem(kind, path, reason);
    }

    /// <summary>The dialog over the window: preparing, the review, the run, or its result.</summary>
    public bool IsRunDialogVisible => IsPreparingUpload || IsReviewingUpload || IsRunningQueue || IsShowingRunReport;

    // What the run did, for its result; problems found while it runs are in it too.
    private ResultLog? _run;

    // Stop was clicked (not Pause): the steps after are not started.
    private bool _runStopped;

    private void StartRun()
    {
        _run ??= new ResultLog(); // a resumed upload keeps what was found while preparing
        _runStopped = false;
        IsShowingRunReport = false;
        IsRunningQueue = true;
    }

    private void FinishRun(string what)
    {
        var run = _run ?? new ResultLog();
        _run = null;
        RecordRun(what, run);
        ShowRunReport(run);
        IsRunningQueue = false;
    }

    /// <summary>A run in the History: its key results and notes, and its log file by file.</summary>
    private void RecordRun(string what, ResultLog run) =>
        Record(string.Join(" ", [$"{what}: {run.KeyResults("nothing was moved, uploaded or moved to the trash")}.", .. run.Notes]),
            run.LogText.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

    private void ShowRunReport(ResultLog run)
    {
        RunReportSummary = run.KeyResults("Nothing was moved, uploaded or moved to the trash.");
        RunReportNotes.Clear();
        foreach (var note in run.Notes)
        {
            RunReportNotes.Add(note);
        }

        RunReportProblems.Clear();
        foreach (var group in run.Groups())
        {
            RunReportProblems.Add(group);
        }

        RunReportLog = run.LogText;
        CanShowOutboxFromReport = OutboxFolder is not null && (run.ProblemCount > 0 || run.Notes.Count > 0);
        IsShowingRunReport = true;
    }

    /// <summary>Show the Outbox in the result: closes it and opens the Outbox, where the photos it names are.</summary>
    [RelayCommand]
    private void ShowOutboxFromReport()
    {
        IsShowingRunReport = false;
        if (OutboxFolder is { } outbox)
        {
            SelectedFolder = outbox;
        }
    }

    /// <summary>Shows a step of the run; with <paramref name="total"/>, its progress in photos, else (or while uploading) set by the step.</summary>
    private void ShowRunStep(string text, bool stoppable, int? total = null, bool pause = false)
    {
        RunStepText = text;
        RunStopText = pause ? "Pause" : "Stop";
        IsRunStoppable = stoppable;
        UploadCurrentFile = string.Empty;
        UploadProgressText = string.Empty;
        IsRunProgressIndeterminate = !pause && total is null;
        if (total is { } count)
        {
            ShowRunProgress(0, count, null);
        }
    }

    private void ShowRunProgress(int done, int total, string? currentFile)
    {
        UploadProgressMaximum = Math.Max(1, total);
        UploadProgressValue = done;
        UploadProgressText = $"{done:N0} of {total:N0} photo(s)";
        UploadCurrentFile = currentFile ?? string.Empty;
    }

    [RelayCommand]
    private void CloseRunReport() => IsShowingRunReport = false;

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

    /// <summary>The Outbox is shown and has uploaded photos (ones kept on this computer after the upload).</summary>
    public bool HasUploaded => SelectedFolder is { IsOutbox: true } && UploadedItems.Count > 0;

    /// <summary>
    /// After an upload (approved in the review, which says so): moves the uploaded photos on this computer to the trash,
    /// never deleting them. Each is read and hashed again and must have the contents the target confirmed, and the
    /// target is asked again that it has them; others are kept (marked Uploaded) and listed under Problems. Inbox
    /// folders this left empty go to the trash too. Returns what was done, for the status.
    /// </summary>
    private async Task<string> TrashUploadedAsync()
    {
        if (_outbox is not { } outbox || _drive?.Target is not { } target || DriveStorageRoot is not { } root || UploadedItems.Count == 0)
        {
            return string.Empty;
        }

        var kept = 0;
        var run = new CancellationTokenSource();
        _uploadRun = run;
        var items = UploadedItems.ToList();
        ShowRunStep($"Moving {items.Count:N0} uploaded photo(s) on this computer to the trash", stoppable: true, total: items.Count);
        var stopped = 0;
        try
        {
            var verified = new List<ShownFile>();
            foreach (var (item, index) in items.Select((item, index) => (item, index)))
            {
                if (run.IsCancellationRequested)
                {
                    stopped = items.Count - index; // kept, marked Uploaded: nothing is lost
                    break;
                }

                ShowRunProgress(index, items.Count, item.LocalPath);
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
                    ReportProblem(KeptOnComputer, file.FullName, $"Could not be read again ({ex.Message})",
                        $"{file.FullName}: uploaded, but it could not be read again ({ex.Message}), so it is kept on this computer.");
                    kept++;
                    continue;
                }

                if (item.Hash is not { } confirmed || !confirmed.Equals(now))
                {
                    ReportProblem(KeptOnComputer, file.FullName, "Changed since the upload",
                        $"{file.FullName}: uploaded, but it changed since the upload, so it is kept on this computer.");
                    kept++;
                    continue;
                }

                if (await target.VerifyStillThereAsync(root, item.RelativeFolder, now, CancellationToken.None) is { } why)
                {
                    ReportProblem(KeptOnComputer, file.FullName, why, $"{file.FullName}: {why} It is kept on this computer.");
                    kept++;
                    continue;
                }

                verified.Add(new ShownFile(file.FullName, file.Length, file.LastWriteTimeUtc));
            }

            var report = await _sorter.MoveFilesToTrashAsync(verified);
            outbox.Remove(report.Trashed);
            foreach (var path in report.Trashed)
            {
                _run?.Count("Moved to the trash", $"Moved to the trash on this computer: {path}");
            }

            if (stopped > 0)
            {
                _run?.Note($"Stopped: {stopped:N0} uploaded photo(s) were not checked and stay on this computer (in the Outbox, as ✓ Uploaded).");
            }
            foreach (var problem in report.Problems)
            {
                ReportProblem(KeptOnComputer, problem.Path, $"Not moved to the trash: {problem.Reason}",
                    $"{problem.Path}: uploaded, but not moved to the trash: {problem.Reason}");
                kept++;
            }

            if (Inbox is { } inbox)
            {
                await TrashEmptiedInboxFoldersAsync(inbox, report.Trashed.Where(IsInInboxOnly));
            }

            await TrashEmptiedPhotoFolderFoldersAsync(report.Trashed.Where(f => !IsInInboxOnly(f)));

            return $"Moved {report.Trashed.Count:N0} uploaded photo(s) on this computer to the trash (they can be restored from there)." +
                   (kept > 0 ? $" {kept:N0} were kept on this computer; see Problems." : string.Empty) +
                   (stopped > 0 ? $" Stopped: {stopped:N0} were not checked and stay on this computer." : string.Empty);
        }
        catch (Exception ex) when (ex is StorageException or IOException or UnauthorizedAccessException or HttpRequestException)
        {
            var text = $"The uploaded photos could not be moved to the trash, so they are kept on this computer: {ex.Message}";
            _run?.Note($"{text} They are in the Outbox as ✓ Uploaded.");
            return text;
        }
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
        if (Inbox is { } inbox)
        {
            inbox.PhotoCount = UnplacedInboxFiles(inbox.Path).Count;
        }

        Report($"Cleared {uploaded.Count:N0} uploaded photo(s) from the Outbox. They stay on this computer.", uploaded);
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
        EmptyOutboxQuestion = $"Start over: {waiting:N0} photo(s) waiting and {uploaded:N0} uploaded are taken out, " +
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
        OutboxChanged();
        if (Inbox is { } inbox)
        {
            inbox.PhotoCount = UnplacedInboxFiles(inbox.Path).Count;
        }

        Report($"Emptied the Outbox: {count:N0} photo(s) taken out. Nothing on this computer or in Google Drive was changed.");
        PhotosTask = LoadPhotosAsync(SelectedFolder);
        await PhotosTask;
        await UpdateDriveStatusAsync();
    }
}
