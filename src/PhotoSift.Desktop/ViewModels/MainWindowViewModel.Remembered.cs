using System.Collections.ObjectModel;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using PhotoSift.Core;
using PhotoSift.Core.GoogleDrive;
using PhotoSift.Desktop.Services;

namespace PhotoSift.Desktop.ViewModels;

/// <summary>
/// What the window remembers between runs: the folders to scan, the master folders, and the open tab.
/// Scan results and marks are never remembered; a new scan of the remembered folders is needed.
/// </summary>
public sealed partial class MainWindowViewModel
{
    private const string FoldersSetting = "duplicates.folders";
    private const string MasterFoldersSetting = "duplicates.masterFolders";
    private const string TabSetting = "window.tab";

    /// <summary>The tabs in the order of the window's TabControl; the setting stores the name, not the index.</summary>
    private static readonly string[] TabNames = ["import", "duplicates", "sort", "upload"];

    private ISettingsStore? _settings;

    /// <summary>Index of the open tab (bound to the window's TabControl).</summary>
    [ObservableProperty]
    public partial int SelectedTabIndex { get; set; } = 1;

    /// <summary>Reads the remembered folders and tab, then saves them whenever they change.</summary>
    private void Remember(ISettingsStore? settings)
    {
        _settings = settings;
        if (settings is null)
        {
            SelectedTabIndex = HasImport ? 0 : 1;
            return;
        }

        LoadFolders(settings, FoldersSetting, Folders);
        LoadFolders(settings, MasterFoldersSetting, MasterFolders);
        SelectedTabIndex = settings.GetSetting(TabSetting) is { } name && Array.IndexOf(TabNames, name) is var index and >= 0 && IsTabShown(index)
            ? index
            : HasImport ? 0 : 1;

        // Master folders saved before they were always scanned too are now in the folders to scan: save that.
        SaveFolders(FoldersSetting, Folders);
        Folders.CollectionChanged += (_, _) => SaveFolders(FoldersSetting, Folders);
        MasterFolders.CollectionChanged += (_, _) => SaveFolders(MasterFoldersSetting, MasterFolders);
    }

    partial void OnSelectedTabIndexChanged(int value)
    {
        if (value >= 0 && value < TabNames.Length)
        {
            _settings?.SetSetting(TabSetting, TabNames[value]);
        }

        if (value == 2 && Sort is not null)
        {
            _ = Sort.OnShownAsync(); // the Inbox (e.g. after an import on the first tab), and Google Drive
        }
    }

    private bool IsTabShown(int index) => index switch
    {
        0 => HasImport,
        2 => HasSort,
        3 => false, // the Upload tab is gone: Organize uploads
        _ => true,
    };

    /// <summary>
    /// Folders are saved as they are, also ones that are missing now or belong to another Google account:
    /// the scan reports them by name, so the user sees why and can remove them.
    /// </summary>
    private static void LoadFolders(ISettingsStore settings, string key, ObservableCollection<string> list)
    {
        if (settings.GetSetting(key) is not { Length: > 0 } json)
        {
            return;
        }

        RememberedFolder[] saved;
        try
        {
            saved = JsonSerializer.Deserialize<RememberedFolder[]>(json) ?? [];
        }
        catch (JsonException)
        {
            return; // A damaged setting: start with an empty list rather than fail.
        }

        foreach (var folder in saved)
        {
            if (string.IsNullOrEmpty(folder.Location) || list.Contains(folder.Location, PathUtil.Comparer))
            {
                continue;
            }

            if (DriveLocations.IsDrive(folder.Location) && !string.IsNullOrEmpty(folder.Label))
            {
                LocationLabels.Register(folder.Location, folder.Label);
            }

            list.Add(folder.Location);
        }
    }

    private void SaveFolders(string key, IEnumerable<string> list) =>
        _settings?.SetSetting(key, JsonSerializer.Serialize(list
            .Select(location => new RememberedFolder(location, DriveLocations.IsDrive(location) ? LocationLabels.Get(location) : null))
            .ToArray()));

    /// <param name="Location">A local path or a Google Drive folder location.</param>
    /// <param name="Label">How a Google Drive folder is shown, e.g. "Google Drive: My Drive/Photos"; null for local folders.</param>
    private sealed record RememberedFolder(string Location, string? Label);
}
