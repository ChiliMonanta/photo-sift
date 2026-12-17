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

    /// <summary>Nothing is selected after Check: the user chooses what to copy.</summary>
    [ObservableProperty]
    public partial bool IsSelected { get; set; }

    partial void OnIsSelectedChanged(bool value) => selectionChanged(this);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StateText), nameof(CanSelect), nameof(IsDone), nameof(IsFailed))]
    public partial ImportFileState State { get; set; } = inDestination ? ImportFileState.InDestination : ImportFileState.NotCopied;

    /// <summary>Why the copy failed, shown with <see cref="ImportFileState.Failed"/>.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StateText))]
    public partial string? FailReason { get; set; }

    public string StateText => State switch
    {
        ImportFileState.InDestination => "In destination",
        ImportFileState.Copied => "Copied",
        ImportFileState.Failed => "⚠ Failed",
        ImportFileState.Removed => "Removed from source",
        _ => "Not copied",
    };

    /// <summary>The destination has the file (copied now or before): shown in green.</summary>
    public bool IsDone => State is ImportFileState.InDestination or ImportFileState.Copied;

    /// <summary>The last copy of this file failed: shown in red, until the next Check reads the source again.</summary>
    public bool IsFailed => State == ImportFileState.Failed;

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

/// <summary>Whether the import list shows the files whose copy failed (in this list, until the next Check).</summary>
public enum ImportFailedFilter
{
    AllFiles,
    WithoutFailed,
    FailedOnly,
}

public static class ImportFailedFilterExtensions
{
    public static bool Matches(this ImportFailedFilter filter, ImportFileViewModel file) => filter switch
    {
        ImportFailedFilter.WithoutFailed => !file.IsFailed,
        ImportFailedFilter.FailedOnly => file.IsFailed,
        _ => true,
    };
}

/// <summary>An entry of the list of failed files' filter, e.g. "Failed only (2)": its count changes as files fail.</summary>
public sealed partial class ImportFailedFilterOption(ImportFailedFilter filter) : ObservableObject
{
    public ImportFailedFilter Filter { get; } = filter;

    [ObservableProperty]
    public partial string Label { get; private set; } = string.Empty;

    /// <summary>"Without failed", without a count.</summary>
    public string Name => Filter switch
    {
        ImportFailedFilter.WithoutFailed => "Without failed",
        ImportFailedFilter.FailedOnly => "Failed only",
        _ => "All files",
    };

    /// <summary>The label with the number of files it shows, out of <paramref name="total"/> with <paramref name="failed"/> failed.</summary>
    public void Count(int total, int failed) => Label = Filter switch
    {
        ImportFailedFilter.WithoutFailed => $"{Name} ({total - failed:N0})",
        ImportFailedFilter.FailedOnly => $"{Name} ({failed:N0})",
        _ => Name,
    };

    public override string ToString() => Label;
}
