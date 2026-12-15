using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using PhotoSift.Core.GoogleDrive;
using PhotoSift.Core.Scanning;
using PhotoSift.Desktop.Services;

namespace PhotoSift.Desktop.ViewModels;

public sealed partial class FileEntryViewModel : ObservableObject
{
    private readonly DuplicateGroupViewModel _group;
    private bool _isMarked;
    private string? _readOnlyReason;

    internal FileEntryViewModel(ScannedFile file, DuplicateGroupViewModel group, string? readOnlyReason)
    {
        File = file;
        _group = group;
        _readOnlyReason = readOnlyReason;
    }

    public ScannedFile File { get; }

    public string Path => File.Path;

    public string FileName => File.FileName;

    public string DirectoryPath => File.DirectoryPath;

    public string DisplayPath => File.DisplayPath;

    public bool IsGoogleDrive => File.SourceId == GoogleDriveFileSource.SourceId;

    /// <summary>Why this copy cannot be moved to the trash (e.g. read-only Google Drive), or null.</summary>
    public string? ReadOnlyReason
    {
        get => _readOnlyReason;
        private set
        {
            if (SetProperty(ref _readOnlyReason, value))
            {
                OnPropertyChanged(nameof(IsReadOnly));
                OnPropertyChanged(nameof(IsWritableDrive));
                _group.RefreshMarkAvailability();
            }
        }
    }

    public bool IsReadOnly => ReadOnlyReason is not null;

    /// <summary>A Google Drive copy that can be moved to the Drive trash.</summary>
    public bool IsWritableDrive => IsGoogleDrive && !IsReadOnly;

    /// <summary>
    /// Updates whether the copy can be moved to the trash, e.g. after Google Drive was connected again with
    /// more access, or disconnected. A copy that becomes read-only is unmarked.
    /// </summary>
    internal void SetReadOnlyReason(string? reason)
    {
        if (reason is not null && IsMarked)
        {
            IsMarked = false;
        }

        ReadOnlyReason = reason;
    }

    /// <summary>
    /// Marks the file for deletion. Marking is refused for read-only copies, and when it would
    /// leave no unmarked copy in the group: at least one copy must always be kept.
    /// </summary>
    public bool IsMarked
    {
        get => _isMarked;
        set
        {
            if (value == _isMarked)
            {
                return;
            }

            if (value && (IsReadOnly || !_group.HasOtherKeptCopy(this)))
            {
                // Push the unchanged value back to the view so the checkbox stays unchecked.
                OnPropertyChanged();
                return;
            }

            SetProperty(ref _isMarked, value);
            _group.OnEntryMarkChanged(value);
        }
    }

    [ObservableProperty]
    public partial bool IsTrashed { get; set; }

    [ObservableProperty]
    public partial bool IsInMasterFolder { get; set; }

    public bool CanMark => !IsTrashed && (IsMarked || (!IsReadOnly && _group.HasOtherKeptCopy(this)));

    /// <summary>True for the last unmarked copy in a group, which cannot be marked.</summary>
    public bool IsLastKeptCopy => !IsTrashed && !IsMarked && !IsReadOnly && !_group.HasOtherKeptCopy(this);

    internal void RefreshMarkAvailability()
    {
        OnPropertyChanged(nameof(CanMark));
        OnPropertyChanged(nameof(IsLastKeptCopy));
    }

    partial void OnIsTrashedChanged(bool value) => _group.RefreshMarkAvailability();
}

public sealed partial class DuplicateGroupViewModel : ObservableObject
{
    private readonly ThumbnailLoader _thumbnailLoader;
    private readonly Action<bool> _onMarkChanged;
    private Bitmap? _thumbnail;
    private bool _thumbnailRequested;

    /// <param name="readOnlyReason">Why a file cannot be moved to the trash, or null when it can.</param>
    public DuplicateGroupViewModel(
        DuplicateGroup group,
        ThumbnailLoader thumbnailLoader,
        Action<bool> onMarkChanged,
        Func<ScannedFile, string?>? readOnlyReason = null)
    {
        Group = group;
        _thumbnailLoader = thumbnailLoader;
        _onMarkChanged = onMarkChanged;
        Files = group.Files.Select(f => new FileEntryViewModel(f, this, readOnlyReason?.Invoke(f))).ToList();
    }

    /// <summary>Whether a copy other than <paramref name="entry"/> is still kept (not marked and not trashed).</summary>
    internal bool HasOtherKeptCopy(FileEntryViewModel entry) =>
        Files.Any(f => !ReferenceEquals(f, entry) && !f.IsMarked && !f.IsTrashed);

    internal void OnEntryMarkChanged(bool marked)
    {
        _onMarkChanged(marked);
        RefreshMarkAvailability();
    }

    internal void RefreshMarkAvailability()
    {
        foreach (var file in Files)
        {
            file.RefreshMarkAvailability();
        }
    }

    public DuplicateGroup Group { get; }

    public IReadOnlyList<FileEntryViewModel> Files { get; }

    public string Header => Group.OnlyAppleIdDiffers
        ? $"{Files.Count} copies of the same photo · {Formatting.FileSize(Group.Size)} each · only Apple's Live Photo ID differs"
        : $"{Files.Count} identical copies · {Formatting.FileSize(Group.Size)} each";

    /// <summary>Why the copies count as the same photo although they are not byte-for-byte identical.</summary>
    public string? AppleIdNote => Group.OnlyAppleIdDiffers
        ? "Same image and same metadata to the last byte, except an ID the iPhone writes anew each time it sends the photo " +
          "(so importing it twice made two files). Any copy can be kept."
        : null;

    public bool HasAppleIdNote => Group.OnlyAppleIdDiffers;

    /// <summary>
    /// Loaded lazily the first time the view binds to it, i.e. when the group is displayed.
    /// One thumbnail is shared by all files in the group.
    /// </summary>
    public Bitmap? Thumbnail
    {
        get
        {
            if (!_thumbnailRequested)
            {
                _thumbnailRequested = true;
                _ = LoadThumbnailAsync();
            }

            return _thumbnail;
        }
    }

    [ObservableProperty]
    public partial bool HasThumbnail { get; private set; }

    [ObservableProperty]
    public partial string ThumbnailStatus { get; private set; } = "Loading preview…";

    private async Task LoadThumbnailAsync()
    {
        try
        {
            var result = await _thumbnailLoader.LoadAsync(Group.Files);
            _thumbnail = result.Bitmap;
            HasThumbnail = result.Bitmap is not null;
            ThumbnailStatus = result.Problem ?? string.Empty;
            OnPropertyChanged(nameof(Thumbnail));
        }
        catch (Exception ex)
        {
            ThumbnailStatus = $"Preview could not be generated: {ex.Message}";
        }
    }
}
