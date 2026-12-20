using System.Collections.ObjectModel;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PhotoSift.Core;
using PhotoSift.Core.GoogleDrive;
using PhotoSift.Core.Import;
using PhotoSift.Core.Metadata;
using PhotoSift.Core.Organize;
using PhotoSift.Core.Scanning;
using PhotoSift.Core.Sorting;
using PhotoSift.Core.Storage;
using PhotoSift.Desktop.Services;

namespace PhotoSift.Desktop.ViewModels;

/// <summary>
/// Sorting photos by hand (the "Sort photos" tab): a photo library folder, its folders, and the
/// photos in the selected folder, which can be moved to another folder.
/// </summary>
public sealed partial class SortViewModel : ObservableObject
{
    private const string LibrarySetting = "sort.library";

    private readonly PhotoSorter _sorter;
    private readonly IFolderPicker _folderPicker;
    private readonly ThumbnailLoader _thumbnails;

    /// <summary>Some videos got no preview because FFmpeg is not installed: the tab says how to install it.</summary>
    [ObservableProperty]
    public partial bool ShowVideoPreviewHelp { get; set; }
    private readonly ISettingsStore? _settings;
    private readonly IFileLauncher? _launcher;
    private FolderContents? _contentsToDelete;
    private int _photoLoad;

    // Canceled when another folder's photos are loaded: the previews still loading for the photos shown until then stop.
    private CancellationTokenSource _previews = new();

    // Where a Shift selection starts: the photo last clicked or toggled.
    private SortPhotoViewModel? _anchor;

    // Set while many photos are selected at once, so the counts are updated once at the end.
    private bool _bulkSelecting;


    /// <param name="openLink">Opens a web link in the browser (the Map link in the info bar).</param>
    /// <param name="launcher">Opens a photo or video in the app the operating system uses for it (double-click, Enter).</param>
    /// <param name="inboxFolder">The Inbox: the import destination, read each time the tree is read (it can change).</param>
    /// <param name="drive">Google Drive, to compare the library with its paired Drive folder; null where Drive is not available.</param>
    /// <param name="targets">
    /// The storage targets; the one that moves photos (a folder on this computer) is used for the photo folder. Without
    /// one, a folder on this computer through <paramref name="sorter"/>.
    /// </param>
    public SortViewModel(PhotoSorter sorter, IFolderPicker folderPicker, ThumbnailLoader thumbnails, ISettingsStore? settings = null,
        Func<Uri, Task<bool>>? openLink = null, IFileLauncher? launcher = null, Func<string?>? inboxFolder = null,
        OrganizeDrive? drive = null, StorageTargets? targets = null)
    {
        _drive = drive;
        _localTarget = targets?.All.FirstOrDefault(t => t.Capabilities.Mode == TransferMode.Move) ?? new LocalStorageTarget(sorter);
        _contentHasher = new Md5ContentHasher(drive?.Hasher);
        _inboxFolder = inboxFolder;
        Problems.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(HasProblems));
            OnPropertyChanged(nameof(ProblemsHeader));
        };
        _sorter = sorter;
        _folderPicker = folderPicker;
        _thumbnails = thumbnails;
        VideoPreviewHelp.Watch(thumbnails, () => ShowVideoPreviewHelp = true);
        _settings = settings;
        _openLink = openLink;
        _launcher = launcher;
        LoadSources();
        LoadKeepPhotos();
        ShowInfo = settings?.GetSetting(InfoSetting) != "off";
        LoadFavorites();
    }

    /// <summary>The folder tree: the Inbox, the Outbox, each photo folder, and the Drive folder.</summary>
    public ObservableCollection<SortFolderViewModel> Folders { get; } = [];

    /// <summary>Every folder in the photo folders (and the Drive folder), for the "Move to" list.</summary>
    public ObservableCollection<SortFolderViewModel> AllFolders { get; } = [];

    public ObservableCollection<SortPhotoViewModel> Photos { get; } = [];

    public ObservableCollection<string> Problems { get; } = [];

    public bool HasProblems => Problems.Count > 0;

    /// <summary>"⚠ Problems (2)": the collapsed line, shown only when there are problems.</summary>
    public string ProblemsHeader => $"⚠ Problems ({Problems.Count:N0})";

    /// <summary>Clear on the Problems line: empties the list (nothing else changes).</summary>
    [RelayCommand]
    private void ClearProblems() => Problems.Clear();

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(NewFolderCommand), nameof(MoveCommand), nameof(RenameFolderCommand),
        nameof(DeleteFolderCommand), nameof(AddFavoriteCommand), nameof(RemoveSelectedFavoriteCommand))]
    [NotifyPropertyChangedFor(nameof(IsSelectedFolderFavorite), nameof(IsSelectedFolderSource), nameof(IsSelectedPhotoFolder),
        nameof(SelectedFolderKeepsPhotos))]
    [NotifyCanExecuteChangedFor(nameof(ToggleKeepPhotosCommand))]
    public partial SortFolderViewModel? SelectedFolder { get; set; }

    /// <summary>The selected row is the Inbox or a photo folder (it can be changed or removed from Organize).</summary>
    public bool IsSelectedFolderSource => SelectedFolder is { IsSource: true };

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(MoveCommand))]
    public partial SortFolderViewModel? MoveTarget { get; set; }

    /// <summary>The folder whose name is being typed in the tree (a new one, or one being renamed), or null.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(NewFolderCommand), nameof(RenameFolderCommand), nameof(DeleteFolderCommand))]
    public partial SortFolderViewModel? EditingFolder { get; private set; }

    /// <summary>The folder waiting for the user to confirm moving it to the trash, or null.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsConfirmingDelete))]
    public partial SortFolderViewModel? FolderToDelete { get; private set; }

    public bool IsConfirmingDelete => FolderToDelete is not null;

    [ObservableProperty]
    public partial string DeleteConfirmationText { get; private set; } = string.Empty;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(AddPhotoFolderCommand), nameof(AddInboxCommand), nameof(ChangeSourceCommand), nameof(RemoveSourceCommand), nameof(RefreshCommand), nameof(NewFolderCommand),
        nameof(MoveCommand), nameof(SelectAllCommand), nameof(SelectNoneCommand),
        nameof(RenameFolderCommand), nameof(DeleteFolderCommand), nameof(ConfirmDeleteCommand), nameof(DeletePhotosCommand))]
    public partial bool IsBusy { get; private set; }

    /// <summary>The photo with the keyboard focus (a frame); arrow keys move it.</summary>
    [ObservableProperty]
    public partial SortPhotoViewModel? FocusedPhoto { get; private set; }

    partial void OnFocusedPhotoChanged(SortPhotoViewModel? oldValue, SortPhotoViewModel? newValue)
    {
        if (oldValue is not null)
        {
            oldValue.IsFocused = false;
        }

        if (newValue is not null)
        {
            newValue.IsFocused = true;
        }

        UpdateInfo();
    }

    [ObservableProperty]
    public partial string StatusText { get; private set; } =
        "Add an Inbox, a photo folder or a Google Drive folder with + Add to start.";

    [ObservableProperty]
    public partial string SelectionText { get; private set; } = string.Empty;

    [ObservableProperty]
    public partial bool HasPhotos { get; private set; }

    public int SelectedCount => Photos.Count(p => p.IsSelected);

    /// <summary>The selected folder's photos being read (to wait for them).</summary>
    public Task PhotosTask { get; private set; } = Task.CompletedTask;

    // ---- Library and folders ------------------------------------------------------------

    /// <summary>Reads the folders again, e.g. after changes outside PhotoSift.</summary>
    [RelayCommand(CanExecute = nameof(CanRefresh))]
    private Task RefreshAsync() => LoadTreeAsync(SelectedFolder?.Path, readDrive: true);

    private bool CanRefresh() => !IsBusy && !IsEmpty;

    /// <summary>Loads the remembered library at startup.</summary>
    // ---- New folder and rename, typed in the tree ----------------------------------------

    /// <summary>
    /// Adds a temporary row under the selected folder, with the name ready to type (as in File
    /// Explorer). Enter creates the folder (<see cref="CommitEditAsync"/>); Esc removes the row.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanNewFolder))]
    private void NewFolder()
    {
        var parent = SelectedFolder!;
        var name = "New folder";
        for (var n = 2; parent.Children.Any(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase)) ||
                        (!parent.IsDrive && Directory.Exists(Path.Combine(parent.Path, name))); n++)
        {
            name = $"New folder ({n})";
        }

        var row = new SortFolderViewModel(string.Empty, string.Empty, parent, 0) { IsNew = true, EditName = name };
        parent.Children.Insert(0, row);
        parent.IsExpanded = true;
        row.IsEditing = true;
        EditingFolder = row;
    }

    /// <summary>A new folder on this computer, or in the Drive folder (planned: created in Drive on upload).</summary>
    private bool CanNewFolder() => !IsBusy && SelectedFolder is { IsSpecial: false } && EditingFolder is null;

    /// <summary>Makes the selected folder's name editable in the tree (F2; Enter on macOS). The photo folder cannot be renamed.</summary>
    [RelayCommand(CanExecute = nameof(CanRenameFolder))]
    private void RenameFolder()
    {
        var folder = SelectedFolder!;
        folder.EditName = folder.Name;
        folder.EditProblem = null;
        folder.IsEditing = true;
        EditingFolder = folder;
    }

    private bool CanRenameFolder() => !IsBusy && SelectedFolder is { Parent: not null, IsDrive: false } && EditingFolder is null;

    /// <summary>
    /// Enter (or clicking elsewhere): creates or renames the folder being edited. Returns false and
    /// shows why under the name when the name is invalid or taken; the name stays editable then.
    /// </summary>
    public async Task<bool> CommitEditAsync()
    {
        if (EditingFolder is not { } folder)
        {
            return true;
        }

        var name = folder.EditName.Trim();
        if (!folder.IsNew && name == folder.Name)
        {
            CancelEdit();
            return true;
        }

        if (PhotoSorter.ValidateFolderName(name) is { } problem)
        {
            folder.EditProblem = problem;
            return false;
        }

        try
        {
            if (folder.IsNew && folder.Parent is { IsDrive: true } driveParent)
            {
                // A Drive folder is only planned: it is created in Drive on upload, when photos go there.
                if (driveParent.Children.Any(c => !c.IsNew && string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase)))
                {
                    folder.EditProblem = $"\"{name}\" is already in this folder.";
                    return false;
                }

                var relative = driveParent.DriveRelative.Length == 0 ? name : $"{driveParent.DriveRelative}/{name}";
                EndEdit(folder);
                _outbox?.AddPlannedFolder(DriveStorageRoot!, relative);
                driveParent.IsExpanded = true;
                OutboxChanged();
                Report($"Planned \"{name}\" in Google Drive: it is created there when photos placed in it are uploaded.", [$"Google Drive: {DriveFolderName(relative)}"]);
                return true;
            }

            if (folder.IsNew)
            {
                var parent = folder.Parent!;
                var path = _sorter.CreateFolder(parent.Path, name);
                EndEdit(folder);
                var created = new SortFolderViewModel(path, name, parent, 0);
                InsertSorted(parent.Children, created);
                RebuildAllFolders();
                MoveTarget = created;
                Report($"Created \"{name}\". Drag photos onto it, or select photos and click Move.", [path]);
            }
            else
            {
                var path = _sorter.RenameFolder(folder.Path, name);
                EndEdit(folder);
                await LoadTreeAsync(path, keepStatus: true, renamed: (folder.Path, path));
                Report($"Renamed \"{folder.Name}\" to \"{name}\".", [$"{folder.Path} → {path}"]);
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            folder.EditProblem = ex.Message;
            return false;
        }
    }

    /// <summary>Esc: a new folder's row disappears; a renamed folder keeps its name.</summary>
    public void CancelEdit()
    {
        if (EditingFolder is { } folder)
        {
            EndEdit(folder);
        }
    }

    /// <summary>Clicking elsewhere: like Enter, but an invalid name cancels instead of keeping the edit open.</summary>
    public async Task CommitOrCancelEditAsync()
    {
        if (EditingFolder is { } folder && !await CommitEditAsync() && ReferenceEquals(EditingFolder, folder))
        {
            var problem = folder.EditProblem;
            CancelEdit();
            StatusText = folder.IsNew
                ? $"The folder was not created: {problem}"
                : $"The folder was not renamed: {problem}";
        }
    }

    private void EndEdit(SortFolderViewModel folder)
    {
        // First end the edit, then hide the name box: hiding it moves the keyboard focus away,
        // and losing the focus must not save a name that was just cancelled (Esc).
        if (ReferenceEquals(EditingFolder, folder))
        {
            EditingFolder = null;
        }

        folder.IsEditing = false;
        folder.EditProblem = null;
        if (folder.IsNew)
        {
            folder.Parent?.Children.Remove(folder);
        }
    }

    // Set while the selection goes back to the folder it was on, without reloading its photos.
    private bool _restoringSelection;

    partial void OnSelectedFolderChanged(SortFolderViewModel? oldValue, SortFolderViewModel? newValue)
    {
        if (_restoringSelection)
        {
            return;
        }

        OnPropertyChanged(nameof(CanSortByDateShown));

        if (newValue is { IsNew: true })
        {
            // A new folder's row (not created yet) is never shown as a folder; stay where we were.
            _restoringSelection = true;
            try
            {
                SelectedFolder = oldValue;
            }
            finally
            {
                _restoringSelection = false;
            }

            return;
        }

        var value = newValue;
        OnShownFolderChangedForTiles(oldValue);
        if (oldValue is not null)
        {
            oldValue.IsCurrent = false;
        }

        if (value is not null)
        {
            value.IsCurrent = true;
        }

        foreach (var favorite in Favorites)
        {
            favorite.IsCurrent = value is not null && PathUtil.Comparer.Equals(favorite.Path, value.Path);
        }

        FolderToDelete = null;
        PhotosTask = LoadPhotosAsync(value);
        OnPropertyChanged(nameof(HasUploaded));
        OnPropertyChanged(nameof(CanEmptyOutboxShown));
        DeletePhotosCommand.NotifyCanExecuteChanged();
        RememberView();
    }


    /// <summary>Asks the user to confirm moving the selected folder to the trash, showing what it contains.</summary>
    [RelayCommand(CanExecute = nameof(CanDeleteFolder))]
    private async Task DeleteFolderAsync()
    {
        var folder = SelectedFolder!;
        if (folder.IsPlanned)
        {
            _outbox?.RemovePlannedFolders(DriveStorageRoot!, [folder.DriveRelative]);
            SelectedFolder = folder.Parent;
            OutboxChanged();
            Report($"\"{folder.Name}\" is no longer planned in Google Drive.");
            return;
        }

        try
        {
            var contents = await Task.Run(() => PhotoSorter.CountContents(folder.Path));
            AskToDelete(folder, contents, changed: false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            StatusText = $"The folder could not be read: {ex.Message}";
        }
    }

    /// <summary>A folder on this computer (to the trash), or a planned Drive folder without photos placed in it.</summary>
    private bool CanDeleteFolder() => !IsBusy && EditingFolder is null &&
                                      SelectedFolder is { Parent: not null, IsDrive: false } or { IsPlanned: true, WaitingCount: 0, Children.Count: 0 };

    [RelayCommand(CanExecute = nameof(IsIdle))]
    private async Task ConfirmDeleteAsync()
    {
        if (FolderToDelete is not { } folder)
        {
            return;
        }

        FolderToDelete = null;
        var above = RowAbove(folder);
        IsBusy = true;
        try
        {
            // The user agreed to what the folder contained then; if that changed, ask again.
            var now = await Task.Run(() => PhotoSorter.CountContents(folder.Path));
            if (now != _contentsToDelete)
            {
                AskToDelete(folder, now, changed: true);
                return;
            }

            await _sorter.MoveFolderToTrashAsync(folder.Path);
            // Photos in it, and photos queued to move into it, are no longer queued.
            _outbox?.Remove(_outbox.Items.Where(i => PathUtil.IsInFolder(i.LocalPath, folder.Path) ||
                                                     IsMove(i) && Outbox.LocalFolderOf(i) is var to && (PathUtil.Comparer.Equals(to, PathUtil.Normalize(folder.Path)) || PathUtil.IsInFolder(to, folder.Path)))
                .Select(i => i.LocalPath).ToList());
            ForgetFavoritesIn(folder.Path);
            Report($"Moved \"{folder.DisplayPath}\" to the trash.", [folder.Path]);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            Report($"\"{folder.DisplayPath}\" was not deleted: {ex.Message}", [folder.Path]);
        }
        finally
        {
            IsBusy = false;
        }

        // The folder above the deleted one is selected, as in File Explorer, and the tree keeps
        // its open folders; the keyboard focus goes back to the tree.
        await LoadTreeAsync(Directory.Exists(folder.Path) ? folder.Path : above?.Path ?? folder.Parent?.Path, keepStatus: true);
        FocusTreeRequested?.Invoke();
    }

    [RelayCommand]
    private void CancelDelete()
    {
        var wasAsking = FolderToDelete is not null;
        FolderToDelete = null;
        if (wasAsking)
        {
            FocusTreeRequested?.Invoke();
        }
    }

    /// <summary>Raised when the keyboard focus should go back to the selected folder in the tree (e.g. after the delete question).</summary>
    public event Action? FocusTreeRequested;

    /// <summary>The folder shown directly above <paramref name="folder"/> in the tree (inside open folders), or null for the top.</summary>
    private SortFolderViewModel? RowAbove(SortFolderViewModel folder)
    {
        var rows = new List<SortFolderViewModel>();
        void Add(IEnumerable<SortFolderViewModel> folders)
        {
            foreach (var f in folders.Where(f => !f.IsNew))
            {
                rows.Add(f);
                if (f.IsExpanded)
                {
                    Add(f.Children);
                }
            }
        }

        Add(Folders);
        var index = rows.IndexOf(folder);
        return index > 0 ? rows[index - 1] : null;
    }

    private void AskToDelete(SortFolderViewModel folder, FolderContents contents, bool changed)
    {
        _contentsToDelete = contents;
        DeleteConfirmationText = (changed ? "The folder changed. " : string.Empty) +
                                 (contents.IsEmpty && contents.Subfolders == 0
                                     ? $"Delete the empty folder \"{folder.DisplayPath}\"? It is moved to the trash."
                                     : $"Delete the whole folder \"{folder.DisplayPath}\", with {Describe(contents)}? It is moved to the trash, where you can restore it.");
        FolderToDelete = folder;
    }

    private static string Describe(FolderContents contents)
    {
        var parts = new List<string> { $"{contents.Photos:N0} photo(s) and video(s)" };
        if (contents.OtherFiles > 0)
        {
            parts.Add($"{contents.OtherFiles:N0} other file(s)");
        }

        if (contents.Subfolders > 0)
        {
            parts.Add($"{contents.Subfolders:N0} subfolder(s)");
        }

        return string.Join(", ", parts);
    }

    // ---- Selecting and moving ----------------------------------------------------------

    [RelayCommand(CanExecute = nameof(IsIdle))]
    private void SelectAll() => Select(_ => true);

    /// <summary>Select none (also Esc): no photo and no folder tile.</summary>
    [RelayCommand(CanExecute = nameof(IsIdle))]
    private void SelectNone()
    {
        Select(_ => false);
        ClearFolderTiles();
    }

    /// <summary>
    /// A click on a photo, as in file managers: only it is selected; with Ctrl it is added or
    /// removed; with Shift, the photos from the last clicked one to it are selected (with Ctrl+Shift
    /// they are added to the selection).
    /// </summary>
    public void ClickPhoto(SortPhotoViewModel photo, bool ctrl, bool shift)
    {
        if (shift)
        {
            SelectRange(_anchor ?? photo, photo, keepOthers: ctrl);
        }
        else if (ctrl)
        {
            photo.IsSelected = !photo.IsSelected;
            _anchor = photo;
        }
        else
        {
            Select(p => ReferenceEquals(p, photo));
            ClearFolderTiles();
            _anchor = photo;
        }

        FocusedPhoto = photo;
    }

    /// <summary>A click on a photo's checkbox: adds or removes it, keeping the others.</summary>
    public void TogglePhoto(SortPhotoViewModel photo)
    {
        photo.IsSelected = !photo.IsSelected;
        _anchor = photo;
        FocusedPhoto = photo;
    }

    /// <summary>
    /// Moves the focus by <paramref name="delta"/> photos (e.g. one row is the number of columns).
    /// Without modifiers the focused photo becomes the only selected one; with Shift the selection
    /// runs from the anchor to it; with Ctrl only the focus moves (Space then toggles).
    /// </summary>
    /// <returns>The index of the focused photo, or -1 when there are no photos.</returns>
    public int MoveFocus(int delta, bool ctrl, bool shift)
    {
        if (Photos.Count == 0)
        {
            return -1;
        }

        var current = FocusedPhoto is { } focused ? Photos.IndexOf(focused) : -1;
        var index = current < 0 ? 0 : (int)Math.Clamp((long)current + delta, 0, Photos.Count - 1);
        var photo = Photos[index];
        if (shift)
        {
            SelectRange(_anchor ?? FocusedPhoto ?? photo, photo, keepOthers: ctrl);
        }
        else if (!ctrl)
        {
            Select(p => ReferenceEquals(p, photo));
            _anchor = photo;
        }

        FocusedPhoto = photo;
        return index;
    }

    /// <summary>
    /// Double-click or Enter: opens the photo or video in the app the system uses for it, such as
    /// the video player. Problems are shown in the status line.
    /// </summary>
    public async Task OpenPhotoAsync(SortPhotoViewModel? photo)
    {
        if (photo is null)
        {
            return;
        }

        if (photo.IsDriveOnly)
        {
            await OpenInDriveAsync(photo);
            return;
        }

        if (_launcher is null)
        {
            return;
        }

        if (!File.Exists(photo.Path))
        {
            StatusText = $"\"{photo.FileName}\" is no longer there. Click Refresh to read the folder again.";
            return;
        }

        bool opened;
        string? problem = null;
        try
        {
            opened = await _launcher.OpenAsync(photo.Path);
        }
        catch (Exception ex)
        {
            opened = false;
            problem = ex.Message;
        }

        if (!opened)
        {
            StatusText = $"\"{photo.FileName}\" could not be opened" +
                         (problem is null ? ". Is there an app set for this file type?" : $": {problem}");
        }
    }

    /// <summary>
    /// A photo or video only in Google Drive opens on its own page on drive.google.com in the web browser (shown
    /// large, or played), with the signed-in account. Nothing is downloaded to this computer.
    /// </summary>
    private async Task OpenInDriveAsync(SortPhotoViewModel photo)
    {
        var account = _drive?.Session.Account;
        var email = account is not null && DriveLocations.TryParse(photo.Path, out var owner, out _, out _) && owner == account.PermissionId
            ? account.Email
            : null; // another account's file: the browser picks the account
        if (DriveLocations.WebPage(photo.Path, email) is not { } page)
        {
            StatusText = $"\"{photo.FileName}\" could not be opened: it is not a file in Google Drive.";
            return;
        }

        try
        {
            StatusText = _openLink is not null && await _openLink(page)
                ? $"Opened \"{photo.FileName}\" in Google Drive in the web browser."
                : $"\"{photo.FileName}\" could not be opened in the web browser.";
        }
        catch (Exception ex)
        {
            StatusText = $"\"{photo.FileName}\" could not be opened in the web browser: {ex.Message}";
        }
    }

    /// <summary>Space: adds or removes the focused photo.</summary>
    public void ToggleFocusedPhoto()
    {
        if (FocusedPhoto is { } photo)
        {
            TogglePhoto(photo);
        }
    }

    private void SelectRange(SortPhotoViewModel from, SortPhotoViewModel to, bool keepOthers)
    {
        var a = Photos.IndexOf(from);
        var b = Photos.IndexOf(to);
        if (a < 0)
        {
            a = b;
        }

        var (first, last) = a <= b ? (a, b) : (b, a);
        _bulkSelecting = true;
        try
        {
            for (var i = 0; i < Photos.Count; i++)
            {
                if (i >= first && i <= last)
                {
                    Photos[i].IsSelected = true;
                }
                else if (!keepOthers)
                {
                    Photos[i].IsSelected = false;
                }
            }
        }
        finally
        {
            _bulkSelecting = false;
        }

        _anchor = Photos[a];
        UpdateSelection();
    }

    private void Select(Func<SortPhotoViewModel, bool> selected)
    {
        _bulkSelecting = true;
        try
        {
            foreach (var photo in Photos)
            {
                photo.IsSelected = selected(photo);
            }
        }
        finally
        {
            _bulkSelecting = false;
        }

        UpdateSelection();
    }

    // ---- Deleting photos -----------------------------------------------------------------

    /// <summary>While Delete moves photos to the trash (the window is locked meanwhile: <see cref="IsBusy"/>).</summary>
    [ObservableProperty]
    public partial bool IsTrashingPhotos { get; private set; }

    /// <summary>
    /// The dialog with the progress and Cancel while Delete moves photos to the trash. It appears only once that
    /// has taken longer than <see cref="TrashDialogDelay"/>, so deleting a photo or two does not flash it.
    /// </summary>
    [ObservableProperty]
    public partial bool IsTrashDialogVisible { get; private set; }

    /// <summary>Photos handled so far (moved to the trash, or kept), of <see cref="TrashTotal"/>.</summary>
    [ObservableProperty]
    public partial int TrashDone { get; private set; }

    [ObservableProperty]
    public partial int TrashTotal { get; private set; } = 1;

    /// <summary>"12 of 340 photos and videos", or that it stops after the photo being handled.</summary>
    [ObservableProperty]
    public partial string TrashProgressText { get; private set; } = string.Empty;

    /// <summary>The photos being moved to the trash: "IMG_1.jpg", or "IMG_1.jpg … IMG_25.jpg" for a batch.</summary>
    [ObservableProperty]
    public partial string TrashCurrentFile { get; private set; } = string.Empty;

    /// <summary>How long Delete runs before its dialog appears (see <see cref="IsTrashDialogVisible"/>).</summary>
    public TimeSpan TrashDialogDelay { get; set; } = TimeSpan.FromMilliseconds(300);

    /// <summary>
    /// How many photos Delete hands to the trash in one call: far faster than one at a time (on macOS and Linux each
    /// call starts a process), and small enough for the progress to move and Cancel to stop soon.
    /// </summary>
    public int TrashBatchSize { get; set; } = 25;

    private CancellationTokenSource? _trashCancel;

    /// <summary>
    /// The Delete key: moves the selected photos to the OS trash at once, without asking, like
    /// File Explorer. They can be restored from the trash; nothing is deleted permanently.
    /// A batch of photos at a time (<see cref="TrashBatchSize"/>), with the progress shown and Cancel between batches.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanDeletePhotos))]
    private async Task DeletePhotosAsync()
    {
        var photos = Photos.Where(p => p.IsSelected).ToList();
        if (photos.Count == 0 || SelectedFolder is not { } folder)
        {
            return;
        }

        IsBusy = true;
        Problems.Clear();
        OnPropertyChanged(nameof(HasProblems));
        using var cancel = new CancellationTokenSource();
        _trashCancel = cancel;
        try
        {
            var focusIndex = FocusedPhoto is { } focused ? Photos.IndexOf(focused) : -1;
            TrashTotal = photos.Count;
            IsTrashingPhotos = true;
            _ = ShowTrashDialogLaterAsync(cancel);
            var trashedPaths = new List<string>();
            var kept = new List<MoveProblem>();
            var handled = 0;
            foreach (var batch in photos.Chunk(Math.Max(1, TrashBatchSize)))
            {
                if (cancel.IsCancellationRequested)
                {
                    break;
                }

                ShowTrashProgress(handled, batch.Length == 1 ? batch[0].FileName : $"{batch[0].FileName} … {batch[^1].FileName}");
                try
                {
                    // Not canceled in the middle of a batch: Cancel stops after the photos being handled.
                    var done = await _sorter.MoveFilesToTrashAsync(batch.Select(p => new ShownFile(p.Path, p.Size, p.LastWriteUtc)).ToList());
                    trashedPaths.AddRange(done.Trashed);
                    kept.AddRange(done.Problems);
                }
                catch (Exception ex)
                {
                    kept.AddRange(batch.Select(p => new MoveProblem(p.Path, ex.Message)));
                }

                handled += batch.Length;
            }

            ShowTrashProgress(handled, string.Empty);
            var report = new TrashReport(trashedPaths, kept);
            var notHandled = photos.Count - handled;
            var trashed = report.Trashed.ToHashSet(PathUtil.Comparer);
            RemovePhotos(photos.Where(p => trashed.Contains(p.Path)).ToList(), focusIndex);
            folder.PhotoCount -= trashed.Count;
            _outbox?.Remove(trashed);
            await TrashEmptiedInboxFoldersAsync(folder, trashed);
            if (trashed.Count > 0)
            {
                OutboxChanged();
            }
            foreach (var problem in report.Problems)
            {
                AddProblem($"{problem.Path}: {problem.Reason}");
            }

            Report((trashed.Count == 1
                       ? $"Moved \"{photos.First(p => trashed.Contains(p.Path)).FileName}\" to the trash."
                       : $"Moved {trashed.Count:N0} photos and videos to the trash.") +
                   (trashed.Count switch { 0 => string.Empty, 1 => " You can restore it from the trash.", _ => " You can restore them from the trash." }) +
                   (report.Problems.Count > 0 ? $" {report.Problems.Count:N0} could not be moved; see Problems." : string.Empty) +
                   (notHandled > 0 ? $" Stopped: the other {notHandled:N0} were not moved." : string.Empty),
                [.. report.Trashed.Select(p => $"To the trash: {p}"), .. report.Problems.Select(p => $"Kept: {p.Path}: {p.Reason}")]);
        }
        catch (Exception ex)
        {
            Report($"The photos could not be moved to the trash: {ex.Message}", photos.Select(p => p.Path));
        }
        finally
        {
            _trashCancel = null;
            IsTrashingPhotos = false;
            IsTrashDialogVisible = false;
            IsBusy = false;
            UpdateSelection();
        }
    }

    private async Task ShowTrashDialogLaterAsync(CancellationTokenSource run)
    {
        if (TrashDialogDelay > TimeSpan.Zero)
        {
            await Task.Delay(TrashDialogDelay);
        }

        if (IsTrashingPhotos && ReferenceEquals(_trashCancel, run))
        {
            IsTrashDialogVisible = true;
        }
    }

    private void ShowTrashProgress(int handled, string currentFile)
    {
        TrashDone = handled;
        TrashCurrentFile = currentFile;
        if (_trashCancel is not { IsCancellationRequested: true })
        {
            TrashProgressText = $"{handled:N0} of {TrashTotal:N0} photos and videos";
        }
    }

    /// <summary>Cancel in the dialog: stops after the photos being moved; those moved already stay in the trash.</summary>
    [RelayCommand]
    private void CancelTrash()
    {
        if (_trashCancel is { IsCancellationRequested: false } cancel)
        {
            cancel.Cancel();
            TrashProgressText = "Stopping after the photos being moved…";
        }
    }

    /// <summary>Photos on this computer; in a Drive folder or the Outbox, Back to Inbox takes placed photos out instead.</summary>
    private bool CanDeletePhotos() => !IsBusy && SelectedCount > 0 && _sorter.CanMoveToTrash && SelectedFolder is { IsDrive: false, IsOutbox: false } &&
                                      !Photos.Any(p => p.IsSelected && p.IsPlaceholder);

    /// <summary>
    /// Removes photos from the grid; a removed focus goes to the next remaining photo (or else the previous one).
    /// When no photo is left selected, that photo is selected, as in File Explorer, so Delete or Ctrl+1 … 9 can
    /// be pressed again for it.
    /// </summary>
    private void RemovePhotos(IReadOnlyCollection<SortPhotoViewModel> removed, int focusIndex)
    {
        if (FocusedPhoto is { } focused && removed.Contains(focused))
        {
            var gone = removed.ToHashSet();
            FocusedPhoto = Photos.Skip(focusIndex + 1).FirstOrDefault(p => !gone.Contains(p))
                           ?? Photos.Take(Math.Max(0, focusIndex)).LastOrDefault(p => !gone.Contains(p));
        }

        foreach (var photo in removed)
        {
            Photos.Remove(photo);
            _folderPhotos.Remove(photo);
        }

        if (_anchor is { } anchor && removed.Contains(anchor))
        {
            _anchor = FocusedPhoto;
        }

        if (FocusedPhoto is { } next && !Photos.Any(p => p.IsSelected))
        {
            Select(p => ReferenceEquals(p, next));
            _anchor = next;
        }
    }

    [RelayCommand(CanExecute = nameof(CanMove))]
    private Task MoveAsync() => MoveToAsync(MoveTarget!, Photos.Where(p => p.IsSelected).ToList());

    private bool CanMove() => SelectedCount > 0 && CanDropOn(MoveTarget);

    // ---- Drag and drop -------------------------------------------------------------------

    /// <summary>
    /// The photos a drag starting on <paramref name="pressed"/> carries: all selected photos if it is
    /// selected; otherwise only it, which then becomes the only selected photo (as in file managers).
    /// With <paramref name="ctrl"/> (held when the drag started), it is added to the selected photos instead:
    /// a Ctrl+click that moved a little must not clear the others.
    /// </summary>
    public IReadOnlyList<SortPhotoViewModel> StartDrag(SortPhotoViewModel pressed, bool ctrl = false)
    {
        if (!pressed.IsSelected)
        {
            if (ctrl)
            {
                pressed.IsSelected = true;
            }
            else
            {
                Select(p => ReferenceEquals(p, pressed));
                ClearFolderTiles();
            }

            _anchor = pressed;
        }

        FocusedPhoto = pressed;
        return Photos.Where(p => p.IsSelected).ToList();
    }

    /// <summary>
    /// Whether photos from the shown folder can be dropped on <paramref name="target"/>: any folder on this computer or
    /// in Drive (the photos are queued for it).
    /// </summary>
    public bool CanDropOn(SortFolderViewModel? target) =>
        !IsBusy && !IsReviewingUpload && target is { IsNew: false, IsSpecial: false } && SelectedFolder is { } source && target != source;

    /// <summary>Marks the folder the pointer is over during a drag (null when it leaves all folders).</summary>
    public void ShowDropTarget(SortFolderViewModel? target)
    {
        foreach (var folder in AllFolders)
        {
            folder.IsDropTarget = ReferenceEquals(folder, target) && CanDropOn(target);
        }
    }

    // ---- Dragging folders in the tree ------------------------------------------------------

    /// <summary>Whether <paramref name="folder"/> can be dropped on <paramref name="target"/> (moved into it).</summary>
    public bool CanDropFolderOn(SortFolderViewModel? folder, SortFolderViewModel? target) =>
        !IsBusy && !IsReviewingUpload && EditingFolder is null && folder is { Parent: not null, IsNew: false, IsDrive: false } &&
        target is { IsNew: false, IsSpecial: false } &&
        (target.IsDrive || PhotoSorter.WhyFolderCannotMove(folder.Path, target.Path) is null && WhyFolderKeptHere(folder, target) is null);

    /// <summary>Marks the folder a dragged folder would be moved into (null when it is over no allowed folder).</summary>
    public void ShowFolderDropTarget(SortFolderViewModel? folder, SortFolderViewModel? target)
    {
        var allowed = CanDropFolderOn(folder, target);
        foreach (var f in AllFolders)
        {
            f.IsDropTarget = allowed && ReferenceEquals(f, target);
        }
    }

    /// <summary>
    /// Moves a dropped folder, with everything in it, into <paramref name="target"/>, as in File
    /// Explorer (no question: nothing is overwritten, and it can be dragged back). The moved folder
    /// stays selected and open folders stay open.
    /// </summary>
    public async Task DropFolderAsync(SortFolderViewModel folder, SortFolderViewModel target)
    {
        ShowFolderDropTarget(null, null);
        if (IsBusy || EditingFolder is not null || folder.Parent is null || folder.IsNew || target.IsNew || target.IsSpecial || folder.IsDrive)
        {
            return;
        }

        if (target.IsDrive)
        {
            await PlaceFolderAsync(folder, target);
            return;
        }

        if ((PhotoSorter.WhyFolderCannotMove(folder.Path, target.Path) ?? WhyFolderKeptHere(folder, target)) is { } problem)
        {
            Report($"\"{folder.Name}\" was not moved: {problem}", [folder.Path]);
            return;
        }

        string moved;
        IsBusy = true;
        try
        {
            moved = await Task.Run(() => _sorter.MoveFolder(folder.Path, target.Path));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Report($"\"{folder.Name}\" was not moved: {ex.Message}", [folder.Path]);
            return;
        }
        finally
        {
            IsBusy = false;
        }

        target.IsExpanded = true;
        await LoadTreeAsync(moved, keepStatus: true, renamed: (folder.Path, moved));
        Report($"Moved \"{folder.Name}\" into \"{target.DisplayPath}\".", [$"{folder.Path} → {moved}"]);
        FocusTreeRequested?.Invoke();
    }

    /// <summary>Moves dropped photos into <paramref name="target"/>.</summary>
    public async Task DropAsync(SortFolderViewModel target, IReadOnlyList<SortPhotoViewModel> photos)
    {
        ShowDropTarget(null);
        var shown = photos.Where(Photos.Contains).ToList();
        if (CanDropOn(target) && shown.Count > 0)
        {
            await MoveToAsync(target, shown);
        }
    }

    /// <summary>Sorting photos into a folder: they are queued (moved or uploaded when the queue runs).</summary>
    private Task MoveToAsync(SortFolderViewModel target, IReadOnlyList<SortPhotoViewModel> selected)
    {
        Queue(target, selected);
        return Task.CompletedTask;
    }

    /// <summary>Moves photos on this computer now (Back to Inbox for photos that are not queued).</summary>
    private async Task MoveFilesAsync(SortFolderViewModel target, IReadOnlyList<SortPhotoViewModel> selected)
    {
        var source = SelectedFolder!;
        if (WhyKeptHere(selected.Select(p => p.Path)) is { } kept)
        {
            Report($"Nothing was moved: {kept}", selected.Select(p => p.Path));
            return;
        }

        IsBusy = true;
        Problems.Clear();
        OnPropertyChanged(nameof(HasProblems));
        try
        {
            var report = await MoveNowAsync(selected.Select(p => p.Path).ToList(), target.Path);
            _outbox?.Moved(report.Moved.Select(m => (m.From, m.To)));
            var movedPaths = report.Moved.Select(m => m.From).ToHashSet(PathUtil.Comparer);
            var focusIndex = FocusedPhoto is { } focused ? Photos.IndexOf(focused) : -1;
            RemovePhotos(selected.Where(p => movedPaths.Contains(p.Path)).ToList(), focusIndex);

            source.PhotoCount -= report.Moved.Count;
            target.PhotoCount += report.Moved.Count;
            await TrashEmptiedInboxFoldersAsync(source, report.Moved.Select(m => m.From));
            ShowProblems(report);
            Report($"Moved {report.Moved.Count:N0} photo(s) to \"{target.DisplayPath}\"." +
                   (report.Problems.Count > 0 ? $" {report.Problems.Count:N0} could not be moved; see Problems." : string.Empty),
                [.. report.Moved.Select(m => $"{m.From} → {m.To}"), .. report.Problems.Select(p => $"Not moved: {p.Path}: {p.Reason}")]);
        }
        finally
        {
            IsBusy = false;
            UpdateSelection();
        }
    }

    /// <summary>
    /// Moves photos into a folder on this computer now, through the target that moves photos (as when the queue runs).
    /// </summary>
    private async Task<MoveReport> MoveNowAsync(IReadOnlyList<string> files, string folder)
    {
        var root = LocalStorageTarget.RootFor(folder);
        var plan = await _localTarget.PlanAsync(root, files.Select(f => new TransferRequest(f, string.Empty, Approved: false)).ToList(), null,
            CancellationToken.None);
        var done = LocalStorageTarget.ToMoveReport(await _localTarget.RunAsync(plan, null, CancellationToken.None));
        return new MoveReport(done.Moved, [
            .. plan.Problems.Select(p => new MoveProblem(p.Request.LocalPath, p.Reason)),
            .. plan.AlreadyThere.Select(i => new MoveProblem(i.Request.LocalPath, "That folder has a file with the same name and the same contents already, so it was not moved.")),
            .. done.Problems]);
    }

    private bool IsIdle() => !IsBusy;

    // ---- Loading ---------------------------------------------------------------------------

    /// <param name="renamed">A folder renamed just before: its open state (and its subfolders') moves to the new path.</param>
    /// <param name="readDrive">Read the paired Google Drive folder again too (Refresh); otherwise only when it was not read yet.</param>
    private async Task LoadTreeAsync(string? selectPath, bool keepStatus = false, (string From, string To)? renamed = null,
        bool readDrive = false)
    {
        CancelEdit();

        // Folders that are open now stay open after reading the tree again.
        var expanded = AllFolders.Where(f => f.IsExpanded)
            .Select(f => renamed is { } r && (PathUtil.Comparer.Equals(f.Path, r.From) || PathUtil.IsInFolder(f.Path, r.From))
                ? r.To + f.Path[r.From.Length..]
                : f.Path)
            .ToHashSet(PathUtil.Comparer);
        AddRestoredExpanded(expanded);

        // Drive folders are built again when Drive is shown; their open state is kept for then.
        foreach (var path in expanded.Where(IsDrivePath))
        {
            _driveExpanded.Add(path);
        }

        if (renamed is { } moved)
        {
            _outbox?.FolderMoved(moved.From, moved.To);
            MoveFavorites(moved.From, moved.To);
        }

        IsBusy = true;
        if (!keepStatus)
        {
            StatusText = "Reading the folders…";
        }

        try
        {
            var problems = new List<string>();
            OpenOutbox(); // queued Inbox photos are not counted in the Inbox

            var (inboxPath, inboxNote) = ResolveInbox();
            var roots = new List<SortFolderViewModel>();
            foreach (var photoFolder in PhotoFolders.ToList())
            {
                var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(photoFolder)) is { Length: > 0 } n ? n : photoFolder;
                try
                {
                    roots.Add(await Task.Run(() => ReadFolder(photoFolder, name, null, problems, exclude: inboxPath)));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // A photo folder that is gone (e.g. an unplugged drive) stays in Organize, empty, with why.
                    problems.Add($"The photo folder {photoFolder} could not be read: {ex.Message}");
                    roots.Add(new SortFolderViewModel(photoFolder, name, null, 0));
                }
            }

            foreach (var root in roots)
            {
                root.KeepsPhotos = KeepsPhotos(root.Path);
            }

            var inbox = inboxPath is null
                ? null
                : new SortFolderViewModel(inboxPath, "Inbox", null, await Task.Run(() => UnplacedInboxFiles(inboxPath, problems).Count))
                {
                    IsInbox = true,
                };
            Folders.Clear();
            OutboxFolder = null;
            if (inbox is not null)
            {
                Folders.Add(inbox);
            }

            foreach (var root in roots)
            {
                Folders.Add(root);
                root.IsExpanded = true;
            }

            Inbox = inbox;
            UpdateOutboxRow();
            InboxNote = inboxNote;
            RebuildAllFolders();
            UpdateLocalQueueCounts(); // "→ 3" and "→ 12 inside" for photos queued earlier, e.g. before PhotoSift was closed
            foreach (var folder in AllFolders.Where(f => expanded.Contains(f.Path)))
            {
                folder.IsExpanded = true;
            }

            foreach (var problem in problems)
            {
                AddProblem(problem);
            }

            var selected = selectPath is null ? null
                : selectPath == OutboxPath ? OutboxFolder
                : IsDrivePath(selectPath) ? null
                : inbox is not null && PathUtil.Comparer.Equals(PathUtil.Normalize(selectPath), inbox.Path) ? inbox
                : AllFolders.FirstOrDefault(f => PathUtil.Comparer.Equals(f.Path, selectPath));
            _wantedDriveFolder = IsDrivePath(selectPath) ? selectPath : null; // a Drive folder, selected once Drive is shown
            SelectedFolder = selected ?? roots.FirstOrDefault() ?? inbox ?? OutboxFolder;
            if (SelectedFolder is { } shown)
            {
                ExpandTo(shown);
            }

            _ = UpdateDriveStatusAsync(readDrive);
            if (!keepStatus)
            {
                StatusText = IsEmpty
                    ? "Add an Inbox, a photo folder or a Google Drive folder with + Add to start."
                    : "Drag photos onto a folder, or select them, choose a folder under \"Move selected to\", and click Move.";
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Folders.Clear();
            Inbox = null;
            AllFolders.Clear();
            Photos.Clear();
            ResolveFavorites();
            StatusText = $"The folder could not be read: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <param name="exclude">A folder left out of the tree (the Inbox, when it is inside the library).</param>
    private static SortFolderViewModel ReadFolder(string path, string name, SortFolderViewModel? parent, List<string> problems, string? exclude = null)
    {
        var directory = new DirectoryInfo(path);
        var count = 0;
        var subfolders = new List<DirectoryInfo>();
        try
        {
            foreach (var entry in directory.EnumerateFileSystemInfos())
            {
                if (entry.LinkTarget is not null || entry.Attributes.HasFlag(FileAttributes.Hidden) ||
                    entry.Attributes.HasFlag(FileAttributes.System))
                {
                    continue;
                }

                if (entry is DirectoryInfo subfolder)
                {
                    if (exclude is null || !PathUtil.Comparer.Equals(PathUtil.Normalize(subfolder.FullName), exclude))
                    {
                        subfolders.Add(subfolder);
                    }
                }
                else if (MediaFormats.IsSupported(entry.Name))
                {
                    count++;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (parent is null)
            {
                throw;
            }

            problems.Add($"{path}: could not be read: {ex.Message}");
        }

        var folder = new SortFolderViewModel(path, name, parent, count);
        foreach (var subfolder in subfolders.OrderBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase))
        {
            folder.Children.Add(ReadFolder(subfolder.FullName, subfolder.Name, folder, problems, exclude));
        }

        return folder;
    }

    private async Task LoadPhotosAsync(SortFolderViewModel? folder)
    {
        var load = ++_photoLoad;
        // The previews of the photos shown until now are no longer wanted: the ones of this folder come first.
        _previews.Cancel();
        _previews = new CancellationTokenSource();
        FocusedPhoto = null;
        _anchor = null;
        _folderPhotos = [];
        Photos.Clear();
        UpdateSelection();
        if (folder is null)
        {
            return;
        }

        if (folder.IsDrive && !await ReadDriveFolderFilesAsync(folder, load))
        {
            return; // another folder was selected meanwhile
        }

        if (folder.IsDrive || folder.IsOutbox)
        {
            MergeDrivePhotos(); // Drive's photos and the placeholders of placed photos
            return;
        }

        try
        {
            var files = await Task.Run(() => (folder.IsInbox
                    // The Inbox: all its photos, also in subfolders, oldest taken first (read like a book).
                    ? OldestTakenFirst(UnplacedInboxFiles(folder.Path), () => load != _photoLoad)
                    : new DirectoryInfo(folder.Path).EnumerateFiles()
                        .Where(f => f.LinkTarget is null && !f.Attributes.HasFlag(FileAttributes.Hidden) && MediaFormats.IsSupported(f.Name))
                        .OrderBy(f => f.Name, StringComparer.CurrentCultureIgnoreCase))
                .Select(f => new ShownFile(f.FullName, f.Length, f.LastWriteTimeUtc))
                .ToList());
            if (load != _photoLoad)
            {
                return; // another folder was selected meanwhile
            }

            _folderPhotos = files.Select(f => NewPhoto(f.Path, f.Size, f.LastWriteUtc)).ToList();
            MergeDrivePhotos();
            folder.PhotoCount = _folderPhotos.Count(p => !p.IsPlaceholder); // queued photos are counted where they go ("→ 3")
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            StatusText = $"The photos in {folder.Path} could not be read: {ex.Message}";
        }

        UpdateSelection();
    }

    /// <summary>
    /// Photos and videos by when they were taken, oldest first: from their contents (EXIF, a video's creation time),
    /// else a date in the file name, else the modified date (which is often when a file was copied or edited, so
    /// ordering by it alone mixes photos up). Taken at the same time: by file name. Read each time, never cached.
    /// </summary>
    /// <param name="stale">True once another folder is shown: the rest is not read (the order no longer matters).</param>
    private static IEnumerable<FileInfo> OldestTakenFirst(IEnumerable<FileInfo> files, Func<bool>? stale = null)
    {
        var taken = new List<(FileInfo File, DateTime Taken)>();
        foreach (var file in files)
        {
            DateTime when;
            if (stale?.Invoke() == true)
            {
                when = file.LastWriteTime;
            }
            else
            {
                try
                {
                    when = MediaMetadataReader.GetCaptureTime(file.FullName).DateTime;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    when = file.LastWriteTime; // unreadable now: shown by its modified date; opening it says why
                }
            }

            taken.Add((file, when));
        }

        return taken.OrderBy(t => t.Taken)
            .ThenBy(t => t.File.Name, StringComparer.CurrentCultureIgnoreCase)
            .Select(t => t.File);
    }

    /// <param name="driveFile">For a photo in Google Drive: its Drive file (read-only, with Drive's preview).</param>
    private SortPhotoViewModel NewPhoto(string path, long size, DateTime lastWriteUtc, ScannedFile? driveFile = null)
    {
        var photo = new SortPhotoViewModel(path, _thumbnails)
        {
            PreviewCanceled = _previews.Token,
            Size = size,
            LastWriteUtc = lastWriteUtc,
            DriveFile = driveFile,
            FileName = driveFile?.DisplayPath ?? System.IO.Path.GetFileName(path),
            IsVideo = MediaFormats.IsVideo(driveFile?.DisplayPath ?? path),
        };
        photo.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(SortPhotoViewModel.IsSelected) && !_bulkSelecting)
            {
                UpdateSelection();
            }
        };
        return photo;
    }

    private void UpdateSelection()
    {
        HasPhotos = Photos.Count > 0;
        var selected = SelectedCount;
        SelectionText = Photos.Count == 0
            ? SelectedFolder is null ? string.Empty
                : SelectedFolder.IsOutbox ? "Nothing in the Outbox. Drag photos onto a Google Drive folder to place them there."
                : SelectedFolder is { IsSpecial: false, Children.Count: > 0 }
                    ? "No photos or videos directly in this folder. Double-click a folder to open it."
                : "No photos or videos in this folder."
            : $"{selected:N0} of {Photos.Count:N0} selected";
        MoveCommand.NotifyCanExecuteChanged();
        DeletePhotosCommand.NotifyCanExecuteChanged();
        NotifyOutboxCommands();
        UpdateInfo();
    }

    private void ShowProblems(MoveReport report)
    {
        foreach (var problem in report.Problems)
        {
            AddProblem($"{problem.Path}: {problem.Reason}");
        }
    }

    private void AddProblem(string problem)
    {
        Problems.Add(problem);
        OnPropertyChanged(nameof(HasProblems));
    }

    private void RebuildAllFolders()
    {
        var target = MoveTarget;
        AllFolders.Clear();
        foreach (var root in Folders.Where(f => !f.IsSpecial)) // the photo folder, then the Drive folder
        {
            AddWithChildren(root);
        }

        // The same folder, also when its row was built again (Drive folders are, after placing photos).
        MoveTarget = target is null ? null : AllFolders.FirstOrDefault(f => PathUtil.Comparer.Equals(f.Path, target.Path));
        ResolveFavorites();
        UpdateSortByDateTargets();

        void AddWithChildren(SortFolderViewModel folder)
        {
            if (folder.IsNew)
            {
                return;
            }

            AllFolders.Add(folder);
            foreach (var child in folder.Children)
            {
                AddWithChildren(child);
            }
        }
    }

    /// <summary>Opens every folder in the tree (the "+" button).</summary>
    [RelayCommand]
    private void ExpandAll()
    {
        foreach (var folder in AllFolders.Where(f => f.Children.Count > 0))
        {
            folder.IsExpanded = true;
        }
    }

    /// <summary>Closes every folder except the photo folder itself, so its top folders stay visible (the "−" button).</summary>
    [RelayCommand]
    private void CollapseAll()
    {
        foreach (var folder in AllFolders)
        {
            folder.IsExpanded = folder.Parent is null;
        }
    }

    private static void ExpandTo(SortFolderViewModel? folder)
    {
        for (var f = folder?.Parent; f is not null; f = f.Parent)
        {
            f.IsExpanded = true;
        }
    }

    private static void InsertSorted(ObservableCollection<SortFolderViewModel> list, SortFolderViewModel folder)
    {
        var index = 0;
        while (index < list.Count && StringComparer.CurrentCultureIgnoreCase.Compare(list[index].Name, folder.Name) < 0)
        {
            index++;
        }

        list.Insert(index, folder);
    }
}

/// <summary>A folder in the photo library.</summary>
public sealed partial class SortFolderViewModel(string path, string name, SortFolderViewModel? parent, int photoCount)
    : ObservableObject
{
    public string Path { get; } = path;

    public string Name { get; } = name;

    public SortFolderViewModel? Parent { get; } = parent;

    private ObservableCollection<SortFolderViewModel>? _children;

    public ObservableCollection<SortFolderViewModel> Children => _children ??= NewChildren();

    /// <summary>A folder added or removed changes what waits inside.</summary>
    private ObservableCollection<SortFolderViewModel> NewChildren()
    {
        var children = new ObservableCollection<SortFolderViewModel>();
        children.CollectionChanged += (_, _) => UpdateInsideWaitingCount();
        return children;
    }

    /// <summary>Photos and videos directly in this folder.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Label), nameof(CountText))]
    public partial int PhotoCount { get; set; } = photoCount;

    /// <summary>"(12)", or nothing for a folder without photos (as in <see cref="Label"/>).</summary>
    public string CountText => PhotoCount > 0 ? $"({PhotoCount:N0})" : string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasInsideBadge))]
    public partial bool IsExpanded { get; set; }

    /// <summary>A favorite: its star in the tree is filled and always shown.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Star), nameof(StarToolTip))]
    public partial bool IsFavorite { get; set; }

    /// <summary>The selected folder: its star is shown even when the pointer is elsewhere.</summary>
    [ObservableProperty]
    public partial bool IsCurrent { get; set; }

    public string Star => IsFavorite ? "★" : "☆";

    public string StarToolTip => IsFavorite
        ? "Remove from favorites (the folder is not changed)"
        : "Add to favorites (listed above the tree)";

    /// <summary>Photos are being dragged over this folder and can be dropped here.</summary>
    [ObservableProperty]
    public partial bool IsDropTarget { get; set; }

    /// <summary>Selected as a tile in the photo grid (the folder shown is its parent).</summary>
    [ObservableProperty]
    public partial bool IsTileSelected { get; set; }

    /// <summary>A photo folder that keeps its photos: photos moved out of it or uploaded are copied (a mark on its row).</summary>
    [ObservableProperty]
    public partial bool KeepsPhotos { get; set; }

    /// <summary>The Drive folder's row while its folders are read from Google Drive (a small progress bar).</summary>
    [ObservableProperty]
    public partial bool IsReading { get; set; }

    public string Label => PhotoCount > 0 ? $"{Name} ({PhotoCount:N0})" : Name;

    /// <summary>A temporary row for a folder that is not created yet (New folder).</summary>
    public bool IsNew { get; init; }

    /// <summary>The name is being typed in the tree.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowStar))]
    public partial bool IsEditing { get; set; }

    /// <summary>The Inbox row at the top of the tree (the import folder), not a folder of the library.</summary>
    public bool IsInbox { get; init; }

    /// <summary>The Outbox row at the top of the tree: the photos placed in Google Drive folders, waiting to be uploaded.</summary>
    public bool IsOutbox { get; init; }

    /// <summary>The Inbox or the Outbox: rows above the folders, not folders themselves.</summary>
    public bool IsSpecial => IsInbox || IsOutbox;

    /// <summary>The Inbox, a photo folder or the Drive folder (a root): it was added to Organize and can be changed or removed.</summary>
    public bool IsSource => !IsNew && (IsInbox || (Parent is null && !IsOutbox));

    /// <summary>A folder in the Google Drive folder (the Drive part of the tree), not on this computer.</summary>
    public bool IsDrive { get; init; }

    /// <summary>For a Drive folder: its path below the Drive folder ("2024/Summer"; "" for the Drive folder itself).</summary>
    public string DriveRelative { get; init; } = string.Empty;

    /// <summary>A Drive folder created in Organize that is not in Drive yet: created there on upload (dashed icon).</summary>
    public bool IsPlanned { get; init; }

    /// <summary>Photos queued for this folder: waiting to be uploaded (a Drive folder) or moved here (a folder on this computer).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DriveBadge), nameof(HasDriveBadge), nameof(DriveToolTip))]
    public partial int WaitingCount { get; set; }

    /// <summary>"↑ 3": photos waiting to be uploaded to this Drive folder; "→ 3": waiting to be moved into this folder.</summary>
    public string? DriveBadge => WaitingCount <= 0 ? null : IsDrive ? $"↑ {WaitingCount:N0}" : $"→ {WaitingCount:N0}";

    public bool HasDriveBadge => DriveBadge is not null;

    /// <summary>Photos queued for the folders inside this one, at any depth (not for this folder itself).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(InsideBadge), nameof(HasInsideBadge), nameof(InsideToolTip), nameof(HasInsideWaiting))]
    public partial int InsideWaitingCount { get; set; }

    /// <summary>"→ 12 inside" (outlined): photos waiting further down, shown while the folder is closed, so they are not hidden in the tree.</summary>
    public string InsideBadge => $"{(IsDrive ? "↑" : "→")} {InsideWaitingCount:N0} inside";

    public bool HasInsideBadge => !IsExpanded && InsideWaitingCount > 0;

    /// <summary>Photos wait to go into folders inside it (its tile in the photo grid says so, open or not).</summary>
    public bool HasInsideWaiting => InsideWaitingCount > 0;

    public string InsideToolTip => IsDrive
        ? $"{InsideWaitingCount:N0} photo(s) waiting to be uploaded to folders inside {Name}. Open it to see where."
        : $"{InsideWaitingCount:N0} photo(s) waiting to be moved into folders inside {Name} when the queue runs. Open it to see where.";

    partial void OnWaitingCountChanged(int value) => Parent?.UpdateInsideWaitingCount();

    partial void OnInsideWaitingCountChanged(int value) => Parent?.UpdateInsideWaitingCount();

    /// <summary>Adds up what waits in the subfolders; called when one of them changes, or a folder is added or removed.</summary>
    private void UpdateInsideWaitingCount() => InsideWaitingCount = Children.Sum(c => c.WaitingCount + c.InsideWaitingCount);

    /// <summary>Drive folders have a folder icon (dashed when planned), so they stand apart from folders on this computer.</summary>
    public bool HasFolderIcon => IsDrive;

    public string? DriveToolTip => !IsDrive ? (WaitingCount > 0 ? $"{WaitingCount:N0} photo(s) waiting to be moved here when the queue runs." : null)
        : (IsPlanned ? "Not in Google Drive yet: created there when the photos placed in it are uploaded. " : "In Google Drive. ") +
          (WaitingCount > 0 ? $"{WaitingCount:N0} photo(s) waiting to be uploaded here." : string.Empty);

    /// <summary>The favorite star: not while the name is typed, and never on the Inbox.</summary>
    public bool ShowStar => !IsEditing && !IsSpecial;

    [ObservableProperty]
    public partial string EditName { get; set; } = string.Empty;

    /// <summary>Why the typed name cannot be used, shown under it; null when it is fine.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasEditProblem))]
    public partial string? EditProblem { get; set; }

    public bool HasEditProblem => EditProblem is not null;

    partial void OnEditNameChanged(string value) => EditProblem = null;

    /// <summary>The path from the library folder, e.g. "Pictures/Trips/Rome".</summary>
    public string DisplayPath => Parent is null ? Name : $"{Parent.DisplayPath}/{Name}";

    public override string ToString() => DisplayPath;
}

/// <summary>A photo or video in the selected folder. The preview loads when it is first shown.</summary>
public sealed partial class SortPhotoViewModel(string path, ThumbnailLoader thumbnails) : ObservableObject
{
    private bool _loadStarted;

    public string Path { get; } = path;

    /// <summary>Canceled when the photo is no longer shown (another folder was opened): its preview stops loading.</summary>
    public CancellationToken PreviewCanceled { get; init; }

    public string FileName { get; init; } = System.IO.Path.GetFileName(path);

    /// <summary>A video, shown with a play symbol; double-click plays it in the system's player.</summary>
    public bool IsVideo { get; init; } = MediaFormats.IsVideo(path);

    /// <summary>Placed in a Google Drive folder (waiting or uploaded); null when it is not.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusMark), nameof(HasStatus), nameof(StatusToolTip), nameof(IsPlaceholder), nameof(ToolTip))]
    public partial OutboxItem? Placement { get; set; }

    /// <summary>Queued for a target that moves photos (a folder on this computer), rather than copies them.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusMark), nameof(StatusToolTip), nameof(ToolTip))]
    public partial bool IsQueuedMove { get; set; }

    /// <summary>Queued from a photo folder that keeps its photos: copied (or uploaded) when the queue runs, and it stays where it is.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusMark), nameof(StatusToolTip), nameof(ToolTip))]
    public partial bool KeepsOriginal { get; set; }

    /// <summary>Queued: waiting to be moved or uploaded; shown as a placeholder in the folder it goes to.</summary>
    public bool IsPlaceholder => Placement is { Status: OutboxStatus.Waiting };

    /// <summary>The Drive folder a placed photo goes to (e.g. "2024 / Summer"); null when it is not placed.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasDestination), nameof(ToolTip))]
    public partial string? Destination { get; set; }

    public bool HasDestination => Destination is not null;

    /// <summary>A placed photo that is no longer on this computer.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusMark), nameof(StatusToolTip))]
    public partial bool IsMissing { get; set; }

    /// <summary>For a photo in Google Drive: its Drive file. Such photos are read-only here and cannot be selected.</summary>
    public ScannedFile? DriveFile { get; init; }

    public bool IsDriveOnly => DriveFile is not null;

    /// <summary>A video: its play button plays it, on this computer in the system's video player, in Google Drive in the web browser.</summary>
    public bool CanPlay => IsVideo;

    /// <summary>The play button's tooltip.</summary>
    public string PlayToolTip => !IsVideo ? string.Empty
        : IsDriveOnly ? "Play in Google Drive (opens in your web browser)"
        : "Play in your video player";

    /// <summary>A video's length on its play button ("0:12"); empty until read, or when it is not known.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasDuration))]
    public partial string DurationText { get; private set; } = string.Empty;

    public bool HasDuration => DurationText.Length > 0;

    /// <summary>The path on this computer (and where it goes, when placed), or for a photo in Google Drive, its name.</summary>
    public string ToolTip => IsDriveOnly ? $"{FileName} (in Google Drive)"
        : Destination is { } destination
            ? $"{Path}{Environment.NewLine}" + (Placement switch
            {
                { Status: OutboxStatus.Done } => $"Uploaded to {destination} in Google Drive",
                not null when IsQueuedMove && KeepsOriginal => $"Copied to {destination} when the queue runs; it stays where it is",
                not null when IsQueuedMove => $"Moved to {destination} when the queue runs",
                not null when KeepsOriginal => $"Uploaded to {destination} in Google Drive when the queue runs; it stays on this computer",
                _ => $"Uploaded to {destination} in Google Drive when the queue runs",
            })
            : Path;

    public bool HasStatus => Placement is not null;

    /// <summary>A small mark: a placed photo's state.</summary>
    public string StatusMark => Placement switch
    {
        { Status: OutboxStatus.Done } => "✓ Uploaded",
        not null when IsMissing => "⚠ Missing",
        not null when IsQueuedMove && KeepsOriginal => "→ Waiting to copy",
        not null when IsQueuedMove => "→ Waiting to move",
        not null => "↑ Not uploaded",
        _ => string.Empty,
    };

    public string StatusToolTip => Placement switch
    {
        { Status: OutboxStatus.Done } => "Uploaded to Google Drive; Drive confirmed its contents",
        not null when IsMissing => "No longer on this computer, so it cannot be uploaded. Take it out with Back to Inbox.",
        not null when IsQueuedMove && KeepsOriginal =>
            "Queued: copied into its folder when you run the queue; its photo folder keeps its photos, so it stays there too. Back to Inbox takes it out.",
        not null when IsQueuedMove => "Queued: moved into its folder when you run the queue. Back to Inbox takes it out.",
        not null when KeepsOriginal =>
            "Queued for a Google Drive folder; not uploaded yet. Its photo folder keeps its photos, so it stays on this computer after the upload.",
        not null => "Queued for a Google Drive folder; not uploaded yet. Nothing is sent until you run the queue.",
        _ => string.Empty,
    };

    /// <summary>Size and date when the folder was read; a file that changed since is not moved to the trash.</summary>
    public long Size { get; init; }

    public DateTime LastWriteUtc { get; init; }

    /// <summary>Selected for moving or deleting; never a photo in Google Drive (read-only here).</summary>
    public bool IsSelected
    {
        get;
        set => SetProperty(ref field, value && !IsDriveOnly);
    }

    /// <summary>Its size, dates, place and camera, once read (see <see cref="GetDetailsAsync"/>); null before.</summary>
    public PhotoDetails? Details { get; private set; }

    private Task<PhotoDetails>? _details;

    /// <summary>Reads the details from the file the first time (off the UI thread); later calls give the same result.</summary>
    public Task<PhotoDetails> GetDetailsAsync() => _details ??= ReadDetailsAsync();

    private async Task<PhotoDetails> ReadDetailsAsync()
    {
        var details = await Task.Run(() => PhotoDetails.Read(Path, LastWriteUtc));
        Details = details;
        return details;
    }

    /// <summary>Has the keyboard focus (shown with a frame).</summary>
    [ObservableProperty]
    public partial bool IsFocused { get; set; }

    public Bitmap? Thumbnail
    {
        get
        {
            if (!_loadStarted)
            {
                _loadStarted = true;
                _ = LoadThumbnailAsync();
            }

            return field;
        }

        private set => SetProperty(ref field, value);
    }

    [ObservableProperty]
    public partial bool HasThumbnail { get; private set; }

    [ObservableProperty]
    public partial string ThumbnailStatus { get; private set; } = "Loading…";

    private async Task LoadThumbnailAsync()
    {
        // Videos get a frame from the operating system's preview, as in its file manager, when it has one.
        // Photos in Google Drive get Drive's preview.
        ThumbnailResult result;
        try
        {
            result = DriveFile is { } driveFile
                ? await thumbnails.LoadAsync([driveFile], PreviewCanceled)
                : await thumbnails.LoadFileAsync(Path, PreviewCanceled);
        }
        catch (OperationCanceledException) when (PreviewCanceled.IsCancellationRequested)
        {
            _loadStarted = false; // no longer shown; loaded again if it is
            return;
        }

        // Without a preview, a video says so, with Windows' reason when there is one (e.g. the file is only in the cloud).
        ThumbnailStatus = result.Bitmap is not null ? string.Empty
            : IsVideo ? (result.Problem is { } why && why.StartsWith("No preview:", StringComparison.Ordinal)
                ? $"Video{Environment.NewLine}{why}"
                : "Video")
            : result.Problem ?? "No preview";
        HasThumbnail = result.Bitmap is not null;
        Thumbnail = result.Bitmap;
        if (IsVideo && !IsDriveOnly) // the header is read from the file on this computer
        {
            DurationText = await Task.Run(() => DurationOf(Path));
        }
    }

    /// <summary>A video's length from its header (only the header is read), or empty when it cannot be read.</summary>
    private static string DurationOf(string path)
    {
        try
        {
            return PhotoSift.Core.Metadata.MediaMetadataReader.Read(path).Duration is { } duration
                ? SortViewModel.FormatDuration(duration)
                : string.Empty;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return string.Empty;
        }
    }
}
