using PhotoSift.Core.Deletion;
using PhotoSift.Core.Hashing;
using PhotoSift.Core.Scanning;
using PhotoSift.Desktop.Services;
using PhotoSift.Desktop.ViewModels;

namespace PhotoSift.Tests;

/// <summary>Moving duplicates to the trash in Find duplicates: progress over a locked window, and Cancel.</summary>
public sealed class DeletionProgressTests : IDisposable
{
    private readonly TempFolder _temp = new();
    private readonly FakeTrashService _trash = new();
    private readonly MainWindowViewModel _vm;

    public DeletionProgressTests()
    {
        for (var i = 0; i < 4; i++)
        {
            _temp.WriteImage($"Pictures/{i}.jpg", seed: i);
            _temp.WriteImage($"Copies/{i}.jpg", seed: i);
        }

        var hasher = new Md5FileHasher();
        _vm = new MainWindowViewModel(new DuplicateScanner(hasher), new SafeDeleter(hasher, _trash), new NoPicker(), new ThumbnailLoader());
        _vm.Folders.Add(_temp.Root);
    }

    public void Dispose() => _temp.Dispose();

    private async Task ScanAndMarkCopiesAsync(int markedCopies = 4)
    {
        await _vm.ScanCommand.ExecuteAsync(null);
        _vm.SetMaster(_temp.PathOf("Pictures"), true);
        Assert.Equal(markedCopies, _vm.MarkedCount);
        _vm.ReviewDeletionCommand.Execute(null);
    }

    [Fact]
    public async Task The_window_is_locked_with_progress_while_files_go_to_the_trash()
    {
        await ScanAndMarkCopiesAsync();
        var seen = new List<(bool Overlay, bool Deleting, int Total)>();
        _trash.BeforeTrash = path =>
        {
            if (File.Exists(path))
            {
                seen.Add((_vm.IsOverlayVisible, _vm.IsDeleting, _vm.DeletionTotal));
            }
        };

        await _vm.ConfirmDeletionCommand.ExecuteAsync(null);

        Assert.Equal(4, seen.Count);
        Assert.All(seen, s => Assert.Equal((true, true, 4), s));
        Assert.False(_vm.IsDeleting);
        Assert.True(_vm.IsShowingDeletionReport);
        Assert.StartsWith("4 moved to trash", _vm.DeletionReportSummary);
    }

    [Fact]
    public async Task Cancel_stops_after_the_file_being_handled_and_says_so()
    {
        await ScanAndMarkCopiesAsync();
        _trash.BeforeTrash = _ =>
        {
            if (_trash.Trashed.Count == 1)
            {
                _vm.ConfirmDeletionCancelCommand.Execute(null);
            }
        };

        await _vm.ConfirmDeletionCommand.ExecuteAsync(null);

        Assert.Equal(2, _trash.Trashed.Count); // the second was being handled when Cancel was clicked
        Assert.StartsWith("Canceled: 2 moved to trash, 2 skipped", _vm.DeletionReportSummary);
        var skipped = Assert.Single(_vm.DeletionReportProblems); // by kind, not file by file
        Assert.Equal("2 file(s) were skipped and left where they are", skipped.Title);
        Assert.StartsWith("Why: ", skipped.Why);
        Assert.Contains("Moved to trash: ", _vm.DeletionReportLog); // Copy log: every file
        Assert.Equal(2, Directory.GetFiles(_temp.PathOf("Copies")).Length);
        Assert.Equal(4, Directory.GetFiles(_temp.PathOf("Pictures")).Length);
    }

    [Fact]
    public async Task Folders_left_empty_go_to_the_trash_but_not_scanned_or_master_folders_or_ones_with_other_files()
    {
        _temp.WriteImage("Copies/Trip/a.jpg", seed: 10);
        _temp.WriteImage("Pictures/Trip/a.jpg", seed: 10);
        _temp.WriteImage("Copies/Notes/b.jpg", seed: 11);
        _temp.WriteImage("Pictures/b.jpg", seed: 11);
        _temp.WriteBytes("Copies/Notes/notes.txt", [1]);
        _temp.WriteBytes("Copies/Trip/Thumbs.db", [1]); // the OS's own file does not keep a folder
        await ScanAndMarkCopiesAsync(markedCopies: 6);

        await _vm.ConfirmDeletionCommand.ExecuteAsync(null);

        Assert.False(Directory.Exists(_temp.PathOf("Copies/Trip")));
        Assert.True(Directory.Exists(_temp.PathOf("Copies/Notes"))); // still holds notes.txt
        Assert.Equal(["Notes"], Directory.GetDirectories(_temp.PathOf("Copies")).Select(Path.GetFileName));
        Assert.Empty(Directory.GetFiles(_temp.PathOf("Copies")));
        Assert.True(Directory.Exists(_temp.PathOf("Pictures/Trip"))); // in the master folder: nothing was deleted there
        Assert.Contains("folder(s) left empty were moved to the trash too", _vm.DeletionReportSummary);
    }

    [Fact]
    public async Task A_scanned_folder_left_empty_stays()
    {
        _vm.Folders.Clear();
        _vm.Folders.Add(_temp.PathOf("Pictures"));
        _vm.Folders.Add(_temp.PathOf("Copies"));
        await ScanAndMarkCopiesAsync();

        await _vm.ConfirmDeletionCommand.ExecuteAsync(null);

        Assert.Equal(4, _trash.Trashed.Count); // the photos only
        Assert.True(Directory.Exists(_temp.PathOf("Copies")));
        Assert.Empty(Directory.GetFileSystemEntries(_temp.PathOf("Copies")));
    }

    private sealed class NoPicker : IFolderPicker
    {
        public Task<FolderPickResult> PickFoldersAsync(string title, bool allowMultiple) => Task.FromResult(new FolderPickResult([], 0));
    }
}
