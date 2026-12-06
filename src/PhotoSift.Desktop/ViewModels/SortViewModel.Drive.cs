using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PhotoSift.Core;
using PhotoSift.Core.Caching;
using PhotoSift.Core.GoogleDrive;
using PhotoSift.Core.Hashing;
using PhotoSift.Core.Organize;
using PhotoSift.Core.Scanning;
using PhotoSift.Core.Storage;
using PhotoSift.Core.Upload;

namespace PhotoSift.Desktop.ViewModels;

/// <summary>What Organize needs for its Google Drive part.</summary>
/// <param name="ChooseFolder">Lets the user choose a folder in My Drive (with a hint); null when closed without choosing.</param>
/// <param name="Target">
/// The storage target the Drive folder in the tree belongs to: read, and uploaded to by the queue; null when uploading
/// is unavailable (the upload journal could not be opened).
/// </param>
/// <param name="SetBusy">Tells the app an upload runs (Google Drive cannot be disconnected meanwhile).</param>
public sealed record OrganizeDrive(
    IDriveSession Session,
    IHashCache Cache,
    IFileHasher Hasher,
    Func<string, Task<DriveFolderChoice?>> ChooseFolder,
    IStorageTarget? Target = null,
    Action<bool>? SetBusy = null);

/// <summary>
/// Organize's Google Drive part: a Drive folder chosen by the user is shown in the tree below the photo folder, with
/// its subfolders and photos (read when the tab is shown and on Refresh; metadata and Drive's previews only).
/// Photos dropped on a Drive folder wait in the Outbox and show there as placeholders until Upload. Inbox photos
/// whose contents are anywhere in the Drive folder are marked. Nothing in Drive changes except by uploading.
/// </summary>
public sealed partial class SortViewModel
{
    private const string PairingSetting = "organize.drive";

    /// <summary>The start of the paths of folders in the Drive part of the tree ("drive:/2024/Summer").</summary>
    internal const string DrivePathPrefix = "drive:/";

    /// <summary>How long a Drive listing is used again when the tab is shown, before Drive is read again.</summary>
    internal static readonly TimeSpan DriveListingLifetime = TimeSpan.FromMinutes(2);

    private readonly OrganizeDrive? _drive;
    private StorageListing? _listing;
    private string? _listingAccount;
    private StorageMatch? _inboxMatch;
    private CancellationTokenSource? _driveRun;
    private Task _driveTask = Task.CompletedTask;
    private string? _wantedDriveFolder;
    private readonly HashSet<string> _driveExpanded = new(StringComparer.OrdinalIgnoreCase);

    // All photos of the selected folder; Photos shows them.
    private List<SortPhotoViewModel> _folderPhotos = [];

    /// <summary>Whether Organize can use Google Drive at all (the Drive part of the tab is shown).</summary>
    public bool IsDriveAvailable => _drive is not null;

    /// <summary>The Drive folder shown in the tree, for the connected account; null when none.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AddDriveFolderText), nameof(CanAddDriveFolderShown))]
    public partial StorageRoot? DriveFolder { get; private set; }

    partial void OnHasDriveStatusChanged(bool value) => OnPropertyChanged(nameof(CanAddDriveFolderShown));

    /// <summary>+ Add → the Drive folder: shown while there is no Drive folder in the tree (none chosen, or it could not be read).</summary>
    public bool CanAddDriveFolderShown => IsDriveAvailable && (DriveFolder is null || DriveRoot is null);

    /// <summary>The + Add item for the Drive folder; says to connect first when Google Drive is not connected.</summary>
    public string AddDriveFolderText => _drive?.Session.Account is null
        ? "Google Drive folder… (connect Google Drive first, top right)"
        : DriveFolder is null ? "Google Drive folder…" : "Another Google Drive folder…";

    /// <summary>Reading Drive, the result, or why it failed.</summary>
    [ObservableProperty]
    public partial string DriveStatusText { get; private set; } = string.Empty;

    /// <summary>The Drive folder is read and shown in the tree.</summary>
    [ObservableProperty]
    public partial bool HasDriveStatus { get; private set; }

    /// <summary>The Drive folder is being read, or the Inbox's photos are being looked for in it.</summary>
    [ObservableProperty]
    public partial bool IsComparing { get; private set; }

    /// <summary>E.g. "4 already in Drive · 10 new" for the Inbox.</summary>
    [ObservableProperty]
    public partial string DriveCountsText { get; private set; } = string.Empty;

    // ---- Choosing the Drive folder ---------------------------------------------------------

    /// <summary>Chooses the Drive folder shown in the tree (remembered per Google account).</summary>
    [RelayCommand(CanExecute = nameof(CanChangeDriveFolder))]
    private async Task ChangeDriveFolderAsync()
    {
        if (_drive is null)
        {
            return;
        }

        var choice = await _drive.ChooseFolder(
            "\"Use this folder\" shows the folder above in Organize, to sort photos into it. Nothing in Google Drive is changed until you upload.");
        if (choice is null || _drive.Session.Account?.PermissionId != choice.AccountId)
        {
            return;
        }

        _settings?.SetSetting(PairingKey(choice.AccountId),
            JsonSerializer.Serialize(new RememberedPairing(choice.FolderId, choice.DisplayPath)));
        _listing = null;
        await UpdateDriveStatusAsync(readDrive: true);
    }

    private bool CanChangeDriveFolder() => _drive?.Session.Account is not null;

    partial void OnDriveFolderChanged(StorageRoot? value)
    {
        NotifyOutboxCommands();
        OnPropertyChanged(nameof(IsEmpty));
        RefreshCommand.NotifyCanExecuteChanged();
    }

    /// <summary>Called when Google Drive is connected or disconnected: reads Drive again, or hides the Drive part.</summary>
    public Task OnDriveConnectionChangedAsync()
    {
        _listing = null;
        OnPropertyChanged(nameof(AddDriveFolderText));
        ChangeDriveFolderCommand.NotifyCanExecuteChanged();
        return UpdateDriveStatusAsync(readDrive: true);
    }

    /// <summary>When the tab is shown: the Inbox count, and Drive read again unless it was read just now.</summary>
    public async Task OnShownAsync()
    {
        await RefreshInboxAsync();
        await UpdateDriveStatusAsync(readDrive: _listing is null || DateTime.UtcNow - _listing.ReadUtc > DriveListingLifetime);
    }

    /// <summary>Saved under the scope, as when it was chosen per photo folder (see SortViewModel.Sources).</summary>
    private string PairingKey(string account) => $"{PairingSetting}:{account}:{(Scope.Length == 0 ? string.Empty : PathUtil.Normalize(Scope))}";

    /// <summary>The Drive folder chosen for the photo folder, as a root of the Drive target; null without one (or without the target).</summary>
    private StorageRoot? LoadPairing()
    {
        if (_drive is not { Target: { } target } || _drive.Session.Account is not { } account ||
            _settings?.GetSetting(PairingKey(account.PermissionId)) is not { Length: > 0 } json)
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<RememberedPairing>(json) is { FolderId.Length: > 0 } p
                ? new StorageRoot(target.Id, account.PermissionId, p.FolderId, p.DisplayPath)
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private sealed record RememberedPairing(string FolderId, string DisplayPath);

    // ---- Reading Drive ---------------------------------------------------------------------

    /// <summary>The reading running now, or the last one (to wait for it).</summary>
    public Task DriveTask => _driveTask;

    /// <summary>
    /// Shows the Drive folder: read again with <paramref name="readDrive"/> (or when it was not read yet); otherwise
    /// the tree is built again from the last reading, e.g. after placing photos. A reading still running is canceled.
    /// </summary>
    public Task UpdateDriveStatusAsync(bool readDrive = false)
    {
        _driveRun?.Cancel();
        var run = new CancellationTokenSource();
        _driveRun = run;
        _driveTask = ReadDriveAsync(readDrive, run);
        return _driveTask;
    }

    private async Task ReadDriveAsync(bool readDrive, CancellationTokenSource run)
    {
        DriveFolder = LoadPairing();
        ChangeDriveFolderCommand.NotifyCanExecuteChanged();
        if (_drive is not { Target: { } target } drive || drive.Session.Account is not { } account || DriveFolder is not { } root)
        {
            ClearDriveStatus();
            DriveStatusText = string.Empty;
            return;
        }

        OpenOutbox();
        var token = run.Token;
        IsComparing = true;

        // Progress reports arrive later than they were sent: one from a step that is over must not replace newer text.
        var step = Step.Reading;
        try
        {
            if (readDrive || _listing is null || _listing.Root != root || _listingAccount != account.PermissionId)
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
                var readProblems = new List<string>();
                var listing = await Task.Run(() => target.ReadAsync(root, read, readProblems, token), token);
                token.ThrowIfCancellationRequested();
                _listing = listing;
                foreach (var problem in readProblems.Where(p => !Problems.Contains(p)))
                {
                    AddProblem(problem);
                }
                _listingAccount = account.PermissionId;
            }

            BuildDriveTree();
            HasDriveStatus = true;
            MergeDrivePhotos();

            // The Inbox's photos that are not placed: are they anywhere in the Drive folder already?
            step = Step.Comparing;
            var hashed = new Progress<(int Done, int Total)>(p =>
            {
                if (!token.IsCancellationRequested && step == Step.Comparing && p.Done % 25 == 0)
                {
                    DriveStatusText = $"Looking for the Inbox's photos in Google Drive… {p.Done:N0} of {p.Total:N0}";
                }
            });
            var current = _listing;
            var inbox = Inbox?.Path;
            // Only a target that lists contents can say whether it has a photo, and only by the hash it compares.
            var match = inbox is null || !target.Capabilities.ListingIncludesHashes || target.Capabilities.HashKind != _contentHasher.Kind
                ? null
                : await Task.Run(() => StorageMirror.MatchAsync(UnplacedInboxFiles(inbox), current, _contentHasher, drive.Cache, hashed, token), token);
            token.ThrowIfCancellationRequested();
            step = Step.Done;
            _inboxMatch = match;
            MergeDrivePhotos();
            var photos = current.Folders.Values.Sum(f => f.Files.Count);
            DriveStatusText = $"{photos:N0} photos and videos in Google Drive · {Uploads.Count:N0} waiting in the Outbox.";
            foreach (var problem in match?.Problems.Where(p => !Problems.Contains(p)) ?? [])
            {
                AddProblem(problem);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // A newer reading replaced this one.
        }
        catch (Exception ex)
        {
            ClearDriveStatus();
            DriveStatusText = ex is StorageException { Kind: StorageErrorKind.NotFound }
                ? $"{root.DisplayPath} is no longer in Google Drive. Choose another folder with + Add → Another Google Drive folder…."
                : $"The Google Drive folder could not be read: {ex.Message}";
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

    /// <summary>Hides everything about Drive (not connected, no Drive folder chosen, or it could not be read).</summary>
    private void ClearDriveStatus()
    {
        // Nothing about Drive shown (e.g. at start, before a Drive folder is chosen): the photos need no new marks.
        var shown = HasDriveStatus || _inboxMatch is not null || DriveRoot is not null;
        _inboxMatch = null;
        HasDriveStatus = false;
        if (DriveRoot is { } root)
        {
            var wasSelected = SelectedFolder is { IsDrive: true };
            Folders.Remove(root);
            RebuildAllFolders();
            if (wasSelected)
            {
                SelectedFolder = Library;
            }
        }

        if (DriveFolder is null)
        {
            UpdateOutboxRow(); // no Drive folder: nothing to upload to (moves still run)
        }

        if (shown)
        {
            MergeDrivePhotos();
        }
    }

    // ---- The Drive part of the tree ----------------------------------------------------------

    /// <summary>The photo folder on this computer (the tree's root below the Inbox and the Outbox).</summary>
    private SortFolderViewModel? Library => Folders.FirstOrDefault(f => !f.IsSpecial && !f.IsDrive) ?? Inbox;

    /// <summary>The Drive folder's row in the tree, or null before it is read.</summary>
    private SortFolderViewModel? DriveRoot => Folders.FirstOrDefault(f => f.IsDrive);

    /// <summary>
    /// Remove from Organize on the Drive folder's row: Organize forgets it (for this Google account). Nothing in Google
    /// Drive is changed; photos queued for it stay in the Outbox and are uploaded once it is chosen again.
    /// </summary>
    private async Task RemoveDriveFolderAsync()
    {
        if (_drive?.Session.Account is not { } account)
        {
            return;
        }

        var queued = Uploads.Count;
        _settings?.SetSetting(PairingKey(account.PermissionId), string.Empty);
        _listing = null;
        await UpdateDriveStatusAsync(readDrive: true);
        StatusText = "The Google Drive folder was removed from Organize. Nothing in Google Drive was changed; add it again with + Add." +
                     (queued > 0 ? $" {queued:N0} photo(s) queued to upload there stay in the Outbox." : string.Empty);
    }

    internal static bool IsDrivePath(string? path) => path?.StartsWith(DrivePathPrefix, StringComparison.Ordinal) == true;

    private static string DrivePathOf(string relative) => DrivePathPrefix + relative;

    private static IEnumerable<SortFolderViewModel> Walk(SortFolderViewModel folder) =>
        folder.Children.SelectMany(Walk).Prepend(folder);

    /// <summary>
    /// Builds the Drive part of the tree from the last reading and the planned folders. Open folders stay open and
    /// a selected Drive folder stays selected.
    /// </summary>
    private void BuildDriveTree()
    {
        if (_listing is not { } listing || DriveFolder is not { } pairing || _outbox is not { } outbox)
        {
            return;
        }

        // Planned folders Drive has now (created by an upload) are planned no more.
        outbox.RemovePlannedFolders(DriveStorageRoot!, PlannedDriveFolders.Where(listing.Folders.ContainsKey));

        var old = DriveRoot;
        if (old is not null)
        {
            foreach (var folder in Walk(old))
            {
                if (folder.IsExpanded)
                {
                    _driveExpanded.Add(folder.Path);
                }
                else
                {
                    _driveExpanded.Remove(folder.Path);
                }
            }
        }

        var selectedPath = SelectedFolder is { IsDrive: true } selected ? selected.Path : _wantedDriveFolder;
        var rootName = $"{(pairing.DisplayPath.Split('/').LastOrDefault() is { Length: > 0 } last ? last : pairing.DisplayPath)} (Google Drive)";
        var root = new SortFolderViewModel(DrivePathOf(string.Empty), rootName, null, 0) { IsDrive = true, DriveRelative = string.Empty };
        var byPath = new Dictionary<string, SortFolderViewModel>(StringComparer.OrdinalIgnoreCase) { [string.Empty] = root };
        var all = listing.Folders.Keys.Where(k => k.Length > 0).Concat(PlannedDriveFolders).Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(p => p.Count(c => c == '/')).ThenBy(p => p, StringComparer.CurrentCultureIgnoreCase).ToList();
        foreach (var relative in all)
        {
            Ensure(relative);
        }

        SortFolderViewModel Ensure(string relative)
        {
            if (byPath.TryGetValue(relative, out var existing))
            {
                return existing;
            }

            var slash = relative.LastIndexOf('/');
            var parent = Ensure(slash < 0 ? string.Empty : relative[..slash]);
            var folder = new SortFolderViewModel(DrivePathOf(relative), relative[(slash + 1)..], parent, 0)
            {
                IsDrive = true,
                DriveRelative = relative,
                IsPlanned = !listing.Folders.ContainsKey(relative),
            };
            InsertSorted(parent.Children, folder);
            byPath[relative] = folder;
            return folder;
        }

        foreach (var folder in Walk(root))
        {
            folder.IsExpanded = folder.Parent is null || _driveExpanded.Contains(folder.Path);
        }

        var wasSelected = old is not null && SelectedFolder is { IsDrive: true };
        if (old is not null)
        {
            Folders[Folders.IndexOf(old)] = root;
        }
        else
        {
            Folders.Add(root);
        }

        UpdateDriveCounts();
        RebuildAllFolders();
        var restore = selectedPath is null ? null : Walk(root).FirstOrDefault(f => string.Equals(f.Path, selectedPath, StringComparison.OrdinalIgnoreCase));
        if (restore is not null)
        {
            _wantedDriveFolder = null;
            SelectedFolder = restore;
            ExpandTo(restore);
        }
        else if (wasSelected)
        {
            SelectedFolder = root; // its folder is gone
        }
    }

    /// <summary>Each Drive folder's count: its photos in Drive and the ones waiting to go there ("↑ 3").</summary>
    private void UpdateDriveCounts()
    {
        if (DriveRoot is not { } root)
        {
            return;
        }

        var waiting = Uploads.GroupBy(i => i.RelativeFolder, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);
        foreach (var folder in Walk(root))
        {
            var inDrive = _listing?.Folders.GetValueOrDefault(folder.DriveRelative)?.Files.Count ?? 0;
            folder.WaitingCount = waiting.GetValueOrDefault(folder.DriveRelative);
            folder.PhotoCount = inDrive + folder.WaitingCount;
        }
    }

    /// <summary>A Drive folder for people: "2024 / Summer", or the Drive folder's name for the Drive folder itself.</summary>
    private string DriveFolderName(string relativePath) =>
        relativePath.Length > 0
            ? relativePath.Replace("/", " / ")
            : DriveFolder?.DisplayPath.Split('/').LastOrDefault() ?? "the Google Drive folder";

    // ---- The selected folder's photos ------------------------------------------------------

    /// <summary>
    /// Gives the selected folder's photos their marks: in a Drive folder, Drive's photos (read-only, with Drive's
    /// preview) and the placeholders of photos waiting to go there; in the Outbox, every placed photo; in the Inbox,
    /// whether Drive has each photo already; elsewhere, where a placed photo goes.
    /// </summary>
    private void MergeDrivePhotos()
    {
        var folder = SelectedFolder;
        if (folder is { IsDrive: true } or { IsOutbox: true })
        {
            _folderPhotos = folder.IsOutbox ? OutboxPhotos() : DriveFolderPhotos(folder);
            ShowFolderPhotos();
            return;
        }

        foreach (var photo in _folderPhotos)
        {
            photo.Placement = _outbox?.Find(photo.Path);
            photo.IsQueuedMove = photo.Placement is { } queued && IsMove(queued);
            photo.Destination = photo.Placement is { } placed ? DestinationOf(placed) : null;
        }

        // Queued photos are sorted: they show in the folder they go to, not in the folder they are in.
        if (folder is { IsSpecial: false, IsDrive: false })
        {
            var here = PathUtil.Normalize(folder.Path);
            _folderPhotos.RemoveAll(p => p.Placement is { Status: OutboxStatus.Waiting } queued &&
                                         !(IsMove(queued) && PathUtil.Comparer.Equals(Outbox.LocalFolderOf(queued), here)));

        }

        // A folder on this computer: the photos queued to move into it, as placeholders.
        if (folder is { IsSpecial: false, IsDrive: false } && _outbox is { } outbox)
        {
            var shown = _folderPhotos.Select(p => p.Path).ToHashSet(PathUtil.Comparer);
            foreach (var queued in Moves.Where(i => PathUtil.Comparer.Equals(Outbox.LocalFolderOf(i), PathUtil.Normalize(folder.Path)) && !shown.Contains(i.LocalPath)))
            {
                _folderPhotos.Add(PlacedPhoto(queued));
            }
        }

        ShowFolderPhotos();
        if (folder is { IsInbox: true })
        {
            MarkInboxPhotos();
        }
        else
        {
            DriveCountsText = string.Empty;
        }
    }

    /// <summary>A Drive folder's photos: the ones in Drive, then the ones waiting to go there.</summary>
    private List<SortPhotoViewModel> DriveFolderPhotos(SortFolderViewModel folder)
    {
        var account = _listingAccount ?? string.Empty;
        var photos = new List<SortPhotoViewModel>();
        foreach (var item in (_listing?.Folders.GetValueOrDefault(folder.DriveRelative)?.Files ?? [])
                 .OrderBy(f => f.Name, StringComparer.CurrentCultureIgnoreCase))
        {
            var location = DriveLocations.File(account, item.Id);
            photos.Add(NewPhoto(location, item.Size, item.ModifiedUtc, DriveFileOf(location, item)));
        }

        foreach (var placed in Uploads.Where(i => string.Equals(i.RelativeFolder, folder.DriveRelative, StringComparison.OrdinalIgnoreCase)))
        {
            photos.Add(PlacedPhoto(placed));
        }

        return photos;
    }

    /// <summary>A photo on this computer placed in a Drive folder, shown as a placeholder there and in the Outbox.</summary>
    private SortPhotoViewModel PlacedPhoto(OutboxItem placed)
    {
        var file = new FileInfo(placed.LocalPath);
        var photo = NewPhoto(placed.LocalPath, file.Exists ? file.Length : 0, file.Exists ? file.LastWriteTimeUtc : default);
        photo.Placement = placed;
        photo.IsQueuedMove = IsMove(placed);
        photo.Destination = DestinationOf(placed);
        photo.IsMissing = !file.Exists;
        return photo;
    }

    /// <summary>Where a queued photo goes: "Photos/2024/Summer" on this computer, or "2024 / Summer" in Google Drive.</summary>
    private string DestinationOf(OutboxItem placed) =>
        IsMove(placed) ? LocalFolderName(Outbox.LocalFolderOf(placed))
        : placed.RootId != DriveFolder?.RootId ? $"{DriveFolderName(placed.RelativeFolder)} (another Drive folder)"
        : DriveFolderName(placed.RelativeFolder);

    /// <summary>A file in the target as the thumbnail loader knows Drive's files (its preview comes from Drive).</summary>
    private static ScannedFile DriveFileOf(string location, StorageEntry item) =>
        new(location, item.Size, item.ModifiedUtc, item.Hash?.Value ?? item.Id)
        {
            SourceId = GoogleDriveFileSource.SourceId,
            DisplayPath = item.Name,
        };

    /// <summary>Shows the folder's photos; photos no longer shown are no longer selected.</summary>
    private void ShowFolderPhotos()
    {
        var wanted = _folderPhotos;
        if (!wanted.SequenceEqual(Photos))
        {
            var visible = wanted.ToHashSet();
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

        UpdateSelection();
    }
}
