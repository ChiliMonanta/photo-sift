using System.Text.Json;
using PhotoSift.Core;

namespace PhotoSift.Desktop.ViewModels;

/// <summary>
/// Where the user was in the folder tree: the selected folder and the open folders are remembered per
/// photo folder (as paths relative to it), so the tree opens the same way at the next start.
/// </summary>
public sealed partial class SortViewModel
{
    private const string ViewSettingPrefix = "sort.view:";

    // Open folders read from the settings at start-up; used once, by the first reading of the tree.
    private HashSet<string>? _restoredExpanded;

    /// <summary>Reads the photo folder's tree, opening the folders and selecting the folder of the last run.</summary>
    public Task InitializeAsync()
    {
        if (LibraryFolder is not { } library)
        {
            return Task.CompletedTask;
        }

        string? select = null;
        if (_settings?.GetSetting(ViewSettingPrefix + library) is { Length: > 0 } json)
        {
            try
            {
                if (JsonSerializer.Deserialize<RememberedView>(json) is { } view)
                {
                    select = view.Inbox ? InboxFolderPath
                        : view.Selected is { } selected ? selected == OutboxPath || IsDrivePath(selected) ? selected : InLibrary(library, selected)
                        : null;
                    _restoredExpanded = (view.Expanded ?? [])
                        .Select(relative => IsDrivePath(relative) ? relative : InLibrary(library, relative))
                        .OfType<string>()
                        .ToHashSet(PathUtil.Comparer);
                }
            }
            catch (JsonException)
            {
                // A damaged setting: open the tree as on a first start rather than fail.
            }
        }

        return LoadTreeAsync(select ?? library);
    }

    /// <summary>
    /// Saves the selected folder and the open folders. Called when the selection changes and when the app
    /// closes (opening and closing folders alone does not save, so "expand all" does not write every folder).
    /// </summary>
    public void RememberView()
    {
        if (_settings is null || LibraryFolder is not { } library || SelectedFolder is not { IsNew: false } selected ||
            AllFolders.Count == 0)
        {
            return;
        }

        var view = new RememberedView(
            selected.IsInbox ? null : selected.IsOutbox || selected.IsDrive ? selected.Path : Path.GetRelativePath(library, selected.Path),
            AllFolders.Where(f => f.IsExpanded && f.Parent is not null && !f.IsNew)
                .Select(f => f.IsDrive ? f.Path : Path.GetRelativePath(library, f.Path))
                .ToArray(),
            selected.IsInbox);
        _settings.SetSetting(ViewSettingPrefix + library, JsonSerializer.Serialize(view));
    }

    /// <summary>Folders opened at start-up: the remembered ones, the first time the tree is read.</summary>
    private void AddRestoredExpanded(HashSet<string> expanded)
    {
        if (_restoredExpanded is { } restored)
        {
            expanded.UnionWith(restored);
            _restoredExpanded = null;
        }
    }

    /// <summary>The full path of a remembered relative path, or null when it would point outside the photo folder.</summary>
    private static string? InLibrary(string library, string relative)
    {
        if (Path.IsPathRooted(relative))
        {
            return null;
        }

        var full = Path.GetFullPath(Path.Combine(library, relative));
        var root = Path.GetFullPath(library);
        return PathUtil.Comparer.Equals(Path.TrimEndingDirectorySeparator(full), Path.TrimEndingDirectorySeparator(root)) ||
               PathUtil.IsInFolder(full, root)
            ? full
            : null;
    }

    /// <param name="Selected">The selected folder, relative to the photo folder ("." for the photo folder itself).</param>
    /// <param name="Expanded">The open folders below the photo folder, relative to it.</param>
    /// <param name="Inbox">The Inbox was selected (it is not in the photo folder, so it has no relative path).</param>
    private sealed record RememberedView(string? Selected, string[]? Expanded, bool Inbox = false);
}
