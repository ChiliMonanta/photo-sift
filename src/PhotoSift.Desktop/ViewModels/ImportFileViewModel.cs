using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using PhotoSift.Core.Import;
using PhotoSift.Desktop.Services;

namespace PhotoSift.Desktop.ViewModels;

/// <summary>Where a file on the phone stands, shown in its row.</summary>
public enum ImportFileState
{
    /// <summary>The destination folder has no file at its path with its size.</summary>
    NotCopied,

    /// <summary>The destination folder has a file at its path (or a numbered name of it) with its size.</summary>
    InDestination,

    Copied,

    Failed,

    /// <summary>Deleted from the phone (or moved to the trash for a folder) after its copy was verified.</summary>
    Removed,
}

/// <summary>A file on the phone or folder, with whether the destination has it; the user chooses which to copy.</summary>
public sealed partial class ImportFileViewModel(ImportItem item, bool inDestination, Action<ImportFileViewModel> selectionChanged)
    : ObservableObject
{
    public ImportItem Item { get; } = item;

    public string FileName => Item.FileName;

    /// <summary>The folder on the source, e.g. "Internal shared storage/DCIM/Camera".</summary>
    public string Folder => Item.RelativePath.LastIndexOf('/') is > 0 and var slash ? Item.RelativePath[..slash] : string.Empty;

    public string DateText => Item.ModifiedUtc is { } date
        ? date.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.CurrentCulture)
        : "No date";

    public string SizeText => Formatting.FileSize(Item.Size);

    /// <summary>Files the destination has already are not selected at first.</summary>
    [ObservableProperty]
    public partial bool IsSelected { get; set; } = !inDestination;

    partial void OnIsSelectedChanged(bool value) => selectionChanged(this);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StateText), nameof(CanSelect), nameof(IsDone))]
    public partial ImportFileState State { get; set; } = inDestination ? ImportFileState.InDestination : ImportFileState.NotCopied;

    /// <summary>Why the copy failed, shown with <see cref="ImportFileState.Failed"/>.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StateText))]
    public partial string? FailReason { get; set; }

    public string StateText => State switch
    {
        ImportFileState.InDestination => "In destination",
        ImportFileState.Copied => "Copied",
        ImportFileState.Failed => "Failed",
        ImportFileState.Removed => "Removed from source",
        _ => "Not copied",
    };

    /// <summary>The destination has the file (copied now or before): shown in green.</summary>
    public bool IsDone => State is ImportFileState.InDestination or ImportFileState.Copied;

    /// <summary>A file removed from the source cannot be copied any more.</summary>
    public bool CanSelect => State != ImportFileState.Removed;
}

/// <summary>An entry of the "select a percentage" list, e.g. "Newest".</summary>
public sealed record ImportSampleOption(string Label, ImportSampleKind Kind)
{
    public override string ToString() => Label;
}

/// <summary>An entry of the "show" list of the import's files, e.g. "Photos only".</summary>
public sealed record ImportMediaFilterOption(string Label, ImportMediaFilter Filter)
{
    public override string ToString() => Label;
}
