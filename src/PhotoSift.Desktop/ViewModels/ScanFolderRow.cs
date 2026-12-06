using PhotoSift.Desktop.Services;

namespace PhotoSift.Desktop.ViewModels;

/// <summary>A folder in Find duplicates' one list of folders to scan; ★ when it is a master folder.</summary>
public sealed record ScanFolderRow(string Location, bool IsMaster)
{
    /// <summary>The path shown: a local path, or "Google Drive: My Drive/…".</summary>
    public string Label => LocationLabels.Get(Location);

    public string Star => IsMaster ? "★" : "☆";

    public string StarTip => IsMaster
        ? "Master folder: copies here are kept. Click to make it an ordinary folder to scan."
        : "Click to make this a master folder: in groups with a copy here, the copies outside every master folder are marked for deletion.";
}
