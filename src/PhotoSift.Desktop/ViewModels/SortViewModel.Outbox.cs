using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PhotoSift.Core;
using PhotoSift.Core.Import;
using PhotoSift.Core.Organize;
using PhotoSift.Core.Sorting;
using PhotoSift.Core.Upload;

namespace PhotoSift.Desktop.ViewModels;

/// <summary>
/// Organize's Outbox: photos dropped on a Google Drive folder are placed there, not uploaded. They leave the Inbox,
/// show in the Drive folder as placeholders ("Not uploaded"), and wait in the Outbox row until Upload, which shows a
/// review first. Nothing on this computer moves when photos are placed. After upload, the uploaded photos can be
/// moved to the trash (each checked against Drive first) or cleared from the Outbox.
/// </summary>
public sealed partial class SortViewModel
{
    /// <summary>The Outbox row's path: not a folder on disk.</summary>
    internal const string OutboxPath = "\u0001outbox";

    private Outbox? _outbox;
    private UploadPlan? _uploadPlan;
    private CancellationTokenSource? _uploadRun;

    // The last placing, to undo: each photo with where it was placed before (null: it was not placed).
    private List<(string Path, OutboxItem? Before)>? _lastPlacement;

    /// <summary>The Outbox row at the top of the tree, once a Drive folder is chosen; null before.</summary>
    [ObservableProperty]
    public partial SortFolderViewModel? OutboxFolder { get; private set; }

    /// <summary>"Upload 12 photo(s) (48 MB)…", or "Nothing waiting in the Outbox".</summary>
    [ObservableProperty]
    public partial string UploadButtonText { get; private set; } = "Upload…";

    /// <summary>The upload button is shown once a Drive folder is chosen.</summary>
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

    /// <summary>The Outbox of this Drive folder (and Google account). Returns whether it is another one than before.</summary>
    private bool OpenOutbox(DrivePairing pairing)
    {
        if (_outbox is not null && _outboxKey == (pairing.AccountId, pairing.FolderId))
        {
            return false;
        }

        _outbox = new Outbox(_settings, pairing.AccountId, pairing.FolderId);
        _outboxKey = (pairing.AccountId, pairing.FolderId);
        _lastPlacement = null;
        UpdateOutboxRow();
        return true;
    }

    private (string, string)? _outboxKey;

    private void CloseOutbox()
    {
        _outbox = null;
        _outboxKey = null;
        _lastPlacement = null;
        UpdateOutboxRow();
    }

    /// <summary>Adds, updates or removes the Outbox row, and the upload button's text.</summary>
    private void UpdateOutboxRow()
    {
        if (_outbox is not { } outbox)
        {
            if (OutboxFolder is { } gone)
            {
                Folders.Remove(gone);
                OutboxFolder = null;
                if (ReferenceEquals(SelectedFolder, gone))
                {
                    SelectedFolder = Library;
                }
            }

            HasOutbox = false;
            UpdateUploadButton();
            return;
        }

        var count = outbox.Waiting.Count();
        if (OutboxFolder is null)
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

    private void UpdateUploadButton()
    {
        OnPropertyChanged(nameof(HasUploaded));
        var waiting = _outbox?.Waiting.ToList() ?? [];
        var bytes = waiting.Sum(i => new FileInfo(i.LocalPath) is { Exists: true } f ? f.Length : 0);
        UploadButtonText = waiting.Count == 0
            ? "Nothing waiting in the Outbox"
            : $"Upload {waiting.Count:N0} photo(s) ({Formatting.FileSize(bytes)})…";
        var paused = _outbox?.Paused ?? [];
        HasPausedUpload = paused.Count > 0;
        ResumeUploadText = $"Resume upload ({paused.Count:N0} photo(s), " +
                           $"{Formatting.FileSize(paused.Sum(i => new FileInfo(i.LocalPath) is { Exists: true } f ? f.Length : 0))})";
        UploadNote = waiting.Count > 0 && _drive is { } drive && !drive.Session.CanUpload
            ? "To upload, connect Google Drive with permission to upload (on the Find duplicates tab)."
            : waiting.Count > 0 && _drive?.Uploader is null
                ? "Uploading is unavailable: the upload journal could not be opened."
                : string.Empty;
        NotifyOutboxCommands();
    }

    /// <summary>After placing or uploading: the Outbox row, the Drive folders' counts, and the shown photos.</summary>
    private void OutboxChanged()
    {
        UpdateOutboxRow();
        if (DriveRoot is not null)
        {
            // New planned folders are added to the tree; counts follow the Outbox.
            BuildDriveTree();
        }
    }

    /// <summary>The Outbox's photos: the ones waiting, then the uploaded ones.</summary>
    private List<SortPhotoViewModel> OutboxPhotos() =>
        (_outbox?.Waiting ?? []).Concat(_outbox?.Uploaded ?? []).Select(PlacedPhoto).ToList();

    /// <summary>The Inbox's photos and videos that are not placed in a Drive folder.</summary>
    private List<FileInfo> UnplacedInboxFiles(string inbox, string library, List<string>? problems = null) =>
        ListInboxFiles(inbox, library, problems).Where(f => _outbox?.Contains(f.FullName) != true).ToList();

    // ---- Placing photos in Drive folders ---------------------------------------------------

    /// <summary>
    /// Places photos in a Drive folder. From the Inbox they leave the Inbox; from a folder on this computer they stay
    /// there, marked with where they go; from a Drive folder or the Outbox they are placed elsewhere instead.
    /// </summary>
    private void Place(SortFolderViewModel target, IReadOnlyList<SortPhotoViewModel> photos)
    {
        if (_outbox is not { } outbox || target is not { IsDrive: true } || SelectedFolder is not { } source)
        {
            return;
        }

        var places = photos.Where(p => !p.IsDriveOnly).ToList();
        _lastPlacement = places.Select(p => (p.Path, outbox.Find(p.Path))).ToList();
        _lastMove = null;
        outbox.Place(places.Select(p => p.Path), target.DriveRelative);
        if (source.IsInbox || source.IsDrive || source.IsOutbox)
        {
            var focusIndex = FocusedPhoto is { } focused ? Photos.IndexOf(focused) : -1;
            RemovePhotos(places.Where(p => !source.IsOutbox).ToList(), focusIndex);
            if (source.IsInbox)
            {
                source.PhotoCount -= places.Count;
            }
        }

        OutboxChanged();
        MergeDrivePhotos();
        StatusText = $"Placed {places.Count:N0} photo(s) in \"{DriveFolderName(target.DriveRelative)}\" in Google Drive. " +
                     "Nothing is uploaded until you click Upload.";
    }

    /// <summary>
    /// A folder on this computer dropped on a Drive folder: its photos and its subfolders' photos are placed in a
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
                outbox.AddPlannedFolder(driveFolder);
            }

            outbox.Place(group.Select(f => f.FullName), driveFolder);
        }

        if (files.Count == 0 && _listing?.Folders.ContainsKey(top) != true)
        {
            outbox.AddPlannedFolder(top);
        }

        OutboxChanged();
        if (ReferenceEquals(SelectedFolder, folder) || SelectedFolder is { IsInbox: true })
        {
            PhotosTask = LoadPhotosAsync(SelectedFolder);
        }

        StatusText = $"Placed \"{folder.Name}\" with {files.Count:N0} photo(s) in \"{DriveFolderName(target.DriveRelative)}\" in Google Drive. " +
                     "Nothing is uploaded until you click Upload.";
    }

    /// <summary>Whether a file is inside a folder that is not part of <paramref name="root"/> (the Inbox inside it).</summary>
    private static bool IsInside(string file, string? folder, string root) =>
        folder is not null && !PathUtil.Comparer.Equals(PathUtil.Normalize(folder), PathUtil.Normalize(root)) &&
        PathUtil.IsInFolder(file, folder);

    /// <summary>Undoes the last placing: the photos go back to where they were placed before, or out of the Outbox.</summary>
    private void UndoPlacement(List<(string Path, OutboxItem? Before)> last)
    {
        if (_outbox is not { } outbox)
        {
            return;
        }

        outbox.Remove(last.Where(l => l.Before is null).Select(l => l.Path));
        foreach (var group in last.Where(l => l.Before is not null).GroupBy(l => l.Before!.DriveFolder, StringComparer.OrdinalIgnoreCase))
        {
            outbox.Place(group.Select(l => l.Path), group.Key);
        }

        OutboxChanged();
        if (Inbox is { } inbox && LibraryFolder is { } library)
        {
            inbox.PhotoCount = UnplacedInboxFiles(inbox.Path, library).Count;
        }

        PhotosTask = LoadPhotosAsync(SelectedFolder);
        StatusText = $"Undid placing {last.Count:N0} photo(s).";
    }

    /// <summary>
    /// Back to Inbox: placed photos (in a Drive folder or the Outbox) are taken out of the Outbox and are in the Inbox
    /// again; photos in a folder on this computer are moved back to the Inbox folder itself.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanBackToInbox))]
    private async Task BackToInboxAsync()
    {
        var selected = Photos.Where(p => p.IsSelected).ToList();
        if (SelectedFolder is { IsDrive: true } or { IsOutbox: true })
        {
            var placed = selected.Where(p => p.Placement is { Status: OutboxStatus.Waiting }).ToList();
            _lastPlacement = placed.Select(p => (p.Path, p.Placement)).ToList();
            _lastMove = null;
            _outbox?.Remove(placed.Select(p => p.Path));
            var focusIndex = FocusedPhoto is { } focused ? Photos.IndexOf(focused) : -1;
            RemovePhotos(placed, focusIndex);
            OutboxChanged();
            if (Inbox is { } inbox && LibraryFolder is { } library)
            {
                inbox.PhotoCount = UnplacedInboxFiles(inbox.Path, library).Count;
            }

            UpdateSelection();
            StatusText = $"Took {placed.Count:N0} photo(s) out of the Outbox; they are in the Inbox again (or their own folder).";
            return;
        }

        await MoveToAsync(Inbox!, selected);
    }

    private bool CanBackToInbox() =>
        !IsBusy && !IsReviewingUpload && SelectedCount > 0 &&
        (SelectedFolder is { IsDrive: true } or { IsOutbox: true }
            ? Photos.Any(p => p.IsSelected && p.Placement is { Status: OutboxStatus.Waiting })
            : Inbox is not null && SelectedFolder is { IsInbox: false });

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

    /// <summary>Upload N photos…: reads the Drive folder and the waiting photos and shows what would happen. Nothing is sent before Upload in the review.</summary>
    [RelayCommand(CanExecute = nameof(CanReviewUpload))]
    private async Task ReviewUploadAsync()
    {
        if (_drive is not { Uploader: { } uploader } drive || drive.Session.Api is not { } api || DriveFolder is not { } pairing ||
            LibraryFolder is not { } library || _outbox is not { } outbox)
        {
            return;
        }

        var missing = new List<string>();
        var files = UploadFiles(outbox.Waiting, missing);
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
            ShowReview(plan, pairing, missing);
            keepBusy = true; // the photos stay as reviewed until Upload or Cancel
        }
        catch (OperationCanceledException) when (run.IsCancellationRequested)
        {
            StatusText = "The upload was canceled. Nothing was sent.";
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

            files.Add(new ImportItem(file.FullName, item.DriveFolder.Length == 0 ? file.Name : $"{item.DriveFolder}/{file.Name}",
                file.Length, file.LastWriteTimeUtc));
        }

        return files;
    }

    private bool CanReviewUpload() =>
        !IsBusy && !IsComparing && !IsReviewingUpload && _drive is { Uploader: not null } drive && drive.Session.CanUpload &&
        DriveFolder is not null && _outbox?.Waiting.Any() == true;

    private void ShowReview(UploadPlan plan, DrivePairing pairing, List<string> missing)
    {
        var created = plan.FoldersToCreate().ToHashSet(StringComparer.OrdinalIgnoreCase);
        ReviewFolders.Clear();
        foreach (var folder in plan.ToUpload
                     .GroupBy(i => i.File.RelativePath.LastIndexOf('/') is var slash and >= 0 ? i.File.RelativePath[..slash] : string.Empty,
                         StringComparer.OrdinalIgnoreCase)
                     .OrderBy(g => g.Key, StringComparer.CurrentCultureIgnoreCase))
        {
            ReviewFolders.Add($"{DriveFolderName(folder.Key)} · {folder.Count():N0} photo(s) ({Formatting.FileSize(folder.Sum(i => i.File.Size))})" +
                              (created.Contains(folder.Key) ? " · new folder in Drive" : string.Empty));
        }

        ReviewNotes.Clear();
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

        ReviewNotes.Add("On this computer: nothing changes. Every photo stays where it is.");
        ReviewTitle = plan.ToUpload.Count == 0
            ? $"Nothing to upload to {pairing.DisplayPath}."
            : $"Upload {plan.ToUpload.Count:N0} photo(s) ({Formatting.FileSize(plan.BytesToUpload)}) to {pairing.DisplayPath}? " +
              "Each goes to the Drive folder it was placed in; nothing in Drive is changed or deleted.";
        IsReviewingUpload = true;
    }

    /// <summary>Upload in the review: sends the reviewed photos, three at a time, with progress and Cancel.</summary>
    [RelayCommand(CanExecute = nameof(CanStartUpload))]
    private async Task StartUploadAsync()
    {
        if (_uploadPlan is not { } plan)
        {
            return;
        }

        IsReviewingUpload = false;
        _uploadPlan = null;
        await RunUploadAsync(plan);
    }

    /// <summary>
    /// Uploads a plan's photos, three at a time, with progress and Pause. The photos are remembered as approved first,
    /// so a pause, a closed app or a computer turned off can be resumed later (Resume upload), without a new review.
    /// </summary>
    private async Task RunUploadAsync(UploadPlan plan)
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
        Problems.Clear();
        OnPropertyChanged(nameof(HasProblems));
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
            outbox.MarkUploaded(uploaded.Concat(plan.Identical.Where(i => md5s.Contains(i.Md5))).Select(i => (i.File.Key, i.Md5)));
            if (!report.WasCanceled && report.StopReason is null)
            {
                outbox.ClearApproved(); // ran to its end: nothing to resume
            }

            StatusText = $"Uploaded {report.UploadedCount:N0} photo(s) to {plan.Target.DisplayPath}." +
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

        await UpdateDriveStatusAsync(readDrive: true); // what is in Drive now
        await MarkAlreadyThereAsync();
        OutboxChanged();
        PhotosTask = LoadPhotosAsync(SelectedFolder);
        await PhotosTask;
    }

    private bool CanStartUpload() => IsReviewingUpload && _uploadPlan is { ToUpload.Count: > 0 };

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
        var files = UploadFiles(outbox.Paused, missing);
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

    private bool CanResumeUpload() =>
        !IsBusy && !IsComparing && !IsReviewingUpload && HasPausedUpload && _drive is { Uploader: not null } drive && drive.Session.CanUpload &&
        DriveFolder is not null;

    partial void OnHasPausedUploadChanged(bool value) => ResumeUploadCommand.NotifyCanExecuteChanged();

    /// <summary>Waiting photos whose contents Drive has in the very folder they were placed in count as uploaded.</summary>
    private async Task MarkAlreadyThereAsync()
    {
        if (_outbox is not { } outbox || _listing is not { } listing || _drive is not { } drive)
        {
            return;
        }

        var there = new List<(string, string)>();
        foreach (var item in outbox.Waiting.ToList())
        {
            var file = new FileInfo(item.LocalPath);
            if (!file.Exists || listing.Folders.GetValueOrDefault(item.DriveFolder) is not { } folder)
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
            outbox.MarkUploaded(there);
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
            StatusText = "The upload was canceled. Nothing was sent.";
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
    public bool HasUploaded => SelectedFolder is { IsOutbox: true } && _outbox?.Uploaded.Any() == true;

    /// <summary>Asks before moving the uploaded photos on this computer to the trash.</summary>
    [RelayCommand(CanExecute = nameof(CanHandleUploaded))]
    private void MoveUploadedToTrash()
    {
        var uploaded = _outbox?.Uploaded.ToList() ?? [];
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
            foreach (var item in outbox.Uploaded.ToList())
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

                if (!string.Equals(md5, item.Md5, StringComparison.OrdinalIgnoreCase) || _listing?.FolderOf(md5) is null)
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
                await TrashEmptiedInboxFoldersAsync(inbox, report.Trashed.Where(p => PathUtil.IsInFolder(p, inbox.Path)));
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

        var uploaded = outbox.Uploaded.Select(i => i.LocalPath).ToList();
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

    private bool CanHandleUploaded() => !IsBusy && _outbox?.Uploaded.Any() == true;

    // ---- Starting over ---------------------------------------------------------------------

    /// <summary>Asking before emptying the Outbox; see <see cref="EmptyOutboxQuestion"/>.</summary>
    [ObservableProperty]
    public partial bool IsConfirmingEmptyOutbox { get; private set; }

    [ObservableProperty]
    public partial string EmptyOutboxQuestion { get; private set; } = string.Empty;

    /// <summary>The Outbox is shown and has something to empty.</summary>
    public bool CanEmptyOutboxShown => SelectedFolder is { IsOutbox: true } && HasOutboxContents;

    private bool HasOutboxContents => _outbox is { } outbox && (outbox.Items.Count > 0 || outbox.PlannedFolders.Count > 0);

    /// <summary>Asks before emptying the Outbox, saying what is forgotten and that no file is touched.</summary>
    [RelayCommand(CanExecute = nameof(CanEmptyOutbox))]
    private void EmptyOutbox()
    {
        var waiting = _outbox?.Waiting.Count ?? 0;
        var uploaded = _outbox?.Uploaded.Count ?? 0;
        var planned = _outbox?.PlannedFolders.Count ?? 0;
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
