using System.Collections.ObjectModel;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PhotoSift.Core;
using PhotoSift.Core.Storage;

namespace PhotoSift.Desktop.ViewModels;

/// <summary>
/// What Organize shows, each part optional: an Inbox (a flat view of the photos to sort, also in its subfolders), any
/// number of photo folders on this computer (shown with their folder structure), and the Google Drive folder. They are
/// added with + Add and changed or removed on their row; removing one only takes it out of Organize, never a file.
/// </summary>
/// <remarks>
/// Before, Organize had one photo folder, and its queue, favorites, view and Drive folder were saved under its path.
/// That path is kept as the "scope" those settings stay saved under, so nothing saved is lost; without one (a first
/// start) they are saved under "".
/// </remarks>
public sealed partial class SortViewModel
{
    private const string PhotoFoldersSetting = "organize.photoFolders";
    private const string InboxRemovedSetting = "organize.inbox.removed";
    private const string ScopeSetting = "organize.scope";

    // The path the Outbox, favorites, view and Drive folder are saved under (see the remarks); null for "".
    private string? _scope;

    /// <summary>The photo folders on this computer, in the order they were added.</summary>
    public ObservableCollection<string> PhotoFolders { get; } = [];

    /// <summary>The key the queue and the other Organize settings are saved under: the photo folder of the version with one, or "".</summary>
    public string Scope => _scope ?? string.Empty;

    /// <summary>The Inbox is part of Organize (it can be removed and added again).</summary>
    [ObservableProperty]
    public partial bool HasInboxFolder { get; private set; }

    /// <summary>Nothing is added yet: no Inbox, no photo folder, no Drive folder.</summary>
    public bool IsEmpty => !HasInboxFolder && PhotoFolders.Count == 0 && DriveFolder is null;

    /// <summary>Reads the photo folders and the scope; a photo folder saved by the version with one is the first.</summary>
    private void LoadSources()
    {
        var single = _settings?.GetSetting(LibrarySetting) is { Length: > 0 } library ? library : null;
        _scope = _settings?.GetSetting(ScopeSetting) is { Length: > 0 } scope ? scope : single;
        if (_scope is not null && _settings?.GetSetting(ScopeSetting) is null)
        {
            _settings?.SetSetting(ScopeSetting, _scope);
        }

        string[]? folders = null;
        if (_settings?.GetSetting(PhotoFoldersSetting) is { } json)
        {
            try
            {
                folders = JsonSerializer.Deserialize<string[]>(json);
            }
            catch (JsonException)
            {
                // A damaged setting: start with the photo folder saved before, if any.
            }
        }

        PhotoFolders.Clear();
        foreach (var folder in (folders ?? (single is null ? [] : [single])).Where(f => f.Length > 0).Distinct(PathUtil.Comparer))
        {
            PhotoFolders.Add(folder);
        }

        HasInboxFolder = InboxFolderPath is not null;
    }

    private void SavePhotoFolders()
    {
        _settings?.SetSetting(PhotoFoldersSetting, JsonSerializer.Serialize(PhotoFolders.ToArray()));
        OnPropertyChanged(nameof(IsEmpty));
        RefreshCommand.NotifyCanExecuteChanged();
    }

    /// <summary>A folder on this computer as saved in the settings: relative to the scope's folder when inside it (as before), else in full.</summary>
    private string ToSaved(string path) =>
        _scope is { } scope && (PathUtil.Comparer.Equals(PathUtil.Normalize(path), PathUtil.Normalize(scope)) || PathUtil.IsInFolder(path, scope))
            ? Path.GetRelativePath(scope, path)
            : path;

    /// <summary>A saved folder on this computer in full: relative ones are below the scope's folder (null when there is none).</summary>
    private string? FromSaved(string saved) =>
        Path.IsPathRooted(saved) ? saved : _scope is { } scope ? Path.GetFullPath(Path.Combine(scope, saved)) : null;

    /// <summary>The photo folder a folder on this computer is in (the folder itself, or one it is below); null when none.</summary>
    private string? PhotoFolderOf(string path)
    {
        var normalized = PathUtil.Normalize(path);
        return PhotoFolders.FirstOrDefault(f => PathUtil.Comparer.Equals(PathUtil.Normalize(f), normalized) || PathUtil.IsInFolder(normalized, PathUtil.Normalize(f)));
    }

    /// <summary>The storage root a folder on this computer belongs to: its photo folder, or the folder itself outside them.</summary>
    private StorageRoot LocalRootFor(string folder) => LocalStorageTarget.RootFor(PhotoFolderOf(folder) ?? folder);

    /// <summary>+ Add → Photo folder…: adds a folder on this computer, shown with its subfolders, to sort photos into.</summary>
    [RelayCommand(CanExecute = nameof(IsIdle))]
    private async Task AddPhotoFolderAsync()
    {
        var result = await _folderPicker.PickFoldersAsync("Add a photo folder: photos are sorted into it and its subfolders", allowMultiple: false);
        if (result.LocalPaths.FirstOrDefault() is not { } folder)
        {
            return;
        }

        if (WhyNotPhotoFolder(folder, except: null) is { } why)
        {
            StatusText = why;
            return;
        }

        PhotoFolders.Add(folder);
        SavePhotoFolders();
        await LoadTreeAsync(selectPath: folder);
    }

    /// <summary>Why a folder cannot be a photo folder (it is one, is inside one, or holds one); null when it can.</summary>
    private string? WhyNotPhotoFolder(string folder, string? except)
    {
        var path = PathUtil.Normalize(folder);
        foreach (var other in PhotoFolders.Where(f => except is null || !PathUtil.Comparer.Equals(f, except)).Select(PathUtil.Normalize))
        {
            if (PathUtil.Comparer.Equals(other, path))
            {
                return $"{folder} is already a photo folder in Organize.";
            }

            if (PathUtil.IsInFolder(path, other))
            {
                return $"{folder} is inside the photo folder {other}, so it is shown there already.";
            }

            if (PathUtil.IsInFolder(other, path))
            {
                return $"{folder} holds the photo folder {other}. Remove that one first, or add another folder.";
            }
        }

        return null;
    }

    /// <summary>+ Add → Inbox…: chooses the folder with the photos to sort (remembered); it can differ from the import destination.</summary>
    [RelayCommand(CanExecute = nameof(IsIdle))]
    private Task AddInboxAsync() => ChangeInboxAsync();

    /// <summary>Change folder… on a row: another folder for the Inbox or for that photo folder.</summary>
    [RelayCommand(CanExecute = nameof(CanChangeSource))]
    private async Task ChangeSourceAsync(SortFolderViewModel? row)
    {
        if (row is { IsInbox: true })
        {
            await ChangeInboxAsync();
            return;
        }

        if (row is { Parent: null, IsDrive: true })
        {
            await ChangeDriveFolderAsync();
            return;
        }

        if (row is not { Parent: null, IsSpecial: false, IsDrive: false } || PhotoFolderOf(row.Path) is not { } old)
        {
            return;
        }

        var result = await _folderPicker.PickFoldersAsync("Choose another folder for this photo folder", allowMultiple: false);
        if (result.LocalPaths.FirstOrDefault() is not { } folder)
        {
            return;
        }

        if (WhyNotPhotoFolder(folder, except: old) is { } why)
        {
            StatusText = why;
            return;
        }

        PhotoFolders[PhotoFolders.IndexOf(old)] = folder;
        MoveKeepPhotos(old, folder);
        SavePhotoFolders();
        await LoadTreeAsync(selectPath: folder);
    }

    private bool CanChangeSource(SortFolderViewModel? row) => !IsBusy && row is { IsSource: true };

    /// <summary>
    /// Remove from Organize on a row: takes the Inbox, a photo folder or the Drive folder out of Organize. No file or
    /// folder is changed (on this computer or in Drive); photos queued for a removed folder stay in the Outbox.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanChangeSource))]
    private async Task RemoveSourceAsync(SortFolderViewModel? row)
    {
        if (row is { Parent: null, IsDrive: true })
        {
            await RemoveDriveFolderAsync();
            return;
        }

        if (row is { IsInbox: true })
        {
            _settings?.SetSetting(InboxRemovedSetting, "1");
            HasInboxFolder = false;
            OnPropertyChanged(nameof(InboxFolderText));
            OnPropertyChanged(nameof(IsEmpty));
            await LoadTreeAsync(null, keepStatus: true);
            StatusText = "The Inbox was removed from Organize. Nothing on this computer was changed. Add it again with + Add.";
            return;
        }

        if (row is not { Parent: null, IsSpecial: false, IsDrive: false } || PhotoFolderOf(row.Path) is not { } folder)
        {
            return;
        }

        PhotoFolders.Remove(folder);
        MoveKeepPhotos(folder, null);
        SavePhotoFolders();
        await LoadTreeAsync(null, keepStatus: true);
        var queued = Moves.Count(i => PathUtil.Comparer.Equals(PathUtil.Normalize(i.RootId), PathUtil.Normalize(folder)));
        StatusText = $"{folder} was removed from Organize. Nothing on this computer was changed; add it again with + Add." +
                     (queued > 0 ? $" {queued:N0} photo(s) queued to move into it are still in the Outbox." : string.Empty);
    }
}
