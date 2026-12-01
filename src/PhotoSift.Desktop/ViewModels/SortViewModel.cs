using System.Collections.ObjectModel;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PhotoSift.Core;
using PhotoSift.Core.Import;
using PhotoSift.Core.Sorting;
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
    private readonly ISettingsStore? _settings;
    private MoveReport? _lastMove;
    private FolderContents? _contentsToDelete;
    private int _photoLoad;

    // Where a Shift selection starts: the photo last clicked or toggled.
    private SortPhotoViewModel? _anchor;

    // Set while many photos are selected at once, so the counts are updated once at the end.
    private bool _bulkSelecting;

    private List<SortPhotoViewModel>? _photosToDelete;

    public SortViewModel(PhotoSorter sorter, IFolderPicker folderPicker, ThumbnailLoader thumbnails, ISettingsStore? settings = null)
    {
        _sorter = sorter;
        _folderPicker = folderPicker;
        _thumbnails = thumbnails;
        _settings = settings;
        LibraryFolder = settings?.GetSetting(LibrarySetting);
    }

    /// <summary>The folder tree; one root, the library folder.</summary>
    public ObservableCollection<SortFolderViewModel> Folders { get; } = [];

    /// <summary>Every folder in the library, for the "Move to" list.</summary>
    public ObservableCollection<SortFolderViewModel> AllFolders { get; } = [];

    public ObservableCollection<SortPhotoViewModel> Photos { get; } = [];

    public ObservableCollection<string> Problems { get; } = [];

    public bool HasProblems => Problems.Count > 0;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RefreshCommand))]
    public partial string? LibraryFolder { get; private set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CreateFolderCommand), nameof(MoveCommand), nameof(RenameFolderCommand),
        nameof(DeleteFolderCommand))]
    public partial SortFolderViewModel? SelectedFolder { get; set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(MoveCommand))]
    public partial SortFolderViewModel? MoveTarget { get; set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CreateFolderCommand), nameof(RenameFolderCommand))]
    public partial string NewFolderName { get; set; } = string.Empty;

    /// <summary>The folder waiting for the user to confirm moving it to the trash, or null.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsConfirmingDelete))]
    public partial SortFolderViewModel? FolderToDelete { get; private set; }

    public bool IsConfirmingDelete => FolderToDelete is not null;

    [ObservableProperty]
    public partial string DeleteConfirmationText { get; private set; } = string.Empty;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ChangeLibraryCommand), nameof(RefreshCommand), nameof(CreateFolderCommand),
        nameof(MoveCommand), nameof(UndoCommand), nameof(SelectAllCommand), nameof(SelectNoneCommand),
        nameof(RenameFolderCommand), nameof(DeleteFolderCommand), nameof(ConfirmDeleteCommand), nameof(DeletePhotosCommand),
        nameof(ConfirmPhotoDeleteCommand))]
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
    }

    /// <summary>Asking before moving the selected photos to the trash.</summary>
    [ObservableProperty]
    public partial bool IsConfirmingPhotoDelete { get; private set; }

    [ObservableProperty]
    public partial string PhotoDeleteConfirmationText { get; private set; } = string.Empty;

    [ObservableProperty]
    public partial string StatusText { get; private set; } =
        "Choose your photo folder. Create folders, select photos, and move them into the folders.";

    [ObservableProperty]
    public partial string SelectionText { get; private set; } = string.Empty;

    [ObservableProperty]
    public partial bool HasPhotos { get; private set; }

    public int SelectedCount => Photos.Count(p => p.IsSelected);

    // ---- Library and folders ------------------------------------------------------------

    [RelayCommand(CanExecute = nameof(IsIdle))]
    private async Task ChangeLibraryAsync()
    {
        var result = await _folderPicker.PickFoldersAsync("Choose your photo folder", allowMultiple: false);
        if (result.LocalPaths.FirstOrDefault() is { } folder)
        {
            LibraryFolder = folder;
            _settings?.SetSetting(LibrarySetting, folder);
            await LoadTreeAsync(selectPath: folder);
        }
    }

    /// <summary>Reads the folders again, e.g. after changes outside PhotoSift.</summary>
    [RelayCommand(CanExecute = nameof(CanRefresh))]
    private Task RefreshAsync() => LoadTreeAsync(SelectedFolder?.Path);

    private bool CanRefresh() => !IsBusy && LibraryFolder is not null;

    /// <summary>Loads the remembered library at startup.</summary>
    public Task InitializeAsync() => LibraryFolder is null ? Task.CompletedTask : LoadTreeAsync(LibraryFolder);

    [RelayCommand(CanExecute = nameof(CanCreateFolder))]
    private void CreateFolder()
    {
        var parent = SelectedFolder!;
        var name = NewFolderName.Trim();
        if (PhotoSorter.ValidateFolderName(name) is { } problem)
        {
            StatusText = problem;
            return;
        }

        try
        {
            var path = _sorter.CreateFolder(parent.Path, name);
            var folder = new SortFolderViewModel(path, name, parent, 0);
            InsertSorted(parent.Children, folder);
            parent.IsExpanded = true;
            RebuildAllFolders();
            MoveTarget = folder;
            NewFolderName = string.Empty;
            StatusText = $"Created \"{name}\". Select photos and click Move to put them in it.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            StatusText = $"The folder could not be created: {ex.Message}";
        }
    }

    private bool CanCreateFolder() => !IsBusy && SelectedFolder is not null && !string.IsNullOrWhiteSpace(NewFolderName);

    partial void OnSelectedFolderChanged(SortFolderViewModel? value)
    {
        FolderToDelete = null;
        _ = LoadPhotosAsync(value);
    }

    /// <summary>Renames the selected folder to the name in the name box. The photo folder itself cannot be renamed.</summary>
    [RelayCommand(CanExecute = nameof(CanRenameFolder))]
    private async Task RenameFolderAsync()
    {
        var folder = SelectedFolder!;
        var name = NewFolderName.Trim();
        if (PhotoSorter.ValidateFolderName(name) is { } problem)
        {
            StatusText = problem;
            return;
        }

        try
        {
            var path = _sorter.RenameFolder(folder.Path, name);
            NewFolderName = string.Empty;
            _lastMove = null; // its paths may be inside the renamed folder
            await LoadTreeAsync(path, keepStatus: true);
            StatusText = $"Renamed \"{folder.Name}\" to \"{name}\".";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            StatusText = $"The folder could not be renamed: {ex.Message}";
        }
    }

    private bool CanRenameFolder() =>
        !IsBusy && SelectedFolder is { Parent: not null } && !string.IsNullOrWhiteSpace(NewFolderName);

    /// <summary>Asks the user to confirm moving the selected folder to the trash, showing what it contains.</summary>
    [RelayCommand(CanExecute = nameof(CanDeleteFolder))]
    private async Task DeleteFolderAsync()
    {
        CancelPhotoDelete();
        var folder = SelectedFolder!;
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

    private bool CanDeleteFolder() => !IsBusy && SelectedFolder is { Parent: not null };

    [RelayCommand(CanExecute = nameof(IsIdle))]
    private async Task ConfirmDeleteAsync()
    {
        if (FolderToDelete is not { } folder)
        {
            return;
        }

        FolderToDelete = null;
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
            _lastMove = null;
            StatusText = $"Moved \"{folder.DisplayPath}\" to the trash.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            StatusText = $"The folder was not deleted: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }

        await LoadTreeAsync(Directory.Exists(folder.Path) ? folder.Path : folder.Parent?.Path, keepStatus: true);
    }

    [RelayCommand]
    private void CancelDelete() => FolderToDelete = null;

    private void AskToDelete(SortFolderViewModel folder, FolderContents contents, bool changed)
    {
        _contentsToDelete = contents;
        DeleteConfirmationText = (changed ? "The folder changed. " : string.Empty) +
                                 (contents.IsEmpty && contents.Subfolders == 0
                                     ? $"Move the empty folder \"{folder.DisplayPath}\" to the trash?"
                                     : $"Move \"{folder.DisplayPath}\" to the trash, with {Describe(contents)}? You can restore it from the trash.");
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

    [RelayCommand(CanExecute = nameof(IsIdle))]
    private void SelectNone() => Select(_ => false);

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

    /// <summary>Asks before moving the selected photos (the Delete key) to the trash.</summary>
    [RelayCommand(CanExecute = nameof(CanDeletePhotos))]
    private void DeletePhotos()
    {
        FolderToDelete = null;
        _photosToDelete = Photos.Where(p => p.IsSelected).ToList();
        var count = _photosToDelete.Count;
        PhotoDeleteConfirmationText = count == 1
            ? $"Move \"{_photosToDelete[0].FileName}\" to the trash? You can restore it from the trash."
            : $"Move {count:N0} photos and videos to the trash? You can restore them from the trash.";
        IsConfirmingPhotoDelete = true;
    }

    private bool CanDeletePhotos() => !IsBusy && SelectedCount > 0 && _sorter.CanMoveToTrash;

    [RelayCommand(CanExecute = nameof(IsIdle))]
    private async Task ConfirmPhotoDeleteAsync()
    {
        var photos = _photosToDelete ?? [];
        CancelPhotoDelete();
        if (photos.Count == 0 || SelectedFolder is not { } folder)
        {
            return;
        }

        IsBusy = true;
        Problems.Clear();
        OnPropertyChanged(nameof(HasProblems));
        try
        {
            var focusIndex = FocusedPhoto is { } focused ? Photos.IndexOf(focused) : -1;
            var report = await _sorter.MoveFilesToTrashAsync(photos.Select(p => new ShownFile(p.Path, p.Size, p.LastWriteUtc)).ToList());
            var trashed = report.Trashed.ToHashSet(PathUtil.Comparer);
            RemovePhotos(photos.Where(p => trashed.Contains(p.Path)).ToList(), focusIndex);
            folder.PhotoCount -= trashed.Count;
            foreach (var problem in report.Problems)
            {
                AddProblem($"{problem.Path}: {problem.Reason}");
            }

            StatusText = $"Moved {trashed.Count:N0} photo(s) to the trash." +
                         (report.Problems.Count > 0 ? $" {report.Problems.Count:N0} could not be moved; see Problems." : string.Empty);
        }
        catch (Exception ex)
        {
            StatusText = $"The photos could not be moved to the trash: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
            UpdateSelection();
        }
    }

    [RelayCommand]
    private void CancelPhotoDelete()
    {
        _photosToDelete = null;
        IsConfirmingPhotoDelete = false;
    }

    /// <summary>Removes photos from the grid; a removed focus goes to the next remaining photo (or else the previous one).</summary>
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
        }

        if (_anchor is { } anchor && removed.Contains(anchor))
        {
            _anchor = FocusedPhoto;
        }
    }

    [RelayCommand(CanExecute = nameof(CanMove))]
    private Task MoveAsync() => MoveToAsync(MoveTarget!, Photos.Where(p => p.IsSelected).ToList());

    private bool CanMove() => !IsBusy && MoveTarget is not null && SelectedFolder is not null && MoveTarget != SelectedFolder &&
                              SelectedCount > 0;

    // ---- Drag and drop -------------------------------------------------------------------

    /// <summary>
    /// The photos a drag starting on <paramref name="pressed"/> carries: all selected photos if it is
    /// selected; otherwise only it, which then becomes the only selected photo (as in file managers).
    /// </summary>
    public IReadOnlyList<SortPhotoViewModel> StartDrag(SortPhotoViewModel pressed)
    {
        if (!pressed.IsSelected)
        {
            Select(p => ReferenceEquals(p, pressed));
            _anchor = pressed;
        }

        FocusedPhoto = pressed;
        return Photos.Where(p => p.IsSelected).ToList();
    }

    /// <summary>Whether photos from the shown folder can be dropped on <paramref name="target"/>.</summary>
    public bool CanDropOn(SortFolderViewModel? target) => !IsBusy && target is not null && SelectedFolder is not null && target != SelectedFolder;

    /// <summary>Marks the folder the pointer is over during a drag (null when it leaves all folders).</summary>
    public void ShowDropTarget(SortFolderViewModel? target)
    {
        foreach (var folder in AllFolders)
        {
            folder.IsDropTarget = ReferenceEquals(folder, target) && CanDropOn(target);
        }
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

    private async Task MoveToAsync(SortFolderViewModel target, IReadOnlyList<SortPhotoViewModel> selected)
    {
        var source = SelectedFolder!;
        IsBusy = true;
        Problems.Clear();
        OnPropertyChanged(nameof(HasProblems));
        try
        {
            var report = await Task.Run(() => _sorter.Move(selected.Select(p => p.Path).ToList(), target.Path));
            _lastMove = report.Moved.Count > 0 ? report : null;
            var movedPaths = report.Moved.Select(m => m.From).ToHashSet(PathUtil.Comparer);
            var focusIndex = FocusedPhoto is { } focused ? Photos.IndexOf(focused) : -1;
            RemovePhotos(selected.Where(p => movedPaths.Contains(p.Path)).ToList(), focusIndex);

            source.PhotoCount -= report.Moved.Count;
            target.PhotoCount += report.Moved.Count;
            ShowProblems(report);
            StatusText = $"Moved {report.Moved.Count:N0} photo(s) to \"{target.DisplayPath}\"." +
                         (report.Problems.Count > 0 ? $" {report.Problems.Count:N0} could not be moved; see Problems." : string.Empty);
        }
        finally
        {
            IsBusy = false;
            UpdateSelection();
        }
    }

    /// <summary>Moves the photos of the last move back to where they were.</summary>
    [RelayCommand(CanExecute = nameof(CanUndo))]
    private async Task UndoAsync()
    {
        var last = _lastMove!;
        _lastMove = null;
        IsBusy = true;
        Problems.Clear();
        OnPropertyChanged(nameof(HasProblems));
        try
        {
            var report = await Task.Run(() => _sorter.Undo(last));
            ShowProblems(report);
            StatusText = $"Moved {report.Moved.Count:N0} photo(s) back." +
                         (report.Problems.Count > 0 ? $" {report.Problems.Count:N0} could not be moved back; see Problems." : string.Empty);
        }
        finally
        {
            IsBusy = false;
        }

        await LoadTreeAsync(SelectedFolder?.Path, keepStatus: true);
    }

    private bool CanUndo() => !IsBusy && _lastMove is not null;

    private bool IsIdle() => !IsBusy;

    // ---- Loading ---------------------------------------------------------------------------

    private async Task LoadTreeAsync(string? selectPath, bool keepStatus = false)
    {
        if (LibraryFolder is not { } library)
        {
            return;
        }

        IsBusy = true;
        if (!keepStatus)
        {
            StatusText = "Reading the folders…";
        }

        try
        {
            var problems = new List<string>();
            var root = await Task.Run(() => ReadFolder(library, Path.GetFileName(Path.TrimEndingDirectorySeparator(library)) is { Length: > 0 } n ? n : library,
                null, problems));
            Folders.Clear();
            Folders.Add(root);
            root.IsExpanded = true;
            RebuildAllFolders();
            foreach (var problem in problems)
            {
                AddProblem(problem);
            }

            SelectedFolder = (selectPath is null ? null : AllFolders.FirstOrDefault(f => PathUtil.Comparer.Equals(f.Path, selectPath))) ?? root;
            ExpandTo(SelectedFolder);
            if (!keepStatus)
            {
                StatusText = "Drag photos onto a folder, or select them, choose a folder under \"Move selected to\", and click Move.";
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Folders.Clear();
            AllFolders.Clear();
            Photos.Clear();
            StatusText = $"The folder could not be read: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private static SortFolderViewModel ReadFolder(string path, string name, SortFolderViewModel? parent, List<string> problems)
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
                    subfolders.Add(subfolder);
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
            folder.Children.Add(ReadFolder(subfolder.FullName, subfolder.Name, folder, problems));
        }

        return folder;
    }

    private async Task LoadPhotosAsync(SortFolderViewModel? folder)
    {
        var load = ++_photoLoad;
        CancelPhotoDelete();
        FocusedPhoto = null;
        _anchor = null;
        Photos.Clear();
        UpdateSelection();
        if (folder is null)
        {
            return;
        }

        try
        {
            var files = await Task.Run(() => new DirectoryInfo(folder.Path).EnumerateFiles()
                .Where(f => f.LinkTarget is null && !f.Attributes.HasFlag(FileAttributes.Hidden) && MediaFormats.IsSupported(f.Name))
                .OrderBy(f => f.Name, StringComparer.CurrentCultureIgnoreCase)
                .Select(f => new ShownFile(f.FullName, f.Length, f.LastWriteTimeUtc))
                .ToList());
            if (load != _photoLoad)
            {
                return; // another folder was selected meanwhile
            }

            foreach (var file in files)
            {
                var photo = new SortPhotoViewModel(file.Path, _thumbnails) { Size = file.Size, LastWriteUtc = file.LastWriteUtc };
                photo.PropertyChanged += (_, e) =>
                {
                    if (e.PropertyName == nameof(SortPhotoViewModel.IsSelected) && !_bulkSelecting)
                    {
                        UpdateSelection();
                    }
                };
                Photos.Add(photo);
            }

            folder.PhotoCount = files.Count;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            StatusText = $"The photos in {folder.Path} could not be read: {ex.Message}";
        }

        UpdateSelection();
    }

    private void UpdateSelection()
    {
        HasPhotos = Photos.Count > 0;
        var selected = SelectedCount;
        SelectionText = Photos.Count == 0
            ? SelectedFolder is null ? string.Empty : "No photos or videos in this folder."
            : $"{selected:N0} of {Photos.Count:N0} selected";
        MoveCommand.NotifyCanExecuteChanged();
        DeletePhotosCommand.NotifyCanExecuteChanged();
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
        foreach (var root in Folders)
        {
            AddWithChildren(root);
        }

        MoveTarget = target is not null && AllFolders.Contains(target) ? target : null;

        void AddWithChildren(SortFolderViewModel folder)
        {
            AllFolders.Add(folder);
            foreach (var child in folder.Children)
            {
                AddWithChildren(child);
            }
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

    public ObservableCollection<SortFolderViewModel> Children { get; } = [];

    /// <summary>Photos and videos directly in this folder.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Label))]
    public partial int PhotoCount { get; set; } = photoCount;

    [ObservableProperty]
    public partial bool IsExpanded { get; set; }

    /// <summary>Photos are being dragged over this folder and can be dropped here.</summary>
    [ObservableProperty]
    public partial bool IsDropTarget { get; set; }

    public string Label => PhotoCount > 0 ? $"{Name} ({PhotoCount:N0})" : Name;

    /// <summary>The path from the library folder, e.g. "Pictures/Trips/Rome".</summary>
    public string DisplayPath => Parent is null ? Name : $"{Parent.DisplayPath}/{Name}";

    public override string ToString() => DisplayPath;
}

/// <summary>A photo or video in the selected folder. The preview loads when it is first shown.</summary>
public sealed partial class SortPhotoViewModel(string path, ThumbnailLoader thumbnails) : ObservableObject
{
    private bool _loadStarted;

    public string Path { get; } = path;

    public string FileName { get; } = System.IO.Path.GetFileName(path);

    /// <summary>Size and date when the folder was read; a file that changed since is not moved to the trash.</summary>
    public long Size { get; init; }

    public DateTime LastWriteUtc { get; init; }

    [ObservableProperty]
    public partial bool IsSelected { get; set; }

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
        var result = MediaFormats.IsVideo(Path)
            ? new ThumbnailResult(null, "Video")
            : await thumbnails.LoadFileAsync(Path);
        ThumbnailStatus = result.Bitmap is null ? result.Problem ?? "No preview" : string.Empty;
        HasThumbnail = result.Bitmap is not null;
        Thumbnail = result.Bitmap;
    }
}
