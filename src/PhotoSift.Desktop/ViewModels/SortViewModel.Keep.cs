using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PhotoSift.Core;
using PhotoSift.Core.Import;
using PhotoSift.Core.Organize;
using PhotoSift.Core.Upload;

namespace PhotoSift.Desktop.ViewModels;

/// <summary>What stays on this computer after photos are uploaded from Organize (remembered per library).</summary>
public enum AfterUploadMode
{
    /// <summary>Everything (full mirror): nothing is moved to the trash.</summary>
    KeepEverything,

    /// <summary>Folders with "Keep this folder on this computer" ticked keep their copies; the others' uploaded photos go to the trash.</summary>
    ChosenFolders,

    /// <summary>Nothing (waiting area): all uploaded photos go to the trash.</summary>
    KeepNothing,
}

/// <summary>
/// Organize, stage 4: what stays on the computer. After an upload, uploaded photos of folders that are not kept go
/// to the OS trash, by section 10's rules (hashed again right before, only when Drive confirmed the MD5, emptied
/// folders too, never the library or the Inbox). Download copies a kept folder's photos that are only in Drive.
/// </summary>
public sealed partial class SortViewModel
{
    private const string AfterUploadSetting = "organize.afterUpload";
    private const string KeptFoldersSetting = "organize.keep";

    // Folders ticked "Keep this folder on this computer", by their path below the library (ignoring case).
    private HashSet<string> _keptFolders = new(StringComparer.OrdinalIgnoreCase);

    // The photos the reviewed upload moves to the trash afterwards (when Drive confirmed them).
    private List<UploadItem> _trashAfterUpload = [];

    // Set while the settings are read, so reading them does not save them again.
    private bool _loadingKeepSettings;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsKeepEverything), nameof(IsKeepChosenFolders), nameof(IsKeepNothing), nameof(AfterUploadHint))]
    public partial AfterUploadMode AfterUpload { get; set; }

    public bool IsKeepEverything { get => AfterUpload == AfterUploadMode.KeepEverything; set { if (value) AfterUpload = AfterUploadMode.KeepEverything; } }

    public bool IsKeepChosenFolders { get => AfterUpload == AfterUploadMode.ChosenFolders; set { if (value) AfterUpload = AfterUploadMode.ChosenFolders; } }

    public bool IsKeepNothing { get => AfterUpload == AfterUploadMode.KeepNothing; set { if (value) AfterUpload = AfterUploadMode.KeepNothing; } }

    /// <summary>What the chosen setting means, under it.</summary>
    public string AfterUploadHint => AfterUpload switch
    {
        AfterUploadMode.ChosenFolders => "Photos in folders with \"Keep this folder on this computer\" stay. The others go to the trash once they are in Google Drive.",
        AfterUploadMode.KeepNothing => "Uploaded photos go to the trash once they are in Google Drive. Their folders stay in the tree as Only in Drive.",
        _ => "Nothing is moved to the trash. This computer keeps a copy of everything.",
    };

    partial void OnAfterUploadChanged(AfterUploadMode value)
    {
        if (!_loadingKeepSettings && LibraryFolder is { } library)
        {
            _settings?.SetSetting(LibraryKey(AfterUploadSetting, library), value switch
            {
                AfterUploadMode.ChosenFolders => "chosen",
                AfterUploadMode.KeepNothing => "nothing",
                _ => "everything",
            });
        }

        UpdateKeepMarks();
    }

    partial void OnLibraryFolderChanged(string? value) => LoadKeepSettings();

    private static string LibraryKey(string setting, string library) => $"{setting}:{PathUtil.Normalize(library)}";

    private void LoadKeepSettings()
    {
        _loadingKeepSettings = true;
        try
        {
            var library = LibraryFolder;
            AfterUpload = (library is null ? null : _settings?.GetSetting(LibraryKey(AfterUploadSetting, library))) switch
            {
                "chosen" => AfterUploadMode.ChosenFolders,
                "nothing" => AfterUploadMode.KeepNothing,
                _ => AfterUploadMode.KeepEverything,
            };
            _keptFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (library is not null && _settings?.GetSetting(LibraryKey(KeptFoldersSetting, library)) is { } json)
            {
                try
                {
                    _keptFolders.UnionWith(JsonSerializer.Deserialize<List<string>>(json) ?? []);
                }
                catch (JsonException)
                {
                    // A damaged setting keeps nothing chosen; the user can tick the folders again.
                }
            }
        }
        finally
        {
            _loadingKeepSettings = false;
        }

        UpdateKeepMarks();
    }

    /// <summary>Whether a library folder (by its path below the library) keeps its photos on this computer after upload.</summary>
    private bool IsKeptOnComputer(string relativePath) => AfterUpload switch
    {
        AfterUploadMode.KeepEverything => true,
        AfterUploadMode.KeepNothing => false,
        _ => KeptBy(relativePath) is not null,
    };

    /// <summary>The ticked folder that keeps this one (itself or a folder above it), or null.</summary>
    private string? KeptBy(string relativePath)
    {
        for (var path = relativePath; ; path = path.LastIndexOf('/') is var slash and >= 0 ? path[..slash] : string.Empty)
        {
            if (_keptFolders.Contains(path))
            {
                return path;
            }

            if (path.Length == 0)
            {
                return null;
            }
        }
    }

    // ---- Keep this folder on this computer -------------------------------------------------

    /// <summary>A folder was renamed or moved: its tick (and its subfolders') goes with it.</summary>
    private void MoveKeptFolders(string from, string to)
    {
        if (LibraryFolder is not { } library || _keptFolders.Count == 0)
        {
            return;
        }

        var oldPath = DriveMirror.RelativePathOf(library, from);
        var newPath = DriveMirror.RelativePathOf(library, to);
        var moved = _keptFolders
            .Where(k => string.Equals(k, oldPath, StringComparison.OrdinalIgnoreCase) || k.StartsWith(oldPath + "/", StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (oldPath.Length == 0 || moved.Count == 0)
        {
            return;
        }

        foreach (var path in moved)
        {
            _keptFolders.Remove(path);
            _keptFolders.Add(newPath + path[oldPath.Length..]);
        }

        _settings?.SetSetting(LibraryKey(KeptFoldersSetting, library),
            JsonSerializer.Serialize(_keptFolders.Order(StringComparer.OrdinalIgnoreCase).ToList()));
    }

    /// <summary>The selected library folder can be ticked (Chosen folders, a folder on this computer).</summary>
    public bool CanKeepSelectedFolder =>
        AfterUpload == AfterUploadMode.ChosenFolders && DriveFolder is not null && LibraryFolder is not null &&
        SelectedFolder is { IsSpecial: false, IsDriveOnly: false, IsNew: false };

    /// <summary>"Keep this folder on this computer" for the selected folder (also ticked when a folder above it is).</summary>
    public bool KeepSelectedFolder
    {
        get => SelectedRelativePath() is { } relative && KeptBy(relative) is not null;
        set
        {
            if (SelectedRelativePath() is not { } relative || LibraryFolder is not { } library || value == KeepSelectedFolder ||
                !IsKeepSelectedFolderEditable)
            {
                return;
            }

            if (value)
            {
                _keptFolders.Add(relative);
            }
            else
            {
                _keptFolders.Remove(relative);
            }

            _settings?.SetSetting(LibraryKey(KeptFoldersSetting, library),
                JsonSerializer.Serialize(_keptFolders.Order(StringComparer.OrdinalIgnoreCase).ToList()));
            UpdateKeepMarks();
        }
    }

    /// <summary>The tick can be changed: it is not inherited from a ticked folder above.</summary>
    public bool IsKeepSelectedFolderEditable =>
        SelectedRelativePath() is not { } relative || KeptBy(relative) is not { } by || string.Equals(by, relative, StringComparison.OrdinalIgnoreCase);

    public string KeepSelectedFolderText =>
        SelectedRelativePath() is { } relative && KeptBy(relative) is { } by && !string.Equals(by, relative, StringComparison.OrdinalIgnoreCase)
            ? $"Kept on this computer with {FolderNameOf(by)}"
            : "Keep this folder on this computer";

    private string? SelectedRelativePath() =>
        SelectedFolder is { IsSpecial: false, IsDriveOnly: false, IsNew: false } folder && LibraryFolder is { } library
            ? DriveMirror.RelativePathOf(library, folder.Path)
            : null;

    private string FolderNameOf(string relativePath) =>
        relativePath.Length > 0
            ? relativePath.Replace("/", " / ")
            : LibraryFolder is { } library && Path.GetFileName(Path.TrimEndingDirectorySeparator(library)) is { Length: > 0 } name ? name : "the photo folder";

    /// <summary>Marks kept folders in the tree, and updates the tick and Download for the selected folder.</summary>
    private void UpdateKeepMarks()
    {
        if (LibraryFolder is { } library)
        {
            foreach (var folder in AllFolders)
            {
                folder.IsKeptOnComputer = AfterUpload == AfterUploadMode.ChosenFolders && !folder.IsDriveOnly &&
                                          KeptBy(DriveMirror.RelativePathOf(library, folder.Path)) is not null;
            }
        }

        OnPropertyChanged(nameof(CanKeepSelectedFolder));
        OnPropertyChanged(nameof(KeepSelectedFolder));
        OnPropertyChanged(nameof(IsKeepSelectedFolderEditable));
        OnPropertyChanged(nameof(KeepSelectedFolderText));
        UpdateDownload();
    }

    // ---- The review and the trash after upload ---------------------------------------------

    /// <summary>
    /// The photos of the plan that go to the trash after upload: the ones sent and the identical copies of them,
    /// from folders not kept. Photos Drive has already (in another folder) stay in the queue, as the review says.
    /// </summary>
    private List<UploadItem> TrashCandidates(UploadPlan plan)
    {
        if (AfterUpload == AfterUploadMode.KeepEverything || _drive?.Remover is null)
        {
            return [];
        }

        return plan.ToUpload.Concat(plan.Identical)
            .Where(i => !IsKeptOnComputer(FolderOfRelative(i.File.RelativePath)))
            .ToList();
    }

    private static string FolderOfRelative(string relativePath) =>
        relativePath.LastIndexOf('/') is var slash and >= 0 ? relativePath[..slash] : string.Empty;

    /// <summary>The review's line about this computer: nothing changes, or which photos go to the trash.</summary>
    private string ReviewComputerNote(UploadPlan plan)
    {
        _trashAfterUpload = TrashCandidates(plan);
        if (_trashAfterUpload.Count == 0)
        {
            return AfterUpload != AfterUploadMode.KeepEverything && _drive?.Remover is null
                ? "On this computer: nothing changes (moving to the trash is not available)."
                : "On this computer: nothing changes. Every photo stays where it is.";
        }

        var folders = string.Join(", ", _trashAfterUpload
            .GroupBy(i => FolderOfRelative(i.File.RelativePath), StringComparer.OrdinalIgnoreCase)
            .OrderBy(g => g.Key, StringComparer.CurrentCultureIgnoreCase)
            .Select(g => $"{FolderNameOf(g.Key)} ({g.Count():N0})"));
        return $"On this computer: {_trashAfterUpload.Count:N0} photo(s) ({Formatting.FileSize(_trashAfterUpload.Sum(i => i.File.Size))}) " +
               $"are moved to the trash after upload: {folders}. Each is checked again right before and goes only when Google Drive " +
               "confirmed it; folders left empty go to the trash too. Nothing is deleted permanently.";
    }

    /// <summary>
    /// After the upload: moves the uploaded photos of folders that are not kept to the trash (not after a cancel).
    /// Each is hashed again right before and goes only when Drive has its MD5. Returns the status to add, or null.
    /// </summary>
    private async Task<string?> MoveUploadedToTrashAsync(UploadPlan plan, UploadReport report, List<UploadItem> candidates)
    {
        if (candidates.Count == 0 || report.WasCanceled || _drive?.Remover is not { } remover || LibraryFolder is not { } library)
        {
            return null;
        }

        // Only what this upload sent (or an identical copy of it); failed files stay in the queue, listed once.
        var sent = report.Outcomes.Where(o => o.Status == UploadOutcomeStatus.Uploaded)
            .Select(o => o.Item.Md5).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var files = candidates.Where(i => sent.Contains(i.Md5)).Select(i => i.File).ToList();
        if (files.Count == 0)
        {
            return null;
        }

        UploadProgressText = "Moving uploaded photos to the trash…";
        var status = new Progress<string>(text =>
        {
            if (IsUploading)
            {
                UploadProgressText = text;
            }
        });
        var keep = new List<string> { library };
        if (Inbox is { } inbox)
        {
            keep.Add(inbox.Path);
        }

        try
        {
            var moved = await Task.Run(() => remover.MoveAsync(plan, files, status, CancellationToken.None, keepFolders: keep, reportNonEmpty: false));
            foreach (var kept in moved.Kept)
            {
                AddProblem($"Kept on this computer: {kept}");
            }

            foreach (var kept in moved.FoldersKept ?? [])
            {
                AddProblem($"Folder kept: {kept}");
            }

            return $" Moved {moved.Moved:N0} uploaded photo(s) ({Formatting.FileSize(moved.BytesMoved)}) to the trash" +
                   (moved.FoldersMoved > 0 ? $", and {moved.FoldersMoved:N0} folder(s) left empty." : ".") +
                   (moved.Kept.Count > 0 ? $" {moved.Kept.Count:N0} stayed on this computer; see Problems." : string.Empty);
        }
        catch (Exception ex)
        {
            return $" The uploaded photos could not be moved to the trash: {ex.Message}";
        }
    }

    // ---- Download from Drive ---------------------------------------------------------------

    /// <summary>"Download 4 from Drive", for a kept folder with photos only in Drive.</summary>
    [ObservableProperty]
    public partial string DownloadText { get; private set; } = string.Empty;

    [ObservableProperty]
    public partial bool CanShowDownload { get; private set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CancelUploadCommand))]
    public partial bool IsDownloading { get; private set; }

    partial void OnIsDownloadingChanged(bool value) => OnPropertyChanged(nameof(IsUploadRunning));

    /// <summary>The selected folder's photos only in Drive, when the folder is kept on this computer.</summary>
    private FolderComparison? DownloadableFolder() =>
        SelectedRelativePath() is { } relative && _comparison?.Get(relative) is { OnComputer: true, OnlyInDrive.Count: > 0 } folder &&
        IsKeptOnComputer(relative)
            ? folder
            : null;

    private void UpdateDownload()
    {
        var folder = DownloadableFolder();
        CanShowDownload = folder is not null;
        DownloadText = folder is null ? string.Empty
            : $"Download {folder.OnlyInDrive.Count:N0} from Drive ({Formatting.FileSize(folder.OnlyInDrive.Sum(f => f.Size ?? 0))})";
        DownloadFromDriveCommand.NotifyCanExecuteChanged();
    }

    /// <summary>
    /// Copies the selected folder's photos that are only in Drive into it: verified against Drive's MD5, written to
    /// a temporary file first, with Drive's date, never replacing a file. Only the photos only in Drive are read.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanDownloadFromDrive))]
    private async Task DownloadFromDriveAsync()
    {
        if (DownloadableFolder() is not { } compared || SelectedFolder is not { } folder || _drive is not { } drive ||
            drive.Session.Api is not { } api)
        {
            return;
        }

        var files = compared.OnlyInDrive.ToList();
        var run = new CancellationTokenSource();
        _uploadRun = run;
        IsBusy = true;
        IsDownloading = true;
        drive.SetBusy?.Invoke(true);
        UploadProgressMaximum = Math.Max(1, files.Sum(f => f.Size ?? 0));
        UploadProgressValue = 0;
        UploadProgressText = $"Downloading {files.Count:N0} photo(s)…";
        try
        {
            var progress = new Progress<DownloadProgress>(p =>
            {
                if (!IsDownloading)
                {
                    return;
                }

                UploadProgressValue = p.DoneBytes;
                UploadProgressText = $"{p.DoneFiles:N0} of {p.TotalFiles:N0} photo(s) · {Formatting.FileSize(p.DoneBytes)} of {Formatting.FileSize(p.TotalBytes)}";
                UploadCurrentFile = p.CurrentFile ?? string.Empty;
            });
            var downloader = new DriveDownloader(drive.Hasher);
            var report = await Task.Run(() => downloader.DownloadAsync(api, folder.Path, files, progress, run.Token));
            foreach (var problem in report.Problems)
            {
                AddProblem(problem);
            }

            StatusText = $"Downloaded {report.Downloaded.Count:N0} photo(s) ({Formatting.FileSize(report.Bytes)}) from Google Drive to {folder.Name}." +
                         (report.AlreadyHere > 0 ? $" {report.AlreadyHere:N0} were here already." : string.Empty) +
                         (report.Problems.Count > 0 ? $" {report.Problems.Count:N0} could not be downloaded; see Problems." : string.Empty) +
                         (report.WasCanceled ? " The download was canceled." : string.Empty);
            folder.PhotoCount += report.Downloaded.Count;
        }
        catch (Exception ex)
        {
            StatusText = $"The download failed: {ex.Message}";
        }
        finally
        {
            IsDownloading = false;
            IsBusy = false;
            drive.SetBusy?.Invoke(false);
            UploadProgressText = string.Empty;
            UploadCurrentFile = string.Empty;
        }

        if (ReferenceEquals(SelectedFolder, folder))
        {
            PhotosTask = LoadPhotosAsync(folder);
            await PhotosTask;
        }

        await UpdateDriveStatusAsync(); // the local side again: the downloaded photos are on both now
    }

    private bool CanDownloadFromDrive() => !IsBusy && !IsComparing && CanShowDownload && _drive?.Session.Api is not null;
}
