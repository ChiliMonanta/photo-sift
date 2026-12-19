using System.Text.Json;
using PhotoSift.Core;

namespace PhotoSift.Desktop.ViewModels;

/// <summary>
/// Where the user was in the folder tree: the selected folder and the open folders are remembered (folders in the
/// scope's folder relative to it, as before, others in full), so the tree opens the same way at the next start.
/// </summary>
public sealed partial class SortViewModel
{
    private const string ViewSettingPrefix = "sort.view:";
    private const string TreeWidthSetting = "sort.treeWidth";

    /// <summary>The folder tree's width at first, and after a double-click on the divider.</summary>
    public const double DefaultTreeWidth = 300;

    /// <summary>The narrowest and widest the tree can be dragged to.</summary>
    public const double MinTreeWidth = 220, MaxTreeWidth = 700;

    /// <summary>
    /// The folder tree's width, set by dragging the divider between it and the photos (remembered; kept between
    /// <see cref="MinTreeWidth"/> and <see cref="MaxTreeWidth"/>).
    /// </summary>
    public double TreeWidth
    {
        get => _settings?.GetSetting(TreeWidthSetting) is { } saved &&
               double.TryParse(saved, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var width) &&
               double.IsFinite(width)
            ? Math.Clamp(width, MinTreeWidth, MaxTreeWidth)
            : DefaultTreeWidth;
        set
        {
            var width = Math.Round(Math.Clamp(double.IsFinite(value) ? value : DefaultTreeWidth, MinTreeWidth, MaxTreeWidth));
            _settings?.SetSetting(TreeWidthSetting, width.ToString(System.Globalization.CultureInfo.InvariantCulture));
            OnPropertyChanged();
        }
    }

    // Open folders read from the settings at start-up; used once, by the first reading of the tree.
    private HashSet<string>? _restoredExpanded;

    /// <summary>Reads the tree, opening the folders and selecting the folder of the last run.</summary>
    public Task InitializeAsync()
    {
        string? select = null;
        if (_settings?.GetSetting(ViewSettingPrefix + Scope) is { Length: > 0 } json)
        {
            try
            {
                if (JsonSerializer.Deserialize<RememberedView>(json) is { } view)
                {
                    select = view.Inbox ? InboxFolderPath
                        : view.Selected is { } selected ? selected == OutboxPath || IsDrivePath(selected) ? selected : Restored(selected)
                        : null;
                    _restoredExpanded = (view.Expanded ?? [])
                        .Select(relative => IsDrivePath(relative) ? relative : Restored(relative))
                        .OfType<string>()
                        .ToHashSet(PathUtil.Comparer);
                }
            }
            catch (JsonException)
            {
                // A damaged setting: open the tree as on a first start rather than fail.
            }
        }

        return LoadTreeAsync(select ?? PhotoFolders.FirstOrDefault());
    }

    /// <summary>
    /// Saves the selected folder and the open folders. Called when the selection changes and when the app
    /// closes (opening and closing folders alone does not save, so "expand all" does not write every folder).
    /// </summary>
    public void RememberView()
    {
        if (_settings is null || SelectedFolder is not { IsNew: false } selected ||
            AllFolders.Count == 0)
        {
            return;
        }

        var view = new RememberedView(
            selected.IsInbox ? null : selected.IsOutbox || selected.IsDrive ? selected.Path : ToSaved(selected.Path),
            AllFolders.Where(f => f.IsExpanded && f.Parent is not null && !f.IsNew)
                .Select(f => f.IsDrive ? f.Path : ToSaved(f.Path))
                .ToArray(),
            selected.IsInbox);
        _settings.SetSetting(ViewSettingPrefix + Scope, JsonSerializer.Serialize(view));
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

    /// <summary>The full path of a remembered folder, or null when it is not in a photo folder (any more).</summary>
    private string? Restored(string saved) =>
        FromSaved(saved) is { } full && PhotoFolderOf(full) is not null ? Path.GetFullPath(full) : null;

    /// <param name="Selected">The selected folder (see ToSaved; "." for the scope's folder itself).</param>
    /// <param name="Expanded">The open folders below the photo folders (see ToSaved).</param>
    /// <param name="Inbox">The Inbox was selected (it is not in a photo folder).</param>
    private sealed record RememberedView(string? Selected, string[]? Expanded, bool Inbox = false);
}
