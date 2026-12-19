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
/// (a photo is sorted once) and show in their folder as placeholders. Run queue asks once first, then moves the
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

    /// <summary>Run the queue now: closes the question and asks whether to run the queue (PhotoSift stays open).</summary>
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
        ToggleKeepPhotosCommand.NotifyCanExecuteChanged();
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
        var copies = moves.Count(KeepsOriginal);
        if (moves.Count - copies > 0)
        {
            parts.Add($"move {moves.Count - copies:N0}");
        }

        if (copies > 0)
        {
            parts.Add($"copy {copies:N0}");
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

    // ---- The question, then the run -------------------------------------------------------

    /// <summary>The question before the queue runs is open; nothing is moved or sent before Run in it.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(StartUploadCommand))]
    public partial bool IsReviewingUpload { get; private set; }

    /// <summary>"Move 12 photo(s) on this computer and upload 40 (186 MB) to Google Drive / Photos?"</summary>
    [ObservableProperty]
    public partial string ReviewTitle { get; private set; } = string.Empty;

    /// <summary>Per folder: "Upload to 2024 / Summer (Google Drive) · 3 photo(s) (12 MB)", "· new folder in Google Drive" for planned ones.</summary>
    public ObservableCollection<string> ReviewFolders { get; } = [];

    /// <summary>"Show the folders (5)": the folder list in the question, collapsed.</summary>
    [ObservableProperty]
    public partial string ReviewFoldersHeader { get; private set; } = string.Empty;

    /// <summary>What running does, with the counts: moved, uploaded, up to how many go to the trash, what cannot go now.</summary>
    public ObservableCollection<string> ReviewNotes { get; } = [];

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CancelUploadCommand))]
    public partial bool IsUploading { get; private set; }

    /// <summary>"3 of 12 files left · 20 MB of 48 MB · 2.1 MB/s · about 1 min left": the step running now.</summary>
    [ObservableProperty]
    public partial string UploadProgressText { get; private set; } = string.Empty;

    [ObservableProperty]
    public partial string UploadCurrentFile { get; private set; } = string.Empty;

    [ObservableProperty]
    public partial double UploadProgressValue { get; private set; }

    [ObservableProperty]
    public partial double UploadProgressMaximum { get; private set; } = 1;

    // The step running now shows the progress in its row.
    partial void OnUploadProgressTextChanged(string value) => _activeStep?.ProgressText = value;

    partial void OnUploadCurrentFileChanged(string value) => _activeStep?.CurrentFile = value;

    partial void OnUploadProgressValueChanged(double value) => _activeStep?.ProgressValue = value;

    partial void OnUploadProgressMaximumChanged(double value) => _activeStep?.ProgressMaximum = value;

    partial void OnIsRunProgressIndeterminateChanged(bool value) => _activeStep?.IsIndeterminate = value;

    partial void OnIsReviewingUploadChanged(bool value)
    {
        CancelUploadCommand.NotifyCanExecuteChanged();
        NotifyOutboxCommands();
        OnPropertyChanged(nameof(IsRunDialogVisible));
    }

    /// <summary>
    /// Run queue: the one question, at once, with the counts from the Outbox (nothing is read yet): what is moved, what
    /// is uploaded, and that the uploaded photos then go to the trash on this computer (up to how many). Run in it is
    /// the confirmation; the queue then runs to the end by itself, the checks first.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanReviewUpload))]
    private Task ReviewUploadAsync()
    {
        if (_outbox is null)
        {
            return Task.CompletedTask;
        }

        var moves = Moves;
        var uploads = CanSendUploads ? Uploads : [];
        var uploaded = CanSendUploads ? UploadedItems : [];
        ReviewFolders.Clear();
        ReviewNotes.Clear();
        var planned = PlannedDriveFolders.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var folder in moves.GroupBy(i => (Folder: Outbox.LocalFolderOf(i), Copy: KeepsOriginal(i)))
                     .Select(g => (Name: LocalFolderName(g.Key.Folder), g.Key.Copy, Count: g.Count()))
                     .OrderBy(g => g.Name, StringComparer.CurrentCultureIgnoreCase).ThenBy(g => g.Copy))
        {
            ReviewFolders.Add($"{(folder.Copy ? "Copy" : "Move")} to {folder.Name} (this computer) · {folder.Count:N0} photo(s)");
        }

        foreach (var folder in uploads.GroupBy(i => i.RelativeFolder, StringComparer.OrdinalIgnoreCase)
                     .Select(g => (Name: DriveFolderName(g.Key), Key: g.Key, Items: g.ToList()))
                     .OrderBy(g => g.Name, StringComparer.CurrentCultureIgnoreCase))
        {
            ReviewFolders.Add($"Upload to {folder.Name} (Google Drive) · {folder.Items.Count:N0} photo(s) ({Formatting.FileSize(SizeOf(folder.Items))})" +
                              (planned.Contains(folder.Key) ? " · new folder in Google Drive" : string.Empty));
        }

        ReviewFoldersHeader = $"Show the folders ({ReviewFolders.Count:N0})";
        var parts = new List<string>();
        var copying = moves.Where(KeepsOriginal).ToList();
        var moving = moves.Count - copying.Count;
        if (moving > 0)
        {
            parts.Add($"move {moving:N0} photo(s) on this computer");
            ReviewNotes.Add($"{moving:N0} photo(s) are moved into their folders on this computer. One whose folder already has a file " +
                            "with the same name and contents goes to the trash instead, after both are checked again right before.");
        }

        if (copying.Count > 0)
        {
            parts.Add($"copy {copying.Count:N0} photo(s) on this computer");
            ReviewNotes.Add($"{copying.Count:N0} photo(s) are copied into their folders on this computer, and also stay where they are: " +
                            $"{KeepingNames(copying)} {KeepVerb(copying)} its photos. One whose folder already has the same photo is not copied.");
        }

        if (uploads.Count > 0)
        {
            parts.Add($"upload {uploads.Count:N0} ({Formatting.FileSize(SizeOf(uploads))}) to {DriveStorageRoot!.DisplayPath}");
            ReviewNotes.Add($"{uploads.Count:N0} photo(s) ({Formatting.FileSize(SizeOf(uploads))}) are uploaded to {DriveStorageRoot!.DisplayPath}, " +
                            "each to the folder it was placed in. Photos Google Drive has there already are not uploaded again.");
        }

        var staying = uploads.Concat(uploaded).Where(KeepsOriginal).ToList();
        if (uploads.Count + uploaded.Count - staying.Count is var leaving and > 0)
        {
            ReviewNotes.Add($"Up to {leaving:N0} uploaded photo(s) then go to the trash on this computer: each only when Google Drive confirms it " +
                            "has it and it is unchanged since. Not deleted: they can be restored from the trash.");
        }

        if (staying.Count > 0)
        {
            ReviewNotes.Add($"{staying.Count:N0} uploaded photo(s) stay on this computer: {KeepingNames(staying)} {KeepVerb(staying)} its photos.");
        }

        if (Uploads.Count > 0 && !CanSendUploads)
        {
            var why = _drive?.Target is { } target && DriveStorageRoot is { } root ? target.UnavailableReason(root) : null;
            ReviewNotes.Add($"{Uploads.Count:N0} photo(s) for Google Drive are not uploaded now: {why ?? UploadNote}");
        }

        ReviewNotes.Add((uploads.Count > 0 ? "Nothing in Google Drive is changed or deleted. " : string.Empty) +
                        "Once started, the queue runs to the end by itself; you can stop it (pause it while uploading).");
        ReviewTitle = parts.Count > 0 ? char.ToUpperInvariant(parts[0][0]) + string.Join(", and ", parts)[1..] + "?" : "Run the queue?";
        IsBusy = true; // nothing else meanwhile: the queue stays as asked about
        IsReviewingUpload = true;
        return Task.CompletedTask;
    }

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

    /// <summary>A folder below a root, for people: on this computer its path in the tree, elsewhere "2024 / Summer".</summary>
    private string FolderName(IStorageTarget target, StorageRoot root, string relativeFolder) =>
        target.Capabilities.Mode == TransferMode.Move
            ? LocalFolderName(Outbox.LocalFolderOf(new OutboxItem(string.Empty, target.Id, root.RootId, relativeFolder)))
            : DriveFolderName(relativeFolder);

    private bool CanReviewUpload() =>
        !IsBusy && !IsReadingDrive && !IsReviewingUpload && _outbox is not null &&
        (Moves.Count > 0 || Uploads.Count > 0 && CanSendUploads);

    /// <summary>
    /// Run in the question: runs the queue to the end, step by step: checking the photos (and what Drive has), the
    /// moves on this computer, the uploads (with Pause), the uploaded photos to the trash, and reading the folders again.
    /// What the checks find (problems too) does not stop it; it is in the result.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanStartUpload))]
    private async Task StartUploadAsync()
    {
        if (_outbox is not { } outbox)
        {
            return;
        }

        Problems.Clear();
        OnPropertyChanged(nameof(HasProblems));
        var sending = CanSendUploads;
        var uploads = sending ? Uploads.Count : 0;
        var keptCopies = Moves.Count(KeepsOriginal);
        var leaving = sending ? Uploads.Concat(UploadedItems).Count(i => !KeepsOriginal(i)) : 0;
        SetUpSteps(
            (RunStepKind.Check, uploads > 0 ? "Check the photos and what Google Drive has" : "Check the photos", string.Empty),
            Moves.Count > 0 ? (RunStepKind.Move, MoveStepTitle(Moves.Count - keptCopies, keptCopies), string.Empty) : null,
            uploads > 0 ? (RunStepKind.Upload, $"Upload {uploads:N0} photo(s) to {DriveStorageRoot!.DisplayPath}", Formatting.FileSize(SizeOf(Uploads))) : null,
            leaving > 0
                ? (RunStepKind.Trash, "Check again, then move the uploaded photos on this computer to the trash", $"up to {leaving:N0}")
                : null,
            (RunStepKind.Read, "Read the folders again", string.Empty));
        StartRun();
        IsReviewingUpload = false; // after StartRun: the dialog stays open, now with the steps
        if (Uploads.Count > 0 && !sending)
        {
            _run?.Info($"{Uploads.Count:N0} photo(s) for Google Drive were not uploaded now: {UploadNote}");
        }

        try
        {
            var plans = await CheckQueueAsync(outbox);
            if (plans is null)
            {
                return; // stopped, or the checks failed: nothing was moved or sent
            }

            foreach (var (target, plan) in plans.Where(p => p.Target.Capabilities.Mode == TransferMode.Copy))
            {
                foreach (var problem in plan.Problems)
                {
                    ReportProblem(NotUploaded, problem.Request.LocalPath, problem.Reason,
                        $"{problem.Request.LocalPath}: not {Verb(target, past: true)}: {problem.Reason}");
                }
            }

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

                SkipWaitingSteps(but: RunStepKind.Read);
                OutboxChanged();
                await ReadFoldersAgainAsync();
                return;
            }

            if (copies.Count == 0)
            {
                // Nothing to send: photos Drive has already (in the folder they were placed in) are done, and leave this computer.
                foreach (var (_, plan) in plans.Where(p => p.Target.Capabilities.Mode == TransferMode.Copy))
                {
                    MarkAlreadyThere(plan);
                }

                EndStep(RunStepKind.Upload, "nothing to upload: Google Drive has them");
                IsBusy = true;
                if (await TrashUploadedAsync() is { Length: > 0 } trashed)
                {
                    StatusText = (moved.Length > 0 ? moved + " " : string.Empty) + trashed;
                }

                IsBusy = false;
                OutboxChanged();
                await ReadFoldersAgainAsync();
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

    /// <summary>
    /// The run's first step: each target works out what it would do (reading what it needs, e.g. the Drive folder, and
    /// hashing the photos it compares). What it finds goes in the result. Null when stopped or failed: nothing changed.
    /// </summary>
    private async Task<List<(IStorageTarget Target, TransferPlan Plan)>?> CheckQueueAsync(Outbox outbox)
    {
        var run = new CancellationTokenSource();
        _uploadRun = run;
        IsBusy = true;
        BeginStep(RunStepKind.Check, "Checking the photos", stoppable: true);
        var plans = new List<(IStorageTarget Target, TransferPlan Plan)>();
        try
        {
            var status = new Progress<string>(text =>
            {
                if (_activeStep?.Kind == RunStepKind.Check)
                {
                    UploadProgressText = text;
                }
            });
            foreach (var (target, root) in QueueRoots())
            {
                var waiting = outbox.WaitingFor(root);
                if (waiting.Count == 0 || target.UnavailableReason(root) is not null)
                {
                    continue;
                }

                var requests = waiting.Select(i => new TransferRequest(i.LocalPath, i.RelativeFolder, i.Approved, KeepsOriginal(i))).ToList();
                var plan = await Task.Run(() => target.PlanAsync(root, requests, status, run.Token), run.Token);
                plans.Add((target, plan));
                TellWhatTheCheckFound(target, plan);
            }
        }
        catch (OperationCanceledException) when (run.IsCancellationRequested)
        {
            StatusText = "Stopped. Nothing was moved or sent.";
            _run?.Note("Stopped while checking: nothing was moved or sent; everything is still in the Outbox.");
            EndStep(RunStepKind.Check, "stopped", problems: true);
            SkipWaitingSteps();
            IsBusy = false;
            return null;
        }
        catch (Exception ex) when (ex is StorageException or IOException or UnauthorizedAccessException)
        {
            StatusText = $"The queue could not be checked: {ex.Message}";
            _run?.Note($"{StatusText} Nothing was moved or sent; everything is still in the Outbox.");
            EndStep(RunStepKind.Check, "failed", problems: true);
            SkipWaitingSteps();
            IsBusy = false;
            return null;
        }

        var checkedCount = plans.Sum(p => p.Plan.ToSend.Count + p.Plan.AlreadyThere.Count + p.Plan.Identical.Count + p.Plan.Problems.Count);
        var problems = plans.Sum(p => p.Plan.Problems.Count);
        EndStep(RunStepKind.Check, $"{checkedCount:N0} checked" + (problems > 0 ? $" · {problems:N0} cannot go" : string.Empty), problems > 0);
        if (Step(RunStepKind.Move) is { } move)
        {
            var toSend = plans.Where(p => p.Target.Capabilities.Mode == TransferMode.Move).SelectMany(p => p.Plan.ToSend).ToList();
            var copying = toSend.Count(i => i.Request.KeepOriginal);
            move.Title = MoveStepTitle(toSend.Count - copying, copying);
        }

        var sendCount = plans.Where(p => p.Target.Capabilities.Mode == TransferMode.Copy).Sum(p => p.Plan.ToSend.Count);
        if (Step(RunStepKind.Upload) is { } upload)
        {
            upload.Title = $"Upload {sendCount:N0} photo(s) to {DriveStorageRoot?.DisplayPath}";
            upload.Detail = Formatting.FileSize(plans.Where(p => p.Target.Capabilities.Mode == TransferMode.Copy).Sum(p => p.Plan.BytesToSend));
        }

        return plans;
    }

    /// <summary>What the check found that needs nothing done, for the result: new Drive folders, photos already there, duplicates.</summary>
    private void TellWhatTheCheckFound(IStorageTarget target, TransferPlan plan)
    {
        if (plan.FoldersToCreate.Count > 0)
        {
            _run?.Info($"These folders are created in {target.DisplayName}: " +
                       $"{string.Join(", ", plan.FoldersToCreate.Order(StringComparer.CurrentCultureIgnoreCase).Select(f => FolderName(target, plan.Root, f)))}.");
        }

        if (plan.AlreadyThere.Count > 0 && target.Capabilities.Mode == TransferMode.Move)
        {
            if (plan.AlreadyThere.Count(i => !i.Request.KeepOriginal) is var trashed and > 0)
            {
                _run?.Info($"{trashed:N0} photo(s) were not moved: their folder on this computer has a file with the same name and the same contents. " +
                           "Each went to the trash instead (it can be restored from there), after both files were checked again right before.");
            }

            if (plan.AlreadyThere.Count(i => i.Request.KeepOriginal) is var kept and > 0)
            {
                _run?.Info($"{kept:N0} photo(s) were not copied: their folder on this computer has a file with the same name and the same contents. " +
                           "They stay where they are.");
            }
        }
        else if (plan.AlreadyThere.Count > 0)
        {
            _run?.Info($"{plan.AlreadyThere.Count:N0} photo(s) were skipped: {target.DisplayName} already has the same photo in the folder they were placed in. " +
                       "They count as uploaded.");
        }

        if (plan.Identical.Count > 0)
        {
            _run?.Info($"{plan.Identical.Count:N0} photo(s) were identical to another waiting photo; only one copy was uploaded.");
        }

        if (plan.ToSend.Count(i => i.Resume is not null) is var resumed and > 0)
        {
            _run?.Info($"{resumed:N0} interrupted upload(s) continued where they stopped.");
        }
    }

    /// <summary>The run's last step: the tree, the photos shown and the Drive folder are read again.</summary>
    private async Task ReadFoldersAgainAsync()
    {
        BeginStep(RunStepKind.Read, "Reading the folders again", stoppable: false);
        await LoadTreeAsync(SelectedFolder?.Path, keepStatus: true);
        await PhotosTask;
        await DriveTask;
        EndStep(RunStepKind.Read, string.Empty);
    }

    /// <summary>Moves the planned photos into their folders on this computer; ones that cannot go stay queued. Returns what was done, for the status.</summary>
    private async Task<string> RunMovesAsync(List<(IStorageTarget Target, TransferPlan Plan)> plans)
    {
        if (_outbox is not { } outbox || plans.Sum(p => p.Plan.ToSend.Count + p.Plan.Problems.Count + p.Plan.AlreadyThere.Count) == 0)
        {
            EndStep(RunStepKind.Move, "nothing to move");
            return string.Empty;
        }

        IsBusy = true;
        var run = new CancellationTokenSource();
        _uploadRun = run;
        var total = plans.Sum(p => p.Plan.ToSend.Count);
        var keep = plans.SelectMany(p => p.Plan.ToSend.Concat(p.Plan.AlreadyThere)).Where(i => i.Request.KeepOriginal)
            .Select(i => i.Request.LocalPath).ToHashSet(PathUtil.Comparer);
        var copyCount = plans.Sum(p => p.Plan.ToSend.Count(i => i.Request.KeepOriginal));
        BeginStep(RunStepKind.Move, MoveStepText(total - copyCount, copyCount), stoppable: true, total: total);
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
                if (keep.Contains(file.From))
                {
                    _run?.Count("Copied", $"Copied (the original stays): {file.From} → {file.To}");
                }
                else
                {
                    _run?.Count("Moved", $"Moved: {file.From} → {file.To}");
                }
            }
        }

        moving = false;
        if (run.IsCancellationRequested)
        {
            _run?.Note($"Stopped: {notMoved:N0} photo(s) were not moved; they are still waiting in the Outbox.");
        }

        // Photos whose folder has the same photo already (same name and contents): to the trash, not moved.
        var duplicates = new List<string>();
        var notCopied = plans.SelectMany(p => p.Plan.AlreadyThere).Where(i => i.Request.KeepOriginal).Select(i => i.Request.LocalPath).ToList();
        foreach (var file in notCopied)
        {
            _run?.Count("Already in their folder", $"Already in its folder (same name and contents), not copied; it stays where it is: {file}");
        }

        if (!run.IsCancellationRequested && plans.Sum(p => p.Plan.AlreadyThere.Count(i => !i.Request.KeepOriginal)) is var same and > 0)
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

        outbox.Remove(moved.Select(m => m.From).Concat(duplicates).Concat(notCopied));
        var copied = moved.Count(m => keep.Contains(m.From));
        foreach (var problem in problems)
        {
            ReportProblem(NotMoved, problem.Path, problem.Reason, $"{problem.Path}: {problem.Reason}");
        }

        if (Inbox is { } inbox)
        {
            await TrashEmptiedInboxFoldersAsync(inbox, moved.Select(m => m.From).Where(f => !keep.Contains(f)).Concat(duplicates).Where(IsInInboxOnly));
        }

        var text = (moved.Count - copied > 0 || copied == 0 ? $"Moved {moved.Count - copied:N0} photo(s) into their folders." : string.Empty) +
                   (copied > 0 ? $"{(moved.Count - copied > 0 ? " " : string.Empty)}Copied {copied:N0} photo(s) into their folders; the originals stay where they are." : string.Empty) +
                   (notCopied.Count > 0 ? $" {notCopied.Count:N0} were already in their folder and were not copied." : string.Empty) +
                   (duplicates.Count > 0 ? $" {duplicates.Count:N0} were already in their folder (same name and contents) and went to the trash." : string.Empty) +
                   (problems.Count > 0 ? $" {problems.Count:N0} could not be moved and stay in the Outbox; see Problems." : string.Empty) +
                   (notMoved > 0 ? $" Stopped: {notMoved:N0} were not moved and stay in the Outbox." : string.Empty);
        StatusText = text;
        EndStep(RunStepKind.Move,
            string.Join(" · ", new[]
            {
                moved.Count - copied > 0 || copied == 0 ? $"{moved.Count - copied:N0} moved" : string.Empty,
                copied > 0 ? $"{copied:N0} copied" : string.Empty,
                notCopied.Count > 0 ? $"{notCopied.Count:N0} already there, not copied" : string.Empty,
                duplicates.Count > 0 ? $"{duplicates.Count:N0} already there, to the trash" : string.Empty,
                problems.Count > 0 ? $"{problems.Count:N0} not moved" : string.Empty,
                notMoved > 0 ? "stopped" : string.Empty,
            }.Where(t => t.Length > 0)),
            problems.Count > 0 || notMoved > 0);
        return text;
    }

    /// <summary>
    /// Copies (uploads) a plan's photos, with progress and Pause. The photos are remembered as approved first, so a
    /// pause, a closed app or a computer turned off can be resumed later (Resume upload), without asking again.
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
        BeginStep(RunStepKind.Upload, $"Uploading {plan.ToSend.Count:N0} photo(s) to {plan.Root.DisplayPath}", stoppable: true, pause: true);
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
            EndStep(RunStepKind.Upload,
                string.Join(" · ", new[]
                {
                    $"{report.DoneCount:N0} uploaded",
                    report.FailedCount > 0 ? $"{report.FailedCount:N0} failed" : string.Empty,
                    report.WasCanceled ? $"paused, {report.NotStarted:N0} not uploaded yet" : string.Empty,
                    report.StopReason is not null ? "stopped" : string.Empty,
                }.Where(t => t.Length > 0)),
                report.FailedCount > 0 || report.WasCanceled || report.StopReason is not null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            StatusText = $"The upload failed: {ex.Message}";
            _run?.Note($"{StatusText} The photos not uploaded are still waiting in the Outbox.");
            EndStep(RunStepKind.Upload, "failed", problems: true);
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

        BeginStep(RunStepKind.Read, "Reading the folders again", stoppable: false);
        await LoadTreeAsync(SelectedFolder?.Path, keepStatus: true, readDrive: true); // the moved photos, and what the target has now
        await DriveTask;
        OutboxChanged();
        PhotosTask = LoadPhotosAsync(SelectedFolder);
        await PhotosTask;
        EndStep(RunStepKind.Read, string.Empty);
    }

    private bool CanStartUpload() => IsReviewingUpload;

    /// <summary>"keeps" for one photo folder, "keep" for several.</summary>
    private string KeepVerb(IEnumerable<OutboxItem> items) =>
        items.Select(i => KeepingName(i.LocalPath)).Distinct(StringComparer.CurrentCultureIgnoreCase).Count() > 1 ? "keep" : "keeps";

    /// <summary>"Move 12 photo(s) into their folders on this computer", "Copy 3 …", "Move 12 and copy 3 …".</summary>
    private static string MoveStepTitle(int moves, int copies) =>
        (moves, copies) switch
        {
            (_, 0) => $"Move {moves:N0} photo(s) into their folders on this computer",
            (0, _) => $"Copy {copies:N0} photo(s) into their folders on this computer",
            _ => $"Move {moves:N0} and copy {copies:N0} photo(s) into their folders on this computer",
        };

    /// <summary>"Moving 12 photo(s) …", "Copying 3 …", "Moving 12 and copying 3 …": the step running now.</summary>
    private static string MoveStepText(int moves, int copies) =>
        (moves, copies) switch
        {
            (_, 0) => $"Moving {moves:N0} photo(s) into their folders on this computer",
            (0, _) => $"Copying {copies:N0} photo(s) into their folders on this computer",
            _ => $"Moving {moves:N0} and copying {copies:N0} photo(s) into their folders on this computer",
        };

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
    /// Continues a paused or cut-off upload: the photos approved before it was paused that are not in the target yet,
    /// without a question (they were approved). Files that were partly sent continue where they stopped (for targets
    /// that can resume). It runs as the queue does, step by step: checking, uploading, the trash, reading again.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanResumeUpload))]
    private async Task ResumeUploadAsync()
    {
        if (_drive?.Target is not { Capabilities.CanResume: true } target || DriveStorageRoot is not { } root || _outbox is not { } outbox)
        {
            return;
        }

        var paused = outbox.PausedFor(root);
        var requests = paused.Select(i => new TransferRequest(i.LocalPath, i.RelativeFolder, Approved: true)).ToList();
        Problems.Clear();
        OnPropertyChanged(nameof(HasProblems));
        SetUpSteps(
            (RunStepKind.Check, "Check the photos and what Google Drive has", string.Empty),
            (RunStepKind.Upload, $"Upload {paused.Count:N0} photo(s) to {root.DisplayPath}", Formatting.FileSize(SizeOf(paused))),
            (RunStepKind.Trash, "Check again, then move the uploaded photos on this computer to the trash", $"up to {paused.Count + UploadedItems.Count:N0}"),
            (RunStepKind.Read, "Read the folders again", string.Empty));
        StartRun();
        try
        {
            var run = new CancellationTokenSource();
            _uploadRun = run;
            IsBusy = true;
            BeginStep(RunStepKind.Check, "Checking the photos", stoppable: true);
            TransferPlan plan;
            try
            {
                var status = new Progress<string>(text =>
                {
                    if (_activeStep?.Kind == RunStepKind.Check)
                    {
                        UploadProgressText = text;
                    }
                });
                plan = await Task.Run(() => target.PlanAsync(root, requests, status, run.Token), run.Token);
            }
            catch (OperationCanceledException) when (run.IsCancellationRequested)
            {
                StatusText = "The upload is still paused.";
                _run?.Note("Stopped while checking: the upload is still paused.");
                EndStep(RunStepKind.Check, "stopped", problems: true);
                IsBusy = false;
                return;
            }
            catch (Exception ex) when (ex is StorageException or IOException or UnauthorizedAccessException)
            {
                StatusText = $"The upload could not be resumed: {ex.Message}";
                _run?.Note($"{StatusText} The upload is still paused.");
                EndStep(RunStepKind.Check, "failed", problems: true);
                IsBusy = false;
                return;
            }

            foreach (var problem in plan.Problems)
            {
                ReportProblem(NotUploaded, problem.Request.LocalPath, problem.Reason, $"{problem.Request.LocalPath}: {problem.Reason}");
            }

            TellWhatTheCheckFound(target, plan);
            EndStep(RunStepKind.Check, $"{requests.Count:N0} checked" + (plan.Problems.Count > 0 ? $" · {plan.Problems.Count:N0} cannot go" : string.Empty),
                plan.Problems.Count > 0);
            if (Step(RunStepKind.Upload) is { } upload)
            {
                upload.Title = $"Upload {plan.ToSend.Count:N0} photo(s) to {root.DisplayPath}";
                upload.Detail = Formatting.FileSize(plan.BytesToSend);
            }

            await RunCopyAsync(target, plan);
        }
        finally
        {
            FinishRun("Resumed the upload");
        }
    }

    private bool CanResumeUpload() => !IsBusy && !IsReadingDrive && !IsReviewingUpload && HasPausedUpload && CanSendUploads;

    partial void OnHasPausedUploadChanged(bool value) => ResumeUploadCommand.NotifyCanExecuteChanged();

    /// <summary>
    /// Cancel in the question: nothing runs. Stop while running: stops after the current photo (what is done stays done;
    /// the rest stays in the Outbox). Pause (the same command while uploading) pauses; Resume upload continues.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanCancelUpload))]
    private void CancelUpload()
    {
        if (IsReviewingUpload)
        {
            IsReviewingUpload = false;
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
            RunFooterText = IsUploading ? "Pausing after the photos being sent…" : "Stopping after the current photo…";
        }
    }

    private bool CanCancelUpload() => IsReviewingUpload || IsUploading || IsRunningQueue && IsRunStoppable;

    // ---- The run dialog --------------------------------------------------------------------

    /// <summary>
    /// The queue runs after Run in the question (or Resume upload): the checks, the moves on this computer, the uploads,
    /// the uploaded photos to the trash, and reading the folders again. The dialog lists every step: the ones done with
    /// what they did, the one running with its progress, and the ones to come; with Stop (Pause while uploading).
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

    /// <summary>What Stop or Pause does, for its tooltip.</summary>
    [ObservableProperty]
    public partial string RunStopTip { get; private set; } = string.Empty;

    /// <summary>The step's progress, in photos (bytes while uploading: see <see cref="UploadProgressValue"/>).</summary>
    [ObservableProperty]
    public partial bool IsRunProgressIndeterminate { get; private set; }

    /// <summary>
    /// The result of the run, in the same dialog: the steps, the key results, the problems and the log; Close closes it.
    /// A run with no problems and no stop closes by itself (the status line and the History keep what it did).
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsRunDialogVisible))]
    public partial bool IsShowingRunReport { get; private set; }

    /// <summary>The key results: "Moved 12 · Uploaded 40 · Moved to the trash 38 · Problems 2".</summary>
    [ObservableProperty]
    public partial string RunReportSummary { get; private set; } = string.Empty;

    /// <summary>What the window says as it is: paused, stopped, failed.</summary>
    public ObservableCollection<string> RunReportNotes { get; } = [];

    /// <summary>What the checks found that needs nothing done (folders created, photos Drive had already).</summary>
    public ObservableCollection<string> RunReportInfos { get; } = [];

    /// <summary>"The queue ran", "The queue ran, with 2 problem(s)", "The upload is paused", ….</summary>
    [ObservableProperty]
    public partial string RunReportTitle { get; private set; } = string.Empty;

    /// <summary>The run's steps, in order: the dialog lists them all, from the start to the result.</summary>
    public ObservableCollection<RunStepViewModel> RunSteps { get; } = [];

    /// <summary>Under the steps while running: that it runs by itself, or that it is stopping (pausing).</summary>
    [ObservableProperty]
    public partial string RunFooterText { get; private set; } = string.Empty;

    /// <summary>"Step 3 of 5 · 2 left after this".</summary>
    [ObservableProperty]
    public partial string RunStepCounter { get; private set; } = string.Empty;

    // The step running now; the progress goes to its row.
    private RunStepViewModel? _activeStep;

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

    /// <summary>The dialog over the window: the question, the run, or its result.</summary>
    public bool IsRunDialogVisible => IsReviewingUpload || IsRunningQueue || IsShowingRunReport;

    // What the run did, for its result; problems found while it runs are in it too.
    private ResultLog? _run;

    // Stop was clicked (not Pause): the steps after are not started.
    private bool _runStopped;

    private void StartRun()
    {
        _run ??= new ResultLog(); // a resumed upload keeps what was found while preparing
        _runStopped = false;
        RunFooterText = "It runs to the end by itself; PhotoSift can be left alone meanwhile.";
        IsShowingRunReport = false;
        IsRunningQueue = true;
    }

    private void FinishRun(string what)
    {
        var run = _run ?? new ResultLog();
        _run = null;
        if (_activeStep is { IsActive: true } active)
        {
            active.Finish(string.Empty);
        }

        _activeStep = null;
        SkipWaitingSteps();
        RunStepCounter = $"{RunSteps.Count(s => !s.IsNotStarted):N0} of {RunSteps.Count:N0} steps";
        RecordRun(what, run);
        ShowRunReport(run);
        IsRunningQueue = false;
    }

    /// <summary>The steps this run has (null ones it does not), numbered, all still to come.</summary>
    private void SetUpSteps(params (RunStepKind Kind, string Title, string Detail)?[] steps)
    {
        RunSteps.Clear();
        _activeStep = null;
        foreach (var (kind, title, detail) in steps.OfType<(RunStepKind, string, string)>())
        {
            RunSteps.Add(new RunStepViewModel(kind, RunSteps.Count + 1, title) { Detail = detail });
        }
    }

    private RunStepViewModel? Step(RunStepKind kind) => RunSteps.FirstOrDefault(s => s.Kind == kind);

    /// <summary>Starts a step of the list (if the run has it) and shows what it does now.</summary>
    private void BeginStep(RunStepKind kind, string text, bool stoppable, int? total = null, bool pause = false)
    {
        if (Step(kind) is { } step)
        {
            if (_activeStep is { IsActive: true } previous && !ReferenceEquals(previous, step))
            {
                previous.Finish(string.Empty);
            }

            step.Start();
            _activeStep = step;
            var left = RunSteps.Count - step.Number;
            RunStepCounter = $"Step {step.Number:N0} of {RunSteps.Count:N0}" +
                             (left > 0 ? $" · {left:N0} left after this" : " · the last one");
        }

        ShowRunStep(text, stoppable, total, pause);
        if (_activeStep is { } active)
        {
            // The new step's row starts from what ShowRunStep set (the change handlers only pass on changes).
            active.ProgressText = UploadProgressText;
            active.CurrentFile = UploadCurrentFile;
            active.ProgressMaximum = UploadProgressMaximum;
            active.ProgressValue = UploadProgressValue;
            active.IsIndeterminate = IsRunProgressIndeterminate;
        }
    }

    /// <summary>A step is done: what it did ("12 moved"); <paramref name="problems"/> marks it with ⚠.</summary>
    private void EndStep(RunStepKind kind, string detail, bool problems = false)
    {
        if (Step(kind) is { } step && !step.IsFinished)
        {
            step.Finish(detail, problems);
            if (ReferenceEquals(_activeStep, step))
            {
                _activeStep = null;
            }
        }
    }

    /// <summary>Steps still to come that will not run (the run stopped), but <paramref name="but"/>.</summary>
    private void SkipWaitingSteps(RunStepKind? but = null)
    {
        foreach (var step in RunSteps.Where(s => s.IsWaiting && s.Kind != but))
        {
            step.Skip();
        }
    }

    /// <summary>A run in the History: its key results and notes, and its log file by file.</summary>
    private void RecordRun(string what, ResultLog run) =>
        Record(string.Join(" ", [$"{what}: {run.KeyResults("nothing was moved, uploaded or moved to the trash")}.", .. run.Notes]),
            run.LogText.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

    private void ShowRunReport(ResultLog run)
    {
        RunReportSummary = run.KeyResults("Nothing was moved, uploaded or moved to the trash.");
        RunReportTitle = run.Notes.Any(n => n.StartsWith("Paused", StringComparison.Ordinal)) ? "The upload is paused"
            : run.Notes.Count > 0 ? "The queue stopped before the end"
            : run.ProblemCount > 0 ? $"The queue ran, with {run.ProblemCount:N0} problem(s)"
            : "The queue ran";
        RunReportNotes.Clear();
        foreach (var note in run.Notes)
        {
            RunReportNotes.Add(note);
        }

        RunReportInfos.Clear();
        foreach (var info in run.Infos)
        {
            RunReportInfos.Add(info);
        }

        RunReportProblems.Clear();
        foreach (var group in run.Groups())
        {
            RunReportProblems.Add(group);
        }

        RunReportLog = run.LogText;
        CanShowOutboxFromReport = OutboxFolder is not null && (run.ProblemCount > 0 || run.Notes.Count > 0);
        IsShowingRunReport = !run.IsClean; // all went well: it closes by itself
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
        RunStopTip = pause
            ? "Pauses the upload after the photos being sent. Resume upload continues it, also after closing PhotoSift; what was sent is not sent again."
            : "Stops after the current photo. What is done stays done; the rest stays in the Outbox, and Run queue continues it.";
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
    /// After an upload (approved with Run in the question, which says so): moves the uploaded photos on this computer to the trash,
    /// never deleting them. Each is read and hashed again and must have the contents the target confirmed, and the
    /// target is asked again that it has them; others are kept (marked Uploaded) and listed under Problems. Inbox
    /// folders this left empty go to the trash too. Returns what was done, for the status.
    /// </summary>
    private async Task<string> TrashUploadedAsync()
    {
        if (_outbox is not { } outbox || _drive?.Target is not { } target || DriveStorageRoot is not { } root || UploadedItems.Count == 0)
        {
            EndStep(RunStepKind.Trash, "nothing to move to the trash");
            return string.Empty;
        }

        // From a photo folder that keeps its photos: uploaded, and they stay on this computer (never to the trash).
        var staying = UploadedItems.Where(KeepsOriginal).ToList();
        if (staying.Count > 0)
        {
            outbox.Remove(staying.Select(i => i.LocalPath));
            foreach (var item in staying)
            {
                _run?.Count("Uploaded, kept on this computer", $"Uploaded, and it stays on this computer ({KeepingName(item.LocalPath)} keeps its photos): {item.LocalPath}");
            }
        }

        var stayText = staying.Count > 0
            ? $"{staying.Count:N0} uploaded photo(s) stay on this computer: {KeepingNames(staying)} {KeepVerb(staying)} its photos."
            : string.Empty;
        if (UploadedItems.Count == 0)
        {
            EndStep(RunStepKind.Trash, "nothing to move to the trash");
            return stayText;
        }

        var kept = 0;
        var run = new CancellationTokenSource();
        _uploadRun = run;
        var items = UploadedItems.ToList();
        BeginStep(RunStepKind.Trash, $"Checking and moving {items.Count:N0} uploaded photo(s) on this computer to the trash", stoppable: true, total: items.Count);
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
            EndStep(RunStepKind.Trash,
                string.Join(" · ", new[]
                {
                    $"{report.Trashed.Count:N0} moved to the trash",
                    kept > 0 ? $"{kept:N0} kept" : string.Empty,
                    stopped > 0 ? $"stopped, {stopped:N0} not checked" : string.Empty,
                }.Where(t => t.Length > 0)),
                kept > 0 || stopped > 0);

            return $"Moved {report.Trashed.Count:N0} uploaded photo(s) on this computer to the trash (they can be restored from there)." +
                   (stayText.Length > 0 ? " " + stayText : string.Empty) +
                   (kept > 0 ? $" {kept:N0} were kept on this computer; see Problems." : string.Empty) +
                   (stopped > 0 ? $" Stopped: {stopped:N0} were not checked and stay on this computer." : string.Empty);
        }
        catch (Exception ex) when (ex is StorageException or IOException or UnauthorizedAccessException or HttpRequestException)
        {
            var text = $"The uploaded photos could not be moved to the trash, so they are kept on this computer: {ex.Message}";
            _run?.Note($"{text} They are in the Outbox as ✓ Uploaded.");
            EndStep(RunStepKind.Trash, "failed: all kept", problems: true);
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
