using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PhotoSift.Core;
using PhotoSift.Core.Caching;
using PhotoSift.Core.GoogleDrive;
using PhotoSift.Core.Hashing;
using PhotoSift.Core.Organize;
using PhotoSift.Core.Scanning;
using PhotoSift.Core.Upload;

namespace PhotoSift.Desktop.ViewModels;

/// <summary>What Organize needs to compare the library with Google Drive.</summary>
/// <param name="ChooseFolder">Lets the user choose a folder in My Drive (with a hint); null when closed without choosing.</param>
/// <param name="Uploader">Uploads the Upload queue (the Upload tab's engine); null when the upload journal could not be opened.</param>
/// <param name="SetBusy">Tells the app an upload runs (Google Drive cannot be disconnected meanwhile).</param>
/// <param name="Remover">Moves uploaded photos to the OS trash after upload (stage 4); null keeps everything on this computer.</param>
public sealed record OrganizeDrive(
    IDriveSession Session,
    IHashCache Cache,
    IFileHasher Hasher,
    Func<string, Task<DriveFolderChoice?>> ChooseFolder,
    DriveUploader? Uploader = null,
    Action<bool>? SetBusy = null,
    UploadedFilesRemover? Remover = null);

/// <summary>Which photos of a folder are shown, once the library is compared with Google Drive.</summary>
public enum PhotoFilter
{
    All,
    NotInDrive,
    OnlyInDrive,
    OnBoth,
}

/// <summary>
/// Organize, stage 2: the library paired with a Google Drive folder. The Drive folder is read (metadata only)
/// when the tab is shown and on Refresh, and compared with the library by relative path and MD5. Folders get
/// a badge, Drive folders that are not on this computer are added to the tree, and a folder's photos can be
/// filtered by where they are. Nothing in Drive is changed; photos only in Drive are shown, read-only.
/// </summary>
public sealed partial class SortViewModel
{
    private const string PairingSetting = "organize.drive";

    /// <summary>How long a Drive listing is used again when the tab is shown, before Drive is read again.</summary>
    internal static readonly TimeSpan DriveListingLifetime = TimeSpan.FromMinutes(2);

    private readonly OrganizeDrive? _drive;
    private DriveListing? _listing;
    private string? _listingAccount;
    private LibraryComparison? _comparison;
    private CancellationTokenSource? _driveRun;
    private Task _driveTask = Task.CompletedTask;
    private string? _wantedDriveOnlyFolder;

    // All photos of the selected folder (with the ones only in Drive); Photos shows the ones the filter lets through.
    private List<SortPhotoViewModel> _folderPhotos = [];

    /// <summary>Whether Organize can use Google Drive at all (the Drive part of the tab is shown).</summary>
    public bool IsDriveAvailable => _drive is not null;

    /// <summary>The Drive folder the library is paired with, for the connected account; null when none.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DriveFolderText))]
    public partial DrivePairing? DriveFolder { get; private set; }

    public string DriveFolderText => DriveFolder?.DisplayPath
                                     ?? (_drive?.Session.Account is null
                                         ? "Not connected. Connect Google Drive on the Find duplicates or Upload tab to compare this photo folder with a Drive folder."
                                         : "Not paired. Click Change… to choose the Google Drive folder that keeps this photo folder.");

    /// <summary>Reading Drive, comparing, the result, or why it failed.</summary>
    [ObservableProperty]
    public partial string DriveStatusText { get; private set; } = string.Empty;

    /// <summary>Whether the library is compared with Drive, so badges, the legend and the filters are shown.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPhotoFilters))]
    public partial bool HasDriveStatus { get; private set; }

    /// <summary>The Drive folder is being read, or the photos are being compared.</summary>
    [ObservableProperty]
    public partial bool IsComparing { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsFilterAll), nameof(IsFilterNotInDrive), nameof(IsFilterOnlyInDrive), nameof(IsFilterOnBoth))]
    public partial PhotoFilter Filter { get; set; }

    partial void OnFilterChanged(PhotoFilter value) => ApplyFilter();

    public bool IsFilterAll { get => Filter == PhotoFilter.All; set { if (value) Filter = PhotoFilter.All; } }

    public bool IsFilterNotInDrive { get => Filter == PhotoFilter.NotInDrive; set { if (value) Filter = PhotoFilter.NotInDrive; } }

    public bool IsFilterOnlyInDrive { get => Filter == PhotoFilter.OnlyInDrive; set { if (value) Filter = PhotoFilter.OnlyInDrive; } }

    public bool IsFilterOnBoth { get => Filter == PhotoFilter.OnBoth; set { if (value) Filter = PhotoFilter.OnBoth; } }

    /// <summary>The filters are shown for a library folder (not the Inbox) once the library is compared.</summary>
    public bool HasPhotoFilters => HasDriveStatus && SelectedFolder is { IsSpecial: false };

    [ObservableProperty]
    public partial string FilterAllText { get; private set; } = "All";

    [ObservableProperty]
    public partial string FilterNotInDriveText { get; private set; } = "Not in Drive yet";

    [ObservableProperty]
    public partial string FilterOnlyInDriveText { get; private set; } = "Only in Drive";

    [ObservableProperty]
    public partial string FilterOnBothText { get; private set; } = "On both";

    /// <summary>E.g. "4 not in Drive yet · 10 on both · 2 only in Drive" for the selected folder.</summary>
    [ObservableProperty]
    public partial string DriveCountsText { get; private set; } = string.Empty;

    // ---- Pairing ---------------------------------------------------------------------------

    /// <summary>Chooses the Drive folder paired with the library (remembered per library and Google account).</summary>
    [RelayCommand(CanExecute = nameof(CanChangeDriveFolder))]
    private async Task ChangeDriveFolderAsync()
    {
        if (_drive is null || LibraryFolder is not { } library)
        {
            return;
        }

        var choice = await _drive.ChooseFolder(
            $"\"Use this folder\" pairs the folder shown above with {library}: its photos are compared with the photos there. Nothing in Google Drive is changed.");
        if (choice is null || _drive.Session.Account?.PermissionId != choice.AccountId)
        {
            return;
        }

        _settings?.SetSetting(PairingKey(choice.AccountId, library),
            JsonSerializer.Serialize(new RememberedPairing(choice.FolderId, choice.DisplayPath)));
        _listing = null;
        await UpdateDriveStatusAsync(readDrive: true);
    }

    partial void OnDriveFolderChanged(DrivePairing? value) => UpdateKeepMarks();

    private bool CanChangeDriveFolder() => _drive?.Session.Account is not null && LibraryFolder is not null;

    /// <summary>Called when Google Drive is connected or disconnected: compares again, or hides the Drive status.</summary>
    public Task OnDriveConnectionChangedAsync()
    {
        _listing = null;
        OnPropertyChanged(nameof(DriveFolderText));
        ChangeDriveFolderCommand.NotifyCanExecuteChanged();
        return UpdateDriveStatusAsync(readDrive: true);
    }

    /// <summary>When the tab is shown: the Inbox count, and Drive read again unless it was read just now.</summary>
    public async Task OnShownAsync()
    {
        await RefreshInboxAsync();
        await UpdateDriveStatusAsync(readDrive: _listing is null || DateTime.UtcNow - _listing.ReadUtc > DriveListingLifetime);
    }

    private static string PairingKey(string account, string library) => $"{PairingSetting}:{account}:{PathUtil.Normalize(library)}";

    private DrivePairing? LoadPairing()
    {
        if (_drive?.Session.Account is not { } account || LibraryFolder is not { } library ||
            _settings?.GetSetting(PairingKey(account.PermissionId, library)) is not { } json)
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<RememberedPairing>(json) is { FolderId.Length: > 0 } p
                ? new DrivePairing(account.PermissionId, p.FolderId, p.DisplayPath)
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private sealed record RememberedPairing(string FolderId, string DisplayPath);

    // ---- Comparing -------------------------------------------------------------------------

    /// <summary>The comparison running now, or the last one (to wait for it).</summary>
    public Task DriveTask => _driveTask;

    /// <summary>
    /// Compares the library with its paired Drive folder and shows the result. Drive is read again with
    /// <paramref name="readDrive"/> (or when it was not read yet); otherwise only the local photos are read again,
    /// e.g. after moving photos. A comparison still running is canceled.
    /// </summary>
    public Task UpdateDriveStatusAsync(bool readDrive = false)
    {
        _driveRun?.Cancel();
        var run = new CancellationTokenSource();
        _driveRun = run;
        _driveTask = CompareAsync(readDrive, run);
        return _driveTask;
    }

    private async Task CompareAsync(bool readDrive, CancellationTokenSource run)
    {
        DriveFolder = LoadPairing();
        ChangeDriveFolderCommand.NotifyCanExecuteChanged();
        if (_drive is not { } drive || drive.Session.Api is not { } api || drive.Session.Account is not { } account ||
            LibraryFolder is not { } library || DriveFolder is not { } pairing)
        {
            ClearDriveStatus();
            DriveStatusText = string.Empty;
            return;
        }

        var token = run.Token;
        IsComparing = true;

        // Progress reports arrive later than they were sent: one from a step that is over must not replace newer text.
        var step = Step.Reading;
        try
        {
            if (readDrive || _listing is null || _listing.FolderId != pairing.FolderId || _listingAccount != account.PermissionId)
            {
                DriveStatusText = "Reading the Google Drive folder…";
                var read = new Progress<int>(n =>
                {
                    if (!token.IsCancellationRequested && step == Step.Reading)
                    {
                        DriveStatusText = $"Reading the Google Drive folder… {n:N0} photos and videos";
                    }
                });
                _listing = null;
                var listing = await Task.Run(() => DriveListing.ReadAsync(api, pairing.FolderId, read, token), token);
                token.ThrowIfCancellationRequested();
                _listing = listing;
                _listingAccount = account.PermissionId;
            }

            step = Step.Comparing;
            var hashed = new Progress<(int Done, int Total)>(p =>
            {
                if (!token.IsCancellationRequested && step == Step.Comparing && p.Done % 25 == 0)
                {
                    DriveStatusText = $"Comparing with Google Drive… {p.Done:N0} of {p.Total:N0} photos and videos";
                }
            });
            var exclude = Inbox?.Path;
            var current = _listing;
            var comparison = await Task.Run(() => DriveMirror.CompareAsync(library, exclude, current, drive.Cache, drive.Hasher, hashed, token,
                exclude is null ? null : ListInboxFiles(exclude, library, problems: null)), token);
            token.ThrowIfCancellationRequested();
            step = Step.Done;
            if (!PathUtil.Comparer.Equals(library, LibraryFolder ?? string.Empty))
            {
                return; // another library was chosen meanwhile
            }

            _comparison = comparison;
            ApplyDriveStatus();
            DriveStatusText = comparison.NotInDriveCount == 0
                ? $"Everything in this photo folder is in Google Drive. {comparison.OnlyInDriveCount:N0} only in Drive."
                : $"{comparison.NotInDriveCount:N0} not in Drive yet · {comparison.OnBothCount:N0} on both · {comparison.OnlyInDriveCount:N0} only in Drive.";
            foreach (var problem in comparison.Problems.Where(p => !Problems.Contains(p)))
            {
                AddProblem(problem);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // A newer comparison replaced this one.
        }
        catch (Exception ex)
        {
            ClearDriveStatus();
            DriveStatusText = ex is DriveApiException { IsNotFound: true }
                ? $"{pairing.DisplayPath} is no longer in Google Drive. Click Change… to choose another folder."
                : $"The photo folder could not be compared with Google Drive: {ex.Message}";
        }
        finally
        {
            if (ReferenceEquals(_driveRun, run))
            {
                IsComparing = false;
            }
        }
    }

    private enum Step
    {
        Reading,
        Comparing,
        Done,
    }

    /// <summary>Shows the comparison: folder badges, folders only in Drive, and the selected folder's photos.</summary>
    private void ApplyDriveStatus()
    {
        if (_comparison is not { } comparison || LibraryFolder is not { } library || Library is not { } root)
        {
            return;
        }

        // Folders only in Drive: added below their parent (which may be only in Drive too), removed when gone.
        var wanted = comparison.Folders.Values.Where(f => !f.OnComputer).Select(f => f.RelativePath)
            .OrderBy(p => p.Count(c => c == '/')).ToList();
        var existing = new Dictionary<string, SortFolderViewModel>(StringComparer.OrdinalIgnoreCase);
        foreach (var folder in Walk(root))
        {
            existing.TryAdd(DriveMirror.RelativePathOf(library, folder.Path), folder);
        }

        foreach (var gone in existing.Values.Where(f => f.IsDriveOnly && !wanted.Contains(DriveMirror.RelativePathOf(library, f.Path), StringComparer.OrdinalIgnoreCase)).ToList())
        {
            gone.Parent?.Children.Remove(gone);
            existing.Remove(DriveMirror.RelativePathOf(library, gone.Path));
            if (ReferenceEquals(SelectedFolder, gone))
            {
                SelectedFolder = root;
            }
        }

        foreach (var relative in wanted.Where(r => !existing.ContainsKey(r)))
        {
            var slash = relative.LastIndexOf('/');
            var parentPath = slash < 0 ? string.Empty : relative[..slash];
            if (!existing.TryGetValue(parentPath, out var parent))
            {
                continue;
            }

            var name = relative[(slash + 1)..];
            var folder = new SortFolderViewModel(Path.Combine(parent.Path, name), name, parent, 0) { IsDriveOnly = true };
            InsertSorted(parent.Children, folder);
            existing[relative] = folder;
        }

        foreach (var (relative, folder) in existing)
        {
            var c = comparison.Get(relative);
            folder.Drive = c is null
                ? new FolderDriveState(0, 0, 0, InDrive: false, OnComputer: true)
                : new FolderDriveState(c.NotInDriveCount, c.OnBothCount, c.OnlyInDrive.Count, c.InDrive, c.OnComputer);
        }

        HasDriveStatus = true;
        UpdateUploadQueue();
        UpdateDownload();
        if (_wantedDriveOnlyFolder is { } wantedPath &&
            existing.Values.FirstOrDefault(f => f.IsDriveOnly && PathUtil.Comparer.Equals(f.Path, wantedPath)) is { } restored)
        {
            _wantedDriveOnlyFolder = null;
            SelectedFolder = restored;
            ExpandTo(restored);
        }

        MergeDrivePhotos();
    }

    /// <summary>Hides everything about Drive (not connected, not paired, or the comparison failed).</summary>
    private void ClearDriveStatus()
    {
        _comparison = null;
        HasDriveStatus = false;
        UpdateUploadQueue();
        UpdateDownload();
        if (Library is { } root)
        {
            foreach (var folder in Walk(root).ToList())
            {
                folder.Drive = null;
                if (folder.IsDriveOnly)
                {
                    folder.Parent?.Children.Remove(folder);
                    if (ReferenceEquals(SelectedFolder, folder))
                    {
                        SelectedFolder = root;
                    }
                }
            }
        }

        MergeDrivePhotos();
    }

    /// <summary>The library folder (the tree's root below the Inbox).</summary>
    private SortFolderViewModel? Library => Folders.FirstOrDefault(f => !f.IsSpecial);

    private static IEnumerable<SortFolderViewModel> Walk(SortFolderViewModel folder) =>
        folder.Children.SelectMany(Walk).Prepend(folder);

    // ---- The selected folder's photos ------------------------------------------------------

    /// <summary>
    /// Gives the selected folder's photos their status, adds the ones only in Drive (read-only, with Drive's
    /// preview) and applies the filter.
    /// </summary>
    private void MergeDrivePhotos()
    {
        var folder = SelectedFolder;
        if (folder is { IsUploadQueue: true })
        {
            _folderPhotos = QueuePhotos();
            foreach (var photo in _folderPhotos)
            {
                photo.Status = MirrorStatus.NotInDrive;
            }

            folder.PhotoCount = _folderPhotos.Count;
            ApplyFilter();
            return;
        }

        var compared = folder is { IsSpecial: false } && LibraryFolder is { } library && _comparison is { } comparison
            ? comparison.Get(DriveMirror.RelativePathOf(library, folder.Path))
            : null;
        var statuses = compared?.Local.ToDictionary(f => f.Path, f => f.Status, PathUtil.Comparer);
        foreach (var photo in _folderPhotos.Where(p => !p.IsDriveOnly))
        {
            photo.Status = statuses is not null && statuses.TryGetValue(photo.Path, out var status) ? status
                : compared is not null ? MirrorStatus.NotInDrive // e.g. added after the comparison
                : null;
        }

        var account = _listingAccount ?? string.Empty;
        var onlyInDrive = compared?.OnlyInDrive ?? [];
        var keep = onlyInDrive.Select(f => DriveLocations.File(account, f.Id)).ToHashSet(StringComparer.Ordinal);
        _folderPhotos.RemoveAll(p => p.IsDriveOnly && !keep.Contains(p.Path));
        var shown = _folderPhotos.Where(p => p.IsDriveOnly).Select(p => p.Path).ToHashSet(StringComparer.Ordinal);
        foreach (var item in onlyInDrive.OrderBy(f => f.Name, StringComparer.CurrentCultureIgnoreCase))
        {
            var location = DriveLocations.File(account, item.Id);
            if (!shown.Contains(location))
            {
                _folderPhotos.Add(NewPhoto(location, item.Size ?? 0, item.ModifiedUtc, DriveFileOf(location, item)));
            }
        }

        ApplyFilter();
        if (folder is { IsInbox: true })
        {
            MarkInboxPhotos();
        }
    }

    private static ScannedFile DriveFileOf(string location, DriveItem item) =>
        new(location, item.Size ?? 0, item.ModifiedUtc, item.Md5Checksum ?? item.Id)
        {
            SourceId = GoogleDriveFileSource.SourceId,
            DisplayPath = item.Name,
        };

    /// <summary>Shows the photos the filter lets through; hidden photos are no longer selected.</summary>
    private void ApplyFilter()
    {
        var filter = HasPhotoFilters ? Filter : PhotoFilter.All;
        var wanted = _folderPhotos.Where(p => filter switch
        {
            PhotoFilter.NotInDrive => p.Status == MirrorStatus.NotInDrive,
            PhotoFilter.OnlyInDrive => p.Status == MirrorStatus.OnlyInDrive,
            PhotoFilter.OnBoth => p.Status == MirrorStatus.OnBoth,
            _ => true,
        }).ToList();
        if (!wanted.SequenceEqual(Photos))
        {
            var visible = wanted.ToHashSet();
            _bulkSelecting = true;
            try
            {
                foreach (var hidden in _folderPhotos.Where(p => !visible.Contains(p)))
                {
                    hidden.IsSelected = false;
                }
            }
            finally
            {
                _bulkSelecting = false;
            }

            if (FocusedPhoto is { } focused && !visible.Contains(focused))
            {
                FocusedPhoto = null;
            }

            if (_anchor is { } anchor && !visible.Contains(anchor))
            {
                _anchor = null;
            }

            Photos.Clear();
            foreach (var photo in wanted)
            {
                Photos.Add(photo);
            }
        }

        UpdateFilterTexts();
        UpdateSelection();
    }

    private void UpdateFilterTexts()
    {
        int notInDrive = 0, onlyInDrive = 0, onBoth = 0;
        foreach (var photo in _folderPhotos)
        {
            switch (photo.Status)
            {
                case MirrorStatus.NotInDrive: notInDrive++; break;
                case MirrorStatus.OnlyInDrive: onlyInDrive++; break;
                case MirrorStatus.OnBoth: onBoth++; break;
            }
        }

        FilterAllText = $"All ({_folderPhotos.Count:N0})";
        FilterNotInDriveText = $"Not in Drive yet ({notInDrive:N0})";
        FilterOnlyInDriveText = $"Only in Drive ({onlyInDrive:N0})";
        FilterOnBothText = $"On both ({onBoth:N0})";
        DriveCountsText = HasPhotoFilters
            ? $"{notInDrive:N0} not in Drive yet · {onBoth:N0} on both · {onlyInDrive:N0} only in Drive"
            : string.Empty;
    }
}

/// <summary>A folder compared with Google Drive: its own photos (not its subfolders').</summary>
public sealed record FolderDriveState(int NotInDrive, int OnBoth, int OnlyInDrive, bool InDrive, bool OnComputer);
