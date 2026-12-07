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

    private async Task ScanAndMarkCopiesAsync()
    {
        await _vm.ScanCommand.ExecuteAsync(null);
        _vm.SetMaster(_temp.PathOf("Pictures"), true);
        Assert.Equal(4, _vm.MarkedCount);
        _vm.ReviewDeletionCommand.Execute(null);
    }

    [Fact]
    public async Task The_window_is_locked_with_progress_while_files_go_to_the_trash()
    {
        await ScanAndMarkCopiesAsync();
        var seen = new List<(bool Overlay, bool Deleting, int Total)>();
        _trash.BeforeTrash = _ => seen.Add((_vm.IsOverlayVisible, _vm.IsDeleting, _vm.DeletionTotal));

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
        Assert.Equal(2, Directory.GetFiles(_temp.PathOf("Copies")).Length);
        Assert.Equal(4, Directory.GetFiles(_temp.PathOf("Pictures")).Length);
    }

    private sealed class NoPicker : IFolderPicker
    {
        public Task<FolderPickResult> PickFoldersAsync(string title, bool allowMultiple) => Task.FromResult(new FolderPickResult([], 0));
    }
}
