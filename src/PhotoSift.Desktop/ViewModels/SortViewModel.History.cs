using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace PhotoSift.Desktop.ViewModels;

/// <summary>
/// One thing done in Organize, for the History: when, what (as the status line said it), and file by file.
/// </summary>
/// <param name="Details">The files (with full paths, and where they went) or folders it was about; may be empty.</param>
public sealed record HistoryEntry(DateTime Time, string Text, IReadOnlyList<string> Details)
{
    public string TimeText => Time.ToString("t", CultureInfo.CurrentCulture);

    public bool HasDetails => Details.Count > 0;

    /// <summary>"Show details (3)": the toggle that shows them, file by file.</summary>
    public string DetailsHeader => $"Show details ({Details.Count:N0})";
}

/// <summary>
/// The History in Organize: what was done since PhotoSift started, newest first (sorting, Back to Inbox, running the
/// queue, moving to the trash, folders made, renamed, moved or deleted). It only tells; it never changes anything,
/// and it is not saved: it starts empty each time.
/// </summary>
public sealed partial class SortViewModel
{
    /// <summary>How many entries the History keeps; the oldest go first.</summary>
    public const int HistoryLimit = 500;

    public ObservableCollection<HistoryEntry> History { get; } = [];

    public bool HasHistory => History.Count > 0;

    /// <summary>"History (3)": the button at the end of the status line, shown once something was done.</summary>
    public string HistoryHeader => $"History ({History.Count:N0})";

    /// <summary>The History dialog is open (over the window; it only tells).</summary>
    [ObservableProperty]
    public partial bool IsHistoryOpen { get; private set; }

    /// <summary>History (N) on the status line: shows the list in a dialog.</summary>
    [RelayCommand]
    private void ShowHistory() => IsHistoryOpen = HasHistory;

    /// <summary>Close (or Esc) in the History dialog.</summary>
    [RelayCommand]
    private void CloseHistory() => IsHistoryOpen = false;

    /// <summary>Clear in the History dialog: empties the list (nothing else changes) and closes it.</summary>
    [RelayCommand]
    private void ClearHistory()
    {
        History.Clear();
        IsHistoryOpen = false;
        OnHistoryChanged();
    }

    /// <summary>Adds what was just done to the History, at the top.</summary>
    private void Record(string text, IEnumerable<string>? details = null)
    {
        History.Insert(0, new HistoryEntry(DateTime.Now, text, details?.ToList() ?? []));
        while (History.Count > HistoryLimit)
        {
            History.RemoveAt(History.Count - 1);
        }

        OnHistoryChanged();
    }

    /// <summary>Sets the status line and adds the same text to the History.</summary>
    private void Report(string text, IEnumerable<string>? details = null)
    {
        StatusText = text;
        Record(text, details);
    }

    /// <summary>A History detail line for a queued photo: "C:\…\IMG_1.jpg → 2025 / Summer (Google Drive)", or the full folder path on this computer.</summary>
    private string QueuedLine(string path, string? driveFolder, string? localFolder) =>
        driveFolder is not null ? $"{path} → {DriveFolderName(driveFolder)} (Google Drive)" : $"{path} → {localFolder}";

    private void OnHistoryChanged()
    {
        OnPropertyChanged(nameof(HasHistory));
        OnPropertyChanged(nameof(HistoryHeader));
    }
}
