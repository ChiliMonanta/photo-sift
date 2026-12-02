using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;

namespace PhotoSift.Desktop.ViewModels;

/// <summary>A folder on this computer in the Upload tab's tree; it can be dragged onto a Google Drive folder.</summary>
/// <param name="photoCount">Photos and videos directly in the folder (those an upload would send).</param>
public sealed partial class LocalUploadFolderViewModel(string path, string name, int photoCount = 0) : ObservableObject
{
    public string Path { get; } = path;

    public string Name { get; } = name;

    public int PhotoCount { get; } = photoCount;

    /// <summary>"Inbox (12)", or just the name when the folder has no photos or videos (as in Sort photos).</summary>
    public string Label => PhotoCount > 0 ? $"{Name} ({PhotoCount:N0})" : Name;

    public ObservableCollection<LocalUploadFolderViewModel> Children { get; } = [];

    [ObservableProperty]
    public partial bool IsExpanded { get; set; }
}

/// <summary>
/// A Google Drive folder in the Upload tab's tree. Its subfolders are read from Drive the first
/// time it is expanded; until then it shows a "Loading…" placeholder, so it can be expanded.
/// </summary>
public sealed partial class DriveUploadFolderViewModel : ObservableObject
{
    private readonly Func<DriveUploadFolderViewModel, Task>? _loadChildren;
    private bool _loadStarted;

    public DriveUploadFolderViewModel(string id, string name, string path, Func<DriveUploadFolderViewModel, Task> loadChildren)
    {
        Id = id;
        Name = name;
        Path = path;
        _loadChildren = loadChildren;
        Children.Add(new DriveUploadFolderViewModel());
    }

    /// <summary>The "Loading…" placeholder.</summary>
    private DriveUploadFolderViewModel()
    {
        Id = string.Empty;
        Name = "Loading…";
        Path = string.Empty;
        IsPlaceholder = true;
    }

    public string Id { get; }

    public string Name { get; }

    /// <summary>E.g. "My Drive/Photos".</summary>
    public string Path { get; }

    public bool IsPlaceholder { get; }

    public ObservableCollection<DriveUploadFolderViewModel> Children { get; } = [];

    [ObservableProperty]
    public partial bool IsExpanded { get; set; }

    /// <summary>A local folder is being dragged over this folder and can be dropped here.</summary>
    [ObservableProperty]
    public partial bool IsDropTarget { get; set; }

    /// <summary>Reads the subfolders from Drive, once.</summary>
    public Task LoadChildrenAsync()
    {
        if (_loadStarted || _loadChildren is null)
        {
            return Task.CompletedTask;
        }

        _loadStarted = true;
        return _loadChildren(this);
    }

    /// <summary>Reads the subfolders again the next time the folder is expanded (e.g. after a failed read).</summary>
    public void AllowReload() => _loadStarted = false;

    partial void OnIsExpandedChanged(bool value)
    {
        if (value)
        {
            _ = LoadChildrenAsync();
        }
    }
}

public enum UploadQueueState
{
    Waiting,

    Checking,

    Checked,

    Uploading,

    Done,

    Failed,
}

/// <summary>A local folder waiting to be uploaded to a Google Drive folder.</summary>
/// <param name="drivePath">The Drive folder it goes into, e.g. "My Drive/Photos".</param>
/// <param name="intoFolder">Its photos and subfolders go straight into the Drive folder, instead of into a folder named after it there.</param>
public sealed partial class UploadQueueItemViewModel(string localFolder, string accountId, string driveFolderId, string drivePath, bool intoFolder = false)
    : ObservableObject
{
    public string LocalFolder { get; } = localFolder;

    public string AccountId { get; } = accountId;

    public string DriveFolderId { get; } = driveFolderId;

    public string DrivePath { get; } = drivePath;

    public string LocalName => System.IO.Path.GetFileName(LocalFolder) is { Length: > 0 } name ? name : LocalFolder;

    /// <summary>The photos go straight into the Drive folder (merged with what is there).</summary>
    public bool IntoFolder { get; } = intoFolder;

    /// <summary>
    /// Where the photos end up: the Drive folder itself, or a folder named after the local folder inside it.
    /// Subfolders keep their structure below that.
    /// </summary>
    public string Destination => IntoFolder ? DrivePath : $"{DrivePath}/{LocalName}";

    /// <summary>A short name for the local folder, e.g. "Pictures/Phone backup" (below the tree's folder); set when shown.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Title))]
    public partial string LocalDisplay { get; set; } = localFolder;

    public string Title => IntoFolder
        ? $"{LocalDisplay}  →  into {Destination}"
        : $"{LocalDisplay}  →  {Destination}";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsFinished))]
    public partial UploadQueueState State { get; set; }

    [ObservableProperty]
    public partial string StatusText { get; set; } = "Waiting. Click Upload to start.";

    /// <summary>After uploading, move the local files whose contents are in Google Drive to this computer's trash.</summary>
    [ObservableProperty]
    public partial bool RemoveAfterUpload { get; set; }

    public bool IsFinished => State == UploadQueueState.Done;

    public bool IsRunning => State is UploadQueueState.Checking or UploadQueueState.Uploading;

    partial void OnStateChanged(UploadQueueState value) => OnPropertyChanged(nameof(IsRunning));
}
