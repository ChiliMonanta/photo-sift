using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PhotoSift.Core;
using PhotoSift.Core.Import;
using PhotoSift.Core.Organize;
using PhotoSift.Core.Upload;

namespace PhotoSift.Desktop.ViewModels;

/// <summary>
/// Organize, stage 3: uploading from Organize. The Upload queue is every photo in the library that is not in the
/// paired Drive folder yet (there is no separate queue to manage); Inbox photos are marked Already in Drive or New;
/// Upload opens a review, and only Upload in the review sends anything, with the upload engine of the Upload tab.
/// </summary>
public sealed partial class SortViewModel
{
    /// <summary>The Upload queue row's path: not a folder on disk.</summary>
    internal const string UploadQueuePath = "\u0001upload-queue";

    private UploadPlan? _uploadPlan;
    private CancellationTokenSource? _uploadRun;

    /// <summary>The Upload queue row at the top of the tree, once the library is compared with Drive; null before.</summary>
    [ObservableProperty]
    public partial SortFolderViewModel? UploadQueue { get; private set; }

    /// <summary>"Upload 12 photos (48 MB)…", or "Everything is in Google Drive".</summary>
    [ObservableProperty]
    public partial string UploadButtonText { get; private set; } = "Upload…";

    /// <summary>The upload button is shown once the library is compared with Drive and photos are not in Drive yet.</summary>
    [ObservableProperty]
    public partial bool HasUploadQueue { get; private set; }

    /// <summary>Why photos cannot be uploaded (e.g. no permission to upload); empty when they can.</summary>
    [ObservableProperty]
    public partial string UploadNote { get; private set; } = string.Empty;

    // ---- Review -----------------------------------------------------------------------------

    /// <summary>The review before uploading is open; nothing is sent before Upload in it.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(StartUploadCommand))]
    public partial bool IsReviewingUpload { get; private set; }

    [ObservableProperty]
    public partial string ReviewTitle { get; private set; } = string.Empty;

    /// <summary>Per folder: "2024 / Summer · 3 photos (12 MB)", with "(new folder in Drive)" for folders created.</summary>
    public ObservableCollection<string> ReviewFolders { get; } = [];

    /// <summary>What is skipped, and what happens on this computer afterwards.</summary>
    public ObservableCollection<string> ReviewNotes { get; } = [];

    // ---- Uploading --------------------------------------------------------------------------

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

    /// <summary>Preparing, uploading or downloading: the progress panel with Cancel is shown.</summary>
    public bool IsUploadRunning => IsUploading || IsPreparingUpload || IsDownloading;

    partial void OnIsUploadingChanged(bool value) => OnPropertyChanged(nameof(IsUploadRunning));

    partial void OnIsPreparingUploadChanged(bool value) => OnPropertyChanged(nameof(IsUploadRunning));

    partial void OnIsBusyChanged(bool value) => NotifyUploadCommands();

    partial void OnIsComparingChanged(bool value) => NotifyUploadCommands();

    private void NotifyUploadCommands()
    {
        ReviewUploadCommand.NotifyCanExecuteChanged();
        BackToInboxCommand.NotifyCanExecuteChanged();
        SelectAlreadyInDriveCommand.NotifyCanExecuteChanged();
        DownloadFromDriveCommand.NotifyCanExecuteChanged();
    }

    // ---- The Inbox: Already in Drive or New ------------------------------------------------

    /// <summary>"Select the 3 already in Drive", for the Inbox.</summary>
    [ObservableProperty]
    public partial string SelectAlreadyInDriveText { get; private set; } = string.Empty;

    /// <summary>The Inbox is shown and some of its photos are already in Drive.</summary>
    [ObservableProperty]
    public partial bool HasAlreadyInDrive { get; private set; }

    /// <summary>Selects the Inbox photos whose contents are already in the paired Drive folder, e.g. to move them to the trash.</summary>
    [RelayCommand(CanExecute = nameof(CanSelectAlreadyInDrive))]
    private void SelectAlreadyInDrive()
    {
        Select(p => p.InboxMatch is { IsInDrive: true });
        _anchor = null;
    }

    private bool CanSelectAlreadyInDrive() => !IsBusy && HasAlreadyInDrive;

    /// <summary>Gives the Inbox's photos their mark (Already in Drive, with where, or New) once the Inbox was compared.</summary>
    private void MarkInboxPhotos()
    {
        var compared = _comparison?.Inbox;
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

    /// <summary>A Drive folder for people: "2024 / Summer", or the paired folder's name for the paired folder itself.</summary>
    private string DriveFolderName(string relativePath) =>
        relativePath.Length > 0
            ? relativePath.Replace("/", " / ")
            : DriveFolder?.DisplayPath.Split('/').LastOrDefault() ?? "the Google Drive folder";

    // ---- The Upload queue ------------------------------------------------------------------

    /// <summary>Adds, updates or removes the Upload queue row, from the comparison.</summary>
    private void UpdateUploadQueue()
    {
        if (_comparison is not { } comparison)
        {
            if (UploadQueue is { } gone)
            {
                Folders.Remove(gone);
                UploadQueue = null;
                if (ReferenceEquals(SelectedFolder, gone))
                {
                    SelectedFolder = Library;
                }
            }

            HasUploadQueue = false;
            UpdateUploadButton();
            return;
        }

        var count = comparison.NotInDriveCount;
        if (UploadQueue is null)
        {
            UploadQueue = new SortFolderViewModel(UploadQueuePath, "Upload queue", null, count) { IsUploadQueue = true };
            Folders.Insert(Inbox is not null && Folders.Contains(Inbox) ? 1 : 0, UploadQueue);
        }
        else
        {
            UploadQueue.PhotoCount = count;
        }

        HasUploadQueue = true;
        UpdateUploadButton();
    }

    private void UpdateUploadButton()
    {
        var queue = _comparison?.NotInDrive.ToList() ?? [];
        UploadButtonText = queue.Count == 0
            ? "Everything is in Google Drive"
            : $"Upload {queue.Count:N0} photo(s) ({Formatting.FileSize(queue.Sum(q => q.File.Size))})…";
        UploadNote = queue.Count > 0 && _drive is { } drive && !drive.Session.CanUpload
            ? "To upload, connect Google Drive with permission to upload (on the Upload tab)."
            : queue.Count > 0 && _drive?.Uploader is null
                ? "Uploading is unavailable: the upload journal could not be opened."
                : string.Empty;
        ReviewUploadCommand.NotifyCanExecuteChanged();
    }

    /// <summary>The queue's photos, each with the folder it goes to, for the grid.</summary>
    private List<SortPhotoViewModel> QueuePhotos()
    {
        if (_comparison is not { } comparison || LibraryFolder is not { } library)
        {
            return [];
        }

        var shown = _folderPhotos.Where(p => !p.IsDriveOnly).ToDictionary(p => p.Path, PathUtil.Comparer);
        var libraryName = Path.GetFileName(Path.TrimEndingDirectorySeparator(library)) is { Length: > 0 } n ? n : library;
        return comparison.NotInDrive
            .Select(q => shown.TryGetValue(q.File.Path, out var photo)
                ? photo
                : NewPhoto(q.File.Path, q.File.Size, q.File.LastWriteUtc, destination:
                    q.Folder.RelativePath.Length == 0 ? libraryName : q.Folder.RelativePath.Replace("/", " / ")))
            .ToList();
    }

    /// <summary>
    /// Moves the selected photos back to the Inbox folder (not into its subfolders), e.g. photos sorted into the
    /// library by mistake: they leave the Upload queue.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanBackToInbox))]
    private Task BackToInboxAsync() => MoveToAsync(Inbox!, Photos.Where(p => p.IsSelected).ToList());

    private bool CanBackToInbox() => !IsBusy && Inbox is not null && SelectedFolder is { IsInbox: false, IsDriveOnly: false } && SelectedCount > 0;

    /// <summary>Photos left a folder (moved or to the trash): from the Upload queue, their own folders' counts go down too.</summary>
    private void CountRemoved(SortFolderViewModel source, IReadOnlyCollection<string> removed)
    {
        source.PhotoCount -= removed.Count;
        if (!source.IsUploadQueue)
        {
            return;
        }

        foreach (var group in removed.GroupBy(f => PathUtil.Normalize(Path.GetDirectoryName(f) ?? string.Empty), PathUtil.Comparer))
        {
            if (AllFolders.FirstOrDefault(f => PathUtil.Comparer.Equals(PathUtil.Normalize(f.Path), group.Key)) is { } folder)
            {
                folder.PhotoCount -= group.Count();
            }
        }
    }

    // ---- Review and upload -----------------------------------------------------------------

    /// <summary>
    /// Upload N photos…: reads the Drive folder and the queue's photos and shows what would happen. Nothing is sent
    /// before Upload in the review.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanReviewUpload))]
    private async Task ReviewUploadAsync()
    {
        if (_drive is not { Uploader: { } uploader } drive || drive.Session.Api is not { } api || DriveFolder is not { } pairing ||
            LibraryFolder is not { } library || _comparison is not { } comparison)
        {
            return;
        }

        var files = comparison.NotInDrive
            .Select(q => new ImportItem(q.File.Path,
                q.Folder.RelativePath.Length == 0 ? Path.GetFileName(q.File.Path) : $"{q.Folder.RelativePath}/{Path.GetFileName(q.File.Path)}",
                q.File.Size, q.File.LastWriteUtc))
            .ToList();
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
            ShowReview(plan, pairing);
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

    private bool CanReviewUpload() =>
        !IsBusy && !IsComparing && !IsReviewingUpload && _drive is { Uploader: not null } drive && drive.Session.CanUpload &&
        DriveFolder is not null && _comparison is { NotInDriveCount: > 0 };

    private void ShowReview(UploadPlan plan, DrivePairing pairing)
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
            ReviewNotes.Add($"{plan.AlreadyOnDrive:N0} photo(s) are skipped: Google Drive already has the same photo, in another folder. " +
                            "They stay in the Upload queue; move them to the folder Drive has them in, or move them to the trash.");
        }

        if (plan.DuplicatesInFolder > 0)
        {
            ReviewNotes.Add($"{plan.DuplicatesInFolder:N0} photo(s) are identical to another photo in the queue; only one copy is uploaded.");
        }

        if (plan.Resumed > 0)
        {
            ReviewNotes.Add($"{plan.Resumed:N0} interrupted upload(s) continue where they stopped.");
        }

        foreach (var problem in plan.Problems)
        {
            ReviewNotes.Add($"Not uploaded: {problem}");
        }

        ReviewNotes.Add(ReviewComputerNote(plan));
        ReviewTitle = plan.ToUpload.Count == 0
            ? $"Nothing to upload to {pairing.DisplayPath}."
            : $"Upload {plan.ToUpload.Count:N0} photo(s) ({Formatting.FileSize(plan.BytesToUpload)}) to {pairing.DisplayPath}? " +
              "Files go to the same folders in Google Drive; nothing there is changed or deleted.";
        IsReviewingUpload = true;
    }

    /// <summary>Upload in the review: sends the reviewed photos, three at a time, with progress and Cancel.</summary>
    [RelayCommand(CanExecute = nameof(CanStartUpload))]
    private async Task StartUploadAsync()
    {
        if (_uploadPlan is not { } plan || _drive is not { Uploader: { } uploader } drive)
        {
            return;
        }

        IsReviewingUpload = false;
        _uploadPlan = null;
        var trashAfter = _trashAfterUpload;
        _trashAfterUpload = [];
        string? trashed = null;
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

            StatusText = $"Uploaded {report.UploadedCount:N0} photo(s) to {plan.Target.DisplayPath}." +
                         (report.FailedCount > 0 ? $" {report.FailedCount:N0} could not be uploaded; see Problems." : string.Empty) +
                         (report.WasCanceled ? $" The upload was canceled; {report.NotStarted:N0} photo(s) were not sent." : string.Empty) +
                         (report.StopReason is { } why ? $" {why}" : string.Empty);
            trashed = await MoveUploadedToTrashAsync(plan, report, trashAfter);
            StatusText += trashed;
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

        if (trashed is not null)
        {
            // Photos and folders went to the trash: the folders are read again, and Drive with them.
            await LoadTreeAsync(SelectedFolder?.Path, keepStatus: true, readDrive: true);
            await PhotosTask;
            await DriveTask;
            return;
        }

        await UpdateDriveStatusAsync(readDrive: true); // what is in Drive now
    }

    private bool CanStartUpload() => IsReviewingUpload && _uploadPlan is { ToUpload.Count: > 0 };

    /// <summary>Cancel: closes the review, or stops preparing or uploading (files being sent continue next time).</summary>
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

    private bool CanCancelUpload() => IsReviewingUpload || IsUploading || IsPreparingUpload || IsDownloading;

    partial void OnIsReviewingUploadChanged(bool value)
    {
        CancelUploadCommand.NotifyCanExecuteChanged();
        ReviewUploadCommand.NotifyCanExecuteChanged();
    }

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
}

/// <summary>An Inbox photo compared with Google Drive: the Drive folder with the same contents, or null when it is new.</summary>
public sealed record InboxDriveMatch(string? Folder)
{
    public bool IsInDrive => Folder is not null;
}
