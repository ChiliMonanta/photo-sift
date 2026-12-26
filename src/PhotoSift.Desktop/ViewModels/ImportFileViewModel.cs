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

    /// <summary>
    /// Not at its path, but a file with the same name and size is in another folder of the destination. Its contents
    /// are compared when it is copied (an identical file is not copied twice); name and size alone never allow removing it.
    /// </summary>
    ProbablyInDestination,

    Copied,

    Failed,

    /// <summary>Deleted from the phone (or moved to the trash for a folder) after its copy was verified.</summary>
    Removed,
}

/// <summary>A file on the phone or folder, with whether the destination has it; the user chooses which to copy.</summary>
/// <param name="foundAt">For <see cref="ImportFileState.ProbablyInDestination"/>: the file with the same name and size.</param>
public sealed partial class ImportFileViewModel(
    ImportItem item, ImportFileState state, Action<ImportFileViewModel> selectionChanged, string? foundAt = null)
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
    [NotifyPropertyChangedFor(nameof(StateText), nameof(StateTip), nameof(CanSelect), nameof(IsDone), nameof(IsFailed), nameof(IsProbable))]
    public partial ImportFileState State { get; set; } = state;

    /// <summary>Why the copy failed, shown with <see cref="ImportFileState.Failed"/>.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StateText), nameof(StateTip))]
    public partial string? FailReason { get; set; }

    /// <summary>
    /// The file in the destination: for <see cref="ImportFileState.ProbablyInDestination"/> the one with the same name
    /// and size; after a copy found the same contents, that file; null otherwise.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StateTip))]
    public partial string? FoundAt { get; set; } = foundAt;

    /// <summary>The state's tooltip: why it failed, or where in the destination the file was found.</summary>
    public string? StateTip => State switch
    {
        ImportFileState.Failed => FailReason,
        ImportFileState.ProbablyInDestination when FoundAt is not null =>
            $"A file with the same name and size is at {FoundAt}. Its contents are compared when it is copied, and it is not saved twice.",
        ImportFileState.InDestination when FoundAt is not null => $"Already in destination: {FoundAt}",
        _ => null,
    };

    public string StateText => State switch
    {
        ImportFileState.InDestination => "In destination",
        ImportFileState.ProbablyInDestination => "Probably in destination",
        ImportFileState.Copied => "Copied",
        ImportFileState.Failed => "⚠ Failed",
        ImportFileState.Removed => "Removed from source",
        _ => "Not copied",
    };

    /// <summary>The destination has the file (copied now or before): shown in green.</summary>
    public bool IsDone => State is ImportFileState.InDestination or ImportFileState.Copied;

    /// <summary>A file with its name and size is elsewhere in the destination; its contents are not compared yet.</summary>
    public bool IsProbable => State == ImportFileState.ProbablyInDestination;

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
