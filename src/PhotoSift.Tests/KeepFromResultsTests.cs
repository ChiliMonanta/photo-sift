using PhotoSift.Core;
using PhotoSift.Core.Caching;
using PhotoSift.Core.Deletion;
using PhotoSift.Core.GoogleDrive;
using PhotoSift.Core.Hashing;
using PhotoSift.Core.Scanning;
using PhotoSift.Core.Sources;
using PhotoSift.Desktop.Services;
using PhotoSift.Desktop.ViewModels;

namespace PhotoSift.Tests;

/// <summary>Right-clicking a file in the duplicate results: "Keep this copy" and "Keep everything in folder".</summary>
public sealed class KeepFromResultsTests : IDisposable
{
    private readonly TempFolder _temp = new();
    private readonly MainWindowViewModel _vm;

    public KeepFromResultsTests()
    {
        // Two photos, each with copies in Pictures/2024/Summer, Backup and Downloads.
        foreach (var (name, seed) in new[] { ("a.jpg", 1), ("b.jpg", 2) })
        {
            _temp.WriteImage($"Pictures/2024/Summer/{name}", seed);
            _temp.WriteImage($"Backup/{name}", seed);
            _temp.WriteImage($"Downloads/{name}", seed);
        }

        _temp.WriteImage("Pictures/2024/c.jpg", seed: 3);
        _temp.WriteImage("Downloads/c.jpg", seed: 3);

        var hasher = new Md5FileHasher();
        _vm = new MainWindowViewModel(
            new DuplicateScanner(hasher, NullHashCache.Instance),
            new SafeDeleter(hasher, new FakeTrashService()),
            new NoPicker(),
            new ThumbnailLoader());
        _vm.Folders.Add(PathUtil.Normalize(_temp.Root));
    }

    public void Dispose() => _temp.Dispose();

    private async Task ScanAsync()
    {
        await _vm.ScanCommand.ExecuteAsync(null);
        Assert.True(_vm.CurrentScan?.IsComplete);
        Assert.Equal(3, _vm.Groups.Count);
    }

    private FileEntryViewModel Entry(string relativePath) =>
        _vm.Groups.SelectMany(g => g.Files).Single(f => f.Path == _temp.PathOf(relativePath));

    private string[] Marked() => _vm.Groups.SelectMany(g => g.Files).Where(f => f.IsMarked)
        .Select(f => Path.GetRelativePath(_temp.Root, f.Path).Replace('\\', '/')).Order().ToArray();

    [Fact]
    public async Task Keep_this_copy_marks_the_other_copies_in_its_group_only()
    {
        await ScanAsync();

        _vm.KeepOnly(Entry("Backup/a.jpg"));

        Assert.Equal(["Downloads/a.jpg", "Pictures/2024/Summer/a.jpg"], Marked());
        Assert.Empty(_vm.MasterFolders);
        Assert.Equal($"Keeping a.jpg in {_temp.PathOf("Backup")}: 2 other copy(ies) of it marked for deletion.", _vm.StatusText);
    }

    [Fact]
    public async Task Keep_this_copy_unmarks_it_and_switches_which_copy_is_kept()
    {
        await ScanAsync();
        _vm.KeepOnly(Entry("Backup/a.jpg"));

        _vm.KeepOnly(Entry("Downloads/a.jpg"));

        Assert.Equal(["Backup/a.jpg", "Pictures/2024/Summer/a.jpg"], Marked());
    }

    [Fact]
    public async Task The_folder_choices_go_from_the_files_folder_up_to_the_scanned_folder()
    {
        await ScanAsync();

        var choices = _vm.KeepFolderChoices(Entry("Pictures/2024/Summer/a.jpg"));

        Assert.Equal(
            [_temp.PathOf("Pictures/2024/Summer"), _temp.PathOf("Pictures/2024"), _temp.PathOf("Pictures"), PathUtil.Normalize(_temp.Root)],
            choices.Select(c => c.Location));
        var scanned = Path.GetFileName(PathUtil.Normalize(_temp.Root));
        var sep = Path.DirectorySeparatorChar;
        Assert.Equal([$"{scanned}{sep}Pictures{sep}2024{sep}Summer", $"{scanned}{sep}Pictures{sep}2024", $"{scanned}{sep}Pictures", scanned],
            choices.Select(c => c.DisplayPath));
    }

    [Fact]
    public async Task Keep_everything_in_a_folder_adds_it_as_a_master_folder_and_marks_copies_elsewhere()
    {
        await ScanAsync();
        var pictures = _vm.KeepFolderChoices(Entry("Pictures/2024/Summer/a.jpg")).Single(c => c.Location == _temp.PathOf("Pictures"));

        _vm.KeepFolder(pictures);

        Assert.Equal([_temp.PathOf("Pictures")], _vm.MasterFolders);
        Assert.Equal(["Backup/a.jpg", "Backup/b.jpg", "Downloads/a.jpg", "Downloads/b.jpg", "Downloads/c.jpg"], Marked());
        Assert.True(Entry("Pictures/2024/c.jpg").IsInMasterFolder); // subfolders count

        _vm.KeepFolder(pictures); // again: no second entry
        Assert.Single(_vm.MasterFolders);
    }

    [Fact]
    public async Task A_copy_kept_with_Keep_this_copy_is_not_marked_by_a_master_folder_later()
    {
        await ScanAsync();
        _vm.KeepOnly(Entry("Backup/a.jpg"));

        _vm.KeepFolder(_vm.KeepFolderChoices(Entry("Pictures/2024/Summer/a.jpg"))[0]);

        Assert.False(Entry("Backup/a.jpg").IsMarked);
        Assert.True(Entry("Downloads/b.jpg").IsMarked);
        Assert.True(Entry("Backup/b.jpg").IsMarked);
    }

    [Fact]
    public async Task Clear_marks_forgets_the_kept_copies()
    {
        await ScanAsync();
        _vm.KeepOnly(Entry("Backup/a.jpg"));

        _vm.ClearMarksCommand.Execute(null);
        _vm.KeepFolder(_vm.KeepFolderChoices(Entry("Pictures/2024/Summer/a.jpg"))[0]);

        Assert.True(Entry("Backup/a.jpg").IsMarked);
    }

    [Fact]
    public async Task Drive_folders_are_offered_with_their_paths_up_to_the_scanned_Drive_folder()
    {
        var drive = new FakeDriveApi();
        var photos = drive.AddFolder("Photos");
        var phone = drive.AddFolder("Phone", photos);
        var md5 = new string('c', 32);
        drive.AddFile("x.jpg", phone, md5);
        drive.AddFile("y.jpg", photos, md5);
        var sources = new FileSources(
            new LocalFileSource(new Md5FileHasher(), trash: new FakeTrashService()),
            new GoogleDriveFileSource(new FakeDriveSession(drive)));
        var vm = new MainWindowViewModel(new DuplicateScanner(sources), new SafeDeleter(sources), new NoPicker(), new ThumbnailLoader());
        var account = drive.Account.PermissionId;
        vm.AddDriveFolder(DriveLocations.Folder(account, photos), "Google Drive: My Drive/Photos", asMaster: false);
        await vm.ScanCommand.ExecuteAsync(null);

        var entry = vm.Groups.Single().Files.Single(f => f.FileName == "x.jpg");
        var choices = vm.KeepFolderChoices(entry);

        Assert.Equal(["My Drive/Photos/Phone", "My Drive/Photos"], choices.Select(c => c.DisplayPath));
        Assert.Equal([DriveLocations.Folder(account, phone), DriveLocations.Folder(account, photos)], choices.Select(c => c.Location));

        vm.KeepFolder(choices[0]);
        Assert.Equal("Google Drive: My Drive/Photos/Phone", LocationLabels.Get(choices[0].Location));
        Assert.True(vm.Groups.Single().Files.Single(f => f.FileName == "y.jpg").IsMarked);
    }

    private sealed class NoPicker : IFolderPicker
    {
        public Task<FolderPickResult> PickFoldersAsync(string title, bool allowMultiple) =>
            Task.FromResult(new FolderPickResult([], 0));
    }
}
