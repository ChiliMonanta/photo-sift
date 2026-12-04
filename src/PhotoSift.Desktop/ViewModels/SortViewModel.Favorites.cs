using System.Collections.ObjectModel;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PhotoSift.Core;

namespace PhotoSift.Desktop.ViewModels;

/// <summary>
/// Favorite folders in Sort photos: shortcuts above the folder tree to drop photos on, or to move the
/// selected photos to with Ctrl+1 … Ctrl+9. They are remembered per photo folder. Removing a favorite
/// only removes the shortcut; the folder is not touched.
/// </summary>
public sealed partial class SortViewModel
{
    private const string FavoritesSettingPrefix = "sort.favorites:";

    /// <summary>The favorites, in the order they were added; the first nine have Ctrl+1 … Ctrl+9.</summary>
    public ObservableCollection<SortFavoriteViewModel> Favorites { get; } = [];

    public bool HasFavorites => Favorites.Count > 0;

    /// <summary>The selected folder is a favorite (the folder menu then offers Remove instead of Add).</summary>
    public bool IsSelectedFolderFavorite => SelectedFolder is { } folder && FavoriteFor(folder.Path) is not null;

    /// <summary>Right-click a folder → Add to favorites.</summary>
    [RelayCommand(CanExecute = nameof(CanAddFavorite))]
    private void AddFavorite() => AddFavorite(SelectedFolder!);

    /// <summary>The star next to a folder in the tree: makes it a favorite, or removes the favorite (not the folder).</summary>
    public void ToggleFavorite(SortFolderViewModel folder)
    {
        if (folder.IsNew || folder.IsSpecial)
        {
            return;
        }

        if (FavoriteFor(folder.Path) is { } favorite)
        {
            RemoveFavorite(favorite);
        }
        else
        {
            AddFavorite(folder);
        }
    }

    private void AddFavorite(SortFolderViewModel folder)
    {
        Favorites.Add(new SortFavoriteViewModel(folder.Path) { Folder = folder });
        FavoritesChanged();
        var number = Favorites.Count;
        StatusText = number <= 9
            ? $"Added \"{folder.DisplayPath}\" to favorites. Drag photos onto it, or select photos and press {SortFavoriteViewModel.ShortcutFor(number)}."
            : $"Added \"{folder.DisplayPath}\" to favorites. Drag photos onto it.";
    }

    private bool CanAddFavorite() => SelectedFolder is { IsNew: false, IsSpecial: false } folder && FavoriteFor(folder.Path) is null;

    /// <summary>Right-click a folder that is a favorite → Remove from favorites.</summary>
    [RelayCommand(CanExecute = nameof(IsSelectedFolderFavorite))]
    private void RemoveSelectedFavorite()
    {
        if (SelectedFolder is { } folder && FavoriteFor(folder.Path) is { } favorite)
        {
            RemoveFavorite(favorite);
        }
    }

    /// <summary>Removes the shortcut only; the folder and its photos are not touched.</summary>
    public void RemoveFavorite(SortFavoriteViewModel favorite)
    {
        if (Favorites.Remove(favorite))
        {
            FavoritesChanged();
            StatusText = $"Removed \"{favorite.Label}\" from favorites. The folder itself is not changed.";
        }
    }

    /// <summary>A click on a favorite: shows its folder in the tree and its photos.</summary>
    public void OpenFavorite(SortFavoriteViewModel favorite)
    {
        if (favorite.Folder is not { } folder)
        {
            StatusText = $"The folder of the favorite \"{favorite.Label}\" is gone. Right-click it to remove it, or Refresh if it is back.";
            return;
        }

        ExpandTo(folder);
        SelectedFolder = folder;
        FocusTreeRequested?.Invoke();
    }

    /// <summary>Ctrl+1 … Ctrl+9: moves the selected photos to favorite <paramref name="number"/>.</summary>
    public async Task MoveToFavoriteAsync(int number)
    {
        if (IsBusy)
        {
            return;
        }

        if (number < 1 || number > Favorites.Count)
        {
            StatusText = $"There is no favorite {number}. Right-click a folder and choose Add to favorites.";
            return;
        }

        var favorite = Favorites[number - 1];
        var selected = Photos.Where(p => p.IsSelected).ToList();
        if (favorite.Folder is not { } target)
        {
            StatusText = $"The folder of the favorite \"{favorite.Label}\" is gone; nothing was moved.";
        }
        else if (selected.Count == 0)
        {
            StatusText = $"Select photos first, then press {SortFavoriteViewModel.ShortcutFor(number)} to move them to \"{favorite.Label}\".";
        }
        else if (!CanDropOn(target))
        {
            StatusText = $"The photos are already in \"{target.DisplayPath}\".";
        }
        else
        {
            await MoveToAsync(target, selected);
        }
    }

    private SortFavoriteViewModel? FavoriteFor(string path) =>
        Favorites.FirstOrDefault(f => PathUtil.Comparer.Equals(f.Path, path));

    private string? FavoritesSetting => LibraryFolder is { } library ? FavoritesSettingPrefix + library : null;

    /// <summary>Reads the remembered favorites of the photo folder (their folders are found when the tree is read).</summary>
    private void LoadFavorites()
    {
        Favorites.Clear();
        if (LibraryFolder is { } library && FavoritesSetting is { } key && _settings?.GetSetting(key) is { } json)
        {
            string[]? relative = null;
            try
            {
                relative = JsonSerializer.Deserialize<string[]>(json);
            }
            catch (JsonException)
            {
                // An unreadable setting: start without favorites rather than fail.
            }

            // Drive folders are kept as they are ("drive:/2024/Summer"); folders on this computer relative to the photo folder.
            foreach (var path in (relative ?? []).Select(r => IsDrivePath(r) ? r : Path.GetFullPath(Path.Combine(library, r))))
            {
                if ((IsDrivePath(path) || PathUtil.Comparer.Equals(path, library) || PathUtil.IsInFolder(path, library)) && FavoriteFor(path) is null)
                {
                    Favorites.Add(new SortFavoriteViewModel(path));
                }
            }
        }

        FavoritesChanged(save: false);
    }

    /// <summary>Links each favorite to its folder in the tree; favorites whose folder is gone are shown as missing.</summary>
    private void ResolveFavorites()
    {
        foreach (var favorite in Favorites)
        {
            favorite.Folder = AllFolders.FirstOrDefault(f => PathUtil.Comparer.Equals(f.Path, favorite.Path));
        }

        FavoritesChanged(save: false);
    }

    /// <summary>A folder renamed or moved in PhotoSift: favorites in it follow.</summary>
    private void MoveFavorites(string from, string to)
    {
        var changed = false;
        for (var i = 0; i < Favorites.Count; i++)
        {
            var path = Favorites[i].Path;
            if (PathUtil.Comparer.Equals(path, from) || PathUtil.IsInFolder(path, from))
            {
                Favorites[i] = new SortFavoriteViewModel(to + path[from.Length..]);
                changed = true;
            }
        }

        if (changed)
        {
            FavoritesChanged();
        }
    }

    /// <summary>A folder deleted in PhotoSift: favorites in it are removed too.</summary>
    private void ForgetFavoritesIn(string folder)
    {
        var gone = Favorites.Where(f => PathUtil.Comparer.Equals(f.Path, folder) || PathUtil.IsInFolder(f.Path, folder)).ToList();
        foreach (var favorite in gone)
        {
            Favorites.Remove(favorite);
        }

        if (gone.Count > 0)
        {
            FavoritesChanged();
        }
    }

    /// <summary>Updates numbers, labels and the current mark, and saves the list.</summary>
    private void FavoritesChanged(bool save = true)
    {
        // Two favorites with the same name show their parent folder too ("2024/Summer", "2025/Summer").
        var names = Favorites.GroupBy(f => f.Name, StringComparer.CurrentCultureIgnoreCase).Where(g => g.Count() > 1)
            .Select(g => g.Key).ToHashSet(StringComparer.CurrentCultureIgnoreCase);
        for (var i = 0; i < Favorites.Count; i++)
        {
            var favorite = Favorites[i];
            favorite.Number = i + 1;
            var name = names.Contains(favorite.Name) && Path.GetFileName(Path.GetDirectoryName(favorite.Path)) is { Length: > 0 } parent && !IsDrivePath(parent + "/")
                ? $"{parent}/{favorite.Name}"
                : favorite.Name;
            favorite.Label = favorite.IsDrive ? $"☁ {name}" : name; // a Drive folder: photos dropped there wait in the Outbox
            favorite.IsCurrent = SelectedFolder is { } selected && PathUtil.Comparer.Equals(selected.Path, favorite.Path);
        }

        // The filled stars in the tree.
        var paths = Favorites.Select(f => f.Path).ToHashSet(PathUtil.Comparer);
        foreach (var folder in AllFolders)
        {
            folder.IsFavorite = paths.Contains(folder.Path);
        }

        if (save && LibraryFolder is { } library && FavoritesSetting is { } key && _settings is not null)
        {
            _settings.SetSetting(key, JsonSerializer.Serialize(Favorites.Select(f => f.IsDrive ? f.Path : Path.GetRelativePath(library, f.Path)).ToArray()));
        }

        OnPropertyChanged(nameof(HasFavorites));
        OnPropertyChanged(nameof(IsSelectedFolderFavorite));
        AddFavoriteCommand.NotifyCanExecuteChanged();
        RemoveSelectedFavoriteCommand.NotifyCanExecuteChanged();
    }
}

/// <summary>A favorite folder: a shortcut to a folder in the photo folder.</summary>
public sealed partial class SortFavoriteViewModel(string path) : ObservableObject
{
    public string Path { get; } = path;

    public string Name { get; } = path == SortViewModel.DrivePathPrefix ? "Google Drive"
        : System.IO.Path.GetFileName(System.IO.Path.TrimEndingDirectorySeparator(path)) is { Length: > 0 } name ? name : path;

    /// <summary>A folder in the Google Drive part of the tree.</summary>
    public bool IsDrive => SortViewModel.IsDrivePath(Path);

    /// <summary>The folder in the tree, or null when it is gone.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsMissing), nameof(ToolTip))]
    public partial SortFolderViewModel? Folder { get; set; }

    public bool IsMissing => Folder is null;

    /// <summary>Its place in the list (1-based); 1 … 9 have a keyboard shortcut.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Shortcut), nameof(ToolTip))]
    public partial int Number { get; set; }

    public string Shortcut => Number is >= 1 and <= 9 ? ShortcutFor(Number) : string.Empty;

    /// <summary>The name, with its parent folder when another favorite has the same name.</summary>
    [ObservableProperty]
    public partial string Label { get; set; } = string.Empty;

    /// <summary>Its folder is the one shown.</summary>
    [ObservableProperty]
    public partial bool IsCurrent { get; set; }

    public string ToolTip =>
        (Folder?.DisplayPath ?? $"{Path} (not found)") +
        (Shortcut.Length > 0 ? $"\nDrop photos here, or select photos and press {Shortcut}." : "\nDrop photos here.");

    public static string ShortcutFor(int number) => OperatingSystem.IsMacOS() ? $"⌘{number}" : $"Ctrl+{number}";
}
