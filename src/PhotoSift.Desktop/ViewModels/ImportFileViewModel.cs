using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using PhotoSift.Core.Import;
using PhotoSift.Desktop.Services;

namespace PhotoSift.Desktop.ViewModels;

/// <summary>A new file on the phone or folder, which the user can choose to copy or not.</summary>
public sealed partial class ImportFileViewModel(ImportItem item, Action<ImportFileViewModel> selectionChanged) : ObservableObject
{
    public ImportItem Item { get; } = item;

    public string FileName => Item.FileName;

    /// <summary>The folder on the source, e.g. "Internal shared storage/DCIM/Camera".</summary>
    public string Folder => Item.RelativePath.LastIndexOf('/') is > 0 and var slash ? Item.RelativePath[..slash] : string.Empty;

    public string DateText => Item.ModifiedUtc is { } date
        ? date.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.CurrentCulture)
        : "No date";

    public string SizeText => Formatting.FileSize(Item.Size);

    [ObservableProperty]
    public partial bool IsSelected { get; set; } = true;

    partial void OnIsSelectedChanged(bool value) => selectionChanged(this);
}

/// <summary>An entry of the "select a percentage" list, e.g. "Newest".</summary>
public sealed record ImportSampleOption(string Label, ImportSampleKind Kind)
{
    public override string ToString() => Label;
}
