using CommunityToolkit.Mvvm.Input;
using PhotoSift.Core;

namespace PhotoSift.Desktop.ViewModels;

/// <summary>
/// The folders in the photo grid: a photo folder, a folder in it or a Drive folder shows its subfolders as tiles
/// before its photos (the Inbox and the Outbox show photos only). A tile opens its folder on a double-click (the tree
/// follows), photos and folders can be dropped on it, and folders on this computer can be dragged from the grid, one
/// or several, onto any folder (a Drive folder queues their photos, as dragging them in the tree does).
/// </summary>
public sealed partial class SortViewModel
{
    private SortFolderViewModel? _tileAnchor;

    /// <summary>Whether the shown folder's subfolders are shown as tiles (not in the Inbox or the Outbox).</summary>
    public bool ShowsFolderTiles => SelectedFolder is { IsSpecial: false };

    /// <summary>The shown folder has a folder above it (in its photo folder or Drive folder): Up is shown.</summary>
    public bool HasParentFolder => SelectedFolder is { Parent: not null, IsNew: false };

    /// <summary>"↑ 2024": back to the folder above the shown one (in the same photo folder or Drive folder).</summary>
    public string UpText => SelectedFolder?.Parent is { } parent ? $"↑ {parent.Name}" : "↑ Up";

    /// <summary>The folder tiles selected now (in the shown folder).</summary>
    public IReadOnlyList<SortFolderViewModel> SelectedFolderTiles =>
        SelectedFolder is { IsSpecial: false } shown ? shown.Children.Where(f => f.IsTileSelected).ToList() : [];

    /// <summary>Up: shows the folder above the shown one, with it as the selected tile.</summary>
    [RelayCommand(CanExecute = nameof(CanGoUp))]
    private void GoUp()
    {
        if (SelectedFolder is { Parent: { } parent } shown)
        {
            SelectedFolder = parent;
            ExpandTo(parent);
            shown.IsTileSelected = true;
            _tileAnchor = shown;
        }
    }

    private bool CanGoUp() => SelectedFolder is { Parent: not null, IsNew: false };

    /// <summary>A double-click on a folder tile: shows that folder, opened in the tree.</summary>
    public void OpenFolderTile(SortFolderViewModel folder)
    {
        if (folder.IsNew)
        {
            return;
        }

        ClearFolderTiles();
        ExpandTo(folder);
        folder.IsExpanded = true; // its folders show in the tree too
        SelectedFolder = folder;
    }

    /// <summary>
    /// A click on a folder tile, as on a photo: only it is selected (and no photo); with Ctrl it is added or removed;
    /// with Shift the tiles from the last clicked one to it.
    /// </summary>
    public void ClickFolderTile(SortFolderViewModel folder, bool ctrl, bool shift)
    {
        if (SelectedFolder is not { IsSpecial: false } shown || !ReferenceEquals(folder.Parent, shown))
        {
            return;
        }

        if (shift && _tileAnchor is { } anchor && shown.Children.IndexOf(anchor) is var from and >= 0)
        {
            var to = shown.Children.IndexOf(folder);
            var (low, high) = from <= to ? (from, to) : (to, from);
            for (var i = 0; i < shown.Children.Count; i++)
            {
                var inRange = i >= low && i <= high;
                if (inRange || !ctrl)
                {
                    shown.Children[i].IsTileSelected = inRange;
                }
            }
        }
        else if (ctrl)
        {
            folder.IsTileSelected = !folder.IsTileSelected;
            _tileAnchor = folder;
        }
        else
        {
            foreach (var tile in shown.Children)
            {
                tile.IsTileSelected = ReferenceEquals(tile, folder);
            }

            Select(_ => false); // no photo: the folders are what is selected
            _tileAnchor = folder;
        }

        OnPropertyChanged(nameof(SelectedFolderTiles));
    }

    /// <summary>
    /// Folders dragged from the grid: the selected tiles when the pressed one is among them, otherwise only it (then
    /// the only one selected). Only folders on this computer can be dragged; Drive folders are not moved.
    /// </summary>
    public IReadOnlyList<SortFolderViewModel> StartFolderTileDrag(SortFolderViewModel pressed, bool ctrl = false)
    {
        if (!pressed.IsTileSelected)
        {
            if (ctrl)
            {
                pressed.IsTileSelected = true;
            }
            else
            {
                ClickFolderTile(pressed, ctrl: false, shift: false);
            }
        }

        return SelectedFolderTiles.Where(f => f is { IsDrive: false, IsNew: false, Parent: not null }).ToList();
    }

    /// <summary>Whether all of <paramref name="folders"/> can be dropped on <paramref name="target"/>.</summary>
    public bool CanDropFoldersOn(IReadOnlyList<SortFolderViewModel> folders, SortFolderViewModel? target) =>
        folders.Count > 0 && folders.All(f => CanDropFolderOn(f, target));

    /// <summary>Marks the folder dragged folders would go into (null when it is over no allowed folder).</summary>
    public void ShowFoldersDropTarget(IReadOnlyList<SortFolderViewModel> folders, SortFolderViewModel? target)
    {
        var allowed = CanDropFoldersOn(folders, target);
        foreach (var f in AllFolders)
        {
            f.IsDropTarget = allowed && ReferenceEquals(f, target);
        }
    }

    /// <summary>
    /// Folders dropped on <paramref name="target"/>, one by one as when each is dragged in the tree: on a Drive folder
    /// their photos are queued; on a folder on this computer they are moved into it. Dragged from the photo grid
    /// (<paramref name="fromGrid"/>) or several, the folder shown before stays shown; one dragged in the tree is shown
    /// where it went, as before.
    /// </summary>
    public async Task DropFoldersAsync(IReadOnlyList<SortFolderViewModel> folders, SortFolderViewModel target, bool fromGrid = false)
    {
        if (folders.Count == 1 && !fromGrid)
        {
            await DropFolderAsync(folders[0], target);
            return;
        }

        var shownPath = SelectedFolder?.Path;
        foreach (var folder in folders.ToList())
        {
            await DropFolderAsync(folder, target);
        }

        if (!target.IsDrive && shownPath is not null &&
            AllFolders.FirstOrDefault(f => !f.IsDrive && PathUtil.Comparer.Equals(f.Path, shownPath)) is { } shown &&
            !ReferenceEquals(shown, SelectedFolder))
        {
            ExpandTo(shown);
            SelectedFolder = shown;
            await PhotosTask;
        }
    }

    /// <summary>The folder tiles that go along when selected photos are dragged (selected with Ctrl+click too).</summary>
    public IReadOnlyList<SortFolderViewModel> DraggableSelectedTiles =>
        SelectedFolderTiles.Where(f => f is { IsDrive: false, IsNew: false, Parent: not null }).ToList();

    /// <summary>The photos that go along when selected folder tiles are dragged.</summary>
    public IReadOnlyList<SortPhotoViewModel> SelectedPhotos => Photos.Where(p => p.IsSelected).ToList();

    /// <summary>Whether dragged folders and photos (either may be none) can all be dropped on <paramref name="target"/>.</summary>
    public bool CanDropSelectionOn(IReadOnlyList<SortFolderViewModel> folders, IReadOnlyList<SortPhotoViewModel> photos, SortFolderViewModel? target) =>
        (folders.Count > 0 || photos.Count > 0) &&
        (folders.Count == 0 || CanDropFoldersOn(folders, target)) &&
        (photos.Count == 0 || CanDropOn(target));

    /// <summary>Marks the folder dragged folders and photos would go into (null when it is over no allowed folder).</summary>
    public void ShowSelectionDropTarget(IReadOnlyList<SortFolderViewModel> folders, IReadOnlyList<SortPhotoViewModel> photos, SortFolderViewModel? target)
    {
        var allowed = CanDropSelectionOn(folders, photos, target);
        foreach (var f in AllFolders)
        {
            f.IsDropTarget = allowed && ReferenceEquals(f, target);
        }
    }

    /// <summary>
    /// Dragged folders and photos dropped on <paramref name="target"/>: the photos are queued for it first (they are
    /// in the folder shown), then the folders go there as in <see cref="DropFoldersAsync"/>.
    /// </summary>
    public async Task DropSelectionAsync(
        IReadOnlyList<SortFolderViewModel> folders, IReadOnlyList<SortPhotoViewModel> photos, SortFolderViewModel target, bool fromGrid)
    {
        ShowDropTarget(null);
        if (!CanDropSelectionOn(folders, photos, target))
        {
            return;
        }

        if (photos.Count > 0)
        {
            await DropAsync(target, photos);
        }

        if (folders.Count > 0)
        {
            await DropFoldersAsync(folders, target, fromGrid || photos.Count > 0);
        }
    }

    /// <summary>No folder tile selected (another folder shown, or a photo clicked).</summary>
    private void ClearFolderTiles(SortFolderViewModel? folder = null)
    {
        if ((folder ?? SelectedFolder) is { } shown)
        {
            foreach (var tile in shown.Children)
            {
                tile.IsTileSelected = false;
            }
        }

        _tileAnchor = null;
        OnPropertyChanged(nameof(SelectedFolderTiles));
    }

    private void OnShownFolderChangedForTiles(SortFolderViewModel? oldValue)
    {
        ClearFolderTiles(oldValue);
        OnPropertyChanged(nameof(ShowsFolderTiles));
        OnPropertyChanged(nameof(UpText));
        OnPropertyChanged(nameof(HasParentFolder));
        GoUpCommand.NotifyCanExecuteChanged();
    }
}
