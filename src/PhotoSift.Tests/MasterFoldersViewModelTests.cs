using PhotoSift.Core.Deletion;
using PhotoSift.Core.Hashing;
using PhotoSift.Core.Scanning;
using PhotoSift.Desktop.Services;
using PhotoSift.Desktop.ViewModels;

namespace PhotoSift.Tests;

public sealed class MasterFoldersViewModelTests : IDisposable
{
    private readonly TempFolder _temp = new();
    private readonly FakeFolderPicker _picker = new();
    private readonly MainWindowViewModel _vm;

    private readonly string _inPictures;
    private readonly string _inArchive;
    private readonly string _inDownloads;

    public MasterFoldersViewModelTests()
    {
        _inPictures = _temp.WriteImage("Pictures/a.jpg", seed: 1);
        _inArchive = _temp.WriteImage("Archive/a.jpg", seed: 1);
        _inDownloads = _temp.WriteImage("Downloads/a.jpg", seed: 1);

        var hasher = new Md5FileHasher();
        _vm = new MainWindowViewModel(
            new DuplicateScanner(hasher),
            new SafeDeleter(hasher, new FakeTrashService()),
            _picker,
            new ThumbnailLoader());
        _vm.Folders.Add(_temp.Root);
    }

    public void Dispose() => _temp.Dispose();

    private async Task ScanAsync()
    {
        await _vm.ScanCommand.ExecuteAsync(null);
        Assert.True(_vm.CurrentScan?.IsComplete);
    }

    // ★ on a folder: a folder not in the list yet is added to it first.
    private Task AddMastersAsync(params string[] relativeFolders)
    {
        foreach (var folder in relativeFolders)
        {
            _vm.SetMaster(_temp.PathOf(folder), true);
        }

        return Task.CompletedTask;
    }

    private ScanFolderRow Row(string relativeFolder) => _vm.FolderRows.Single(r => r.Location == _temp.PathOf(relativeFolder));

    private FileEntryViewModel Entry(string path) =>
        _vm.Groups.SelectMany(g => g.Files).Single(f => f.Path == path);

    [Fact]
    public async Task The_confirm_button_is_enabled_after_the_first_scan()
    {
        // The window's "Move to trash" button asks once at start-up (no scan yet: off) and then only
        // when told that the answer may have changed.
        var confirm = _vm.ConfirmDeletionCommand;
        Assert.False(confirm.CanExecute(null));
        var lastAnswer = false;
        confirm.CanExecuteChanged += (_, _) => lastAnswer = confirm.CanExecute(null);

        await ScanAsync();
        await AddMastersAsync("Pictures");
        _vm.ReviewDeletionCommand.Execute(null);

        Assert.True(_vm.IsConfirmingDeletion);
        Assert.True(lastAnswer);
    }

    [Fact]
    public async Task A_master_folder_is_in_the_list_of_folders_to_scan_and_is_scanned()
    {
        _vm.Folders.Clear();
        _vm.Folders.Add(_temp.PathOf("Downloads"));
        await AddMastersAsync("Pictures");

        Assert.Equal([_temp.PathOf("Downloads"), _temp.PathOf("Pictures")], _vm.Folders);
        Assert.Equal([false, true], _vm.FolderRows.Select(r => r.IsMaster));
        await ScanAsync();

        Assert.Equal([_inDownloads, _inPictures], _vm.Groups.Single().Files.Select(f => f.Path).Order());
        Assert.True(Entry(_inDownloads).IsMarked);
        Assert.False(Entry(_inPictures).IsMarked);
    }

    [Fact]
    public async Task A_folder_removed_from_the_list_is_no_longer_a_master_folder()
    {
        await ScanAsync();
        await AddMastersAsync("Pictures");
        Assert.True(Entry(_inArchive).IsMarked);

        _vm.RemoveFolderCommand.Execute(Row("Pictures"));

        Assert.Empty(_vm.MasterFolders);
        Assert.Equal([_temp.Root], _vm.Folders);
        Assert.False(Entry(_inArchive).IsMarked);
    }

    [Fact]
    public async Task Select_none_unmarks_everything_and_select_by_master_folders_marks_again()
    {
        await ScanAsync();
        await AddMastersAsync("Pictures");
        Assert.Equal(2, _vm.MarkedCount);

        _vm.SelectNoneCommand.Execute(null);
        Assert.Equal(0, _vm.MarkedCount);

        _vm.ApplyMasterFoldersCommand.Execute(null);
        Assert.True(Entry(_inArchive).IsMarked);
        Assert.True(Entry(_inDownloads).IsMarked);
        Assert.False(Entry(_inPictures).IsMarked);
    }

    [Fact]
    public async Task Copies_in_every_master_folder_are_kept()
    {
        await ScanAsync();
        await AddMastersAsync("Pictures", "Archive");

        Assert.Equal(2, _vm.MasterFolders.Count);
        Assert.False(Entry(_inPictures).IsMarked);
        Assert.False(Entry(_inArchive).IsMarked);
        Assert.True(Entry(_inDownloads).IsMarked);
        Assert.True(Entry(_inPictures).IsInMasterFolder);
        Assert.True(Entry(_inArchive).IsInMasterFolder);
        Assert.False(Entry(_inDownloads).IsInMasterFolder);
    }

    [Fact]
    public async Task Adding_a_master_folder_unmarks_copies_the_rule_marked_before()
    {
        await ScanAsync();
        await AddMastersAsync("Pictures");
        Assert.True(Entry(_inArchive).IsMarked);

        await AddMastersAsync("Archive");

        Assert.False(Entry(_inArchive).IsMarked);
        Assert.True(Entry(_inDownloads).IsMarked);
        Assert.Equal(1, _vm.MarkedCount);
    }

    [Fact]
    public async Task Removing_a_master_folder_reapplies_the_rule()
    {
        await ScanAsync();
        await AddMastersAsync("Pictures", "Archive");

        _vm.ToggleMasterCommand.Execute(Row("Archive"));

        Assert.Equal([_temp.PathOf("Pictures")], _vm.MasterFolders);
        Assert.Contains(_temp.PathOf("Archive"), _vm.Folders); // still scanned
        Assert.False(Entry(_inPictures).IsMarked);
        Assert.True(Entry(_inArchive).IsMarked);
        Assert.True(Entry(_inDownloads).IsMarked);
    }

    [Fact]
    public async Task Unstarring_the_last_master_folder_removes_rule_marks_but_keeps_manual_marks()
    {
        _temp.WriteImage("Phone/b.jpg", seed: 2);
        var manual = _temp.WriteImage("Downloads/b.jpg", seed: 2);
        await ScanAsync();

        Entry(manual).IsMarked = true;
        await AddMastersAsync("Pictures");
        Assert.Equal(3, _vm.MarkedCount);

        _vm.ToggleMasterCommand.Execute(Row("Pictures"));

        Assert.Empty(_vm.MasterFolders);
        Assert.False(Entry(_inArchive).IsMarked);
        Assert.False(Entry(_inDownloads).IsMarked);
        Assert.True(Entry(manual).IsMarked);
        Assert.Equal(1, _vm.MarkedCount);
    }

    [Fact]
    public async Task Master_folders_added_before_scan_are_applied_after_scan()
    {
        await AddMastersAsync("Pictures", "Archive");
        await AddMastersAsync("Pictures");
        Assert.Equal(2, _vm.MasterFolders.Count);

        await ScanAsync();

        Assert.True(Entry(_inDownloads).IsMarked);
        Assert.False(Entry(_inPictures).IsMarked);
        Assert.False(Entry(_inArchive).IsMarked);
    }

    [Fact]
    public async Task Sample_photos_match_the_documented_master_folder_results()
    {
        // Uses a temporary copy of the generated images in samples/test-photos (see its README).
        CopyDirectory(FindSamplesFolder(), _temp.PathOf("samples"));
        _vm.Folders.Clear();
        _vm.Folders.Add(_temp.PathOf("samples"));
        await ScanAsync();

        await AddMastersAsync("samples/Pictures");
        Assert.Equal(
            ["Downloads/IMG_4021.jpg", "Phone backup/DCIM/PXL_20240712.jpg", "Phone backup/DCIM/mountain.png", "Phone backup/DCIM/sunset (1).jpg"],
            MarkedRelativePaths());

        await AddMastersAsync("samples/Downloads");
        Assert.Equal(
            ["Phone backup/DCIM/IMG_0001.heic", "Phone backup/DCIM/PXL_20240712.jpg", "Phone backup/DCIM/forest-copy.jpg",
             "Phone backup/DCIM/mountain.png", "Phone backup/DCIM/sunset (1).jpg"],
            MarkedRelativePaths());

        _vm.ToggleMasterCommand.Execute(Row("samples/Downloads"));
        Assert.Equal(4, _vm.MarkedCount);
    }

    private List<string> MarkedRelativePaths() =>
        _vm.Groups.SelectMany(g => g.Files)
            .Where(f => f.IsMarked)
            .Select(f => Path.GetRelativePath(_temp.PathOf("samples"), f.Path).Replace('\\', '/'))
            .Order(StringComparer.Ordinal)
            .ToList();

    private static string FindSamplesFolder()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "samples", "test-photos");
            if (Directory.Exists(candidate))
            {
                return candidate;
            }
        }

        throw new DirectoryNotFoundException("samples/test-photos was not found above the test output folder.");
    }

    private static void CopyDirectory(string source, string destination)
    {
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(destination, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target);
        }
    }

    private sealed class FakeFolderPicker : IFolderPicker
    {
        public IReadOnlyList<string> Next { get; set; } = [];

        public Task<FolderPickResult> PickFoldersAsync(string title, bool allowMultiple) =>
            Task.FromResult(new FolderPickResult(Next, NonLocalCount: 0));
    }
}
