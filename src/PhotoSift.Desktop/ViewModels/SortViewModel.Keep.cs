using System.Text.Json;
using CommunityToolkit.Mvvm.Input;
using PhotoSift.Core;
using PhotoSift.Core.Organize;

namespace PhotoSift.Desktop.ViewModels;

/// <summary>
/// "Keep photos in this folder", per photo folder on this computer (off by default): nothing Organize does takes a
/// photo out of such a folder. Photos moved inside it still move; photos moved from it to another photo folder, or
/// uploaded to Google Drive, are copied and stay in it (an uploaded one does not go to the trash). Photos moved into it
/// from elsewhere move as usual (the folder they come from decides). The Inbox always moves, also when it is inside a
/// photo folder, and nothing in Google Drive is ever moved. Moves that happen at once (Back to Inbox, dragging a folder
/// out of it) are refused instead.
/// </summary>
public sealed partial class SortViewModel
{
    private const string KeepPhotosSetting = "organize.keepPhotos";

    // The photo folders that keep their photos (normalized paths).
    private readonly HashSet<string> _keepPhotos = new(PathUtil.Comparer);

    private void LoadKeepPhotos()
    {
        _keepPhotos.Clear();
        if (_settings?.GetSetting(KeepPhotosSetting) is not { } json)
        {
            return;
        }

        try
        {
            foreach (var folder in JsonSerializer.Deserialize<string[]>(json) ?? [])
            {
                if (folder is { Length: > 0 })
                {
                    _keepPhotos.Add(PathUtil.Normalize(folder));
                }
            }
        }
        catch (JsonException)
        {
            // A damaged setting: every photo folder moves, as by default.
        }
    }

    private void SaveKeepPhotos() =>
        _settings?.SetSetting(KeepPhotosSetting, JsonSerializer.Serialize(_keepPhotos.Order(StringComparer.OrdinalIgnoreCase).ToArray()));

    /// <summary>Whether a photo folder keeps its photos (Keep photos in this folder on its ⋯ menu).</summary>
    public bool KeepsPhotos(string photoFolder) => _keepPhotos.Contains(PathUtil.Normalize(photoFolder));

    /// <summary>The photo folder that keeps its photos a file is in; null when the file moves (another folder, or the Inbox).</summary>
    private string? KeepingFolderOf(string file)
    {
        if (PhotoFolderOf(Path.GetDirectoryName(file) ?? file) is not { } folder || !KeepsPhotos(folder))
        {
            return null;
        }

        // The Inbox always moves, also when it is inside a photo folder.
        return InboxFolderPath is { Length: > 0 } inbox && PathUtil.IsInFolder(file, inbox) ? null : folder;
    }

    /// <summary>
    /// Whether running the queue copies this photo, so it stays where it is: it is in a photo folder that keeps its
    /// photos, and goes to Google Drive or to a folder outside that photo folder.
    /// </summary>
    private bool KeepsOriginal(OutboxItem item)
    {
        if (KeepingFolderOf(item.LocalPath) is not { } folder)
        {
            return false;
        }

        if (!IsMove(item))
        {
            return true;
        }

        return PhotoFolderOf(Outbox.LocalFolderOf(item)) is not { } to || !PathUtil.Comparer.Equals(PathUtil.Normalize(to), PathUtil.Normalize(folder));
    }

    /// <summary>"Archive": the name of the photo folder that keeps a file, for the question and the result.</summary>
    private string KeepingName(string file) =>
        KeepingFolderOf(file) is { } folder ? Path.GetFileName(Path.TrimEndingDirectorySeparator(folder)) is { Length: > 0 } name ? name : folder : string.Empty;

    /// <summary>"Archive" or "Archive and Old photos": the photo folders that keep these photos.</summary>
    private string KeepingNames(IEnumerable<OutboxItem> items) =>
        Formatting.JoinWithAnd(items.Select(i => KeepingName(i.LocalPath)).Where(n => n.Length > 0).Distinct(StringComparer.CurrentCultureIgnoreCase)
            .Order(StringComparer.CurrentCultureIgnoreCase).ToList());

    /// <summary>The selected row is a photo folder: its menu has Keep photos in this folder.</summary>
    public bool IsSelectedPhotoFolder => IsPhotoFolderRow(SelectedFolder);

    /// <summary>The selected photo folder keeps its photos (the menu item is checked).</summary>
    public bool SelectedFolderKeepsPhotos => SelectedFolder is { KeepsPhotos: true };

    /// <summary>The tooltip of Keep photos in this folder, and of the mark on a row that keeps its photos.</summary>
    public const string KeepPhotosTip =
        "Photos moved from this folder to another folder, or uploaded to Google Drive, are copied and stay here. " +
        "Photos moved between the folders inside it are still moved.";

    /// <summary>A photo folder's row (not the Inbox, the Outbox or the Drive folder).</summary>
    private static bool IsPhotoFolderRow(SortFolderViewModel? row) => row is { Parent: null, IsSpecial: false, IsDrive: false, IsNew: false };

    /// <summary>
    /// Keep photos in this folder, on a photo folder's ⋯ menu: turns it on or off. Nothing is moved or copied now;
    /// it applies when the queue runs (also to photos queued already).
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanToggleKeepPhotos))]
    private void ToggleKeepPhotos(SortFolderViewModel? row)
    {
        if (!IsPhotoFolderRow(row) || PhotoFolderOf(row!.Path) is not { } folder)
        {
            return;
        }

        var keep = !KeepsPhotos(folder);
        if (keep)
        {
            _keepPhotos.Add(PathUtil.Normalize(folder));
        }
        else
        {
            _keepPhotos.Remove(PathUtil.Normalize(folder));
        }

        SaveKeepPhotos();
        row.KeepsPhotos = keep;
        OnPropertyChanged(nameof(SelectedFolderKeepsPhotos));
        foreach (var photo in Photos.Where(p => p.Placement is not null))
        {
            photo.KeepsOriginal = KeepsOriginal(photo.Placement!);
        }

        OutboxChanged();
        Report(keep
            ? $"{row.Name} keeps its photos now: photos moved from it to another folder, or uploaded to Google Drive, are copied and stay in it. " +
              $"Photos moved between the folders inside {row.Name} are still moved."
            : $"{row.Name} no longer keeps its photos: photos moved from it are moved, and uploaded ones go to the trash on this computer after the upload.",
            [folder]);
    }

    private bool CanToggleKeepPhotos(SortFolderViewModel? row) => !IsBusy && IsPhotoFolderRow(row);

    /// <summary>When a photo folder is changed to another folder, the setting goes with its row; when it is removed, it is forgotten.</summary>
    private void MoveKeepPhotos(string from, string? to)
    {
        if (!_keepPhotos.Remove(PathUtil.Normalize(from)))
        {
            return;
        }

        if (to is not null)
        {
            _keepPhotos.Add(PathUtil.Normalize(to));
        }

        SaveKeepPhotos();
    }

    /// <summary>
    /// Why these files cannot be moved out of their folder at once (Back to Inbox): they are in a photo folder that
    /// keeps its photos. Null when none is.
    /// </summary>
    private string? WhyKeptHere(IEnumerable<string> files) =>
        files.Select(KeepingName).FirstOrDefault(n => n.Length > 0) is { } name
            ? $"{name} keeps its photos, so they are not moved out of it. Turn off Keep photos in this folder on its ⋯ menu to move them."
            : null;

    /// <summary>Why a folder cannot be moved into <paramref name="target"/>: it is in a photo folder that keeps its photos, and the target is outside it.</summary>
    private string? WhyFolderKeptHere(SortFolderViewModel folder, SortFolderViewModel target)
    {
        if (PhotoFolderOf(folder.Path) is not { } from || !KeepsPhotos(from) || target.IsDrive)
        {
            return null;
        }

        return PhotoFolderOf(target.Path) is { } to && PathUtil.Comparer.Equals(PathUtil.Normalize(to), PathUtil.Normalize(from))
            ? null
            : $"{Path.GetFileName(Path.TrimEndingDirectorySeparator(from))} keeps its photos, so its folders are not moved out of it. " +
              "Turn off Keep photos in this folder on its ⋯ menu to move it.";
    }
}
