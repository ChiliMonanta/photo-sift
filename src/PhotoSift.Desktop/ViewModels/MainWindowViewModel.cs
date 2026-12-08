using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PhotoSift.Core;
using PhotoSift.Core.Deletion;
using PhotoSift.Core.GoogleDrive;
using PhotoSift.Core.Scanning;
using PhotoSift.Core.Selection;
using PhotoSift.Core.Sources;
using PhotoSift.Desktop.Services;

namespace PhotoSift.Desktop.ViewModels;

public sealed partial class MainWindowViewModel : ObservableObject
{
    private readonly DuplicateScanner _scanner;
    private readonly SafeDeleter _deleter;
    private readonly IFolderPicker _folderPicker;
    private readonly ThumbnailLoader _thumbnailLoader;

    /// <summary>A new version is out (the bar at the top), and About PhotoSift.</summary>
    public UpdatesViewModel? Updates { get; }

    public MainWindowViewModel(
        DuplicateScanner scanner,
        SafeDeleter deleter,
        IFolderPicker folderPicker,
        ThumbnailLoader thumbnailLoader,
        string? startupWarning = null,
        GoogleDriveViewModel? drive = null,
        ImportViewModel? import = null,
        SortViewModel? sort = null,
        ISettingsStore? settings = null,
        UpdatesViewModel? updates = null)
    {
        Sort = sort;
        Updates = updates;
        Import = import;
        _scanner = scanner;
        _deleter = deleter;
        _folderPicker = folderPicker;
        _thumbnailLoader = thumbnailLoader;
        VideoPreviewHelp.Watch(thumbnailLoader, () => ShowVideoPreviewHelp = true);
        Drive = drive;
        if (drive is not null)
        {
            drive.AddFolder = AddDriveFolder;

            // Connecting with more access (or disconnecting) changes which Drive copies can be moved to the trash.
            drive.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName is nameof(GoogleDriveViewModel.CanUpload) or nameof(GoogleDriveViewModel.IsConnected))
                {
                    RefreshTrashAvailability();
                }
            };
        }

        // Master folders are always scanned: one added is added to the folders to scan, and a folder removed from
        // them is no longer a master folder.
        Folders.CollectionChanged += (_, _) =>
        {
            foreach (var master in MasterFolders.Where(m => !Folders.Contains(m, PathUtil.Comparer)).ToList())
            {
                MasterFolders.Remove(master);
            }

            ScanCommand.NotifyCanExecuteChanged();
            UpdateFolderRows();
        };
        MasterFolders.CollectionChanged += (_, _) =>
        {
            foreach (var master in MasterFolders.Where(m => !Folders.Contains(m, PathUtil.Comparer)).ToList())
            {
                Folders.Add(master);
            }

            OnPropertyChanged(nameof(HasMasterFolders));
            ApplyMasterFoldersCommand.NotifyCanExecuteChanged();
            UpdateFolderRows();
        };
        Issues.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasIssues));
        Groups.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasGroups));
        if (startupWarning is not null)
        {
            Issues.Add(startupWarning);
        }

        Remember(settings);
    }

    /// <summary>Some videos got no preview because FFmpeg is not installed: the window says how to install it.</summary>
    [ObservableProperty]
    public partial bool ShowVideoPreviewHelp { get; set; }

    /// <summary>Google Drive connection and folder browser; null when the app runs without Drive support.</summary>
    public GoogleDriveViewModel? Drive { get; }

    public bool HasDrive => Drive is not null;

    /// <summary>Phone import (the "Import from phone" tab); null when the settings could not be opened.</summary>
    public ImportViewModel? Import { get; }

    /// <summary>Sorting photos into folders (the "Sort photos" tab).</summary>
    public SortViewModel? Sort { get; }

    public bool HasSort => Sort is not null;

    /// <summary>The scan found duplicates to show.</summary>
    public bool HasGroups => Groups.Count > 0;

    public bool HasImport => Import is not null;

    // ---- Folders -------------------------------------------------------------

    /// <summary>The folders to scan, master folders included.</summary>
    public ObservableCollection<string> Folders { get; } = [];

    /// <summary>
    /// The folders to scan that are master folders: copies in them are kept, and copies outside all of them are marked
    /// by the master rule. Always also in <see cref="Folders"/>.
    /// </summary>
    public ObservableCollection<string> MasterFolders { get; } = [];

    /// <summary>The one list shown: every folder to scan, ★ for master folders.</summary>
    public ObservableCollection<ScanFolderRow> FolderRows { get; } = [];

    public bool HasMasterFolders => MasterFolders.Count > 0;

    private void UpdateFolderRows()
    {
        FolderRows.Clear();
        foreach (var folder in Folders)
        {
            FolderRows.Add(new ScanFolderRow(folder, MasterFolders.Contains(folder, PathUtil.Comparer)));
        }
    }

    /// <summary>Files marked by the master rule (not by the user), so the rule can be undone when masters change.</summary>
    private readonly HashSet<string> _markedByMasterRule = new(PathUtil.Comparer);

    /// <summary>Copies the user chose to keep ("Keep this copy"); the master rule never marks them.</summary>
    private readonly HashSet<string> _keptByUser = new(PathUtil.Comparer);

    [RelayCommand(CanExecute = nameof(IsIdle))]
    private async Task AddFoldersAsync()
    {
        var result = await _folderPicker.PickFoldersAsync("Select folders to scan", allowMultiple: true);
        foreach (var path in result.LocalPaths)
        {
            var normalized = PathUtil.Normalize(path);
            if (!Folders.Contains(normalized, PathUtil.Comparer))
            {
                Folders.Add(normalized);
            }
        }

        ReportNonLocalFolders(result);
    }

    /// <summary>✕ on a row: the folder is no longer scanned (nor a master folder). Nothing on disk or in Drive changes.</summary>
    [RelayCommand(CanExecute = nameof(CanChangeFolder))]
    private void RemoveFolder(ScanFolderRow? row)
    {
        if (row is null || Folders.FirstOrDefault(f => PathUtil.Comparer.Equals(f, row.Location)) is not { } folder)
        {
            return;
        }

        var wasMaster = MasterFolders.Contains(folder, PathUtil.Comparer);
        Folders.Remove(folder);
        if (wasMaster)
        {
            ApplyMasterFolders();
        }
    }

    /// <summary>★ on a row: makes the folder a master folder, or an ordinary folder to scan again, and applies the rule.</summary>
    [RelayCommand(CanExecute = nameof(CanChangeFolder))]
    private void ToggleMaster(ScanFolderRow? row)
    {
        if (row is not null)
        {
            SetMaster(row.Location, !row.IsMaster);
        }
    }

    private bool CanChangeFolder(ScanFolderRow? row) => row is not null && IsIdle();

    /// <summary>Makes a folder a master folder (adding it to the folders to scan) or no longer one, then applies the rule.</summary>
    public void SetMaster(string location, bool isMaster)
    {
        if (!IsIdle())
        {
            return;
        }

        var master = MasterFolders.FirstOrDefault(m => PathUtil.Comparer.Equals(m, location));
        if (isMaster && master is null)
        {
            MasterFolders.Add(location);
        }
        else if (!isMaster && master is not null)
        {
            MasterFolders.Remove(master);
        }
        else
        {
            return;
        }

        ApplyMasterFolders();
    }

    /// <summary>Adds a folder chosen in the Google Drive browser to the folders to scan or the master folders.</summary>
    public void AddDriveFolder(string location, string label, bool asMaster)
    {
        if (!IsIdle())
        {
            return;
        }

        LocationLabels.Register(location, label);
        if (asMaster)
        {
            SetMaster(location, true);
        }
        else if (!Folders.Contains(location, PathUtil.Comparer))
        {
            Folders.Add(location);
        }
    }

    /// <summary>
    /// In groups with a copy in any master folder, marks every copy outside all master folders.
    /// Groups without a master copy, and copies inside a master folder, are left untouched.
    /// Marks the rule set earlier that no longer apply (e.g. after a master folder was removed)
    /// are cleared; marks the user set manually are never changed.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanChangeMasterFolders))]
    private void ApplyMasterFolders()
    {
        UpdateMasterFlags();

        var toMark = MasterFolderSelector
            .SelectCopiesOutsideMasters(Groups.Select(g => g.Group), MasterFolders, _scanner.Sources)
            .Select(f => f.Path)
            .ToHashSet(PathUtil.Comparer);

        var readOnlyKept = 0;
        var unmarked = 0;
        foreach (var entry in AllFiles().Where(f => _markedByMasterRule.Contains(f.Path) && !toMark.Contains(f.Path)))
        {
            if (entry.IsMarked)
            {
                entry.IsMarked = false;
                unmarked++;
            }

            _markedByMasterRule.Remove(entry.Path);
        }

        foreach (var entry in AllFiles().Where(f => !f.IsTrashed && !f.IsMarked && toMark.Contains(f.Path) && !_keptByUser.Contains(f.Path)))
        {
            if (entry.IsReadOnly)
            {
                readOnlyKept++;
                continue;
            }

            entry.IsMarked = true;
            if (entry.IsMarked)
            {
                _markedByMasterRule.Add(entry.Path);
            }
        }

        if (Groups.Count == 0)
        {
            return;
        }

        StatusText = MasterFolders.Count == 0
            ? $"No master folders: {unmarked} mark(s) set by the master rule were removed."
            : $"Master folders applied: {toMark.Count - readOnlyKept} copies outside the master folders are marked for deletion." +
              (readOnlyKept > 0 ? $" {readOnlyKept} read-only Google Drive copies outside them are kept." : string.Empty);
    }

    private bool CanChangeMasterFolders() => MasterFolders.Count > 0 && IsIdle();

    // ---- Keeping from the results (right-click a file) ------------------------

    /// <summary>
    /// "Keep this copy": marks the other copies in its group for deletion and keeps this one, also when
    /// master folders are applied later. Read-only and trashed copies are left as they are.
    /// </summary>
    public void KeepOnly(FileEntryViewModel entry)
    {
        if (!IsIdle() || entry.IsTrashed || Groups.FirstOrDefault(g => g.Files.Contains(entry)) is not { } group)
        {
            return;
        }

        _keptByUser.Add(entry.Path);
        _markedByMasterRule.Remove(entry.Path);
        entry.IsMarked = false;

        var readOnly = 0;
        foreach (var other in group.Files.Where(f => !ReferenceEquals(f, entry) && !f.IsTrashed))
        {
            if (other.IsReadOnly)
            {
                readOnly++;
                continue;
            }

            _keptByUser.Remove(other.Path);
            other.IsMarked = true;
        }

        var marked = group.Files.Count(f => !ReferenceEquals(f, entry) && f.IsMarked);
        StatusText = $"Keeping {entry.FileName} in {entry.DirectoryPath}: {marked} other copy(ies) of it marked for deletion." +
                     (readOnly > 0 ? $" {readOnly} read-only Google Drive copy(ies) are kept." : string.Empty);
    }

    /// <summary>
    /// The folders offered for "Keep everything in folder": the file's folder and the folders above it,
    /// up to the scanned folder it was found in (innermost first).
    /// </summary>
    public IReadOnlyList<SourceFolder> KeepFolderChoices(FileEntryViewModel entry)
    {
        var all = _scanner.Sources.Get(entry.File.SourceId)?.ContainingFolders(entry.File) ?? [];
        var choices = new List<SourceFolder>();
        foreach (var folder in all)
        {
            choices.Add(folder);
            if (Folders.Contains(folder.Location, PathUtil.Comparer))
            {
                // Local paths are shown from the scanned folder's name on (e.g. "Photos/2024/Summer"), not in full.
                var above = PathUtil.IsLocal(folder.Location) ? Path.GetDirectoryName(folder.Location) : null;
                return string.IsNullOrEmpty(above)
                    ? choices
                    : choices.Select(c => c with { DisplayPath = Path.GetRelativePath(above, c.Location) }).ToList();
            }
        }

        // The scanned folder is no longer in the list (or was not found): offer only the file's own folder.
        return all.Count > 0 ? [all[0]] : [];
    }

    /// <summary>
    /// "Keep everything in folder": makes the folder a master folder (a ★ row in the list, added when it is not
    /// there) and applies the rule to all groups.
    /// </summary>
    public void KeepFolder(SourceFolder folder)
    {
        if (!IsIdle())
        {
            return;
        }

        if (DriveLocations.IsDrive(folder.Location))
        {
            LocationLabels.Register(folder.Location, $"Google Drive: {folder.DisplayPath}");
        }

        if (MasterFolders.Contains(folder.Location, PathUtil.Comparer))
        {
            ApplyMasterFolders();
            return;
        }

        SetMaster(folder.Location, true);
    }

    // ---- Scanning ------------------------------------------------------------

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanReviewDeletion))]
    [NotifyCanExecuteChangedFor(nameof(ScanCommand), nameof(AddFoldersCommand), nameof(RemoveFolderCommand),
        nameof(ToggleMasterCommand), nameof(ApplyMasterFoldersCommand), nameof(ReviewDeletionCommand), nameof(ConfirmDeletionCommand), nameof(SelectNoneCommand))]
    public partial bool IsScanning { get; private set; }

    partial void OnIsScanningChanged(bool value) => Drive?.SetAppBusy(!IsIdle());

    [ObservableProperty]
    public partial double ProgressValue { get; private set; }

    [ObservableProperty]
    public partial double ProgressMaximum { get; private set; } = 1;

    [ObservableProperty]
    public partial bool IsProgressIndeterminate { get; private set; }

    [ObservableProperty]
    public partial string StatusText { get; private set; } = "Add one or more folders, then start a scan.";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanReviewDeletion), nameof(IsScanIncomplete), nameof(ScanSummary))]
    // The confirm button is created with the window, before any scan: it must hear when a scan result arrives.
    [NotifyCanExecuteChangedFor(nameof(ReviewDeletionCommand), nameof(ConfirmDeletionCommand))]
    public partial ScanResult? CurrentScan { get; private set; }

    public bool IsScanIncomplete => CurrentScan is { IsComplete: false };

    public string ScanSummary => CurrentScan switch
    {
        null => string.Empty,
        { WasCanceled: true } => "Scan canceled — results are incomplete. Review is possible, but deletion is disabled.",
        { IsComplete: false } => $"{CurrentScan.Errors.Count} file(s) or folder(s) could not be scanned — results are incomplete. Deletion is disabled.",
        _ => string.Empty,
    };

    public ObservableCollection<DuplicateGroupViewModel> Groups { get; } = [];

    public ObservableCollection<string> Issues { get; } = [];

    public bool HasIssues => Issues.Count > 0;

    [RelayCommand(IncludeCancelCommand = true, CanExecute = nameof(CanScan))]
    private async Task ScanAsync(CancellationToken cancellationToken)
    {
        IsScanning = true;
        CurrentScan = null;
        Groups.Clear();
        Issues.Clear();
        MarkedCount = 0;
        IsProgressIndeterminate = true;
        ProgressValue = 0;
        StatusText = "Scanning…";
        WarnAboutDriveForDesktop();

        var progress = new Progress<ScanProgress>(p =>
        {
            if (!IsScanning)
            {
                return;
            }

            IsProgressIndeterminate = !p.EnumerationComplete;
            ProgressMaximum = Math.Max(1, p.FilesDiscovered);
            ProgressValue = p.FilesProcessed;
            StatusText = p.EnumerationComplete
                ? $"Hashing… {p.FilesProcessed:N0} of {p.FilesDiscovered:N0} photos and videos"
                : $"Finding photos and videos… {p.FilesDiscovered:N0} found, {p.FilesProcessed:N0} hashed";
        });

        try
        {
            var result = await _scanner.ScanAsync(Folders.ToList(), progress, cancellationToken);
            ShowResult(result);
        }
        catch (Exception ex)
        {
            StatusText = "The scan failed.";
            Issues.Add($"Scan failed: {ex.Message}");
        }
        finally
        {
            IsScanning = false;
            IsProgressIndeterminate = false;
        }
    }

    private bool CanScan() => Folders.Count > 0 && IsIdle();

    private void ShowResult(ScanResult result)
    {
        _markedByMasterRule.Clear();
        _keptByUser.Clear();
        foreach (var group in result.Groups)
        {
            Groups.Add(new DuplicateGroupViewModel(group, _thumbnailLoader, OnMarkChanged, ReadOnlyReason));
        }

        foreach (var error in result.Errors)
        {
            Issues.Add($"Error: {error.Path} — {error.Reason}");
        }

        foreach (var notice in result.Notices)
        {
            Issues.Add($"Note: {notice.Path} — {notice.Message}");
        }

        CurrentScan = result;
        ProgressMaximum = Math.Max(1, result.FilesScanned);
        ProgressValue = result.FilesScanned;

        var copies = result.Groups.Sum(g => g.Files.Count);
        StatusText = $"{(result.WasCanceled ? "Scan canceled" : "Scan finished")}: {ScannedText(result)}, " +
                     $"{result.Groups.Count:N0} duplicate groups ({copies:N0} files), {result.Errors.Count:N0} errors.";

        if (MasterFolders.Count > 0)
        {
            ApplyMasterFolders();
        }
    }

    /// <summary>How many photos and videos were compared from where: read and hashed on this computer, or by Drive's checksum.</summary>
    private static string ScannedText(ScanResult result)
    {
        var local = result.FilesBySource.GetValueOrDefault(LocalFileSource.SourceId);
        var drive = result.FilesBySource.GetValueOrDefault(GoogleDriveFileSource.SourceId);
        return drive == 0
            ? $"{local:N0} photos and videos read and hashed"
            : $"{local:N0} photos and videos read and hashed on this computer and {drive:N0} in Google Drive (by Drive's MD5 checksum)";
    }

    // ---- Marking and deletion ------------------------------------------------

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanReviewDeletion), nameof(MarkedSummary))]
    [NotifyCanExecuteChangedFor(nameof(ReviewDeletionCommand), nameof(SelectNoneCommand))]
    public partial int MarkedCount { get; private set; }

    public string MarkedSummary => $"{MarkedCount:N0} file(s) marked for deletion";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanReviewDeletion), nameof(IsOverlayVisible))]
    [NotifyCanExecuteChangedFor(nameof(ReviewDeletionCommand), nameof(ConfirmDeletionCommand), nameof(ScanCommand),
        nameof(AddFoldersCommand), nameof(RemoveFolderCommand), nameof(ToggleMasterCommand), nameof(ApplyMasterFoldersCommand),
        nameof(SelectNoneCommand))]
    public partial bool IsDeleting { get; private set; }

    /// <summary>While moving to the trash: files done so far, of <see cref="DeletionTotal"/>.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DeletionProgressText))]
    public partial int DeletionDone { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DeletionProgressText))]
    public partial int DeletionTotal { get; private set; }

    /// <summary>"Checking and moving to the trash… 12 of 40".</summary>
    public string DeletionProgressText => $"Checking each file and moving it to the trash… {DeletionDone:N0} of {DeletionTotal:N0}";

    partial void OnIsDeletingChanged(bool value) => Drive?.SetAppBusy(!IsIdle());

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsOverlayVisible))]
    public partial bool IsConfirmingDeletion { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsOverlayVisible))]
    public partial bool IsShowingDeletionReport { get; private set; }

    /// <summary>The overlay covers the window while asking, while moving files to the trash (the window is locked), and for the result.</summary>
    public bool IsOverlayVisible => IsConfirmingDeletion || IsDeleting || IsShowingDeletionReport;

    [ObservableProperty]
    public partial string DeletionReportSummary { get; private set; } = string.Empty;

    public ObservableCollection<FileEntryViewModel> PendingDeletion { get; } = [];

    /// <summary>Said in the question when some of the files are in Google Drive.</summary>
    [ObservableProperty]
    public partial string PendingDriveText { get; private set; } = string.Empty;

    public bool HasPendingDrive => PendingDriveText.Length > 0;

    partial void OnPendingDriveTextChanged(string value) => OnPropertyChanged(nameof(HasPendingDrive));

    /// <summary>The result's problems by kind (not file by file): how many, why, where they are now.</summary>
    public ObservableCollection<ProblemGroup> DeletionReportProblems { get; } = [];

    /// <summary>The result file by file, with full paths: what Copy log copies.</summary>
    [ObservableProperty]
    public partial string DeletionReportLog { get; private set; } = string.Empty;

    private static readonly ProblemKind SkippedFiles = new(n => $"{n:N0} file(s) were skipped and left where they are",
        "Scan again to see them as they are now.");

    private static readonly ProblemKind FailedFiles = new(n => $"{n:N0} file(s) could not be moved to the trash",
        "They are left where they are. Scan again and try again.");

    private static readonly ProblemKind KeptFolders = new(n => $"{n:N0} folder(s) left empty were not moved to the trash",
        "They are still there. No file is affected.");

    public bool CanReviewDeletion => CurrentScan is { IsComplete: true } && MarkedCount > 0 && IsIdle();

    /// <summary>Select none: unmarks every copy (and forgets "Keep this copy"). Select by master folders marks them again.</summary>
    [RelayCommand(CanExecute = nameof(CanSelectNone))]
    private void SelectNone()
    {
        _keptByUser.Clear();
        foreach (var entry in AllFiles())
        {
            entry.IsMarked = false;
        }
    }

    private bool CanSelectNone() => MarkedCount > 0 && IsIdle();

    [RelayCommand(CanExecute = nameof(CanReviewDeletion))]
    private void ReviewDeletion()
    {
        PendingDeletion.Clear();
        foreach (var entry in AllFiles().Where(f => f.IsMarked && !f.IsTrashed))
        {
            PendingDeletion.Add(entry);
        }

        var inDrive = PendingDeletion.Count(e => e.IsGoogleDrive);
        PendingDriveText = inDrive == 0
            ? string.Empty
            : $"{inDrive:N0} of them are in Google Drive and go to the Google Drive trash, where they can be restored for 30 days.";
        IsConfirmingDeletion = true;
    }

    [RelayCommand]
    private void CancelDeletion()
    {
        IsConfirmingDeletion = false;
        PendingDeletion.Clear();
    }

    /// <summary>
    /// Moves the confirmed files to the trash, showing progress over a locked window. Cancel stops after the file being
    /// handled: files moved already stay in the trash, the rest are reported as not moved.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanConfirmDeletion), IncludeCancelCommand = true)]
    private async Task ConfirmDeletionAsync(CancellationToken cancellationToken)
    {
        if (CurrentScan is not { IsComplete: true } scan)
        {
            IsConfirmingDeletion = false;
            StatusText = "Deletion is only possible after a complete scan.";
            return;
        }

        var entries = PendingDeletion.ToList();
        DeletionDone = 0;
        DeletionTotal = entries.Count;
        IsDeleting = true;
        IsConfirmingDeletion = false;
        StatusText = $"Verifying and moving {entries.Count:N0} file(s) to the trash…";

        try
        {
            var progress = new Progress<int>(done => DeletionDone = done);
            var report = await Task.Run(() => _deleter.MoveToTrashAsync(scan, entries.Select(e => e.Path), progress, cancellationToken, MasterFolders.ToList()));
            var byPath = entries.ToDictionary(e => e.Path, PathUtil.Comparer);

            var log = new ResultLog();
            foreach (var outcome in report.Outcomes)
            {
                if (outcome.Status == DeletionStatus.MovedToTrash && byPath.TryGetValue(outcome.Path, out var entry))
                {
                    entry.IsMarked = false;
                    entry.IsTrashed = true;
                }

                switch (outcome.Status)
                {
                    case DeletionStatus.MovedToTrash:
                        log.Count("Moved to trash", $"Moved to trash: {outcome.DisplayPath}");
                        break;
                    case DeletionStatus.Skipped:
                        log.Problem(SkippedFiles, outcome.DisplayPath, outcome.Reason ?? "Unknown reason");
                        break;
                    default:
                        log.Problem(FailedFiles, outcome.DisplayPath, outcome.Reason ?? "Unknown reason");
                        break;
                }
            }

            foreach (var problem in report.FolderProblems)
            {
                var parts = problem.Split(" (folder): ", 2); // "Camera (folder): kept, because …"
                log.Problem(KeptFolders, parts.Length == 2 ? parts[0] : null, parts[^1]);
            }

            ShowDeletionProblems(log);

            DeletionReportSummary = (cancellationToken.IsCancellationRequested ? "Canceled: " : string.Empty) +
                $"{report.MovedToTrashCount:N0} moved to trash, {report.SkippedCount:N0} skipped, {report.FailedCount:N0} failed." +
                (report.EmptiedFoldersMovedToTrash > 0 ? $" {report.EmptiedFoldersMovedToTrash:N0} folder(s) left empty were moved to the trash too." : string.Empty) +
                (cancellationToken.IsCancellationRequested ? " The files not handled yet were left where they are." : string.Empty);
            StatusText = DeletionReportSummary;
        }
        catch (Exception ex)
        {
            var log = new ResultLog();
            log.Note(ex.Message);
            ShowDeletionProblems(log);
            DeletionReportSummary = $"Deletion failed: {ex.Message} No further files were processed.";
            StatusText = DeletionReportSummary;
        }
        finally
        {
            PendingDeletion.Clear();
            IsDeleting = false;
            IsShowingDeletionReport = true;
        }
    }

    private bool CanConfirmDeletion() => CurrentScan is { IsComplete: true } && !IsDeleting && !IsScanning;

    [RelayCommand]
    private void CloseDeletionReport() => IsShowingDeletionReport = false;

    private void ShowDeletionProblems(ResultLog log)
    {
        DeletionReportProblems.Clear();
        foreach (var group in log.Groups())
        {
            DeletionReportProblems.Add(group);
        }

        DeletionReportLog = log.LogText;
    }

    // ---- Helpers -------------------------------------------------------------

    private bool IsIdle() => !IsScanning && !IsDeleting;

    private IEnumerable<FileEntryViewModel> AllFiles() => Groups.SelectMany(g => g.Files);

    private void OnMarkChanged(bool marked) => MarkedCount += marked ? 1 : -1;

    /// <summary>Asks each file's source again whether it can be moved to the trash.</summary>
    public void RefreshTrashAvailability()
    {
        foreach (var entry in AllFiles())
        {
            entry.SetReadOnlyReason(ReadOnlyReason(entry.File));
        }
    }

    private string? ReadOnlyReason(ScannedFile file) =>
        _deleter.Sources.Get(file.SourceId) is { } source ? source.TrashUnavailableReason : "The file's source is not available.";

    /// <summary>
    /// Scanning a Google Drive for desktop folder together with Drive itself finds the same files twice,
    /// and deleting the local "copy" deletes the file from Drive as well.
    /// </summary>
    private void WarnAboutDriveForDesktop()
    {
        if (!Folders.Any(DriveLocations.IsDrive))
        {
            return;
        }

        foreach (var folder in Folders.Where(f => PathUtil.IsLocal(f) && DriveForDesktop.IsInside(f)))
        {
            Issues.Add($"Warning: {folder} looks like a Google Drive for desktop folder. Its files may also be found through " +
                       "Google Drive and show up as duplicates of themselves; moving such a local copy to the trash also deletes it from Drive. " +
                       "PhotoSift never counts such a copy and a Drive copy as each other's kept copy.");
        }
    }

    private void UpdateMasterFlags()
    {
        foreach (var entry in AllFiles())
        {
            entry.IsInMasterFolder = MasterFolderSelector.IsInAnyMasterFolder(entry.File, MasterFolders, _scanner.Sources);
        }
    }

    private void ReportNonLocalFolders(FolderPickResult result)
    {
        if (result.NonLocalCount > 0)
        {
            Issues.Add($"{result.NonLocalCount} selected folder(s) are not local folders and were ignored.");
        }
    }
}
