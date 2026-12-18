using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.Input;
using PhotoSift.Core;
using PhotoSift.Core.Metadata;
using PhotoSift.Core.Sorting;
using PhotoSift.Core.Storage;

namespace PhotoSift.Desktop.ViewModels;

/// <summary>A folder "Sort by date into…" can sort into: a photo folder on this computer, or the Google Drive folder.</summary>
public sealed record SortByDateTarget(string Label, IAsyncRelayCommand Command);

/// <summary>
/// Sort by date into…: queues the Inbox's photos (the selected ones, or all) for a folder per month below a photo
/// folder or the Drive folder, "2024/202406", by when each was taken. Like any sorting it only queues: nothing is
/// moved or uploaded until the queue runs. Month folders that are there already are used (never a second one with
/// the same name); missing ones are created on this computer, and planned in Google Drive (created on upload).
/// Photos without a reliable capture time (only the modified date) stay in the Inbox.
/// </summary>
public sealed partial class SortViewModel
{
    /// <summary>The folder a photo taken at <paramref name="taken"/> goes in, below the chosen folder: "2024/202406".</summary>
    public static string DateFolder(DateTime taken) =>
        taken.ToString("yyyy", CultureInfo.InvariantCulture) + "/" + taken.ToString("yyyyMM", CultureInfo.InvariantCulture);

    /// <summary>The folders photos can be sorted by date into (the photo folders, and the Drive folder when there is one).</summary>
    public ObservableCollection<SortByDateTarget> SortByDateTargets { get; } = [];

    /// <summary>"Sort by date into…" is offered on the Inbox, when there is a folder to sort into.</summary>
    public bool CanSortByDateShown => SelectedFolder is { IsInbox: true } && SortByDateTargets.Count > 0;

    private void UpdateSortByDateTargets()
    {
        SortByDateTargets.Clear();
        foreach (var root in Folders.Where(f => f is { Parent: null, IsSpecial: false }))
        {
            var label = root.IsDrive ? $"{DriveFolderName(root.DriveRelative)} (Google Drive)" : $"{root.Name} (this computer)";
            SortByDateTargets.Add(new SortByDateTarget(label, new AsyncRelayCommand(() => SortByDateAsync(root))));
        }

        OnPropertyChanged(nameof(CanSortByDateShown));
    }

    /// <summary>
    /// Queues the Inbox's selected photos (or all of them, when none is selected) for their month folder below
    /// <paramref name="root"/>, by when they were taken.
    /// </summary>
    internal async Task SortByDateAsync(SortFolderViewModel root)
    {
        if (_outbox is not { } outbox || SelectedFolder is not { IsInbox: true } inbox || IsBusy)
        {
            return;
        }

        var photos = Photos.Where(p => p.IsSelected).ToList() is { Count: > 0 } selected ? selected : Photos.ToList();
        photos = photos.Where(p => !p.IsPlaceholder && !p.IsDriveOnly).ToList();
        if (photos.Count == 0)
        {
            StatusText = "There are no photos in the Inbox to sort.";
            return;
        }

        IsBusy = true;
        try
        {
            StatusText = $"Reading when {photos.Count:N0} photo(s) were taken…";
            var taken = await Task.Run(() => photos.Select(p => (Photo: p, Folder: DateFolderOf(p.Path))).ToList());
            var dated = taken.Where(t => t.Folder is not null).ToList();
            var undatedPaths = taken.Where(t => t.Folder is null).Select(t => t.Photo.Path).ToHashSet(PathUtil.Comparer);
            var undated = undatedPaths.Count;
            foreach (var path in undatedPaths)
            {
                AddProblem($"{Path.GetFileName(path)}: no capture date in the file or in its name, so it stays in the Inbox. Sort it by hand.");
            }

            if (dated.Count == 0)
            {
                StatusText = $"None of the {photos.Count:N0} photo(s) has a capture date, so they stay in the Inbox (see Problems). Sort them by hand.";
                return;
            }

            var placement = dated.Select(t => t.Photo.Path).ToList();
            var queuedTo = new Dictionary<string, string>(PathUtil.Comparer); // each photo's line for the History
            var months = dated.GroupBy(t => t.Folder!, StringComparer.Ordinal).ToList();
            var problems = new List<string>();
            var created = 0;
            foreach (var month in months)
            {
                var paths = month.Select(t => t.Photo.Path).ToList();
                if (root.IsDrive)
                {
                    var folder = root.DriveRelative.Length == 0 ? month.Key : $"{root.DriveRelative}/{month.Key}";
                    if (_listing?.Folders.ContainsKey(folder) != true)
                    {
                        outbox.AddPlannedFolder(DriveStorageRoot!, folder); // created in Drive on upload, once
                    }

                    outbox.Place(paths, DriveStorageRoot!, folder);
                    paths.ForEach(p => queuedTo[p] = QueuedLine(p, folder, null));
                }
                else
                {
                    try
                    {
                        var (path, made) = EnsureLocalFolder(root.Path, month.Key);
                        created += made;
                        var target = LocalRootFor(path);
                        outbox.Place(paths, target, StoragePaths.RelativeFolderOf(target.RootId, path));
                        paths.ForEach(p => queuedTo[p] = QueuedLine(p, null, path));
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
                    {
                        problems.Add($"{month.Key}: the folder could not be created ({ex.Message}); its {paths.Count:N0} photo(s) stay in the Inbox.");
                        placement.RemoveAll(p => paths.Contains(p, PathUtil.Comparer));
                    }
                }
            }

            foreach (var problem in problems)
            {
                AddProblem(problem);
            }

            OutboxChanged();
            if (created > 0)
            {
                await LoadTreeAsync(inbox.Path, keepStatus: true); // the new month folders, with their queued photos
                if (Inbox is { } shown && !ReferenceEquals(SelectedFolder, shown))
                {
                    SelectedFolder = shown; // stay in the Inbox, with the photos left to sort
                }

                await PhotosTask;
            }
            else
            {
                PhotosTask = LoadPhotosAsync(SelectedFolder);
                await PhotosTask;
            }

            // The photos left behind stay selected, so it is plain which ones they are.
            _bulkSelecting = true;
            try
            {
                foreach (var photo in Photos)
                {
                    photo.IsSelected = undatedPaths.Contains(photo.Path);
                }
            }
            finally
            {
                _bulkSelecting = false;
            }

            var queued = placement.Count;
            var where = root.IsDrive ? $"\"{DriveFolderName(root.DriveRelative)}\" in Google Drive" : $"\"{root.Name}\"";
            Report($"Queued {queued:N0} photo(s) into {months.Count:N0} month folder(s) in {where}. " +
                   (root.IsDrive ? "Nothing is uploaded until you run the queue." : "Nothing is moved until you run the queue.") +
                   (undated > 0 ? $" {undated:N0} photo(s) have no capture date and stay in the Inbox, selected (see Problems); sort them by hand." : string.Empty) +
                   (problems.Count > 0 ? " Some month folders could not be created; see Problems." : string.Empty),
                [.. placement.Select(p => queuedTo[p]), .. problems]);
        }
        finally
        {
            IsBusy = false;
            UpdateSelection();
        }
    }

    /// <summary>The month folder for a photo, or null when it has no reliable capture time (only its modified date).</summary>
    private static string? DateFolderOf(string path)
    {
        try
        {
            return MediaMetadataReader.GetCaptureTime(path) is { IsUncertain: false } taken ? DateFolder(taken.DateTime) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null; // unreadable now: it stays in the Inbox
        }
    }

    /// <summary>
    /// The folder <paramref name="relative"/> ("2024/202406") below <paramref name="root"/>: each part is used when it is
    /// there (whatever its case), and created when not. Returns its path and how many folders were created.
    /// </summary>
    private (string Path, int Created) EnsureLocalFolder(string root, string relative)
    {
        var path = root;
        var created = 0;
        foreach (var name in relative.Split('/'))
        {
            var existing = Directory.Exists(path)
                ? new DirectoryInfo(path).EnumerateDirectories().FirstOrDefault(d => string.Equals(d.Name, name, StringComparison.OrdinalIgnoreCase))
                : null;
            if (existing is not null)
            {
                path = existing.FullName;
                continue;
            }

            path = _sorter.CreateFolder(path, name);
            created++;
        }

        return (path, created);
    }
}
