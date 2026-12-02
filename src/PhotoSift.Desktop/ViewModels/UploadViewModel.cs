using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PhotoSift.Core;
using PhotoSift.Core.GoogleDrive;
using PhotoSift.Core.Import;
using PhotoSift.Core.Upload;
using PhotoSift.Desktop.Services;

namespace PhotoSift.Desktop.ViewModels;

/// <summary>
/// The "Upload to Google Drive" tab: a tree of local folders and a tree of Google Drive folders.
/// Dragging a local folder onto a Drive folder adds it to the upload queue; nothing is uploaded
/// until the user clicks Upload.
/// </summary>
public sealed partial class UploadViewModel : ObservableObject
{
    private const string LocalFolderSetting = "upload.localFolder";
    private const string QueueSetting = "upload.queue";
    private const string RemoveAfterUploadSetting = "upload.removeAfterUpload";
    private const string BusyPart = "upload";

    private const string IdleText =
        "Drag folders from this computer onto a Google Drive folder to add them to the upload queue. " +
        "Nothing is uploaded until you click Upload.";

    private readonly DriveUploader _uploader;
    private readonly UploadJournal _journal;
    private readonly GoogleDriveViewModel _drive;
    private readonly IFolderPicker _folderPicker;
    private readonly UploadedFilesRemover? _remover;
    private bool _uploadConfirmed;
    private (LocalUploadFolderViewModel Local, DriveUploadFolderViewModel Drive, bool IntoFolder)? _pendingAdd;
    private string? _driveTreeAccount;

    // Progress callbacks are posted to the UI thread and can arrive after a step finished; they are
    // ignored then, so they cannot overwrite the final status.
    private int _step;

    /// <param name="remover">Moves uploaded local files to the trash; without it, that option is not offered.</param>
    public UploadViewModel(
        DriveUploader uploader, UploadJournal journal, GoogleDriveViewModel drive, IFolderPicker folderPicker,
        UploadedFilesRemover? remover = null)
    {
        _remover = remover;
        _uploader = uploader;
        _journal = journal;
        _drive = drive;
        _folderPicker = folderPicker;
        RemoveAfterUploadDefault = remover is not null && journal.GetSetting(RemoveAfterUploadSetting) == "true";
        LocalFolder = journal.GetSetting(LocalFolderSetting);
        LoadQueue();
        Queue.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(HasQueue));
            StartCommand.NotifyCanExecuteChanged();
            CheckCommand.NotifyCanExecuteChanged();
            ClearQueueCommand.NotifyCanExecuteChanged();
        };
        drive.PropertyChanged += OnDriveChanged;
    }

    public UploadJournal Journal => _journal;

    // ---- Trees -----------------------------------------------------------------------------

    /// <summary>The chosen local folder, as the root of the local tree.</summary>
    public ObservableCollection<LocalUploadFolderViewModel> LocalFolders { get; } = [];

    /// <summary>My Drive, as the root of the Drive tree (empty when not connected).</summary>
    public ObservableCollection<DriveUploadFolderViewModel> DriveFolders { get; } = [];

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RefreshLocalCommand))]
    public partial string? LocalFolder { get; private set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(AddToQueueCommand), nameof(AddIntoQueueCommand), nameof(CleanUpCommand))]
    [NotifyPropertyChangedFor(nameof(AddIntoText), nameof(AddAsFolderText), nameof(CanAdd))]
    public partial LocalUploadFolderViewModel? SelectedLocalFolder { get; set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(AddToQueueCommand), nameof(AddIntoQueueCommand), nameof(CleanUpCommand))]
    [NotifyPropertyChangedFor(nameof(AddIntoText), nameof(AddAsFolderText), nameof(CanAdd))]
    public partial DriveUploadFolderViewModel? SelectedDriveFolder { get; set; }

    [ObservableProperty]
    public partial string DriveTreeText { get; private set; } = string.Empty;

    // ---- Queue -----------------------------------------------------------------------------

    public ObservableCollection<UploadQueueItemViewModel> Queue { get; } = [];

    public bool HasQueue => Queue.Count > 0;

    /// <summary>Whether uploaded local files can be moved to the trash (the option is shown).</summary>
    public bool CanRemoveAfterUpload => _remover is not null;

    /// <summary>Whether folders dropped from now on have "Move to trash after upload" ticked; remembered.</summary>
    [ObservableProperty]
    public partial bool RemoveAfterUploadDefault { get; set; }

    partial void OnRemoveAfterUploadDefaultChanged(bool value) =>
        _journal.SetSetting(RemoveAfterUploadSetting, value ? "true" : "false");

    /// <summary>Asking before an upload that moves local files to the trash afterwards.</summary>
    [ObservableProperty]
    public partial bool IsConfirmingUpload { get; private set; }

    [ObservableProperty]
    public partial string UploadConfirmationText { get; private set; } = string.Empty;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RemoveFromQueueCommand), nameof(CleanUpCommand))]
    public partial UploadQueueItemViewModel? SelectedQueueItem { get; set; }

    /// <summary>A folder dropped where it could be uploaded twice; the user confirms or cancels.</summary>
    public bool IsConfirmingAdd => _pendingAdd is not null;

    [ObservableProperty]
    public partial string AddWarningText { get; private set; } = string.Empty;

    // ---- Status ----------------------------------------------------------------------------

    public ObservableCollection<string> Problems { get; } = [];

    public bool HasProblems => Problems.Count > 0;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CheckCommand), nameof(StartCommand), nameof(ChangeLocalFolderCommand),
        nameof(RefreshLocalCommand), nameof(RefreshDriveCommand), nameof(RemoveFromQueueCommand), nameof(ClearQueueCommand),
        nameof(CleanUpCommand))]
    [NotifyPropertyChangedFor(nameof(IsIdle))]
    public partial bool IsBusy { get; private set; }

    public bool IsIdle => !IsBusy;

    /// <summary>Why uploading is not possible right now (not connected, or read-only sign-in), or empty.</summary>
    public string ConnectionText => !_drive.IsAvailable
        ? "Google Drive is not available in this build."
        : !_drive.IsConnected
            ? "Connect Google Drive above to upload."
            : !_drive.CanUpload
                ? "Your Google Drive connection is read-only. Click \"Allow uploads…\" above and allow PhotoSift to add files."
                : string.Empty;

    public bool HasConnectionText => ConnectionText.Length > 0;

    [ObservableProperty]
    public partial string StatusText { get; private set; } = IdleText;

    [ObservableProperty]
    public partial string SummaryText { get; private set; } = string.Empty;

    [ObservableProperty]
    public partial double ProgressValue { get; private set; }

    [ObservableProperty]
    public partial double ProgressMaximum { get; private set; } = 1;

    [ObservableProperty]
    public partial bool IsProgressIndeterminate { get; private set; }

    [ObservableProperty]
    public partial string FilesLeftText { get; private set; } = string.Empty;

    [ObservableProperty]
    public partial string CurrentFileText { get; private set; } = string.Empty;

    /// <summary>The total upload speed of the current (or last) upload, for the graph; sampled every second.</summary>
    public SpeedHistory Speed { get; } = new();

    /// <summary>The graph shows once an upload has sent something, and stays until the next upload.</summary>
    [ObservableProperty]
    public partial bool HasSpeedHistory { get; private set; }

    /// <summary>The average speed over the upload (bytes per second), for the graph's dashed line.</summary>
    [ObservableProperty]
    public partial double SpeedAverage { get; private set; }

    // Bytes sent in this upload run: by the folders done before, and in total (for the speed graph).
    private long _bytesBeforeFolder;
    private long _bytesSent;

    /// <summary>Reads both trees at startup.</summary>
    public async Task InitializeAsync()
    {
        await RefreshLocalAsync();
        await LoadDriveRootAsync();
    }

    // ---- Local tree ------------------------------------------------------------------------

    [RelayCommand(CanExecute = nameof(IsIdle))]
    private async Task ChangeLocalFolderAsync()
    {
        var result = await _folderPicker.PickFoldersAsync("Show this folder", allowMultiple: false);
        if (result.LocalPaths.FirstOrDefault() is { } folder)
        {
            LocalFolder = folder;
            _journal.SetSetting(LocalFolderSetting, folder);
            await RefreshLocalAsync();
        }
    }

    /// <summary>Reads the local folders again; open folders stay open and the selected folder stays selected (as in Sort photos).</summary>
    [RelayCommand(CanExecute = nameof(CanRefreshLocal))]
    private async Task RefreshLocalAsync()
    {
        var expanded = FlattenLocal().Where(f => f.IsExpanded).Select(f => f.Path).ToHashSet(PathUtil.Comparer);
        var selected = SelectedLocalFolder?.Path;
        LocalFolders.Clear();
        SelectedLocalFolder = null;
        foreach (var item in Queue)
        {
            item.LocalDisplay = Display(item.LocalFolder);
        }

        if (LocalFolder is not { } folder)
        {
            return;
        }

        try
        {
            var root = await Task.Run(() => ReadLocalFolder(folder, Path.GetFileName(folder) is { Length: > 0 } name ? name : folder, isRoot: true));
            root.IsExpanded = true;
            LocalFolders.Add(root);
            foreach (var f in FlattenLocal())
            {
                f.IsExpanded |= expanded.Contains(f.Path);
            }

            SelectedLocalFolder = selected is null ? null : FlattenLocal().FirstOrDefault(f => PathUtil.Comparer.Equals(f.Path, selected));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            StatusText = $"The folder could not be read: {ex.Message}";
        }
    }

    private bool CanRefreshLocal() => IsIdle && LocalFolder is not null;

    /// <summary>Opens every local folder (the "+" button above the tree).</summary>
    [RelayCommand]
    private void ExpandAllLocal()
    {
        foreach (var folder in FlattenLocal().Where(f => f.Children.Count > 0))
        {
            folder.IsExpanded = true;
        }
    }

    /// <summary>Closes every local folder except the top one, so its folders stay visible (the "−" button).</summary>
    [RelayCommand]
    private void CollapseAllLocal()
    {
        foreach (var folder in FlattenLocal())
        {
            folder.IsExpanded = LocalFolders.Contains(folder);
        }
    }

    /// <summary>
    /// Closes every Google Drive folder except My Drive (the "−" button). There is no "expand all" for Drive:
    /// it would read every folder in Drive.
    /// </summary>
    [RelayCommand]
    private void CollapseAllDrive()
    {
        foreach (var folder in AllDriveFolders().Where(f => !f.IsPlaceholder))
        {
            folder.IsExpanded = DriveFolders.Contains(folder);
        }
    }

    private IEnumerable<LocalUploadFolderViewModel> FlattenLocal()
    {
        var stack = new Stack<LocalUploadFolderViewModel>(LocalFolders);
        while (stack.Count > 0)
        {
            var folder = stack.Pop();
            yield return folder;
            foreach (var child in folder.Children)
            {
                stack.Push(child);
            }
        }
    }

    /// <summary>
    /// Folders, with the number of photos and videos directly in each (counted as the upload picks files:
    /// supported formats, no links). Hidden and system folders and symbolic links are skipped. Unreadable
    /// subfolders show without children or count.
    /// </summary>
    private static LocalUploadFolderViewModel ReadLocalFolder(string path, string name, bool isRoot = false)
    {
        List<DirectoryInfo> subfolders;
        int photos;
        try
        {
            var entries = new DirectoryInfo(path).EnumerateFileSystemInfos().Where(e => e.LinkTarget is null).ToList();
            photos = entries.Count(e => e is FileInfo && MediaFormats.IsSupported(e.Name));
            subfolders = entries.OfType<DirectoryInfo>()
                .Where(d => !d.Attributes.HasFlag(FileAttributes.Hidden) && !d.Attributes.HasFlag(FileAttributes.System))
                .OrderBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase)
                .ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && !isRoot)
        {
            return new LocalUploadFolderViewModel(path, name);
        }

        var folder = new LocalUploadFolderViewModel(path, name, photos);

        foreach (var subfolder in subfolders)
        {
            folder.Children.Add(ReadLocalFolder(subfolder.FullName, subfolder.Name));
        }

        return folder;
    }

    // ---- Drive tree ------------------------------------------------------------------------

    [RelayCommand(CanExecute = nameof(CanRefreshDrive))]
    private Task RefreshDriveAsync() => LoadDriveRootAsync();

    private bool CanRefreshDrive() => IsIdle && _drive.IsConnected;

    private async Task LoadDriveRootAsync()
    {
        DriveFolders.Clear();
        SelectedDriveFolder = null;
        _driveTreeAccount = _drive.Session.Account?.PermissionId;
        if (_drive.Session.Api is not { } api || _driveTreeAccount is null)
        {
            DriveTreeText = "Connect Google Drive to see its folders.";
            return;
        }

        try
        {
            DriveTreeText = "Loading…";
            var root = await api.GetItemAsync("root", CancellationToken.None);
            var node = new DriveUploadFolderViewModel(root.Id, DriveLocations.RootName, DriveLocations.RootName, LoadDriveChildrenAsync);
            DriveFolders.Add(node);
            DriveTreeText = string.Empty;
            node.IsExpanded = true;
        }
        catch (Exception ex)
        {
            DriveTreeText = $"Google Drive could not be read: {ex.Message}";
        }
    }

    private async Task LoadDriveChildrenAsync(DriveUploadFolderViewModel folder)
    {
        if (_drive.Session.Api is not { } api)
        {
            folder.AllowReload();
            return;
        }

        try
        {
            var children = await api.ListChildrenAsync(folder.Id, foldersOnly: true, CancellationToken.None);
            folder.Children.Clear();
            foreach (var child in children)
            {
                folder.Children.Add(new DriveUploadFolderViewModel(child.Id, child.Name, $"{folder.Path}/{child.Name}", LoadDriveChildrenAsync));
            }
        }
        catch (Exception ex)
        {
            folder.AllowReload();
            DriveTreeText = $"\"{folder.Path}\" could not be read: {ex.Message}";
        }
    }

    /// <summary>
    /// After an upload: reads the Drive folder's subfolders again (the upload may have created some) and
    /// opens it, so the new folders show. Its subfolders that were open are read again and stay open, and the
    /// selected folder stays selected. A folder that is not in the tree (its parent was never opened) is left.
    /// </summary>
    private async Task ShowInDriveTreeAsync(string folderId)
    {
        if (AllDriveFolders().FirstOrDefault(f => !f.IsPlaceholder && f.Id == folderId) is not { } folder)
        {
            return;
        }

        var open = Below(folder).Where(f => f.IsExpanded && !f.IsPlaceholder).Select(f => f.Id).ToHashSet(StringComparer.Ordinal);
        var selected = SelectedDriveFolder?.Id;
        folder.AllowReload();
        await folder.LoadChildrenAsync();
        folder.IsExpanded = true;
        await ReopenAsync(folder.Children, open);
        if (selected is not null && SelectedDriveFolder is { } current && !AllDriveFolders().Contains(current))
        {
            SelectedDriveFolder = AllDriveFolders().FirstOrDefault(f => f.Id == selected);
        }

        static IEnumerable<DriveUploadFolderViewModel> Below(DriveUploadFolderViewModel f) =>
            f.Children.SelectMany(c => new[] { c }.Concat(Below(c)));
    }

    private static async Task ReopenAsync(IEnumerable<DriveUploadFolderViewModel> folders, HashSet<string> open)
    {
        foreach (var folder in folders.Where(f => open.Contains(f.Id)).ToList())
        {
            await folder.LoadChildrenAsync();
            folder.IsExpanded = true;
            await ReopenAsync(folder.Children, open);
        }
    }

    // ---- Adding to the queue (drag and drop, or the Add button) ---------------------------

    /// <summary>Whether a local folder can be dropped on <paramref name="target"/>.</summary>
    public bool CanDropOn(DriveUploadFolderViewModel? target) =>
        target is { IsPlaceholder: false } && _drive.IsConnected && _driveTreeAccount is not null;

    /// <summary>Marks the Drive folder the pointer is over during a drag (null when it leaves all folders).</summary>
    public void ShowDropTarget(DriveUploadFolderViewModel? target)
    {
        foreach (var folder in AllDriveFolders())
        {
            folder.IsDropTarget = ReferenceEquals(folder, target) && CanDropOn(target);
        }
    }

    /// <summary>
    /// Adds <paramref name="local"/> to the queue, to go into <paramref name="target"/>; warns first if it could
    /// be uploaded twice. With <paramref name="intoFolder"/> its photos go straight into the Drive folder;
    /// otherwise into a folder named after it there.
    /// </summary>
    public void Drop(LocalUploadFolderViewModel local, DriveUploadFolderViewModel target, bool intoFolder)
    {
        ShowDropTarget(null);
        if (CanDropOn(target))
        {
            RequestAdd(local, target, intoFolder);
        }
    }

    /// <summary>The menu choice that puts the photos straight into the Drive folder, e.g. "Put the photos in "Summer"".</summary>
    public static string IntoFolderChoice(DriveUploadFolderViewModel target) => $"Put the photos in \"{target.Name}\"";

    /// <summary>The menu choice that makes a folder for them, e.g. "Create the folder "Inbox" in "Summer"".</summary>
    public static string AsFolderChoice(LocalUploadFolderViewModel local, DriveUploadFolderViewModel target) =>
        $"Create the folder \"{local.Name}\" in \"{target.Name}\"";

    /// <summary>The choices for the Add to queue button, for the selected folders.</summary>
    public string AddIntoText => SelectedDriveFolder is { IsPlaceholder: false } target ? IntoFolderChoice(target) : "Put the photos in the Google Drive folder";

    public string AddAsFolderText => SelectedLocalFolder is { } local && SelectedDriveFolder is { IsPlaceholder: false } target
        ? AsFolderChoice(local, target)
        : "Create the folder in the Google Drive folder";

    [RelayCommand(CanExecute = nameof(CanAddToQueue))]
    private void AddToQueue() => RequestAdd(SelectedLocalFolder!, SelectedDriveFolder!, intoFolder: false);

    [RelayCommand(CanExecute = nameof(CanAddToQueue))]
    private void AddIntoQueue() => RequestAdd(SelectedLocalFolder!, SelectedDriveFolder!, intoFolder: true);

    private bool CanAddToQueue() => SelectedLocalFolder is not null && CanDropOn(SelectedDriveFolder);

    /// <summary>The Add to queue button (which opens the two choices) can be used.</summary>
    public bool CanAdd => CanAddToQueue();

    private void RequestAdd(LocalUploadFolderViewModel local, DriveUploadFolderViewModel target, bool intoFolder)
    {
        CancelAdd();
        var path = PathUtil.Normalize(local.Path);
        if (Queue.FirstOrDefault(i => !i.IsFinished && PathUtil.Comparer.Equals(i.LocalFolder, path) && i.DriveFolderId == target.Id) is { } same)
        {
            StatusText = $"\"{same.LocalDisplay}\" is already in the queue to go to {same.DrivePath}.";
            return;
        }

        if (Queue.FirstOrDefault(i => Overlaps(i.LocalFolder, path)) is { } overlap)
        {
            var name = Display(path);
            var relation = PathUtil.Comparer.Equals(overlap.LocalFolder, path)
                ? $"\"{name}\" is already in the queue"
                : PathUtil.IsInFolder(path, overlap.LocalFolder)
                    ? $"\"{name}\" is inside \"{overlap.LocalDisplay}\", which is already in the queue"
                    : $"\"{name}\" contains \"{overlap.LocalDisplay}\", which is already in the queue";
            var when = overlap.IsFinished ? "was uploaded" : "goes";
            AddWarningText = $"{relation} ({when} to {overlap.Destination}). Uploading it to {target.Path} too can put " +
                             "the same photos in Google Drive twice. Add it anyway?";
            _pendingAdd = (local, target, intoFolder);
            OnPropertyChanged(nameof(IsConfirmingAdd));
            return;
        }

        Add(path, target, intoFolder);
    }

    [RelayCommand]
    private void ConfirmAdd()
    {
        if (_pendingAdd is { } pending)
        {
            CancelAdd();
            Add(PathUtil.Normalize(pending.Local.Path), pending.Drive, pending.IntoFolder);
        }
    }

    [RelayCommand]
    private void CancelAdd()
    {
        _pendingAdd = null;
        AddWarningText = string.Empty;
        OnPropertyChanged(nameof(IsConfirmingAdd));
    }

    private void Add(string localFolder, DriveUploadFolderViewModel target, bool intoFolder)
    {
        var item = new UploadQueueItemViewModel(localFolder, _driveTreeAccount!, target.Id, target.Path, intoFolder)
        {
            LocalDisplay = Display(localFolder),
            RemoveAfterUpload = RemoveAfterUploadDefault && CanRemoveAfterUpload,
        };
        Watch(item);
        Queue.Add(item);
        SaveQueue();
        StatusText = $"Added to the queue: {item.Title}. Click Upload to start.";
    }

    /// <summary>The path from the local tree's folder on, e.g. "Pictures/Phone backup"; the full path for folders outside it.</summary>
    private string Display(string path)
    {
        if (LocalFolder is not { } rootFolder)
        {
            return path;
        }

        var root = PathUtil.Normalize(rootFolder);
        var name = Path.GetFileName(root) is { Length: > 0 } n ? n : root;
        if (PathUtil.Comparer.Equals(path, root))
        {
            return name;
        }

        return PathUtil.IsInFolder(path, root)
            ? $"{name}/{Path.GetRelativePath(root, path).Replace(Path.DirectorySeparatorChar, '/')}"
            : path;
    }

    private static bool Overlaps(string a, string b) =>
        PathUtil.Comparer.Equals(a, b) || PathUtil.IsInFolder(a, b) || PathUtil.IsInFolder(b, a);

    [RelayCommand(CanExecute = nameof(CanRemoveFromQueue))]
    private void RemoveFromQueue()
    {
        Queue.Remove(SelectedQueueItem!);
        SelectedQueueItem = null;
        SaveQueue();
    }

    private bool CanRemoveFromQueue() => SelectedQueueItem is { IsRunning: false } && !IsBusy;

    /// <summary>
    /// Empties the queue: folders waiting to be uploaded and finished ones. Only the queue changes; nothing on
    /// this computer or in Google Drive is touched. (Remove takes out just the selected folder.)
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanClearQueue))]
    private void ClearQueue()
    {
        var waiting = Queue.Count(i => !i.IsFinished);
        Queue.Clear();
        SelectedQueueItem = null;
        SaveQueue();
        StatusText = waiting > 0
            ? $"The queue was cleared; {waiting:N0} folder(s) were not uploaded. Nothing was changed on this computer or in Google Drive."
            : "The queue was cleared.";
    }

    private bool CanClearQueue() => !IsBusy && Queue.Count > 0;

    // ---- Check and upload ----------------------------------------------------------------

    /// <summary>Reads the folders of every queued item and shows how many files are new, without uploading anything.</summary>
    [RelayCommand(IncludeCancelCommand = true, CanExecute = nameof(CanStart))]
    private async Task CheckAsync(CancellationToken cancellationToken)
    {
        SetBusy(true);
        ClearProblems();
        try
        {
            var items = Pending();
            int newFiles = 0;
            long newBytes = 0;
            foreach (var item in items)
            {
                if (await PlanAsync(item, cancellationToken) is not { } plan)
                {
                    if (cancellationToken.IsCancellationRequested)
                    {
                        return;
                    }

                    continue;
                }

                newFiles += plan.ToUpload.Count;
                newBytes += plan.BytesToUpload;
                item.State = UploadQueueState.Checked;
                item.StatusText = plan.ToUpload.Count == 0 ? "Everything is already in Google Drive." : Summary(plan);
            }

            SummaryText = $"{newFiles:N0} new files ({Formatting.FileSize(newBytes)}) in {items.Count:N0} folder(s).";
            StatusText = newFiles == 0 ? "Nothing new to upload." : "Click Upload to upload the new files.";
        }
        finally
        {
            SetBusy(false);
        }
    }

    /// <summary>
    /// Uploads the queued folders, one after the other. Each folder is checked just before it is
    /// uploaded, so files an earlier folder already put in Google Drive are skipped. After a cancel
    /// or an interruption, running it again continues where it stopped.
    /// </summary>
    [RelayCommand(IncludeCancelCommand = true, CanExecute = nameof(CanStart))]
    private async Task StartAsync(CancellationToken cancellationToken)
    {
        // Moving local files to the trash afterwards is asked for on every Upload click.
        var removing = Pending(markOtherAccounts: false).Where(i => i.RemoveAfterUpload).ToList();
        if (removing.Count > 0 && !_uploadConfirmed)
        {
            UploadConfirmationText =
                $"After uploading, the photos and videos of {string.Join(", ", removing.Select(i => $"\"{i.LocalDisplay}\""))} " +
                "whose contents are in Google Drive are moved to this computer's trash, where they can be restored. " +
                "Folders that are left empty are moved to the trash too. Continue?";
            IsConfirmingUpload = true;
            StatusText = "Nothing is uploaded or moved until you click Upload and move.";
            return;
        }

        _uploadConfirmed = false;
        IsConfirmingUpload = false;
        SetBusy(true);
        ClearProblems();
        SummaryText = string.Empty;
        Speed.Clear();
        SpeedAverage = 0;
        HasSpeedHistory = false;
        _bytesBeforeFolder = _bytesSent = 0;
        using var sampling = new CancellationTokenSource();
        var sampler = SampleSpeedAsync(sampling.Token);
        int uploaded = 0, failed = 0, folders = 0;
        string? stopped = null;
        try
        {
            var items = Pending();
            for (var index = 0; index < items.Count && stopped is null; index++)
            {
                var item = items[index];
                var prefix = items.Count > 1 ? $"Folder {index + 1} of {items.Count}: " : string.Empty;
                var plan = await PlanAsync(item, cancellationToken, prefix);
                if (plan is null)
                {
                    if (cancellationToken.IsCancellationRequested)
                    {
                        stopped = "Upload canceled. Click Upload to continue.";
                    }

                    continue;
                }

                folders++;
                if (plan.ToUpload.Count == 0)
                {
                    Finish(item, "Done: everything is already in Google Drive.");
                    await RemoveUploadedAsync(item, plan, prefix, cancellationToken);
                    continue;
                }

                item.State = UploadQueueState.Uploading;
                item.StatusText = $"Uploading {plan.ToUpload.Count:N0} file(s)…";
                _bytesBeforeFolder = _bytesSent;
                IsProgressIndeterminate = false;
                ProgressMaximum = Math.Max(1, plan.BytesToUpload);
                ProgressValue = 0;
                StatusText = $"{prefix}Uploading to {item.Destination}…";
                var step = ++_step;
                var progress = new Progress<UploadProgress>(p =>
                {
                    if (step == _step)
                    {
                        ShowProgress(p);
                    }
                });

                UploadReport report;
                try
                {
                    report = await _uploader.RunAsync(plan, progress, cancellationToken);
                }
                catch (Exception ex)
                {
                    _step++;
                    Fail(item, $"The upload failed: {ex.Message}");
                    failed++;
                    continue;
                }

                _step++;
                uploaded += report.UploadedCount;
                failed += report.FailedCount;

                // The speed graph counts the folder's sent bytes from the result too: the last progress report
                // can arrive after this point.
                _bytesSent = Math.Max(_bytesSent, _bytesBeforeFolder + report.Outcomes
                    .Where(o => o.Status == UploadOutcomeStatus.Uploaded).Sum(o => o.Item.File.Size));
                foreach (var outcome in report.Outcomes.Where(o => o.Status == UploadOutcomeStatus.Failed))
                {
                    AddProblem($"{item.LocalName}/{outcome.Item.File.RelativePath}: {outcome.Reason}");
                }

                var done = $"{report.UploadedCount:N0} uploaded" +
                           (report.FailedCount > 0 ? $", {report.FailedCount:N0} failed" : string.Empty) + ".";
                if (report.WasCanceled)
                {
                    item.State = UploadQueueState.Waiting;
                    item.StatusText = $"Canceled: {done} {report.NotStarted + report.FailedCount:N0} file(s) left.";
                    stopped = "Upload canceled. Click Upload to continue.";
                }
                else if (report.StopReason is { } reason)
                {
                    Fail(item, $"Stopped: {done} {reason}");
                    stopped = $"Upload stopped: {reason}";
                }
                else if (report.FailedCount > 0)
                {
                    Fail(item, $"{done} Click Upload to try the failed files again.");
                }
                else
                {
                    Finish(item, $"Done: {done}");
                }

                if (!report.WasCanceled)
                {
                    // Also after failures or a stop: what Drive confirmed is safe to move; the rest is kept.
                    await RemoveUploadedAsync(item, plan, prefix, cancellationToken);
                }

                if (report.UploadedCount > 0)
                {
                    await ShowInDriveTreeAsync(item.DriveFolderId); // new folders appear right away
                }
            }

            CurrentFileText = string.Empty;
            StatusText = stopped ?? (folders == 0 && items.Count > 0
                ? "No folder could be uploaded. See the queue for why."
                : $"Upload finished: {uploaded:N0} uploaded" + (failed > 0 ? $", {failed:N0} failed." : "."));
        }
        finally
        {
            await sampling.CancelAsync();
            await sampler;
            SaveQueue();
            SetBusy(false);
            if (_foldersRemoved)
            {
                _foldersRemoved = false;
                await RefreshLocalAsync(); // emptied folders are gone from the tree
            }
        }
    }

    // Set when moving uploaded files to the trash also removed emptied folders, so the local tree is read again.
    private bool _foldersRemoved;

    private bool CanStart() => !IsBusy && _drive.CanUpload && Queue.Any(i => !i.IsFinished);

    [RelayCommand]
    private async Task ConfirmUploadAsync()
    {
        IsConfirmingUpload = false;
        _uploadConfirmed = true;
        try
        {
            await StartCommand.ExecuteAsync(null);
        }
        finally
        {
            _uploadConfirmed = false;
        }
    }

    [RelayCommand]
    private void CancelUpload()
    {
        IsConfirmingUpload = false;
        StatusText = "Nothing was uploaded or moved.";
    }

    /// <summary>Moves the local files of <paramref name="item"/> whose contents Drive has to the trash, if the item asks for it.</summary>
    private async Task RemoveUploadedAsync(UploadQueueItemViewModel item, UploadPlan plan, string prefix, CancellationToken cancellationToken)
    {
        if (!item.RemoveAfterUpload || _remover is null)
        {
            return;
        }

        IsProgressIndeterminate = true;
        var step = ++_step;
        var status = new Progress<string>(text =>
        {
            if (step == _step)
            {
                StatusText = prefix + text;
            }
        });
        try
        {
            var report = await _remover.RemoveAsync(plan, status, cancellationToken, keepFolder: LocalFolder);
            _foldersRemoved |= report.FoldersMoved > 0 || report.Moved > 0; // the tree's counts changed too
            foreach (var reason in report.Kept)
            {
                AddProblem($"{item.LocalName}/{reason}");
            }

            foreach (var reason in report.FoldersKept ?? [])
            {
                AddProblem(reason);
            }

            item.StatusText += $" {report.Moved:N0} file(s) ({Formatting.FileSize(report.BytesMoved)}){FoldersText(report)} moved to this computer's trash" +
                               (report.Kept.Count > 0 ? $", {report.Kept.Count:N0} kept (see Problems)." : ".") + FoldersKeptText(report);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            item.StatusText += " Moving the uploaded files to the trash was canceled.";
        }
        catch (Exception ex)
        {
            item.StatusText += $" The uploaded files could not be moved to the trash: {ex.Message}";
        }
        finally
        {
            _step++;
            IsProgressIndeterminate = false;
        }
    }

    // ---- Moving uploaded files to the trash later -------------------------------------------

    private (UploadPlan Plan, IReadOnlyList<PhotoSift.Core.Import.ImportItem> Files)? _cleanUp;

    /// <summary>Asking before moving uploaded files to the trash; see <see cref="CleanUpConfirmationText"/>.</summary>
    [ObservableProperty]
    public partial bool IsConfirmingCleanUp { get; private set; }

    [ObservableProperty]
    public partial string CleanUpConfirmationText { get; private set; } = string.Empty;

    /// <summary>
    /// For a folder uploaded without "Move to trash after upload": finds its local photos and videos
    /// whose contents are in Google Drive and asks before moving them to the trash. Works on the
    /// selected queued folder, or else on the folders selected in the two trees.
    /// </summary>
    [RelayCommand(IncludeCancelCommand = true, CanExecute = nameof(CanCleanUp))]
    private async Task CleanUpAsync(CancellationToken cancellationToken)
    {
        if (CleanUpTarget() is not { } target || _drive.Session.Api is not { } api || _remover is null)
        {
            return;
        }

        CancelCleanUp();
        SetBusy(true);
        ClearProblems();
        SummaryText = string.Empty;
        IsProgressIndeterminate = true;
        var step = ++_step;
        var status = new Progress<string>(text =>
        {
            if (step == _step)
            {
                StatusText = text;
            }
        });
        try
        {
            StatusText = "Reading the Google Drive folder…";
            var plan = await _uploader.PlanAsync(
                api, target.Local, new DriveFolderTarget(target.Account, target.FolderId, target.DrivePath), status, cancellationToken);
            var check = await _remover.CheckAsync(plan, status, cancellationToken);
            _step++;
            foreach (var reason in check.Kept)
            {
                AddProblem($"{target.Name}/{reason}");
            }

            if (check.InDrive.Count == 0)
            {
                StatusText = $"No photos or videos in \"{target.Name}\" are in {target.DrivePath}, so nothing is moved.";
                return;
            }

            _cleanUp = (plan, check.InDrive);
            CleanUpConfirmationText =
                $"Move {check.InDrive.Count:N0} file(s) ({Formatting.FileSize(check.Bytes)}) in \"{target.Name}\" to this computer's trash? " +
                $"Their contents are in Google Drive ({target.DrivePath}). Folders that are left empty are moved to the trash too. " +
                "You can restore them from the trash." +
                (check.Kept.Count > 0 ? $" {check.Kept.Count:N0} file(s) are kept (see Problems)." : string.Empty);
            IsConfirmingCleanUp = true;
            StatusText = "Nothing is moved until you click Move to trash.";
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _step++;
            StatusText = "Canceled.";
        }
        catch (Exception ex)
        {
            _step++;
            StatusText = $"The folders could not be read: {ex.Message}";
        }
        finally
        {
            IsProgressIndeterminate = false;
            SetBusy(false);
        }
    }

    private bool CanCleanUp() => _remover is not null && !IsBusy && _drive.IsConnected && CleanUpTarget() is not null;

    [RelayCommand(IncludeCancelCommand = true)]
    private async Task ConfirmCleanUpAsync(CancellationToken cancellationToken)
    {
        if (_cleanUp is not { } cleanUp || _remover is null)
        {
            CancelCleanUp();
            return;
        }

        IsConfirmingCleanUp = false;
        _cleanUp = null;
        SetBusy(true);
        IsProgressIndeterminate = true;
        var step = ++_step;
        var status = new Progress<string>(text =>
        {
            if (step == _step)
            {
                StatusText = text;
            }
        });
        try
        {
            var report = await _remover.MoveAsync(cleanUp.Plan, cleanUp.Files, status, cancellationToken, keepFolder: LocalFolder);
            _step++;
            foreach (var reason in report.Kept.Concat(report.FoldersKept ?? []))
            {
                AddProblem(reason);
            }

            StatusText = $"{report.Moved:N0} file(s) ({Formatting.FileSize(report.BytesMoved)}){FoldersText(report)} moved to this computer's trash" +
                         (report.Kept.Count > 0 ? $", {report.Kept.Count:N0} kept (see Problems)." : ".") + FoldersKeptText(report);
            if (report.FoldersMoved > 0 || report.Moved > 0)
            {
                await RefreshLocalAsync(); // emptied folders are gone, and the counts changed
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _step++;
            StatusText = "Canceled. Files already moved are in the trash.";
        }
        catch (Exception ex)
        {
            _step++;
            StatusText = $"The files could not be moved to the trash: {ex.Message}";
        }
        finally
        {
            IsProgressIndeterminate = false;
            SetBusy(false);
        }
    }

    [RelayCommand]
    private void CancelCleanUp()
    {
        if (IsConfirmingCleanUp)
        {
            StatusText = "Nothing was moved.";
        }

        IsConfirmingCleanUp = false;
        _cleanUp = null;
    }

    /// <summary>The selected queued folder (not while uploading), or else the folders selected in the two trees.</summary>
    private (string Local, string Name, string Account, string FolderId, string DrivePath)? CleanUpTarget()
    {
        var account = _drive.Session.Account?.PermissionId;
        if (SelectedQueueItem is { IsRunning: false } item)
        {
            return item.AccountId == account
                ? (item.LocalFolder, item.LocalDisplay, item.AccountId, item.DriveFolderId, item.DrivePath)
                : null;
        }

        return SelectedLocalFolder is { } local && SelectedDriveFolder is { IsPlaceholder: false } drive && account is not null &&
               account == _driveTreeAccount
            ? (PathUtil.Normalize(local.Path), Display(PathUtil.Normalize(local.Path)), account, drive.Id, drive.Path)
            : null;
    }

    private void Watch(UploadQueueItemViewModel item) => item.PropertyChanged += (_, e) =>
    {
        if (e.PropertyName == nameof(UploadQueueItemViewModel.RemoveAfterUpload))
        {
            SaveQueue();
        }
    };

    /// <summary>The queued items that are not uploaded yet, for the connected account; items of other accounts are marked.</summary>
    private List<UploadQueueItemViewModel> Pending(bool markOtherAccounts = true)
    {
        var account = _drive.Session.Account?.PermissionId;
        var pending = new List<UploadQueueItemViewModel>();
        foreach (var item in Queue.Where(i => !i.IsFinished))
        {
            if (item.AccountId == account)
            {
                pending.Add(item);
            }
            else if (markOtherAccounts)
            {
                item.State = UploadQueueState.Failed;
                item.StatusText = "This folder was queued for another Google account. Connect that account to upload it.";
            }
        }

        return pending;
    }

    private async Task<UploadPlan?> PlanAsync(UploadQueueItemViewModel item, CancellationToken cancellationToken, string prefix = "")
    {
        FilesLeftText = string.Empty;
        CurrentFileText = string.Empty;
        IsProgressIndeterminate = true;
        item.State = UploadQueueState.Checking;
        item.StatusText = "Checking…";
        StatusText = $"{prefix}Reading {item.LocalName}…";
        var step = ++_step;
        try
        {
            if (_drive.Session.Api is not { } api)
            {
                Fail(item, "Connect Google Drive first.");
                return null;
            }

            if (!Directory.Exists(item.LocalFolder))
            {
                Fail(item, "The folder on this computer no longer exists.");
                return null;
            }

            var status = new Progress<string>(text =>
            {
                if (step == _step)
                {
                    StatusText = prefix + text;
                }
            });
            var plan = await _uploader.PlanAsync(
                api, item.LocalFolder, new DriveFolderTarget(item.AccountId, item.DriveFolderId, item.DrivePath), status, cancellationToken,
                item.IntoFolder);
            _step++;
            foreach (var problem in plan.Problems)
            {
                AddProblem($"{item.LocalName}: {problem}");
            }

            item.StatusText = Summary(plan);
            return plan;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _step++;
            item.State = UploadQueueState.Waiting;
            item.StatusText = "Canceled.";
            StatusText = "Canceled.";
            return null;
        }
        catch (Exception ex)
        {
            _step++;
            Fail(item, $"The folders could not be read: {ex.Message}");
            return null;
        }
        finally
        {
            IsProgressIndeterminate = false;
        }
    }

    /// <summary>" and 2 emptied folder(s)", or nothing.</summary>
    private static string FoldersText(LocalRemovalReport report) =>
        report.FoldersMoved > 0 ? $" and {report.FoldersMoved:N0} emptied folder(s)" : string.Empty;

    /// <summary>" 1 folder kept (see Problems).", or nothing.</summary>
    private static string FoldersKeptText(LocalRemovalReport report) =>
        report.FoldersKept is { Count: > 0 } folders ? $" {folders.Count:N0} folder(s) kept (see Problems)." : string.Empty;

    private static string Summary(UploadPlan plan) =>
        $"{plan.ToUpload.Count:N0} new files ({Formatting.FileSize(plan.BytesToUpload)}) · " +
        $"{plan.AlreadyOnDrive:N0} already in Google Drive · {plan.UploadedBefore:N0} uploaded before" +
        (plan.DuplicatesInFolder > 0 ? $" · {plan.DuplicatesInFolder:N0} identical copies skipped" : string.Empty) +
        (plan.Resumed > 0 ? $" · {plan.Resumed:N0} interrupted upload(s) continue" : string.Empty);

    private static void Finish(UploadQueueItemViewModel item, string text)
    {
        item.State = UploadQueueState.Done;
        item.StatusText = text;
    }

    private static void Fail(UploadQueueItemViewModel item, string text)
    {
        item.State = UploadQueueState.Failed;
        item.StatusText = text;
    }

    /// <summary>Every second while uploading: the bytes sent in that second, for the graph (0 when it is stuck).</summary>
    private async Task SampleSpeedAsync(CancellationToken cancellationToken)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var lastTime = TimeSpan.Zero;
        var lastBytes = 0L;
        try
        {
            while (true)
            {
                await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);
                var now = clock.Elapsed;
                var sent = _bytesSent;
                Speed.Add((sent - lastBytes) / Math.Max(0.001, (now - lastTime).TotalSeconds));
                SpeedAverage = Speed.Average;
                HasSpeedHistory |= sent > 0;
                (lastTime, lastBytes) = (now, sent);
            }
        }
        catch (OperationCanceledException)
        {
            // The upload ended: a last sample for what arrived since the last one (a request's bytes count
            // when it finishes, so the end of an upload can fall between two samples).
            var now = clock.Elapsed;
            if (_bytesSent > lastBytes)
            {
                Speed.Add((_bytesSent - lastBytes) / Math.Max(0.001, (now - lastTime).TotalSeconds));
                SpeedAverage = Speed.Average;
                HasSpeedHistory = true;
            }
        }
    }

    private void ShowProgress(UploadProgress p)
    {
        _bytesSent = Math.Max(_bytesSent, _bytesBeforeFolder + p.UploadedBytes);
        ProgressValue = p.UploadedBytes;
        FilesLeftText = $"{p.FilesLeft:N0} of {p.TotalFiles:N0} files left · " +
                        $"{Formatting.FileSize(p.UploadedBytes)} of {Formatting.FileSize(p.TotalBytes)}" +
                        (p.BytesPerSecond > 0
                            ? $" · {Formatting.FileSize((long)p.BytesPerSecond)}/s · {Formatting.TimeLeft((p.TotalBytes - p.UploadedBytes) / p.BytesPerSecond)}"
                            : string.Empty) +
                        (p.FailedFiles > 0 ? $" · {p.FailedFiles:N0} failed" : string.Empty);
        CurrentFileText = p.CurrentFile ?? string.Empty;
    }

    private void AddProblem(string problem)
    {
        Problems.Add(problem);
        OnPropertyChanged(nameof(HasProblems));
    }

    private void ClearProblems()
    {
        Problems.Clear();
        OnPropertyChanged(nameof(HasProblems));
    }

    private void SetBusy(bool busy)
    {
        IsBusy = busy;
        _drive.SetAppBusy(busy, BusyPart);
    }

    // ---- Saving the queue ------------------------------------------------------------------

    private sealed record SavedItem(string Local, string Account, string FolderId, string DrivePath, bool RemoveAfterUpload = false,
        bool IntoFolder = false);

    /// <summary>Folders not uploaded yet are remembered, so the queue survives a restart.</summary>
    private void SaveQueue()
    {
        var saved = Queue.Where(i => !i.IsFinished)
            .Select(i => new SavedItem(i.LocalFolder, i.AccountId, i.DriveFolderId, i.DrivePath, i.RemoveAfterUpload, i.IntoFolder))
            .ToList();
        _journal.SetSetting(QueueSetting, JsonSerializer.Serialize(saved));
    }

    private void LoadQueue()
    {
        if (_journal.GetSetting(QueueSetting) is not { Length: > 0 } json)
        {
            return;
        }

        try
        {
            foreach (var item in JsonSerializer.Deserialize<List<SavedItem>>(json) ?? [])
            {
                var queued = new UploadQueueItemViewModel(item.Local, item.Account, item.FolderId, item.DrivePath, item.IntoFolder)
                {
                    LocalDisplay = Display(item.Local),
                    RemoveAfterUpload = item.RemoveAfterUpload && CanRemoveAfterUpload,
                };
                Watch(queued);
                Queue.Add(queued);
            }
        }
        catch (JsonException)
        {
            StatusText = "The saved upload queue could not be read, so it is empty. " + IdleText;
        }
    }

    // ---- Connection changes ----------------------------------------------------------------

    private IEnumerable<DriveUploadFolderViewModel> AllDriveFolders()
    {
        var stack = new Stack<DriveUploadFolderViewModel>(DriveFolders);
        while (stack.Count > 0)
        {
            var folder = stack.Pop();
            yield return folder;
            foreach (var child in folder.Children)
            {
                stack.Push(child);
            }
        }
    }

    private void OnDriveChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(GoogleDriveViewModel.IsConnected) or nameof(GoogleDriveViewModel.CanUpload)
            or nameof(GoogleDriveViewModel.IsAvailable))
        {
            OnPropertyChanged(nameof(ConnectionText));
            OnPropertyChanged(nameof(HasConnectionText));
            CheckCommand.NotifyCanExecuteChanged();
            StartCommand.NotifyCanExecuteChanged();
            RefreshDriveCommand.NotifyCanExecuteChanged();
            AddToQueueCommand.NotifyCanExecuteChanged();
            AddIntoQueueCommand.NotifyCanExecuteChanged();
            OnPropertyChanged(nameof(CanAdd));
            CleanUpCommand.NotifyCanExecuteChanged();
            if (_drive.Session.Account?.PermissionId != _driveTreeAccount)
            {
                _ = LoadDriveRootAsync();
            }
        }
    }
}
