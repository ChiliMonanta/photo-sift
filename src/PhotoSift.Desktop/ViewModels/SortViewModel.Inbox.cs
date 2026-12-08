using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PhotoSift.Core;
using PhotoSift.Core.Import;

namespace PhotoSift.Desktop.ViewModels;

/// <summary>
/// The Inbox in Organize (optional): a folder the user chooses (at first the import destination), shown at the top of
/// the tree as one flat view of all photos and videos in it and its subfolders (where phone imports land), except the
/// photo folders' and the queued ones. Photos are sorted by moving them out of it or placing them in Drive folders;
/// folders inside it left empty go to the trash, never the Inbox folder itself or a folder holding the library.
/// </summary>
public sealed partial class SortViewModel
{
    private const string InboxSetting = "organize.inbox";

    private readonly Func<string?>? _inboxFolder;

    /// <summary>The Inbox folder: the one chosen in Organize, or else the import destination.</summary>
    private string? InboxFolderPath => _settings?.GetSetting(InboxRemovedSetting) == "1" ? null
        : _settings?.GetSetting(InboxSetting) is { Length: > 0 } chosen ? chosen : _inboxFolder?.Invoke();

    /// <summary>The Inbox folder, for the header.</summary>
    public string InboxFolderText => InboxFolderPath ?? "Not chosen. Click Change… to choose the folder with the photos to sort.";

    /// <summary>Chooses the Inbox folder (remembered); it can differ from the import destination.</summary>
    [RelayCommand(CanExecute = nameof(IsIdle))]
    private async Task ChangeInboxAsync()
    {
        var result = await _folderPicker.PickFoldersAsync("Choose the Inbox: the folder with the photos to sort", allowMultiple: false);
        if (result.LocalPaths.FirstOrDefault() is not { } folder || _settings is null)
        {
            return;
        }

        _settings.SetSetting(InboxSetting, folder);
        _settings.SetSetting(InboxRemovedSetting, string.Empty);
        HasInboxFolder = true;
        OnPropertyChanged(nameof(InboxFolderText));
        OnPropertyChanged(nameof(IsEmpty));
        await LoadTreeAsync(folder, keepStatus: true);
        await UpdateDriveStatusAsync();
    }

    /// <summary>The Inbox row at the top of the tree; null when there is no import folder, or it is the library itself.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanAddInbox))]
    public partial SortFolderViewModel? Inbox { get; private set; }

    /// <summary>
    /// + Add → Inbox… is offered whenever no Inbox is shown: also when one is set but its folder does not exist (e.g.
    /// the import folder before the first import) or is a photo folder, so another folder can always be chosen.
    /// </summary>
    public bool CanAddInbox => Inbox is null;

    /// <summary>Why the Inbox is not shown, when the user should know; null otherwise.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasInboxNote))]
    public partial string? InboxNote { get; private set; }

    public bool HasInboxNote => InboxNote is not null;

    /// <summary>
    /// Reads the Inbox's count again, e.g. when the tab is shown after an import; the whole tree is read again
    /// only when the import folder changed. The photos are read again when the Inbox is selected and changed.
    /// </summary>
    public async Task RefreshInboxAsync()
    {
        try
        {
            await RefreshInboxCoreAsync();
        }
        catch (Exception ex)
        {
            StatusText = $"The Inbox could not be read again: {ex.Message}";
        }
    }

    private async Task RefreshInboxCoreAsync()
    {
        if (IsBusy)
        {
            return;
        }

        var (path, note) = ResolveInbox();
        if (!PathUtil.Comparer.Equals(path ?? string.Empty, Inbox?.Path ?? string.Empty) || note != InboxNote)
        {
            await LoadTreeAsync(SelectedFolder?.Path, keepStatus: true);
            return;
        }

        if (Inbox is not { } inbox)
        {
            return;
        }

        var count = await Task.Run(() => UnplacedInboxFiles(inbox.Path).Count);
        if (count != inbox.PhotoCount && !IsBusy)
        {
            inbox.PhotoCount = count;
            if (ReferenceEquals(SelectedFolder, inbox))
            {
                await LoadPhotosAsync(inbox);
            }
        }
    }

    /// <summary>The Inbox folder to show, or null with why not (null when there is nothing to say).</summary>
    private (string? Path, string? Note) ResolveInbox()
    {
        OnPropertyChanged(nameof(InboxFolderText));
        if (InboxFolderPath is not { Length: > 0 } folder)
        {
            return (null, null);
        }

        var inbox = PathUtil.Normalize(folder);
        if (PhotoFolders.FirstOrDefault(f => PathUtil.Comparer.Equals(inbox, PathUtil.Normalize(f))) is { } same)
        {
            return (null, $"The Inbox is not shown: its folder is the photo folder {same}. " +
                          "Choose another folder for the Inbox with + Add → Inbox….");
        }

        return Directory.Exists(inbox) ? (inbox, null) : (null, null); // nothing imported yet
    }

    /// <summary>
    /// The photos and videos in the Inbox and its subfolders, except the photo folders' (those inside the Inbox).
    /// Hidden and system folders and files, and symbolic links, are skipped, as in the tree.
    /// </summary>
    internal static List<FileInfo> ListInboxFiles(string inbox, IEnumerable<string> photoFolders, List<string>? problems)
    {
        var files = new List<FileInfo>();
        var excluded = photoFolders.Select(PathUtil.Normalize).ToHashSet(PathUtil.Comparer);
        var folders = new Stack<DirectoryInfo>();
        folders.Push(new DirectoryInfo(inbox));
        while (folders.Count > 0)
        {
            var folder = folders.Pop();
            try
            {
                foreach (var entry in folder.EnumerateFileSystemInfos())
                {
                    if (entry.LinkTarget is not null || entry.Attributes.HasFlag(FileAttributes.Hidden) ||
                        entry.Attributes.HasFlag(FileAttributes.System))
                    {
                        continue;
                    }

                    if (entry is DirectoryInfo subfolder)
                    {
                        if (!excluded.Contains(PathUtil.Normalize(subfolder.FullName)))
                        {
                            folders.Push(subfolder);
                        }
                    }
                    else if (entry is FileInfo file && MediaFormats.IsSupported(file.Name))
                    {
                        files.Add(file);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                problems?.Add($"{folder.FullName}: could not be read: {ex.Message}");
            }
        }

        return files;
    }

    /// <summary>After photos left the Inbox (moved or to the trash), moves the Inbox folders this emptied to the trash.</summary>
    private async Task TrashEmptiedInboxFoldersAsync(SortFolderViewModel source, IEnumerable<string> removedFiles)
    {
        if (!source.IsInbox)
        {
            return;
        }

        var folders = removedFiles.Select(Path.GetDirectoryName).OfType<string>().Distinct(PathUtil.Comparer).ToList();
        if (folders.Count == 0)
        {
            return;
        }

        try
        {
            foreach (var problem in await _sorter.MoveEmptiedFoldersToTrashAsync(source.Path, folders, [.. PhotoFolders]))
            {
                AddProblem(problem);
                var parts = problem.Split(" (folder): ", 2); // "Camera (folder): it is empty but …"
                _run?.Problem(InboxFoldersKept, parts.Length == 2 ? parts[0] : null, parts[^1]);
            }
        }
        catch (Exception ex)
        {
            AddProblem($"Emptied folders in the Inbox could not be moved to the trash: {ex.Message}");
            _run?.Problem(InboxFoldersKept, null, ex.Message);
        }
    }
}
