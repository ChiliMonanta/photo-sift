using System.Text.Json;
using Avalonia;
using PhotoSift.Core;
using PhotoSift.Core.Deletion;
using PhotoSift.Core.GoogleDrive;
using PhotoSift.Core.Hashing;
using PhotoSift.Core.Scanning;
using PhotoSift.Core.Sorting;
using PhotoSift.Desktop.Services;
using PhotoSift.Desktop.ViewModels;

namespace PhotoSift.Tests;

/// <summary>
/// What PhotoSift remembers when it is closed: the folders to scan and the master folders, the open tab,
/// where the user was in Sort photos, and the window's size and position.
/// </summary>
public sealed class RememberedStateTests : IDisposable
{
    private readonly TempFolder _temp = new();
    private readonly Settings _settings = new();

    public void Dispose() => _temp.Dispose();

    private MainWindowViewModel NewWindow(SortViewModel? sort = null)
    {
        var hasher = new Md5FileHasher();
        return new MainWindowViewModel(
            new DuplicateScanner(hasher),
            new SafeDeleter(hasher, new FakeTrashService()),
            new NoFolderPicker(),
            new ThumbnailLoader(),
            sort: sort,
            settings: _settings);
    }

    // ---- Find duplicates: folders to scan and master folders ----------------------------------------

    [Fact]
    public void Folders_to_scan_and_master_folders_are_there_after_a_restart()
    {
        var pictures = _temp.PathOf("Pictures");
        var archive = _temp.PathOf("Archive");
        var vm = NewWindow();
        vm.Folders.Add(pictures);
        vm.Folders.Add(archive);
        vm.MasterFolders.Add(archive);

        var again = NewWindow();

        Assert.Equal([pictures, archive], again.Folders);
        Assert.Equal([archive], again.MasterFolders);
    }

    [Fact]
    public void A_removed_folder_stays_removed_after_a_restart()
    {
        var pictures = _temp.PathOf("Pictures");
        var archive = _temp.PathOf("Archive");
        var vm = NewWindow();
        vm.Folders.Add(pictures);
        vm.Folders.Add(archive);
        vm.MasterFolders.Add(archive);
        vm.RemoveFolderCommand.Execute(vm.FolderRows.Single(r => r.Location == pictures));
        vm.ToggleMasterCommand.Execute(vm.FolderRows.Single(r => r.Location == archive));

        var again = NewWindow();

        Assert.Equal([archive], again.Folders);
        Assert.Empty(again.MasterFolders);
    }

    [Fact]
    public void A_master_folder_saved_outside_the_folders_to_scan_is_added_to_them()
    {
        var pictures = _temp.PathOf("Pictures");
        var archive = _temp.PathOf("Archive");
        _settings.Values["duplicates.folders"] = JsonSerializer.Serialize(new[] { new { Location = pictures } });
        _settings.Values["duplicates.masterFolders"] = JsonSerializer.Serialize(new[] { new { Location = archive } });

        var vm = NewWindow();

        Assert.Equal([pictures, archive], vm.Folders);
        Assert.Equal([false, true], vm.FolderRows.Select(r => r.IsMaster));
        Assert.Equal([pictures, archive], NewWindow().Folders); // saved
    }

    [Fact]
    public void A_Google_Drive_folder_is_shown_with_its_path_after_a_restart()
    {
        // A location no other test registers, so the label must come from the settings.
        var location = DriveLocations.Folder("remembered-account", Guid.NewGuid().ToString("N"));
        _settings.Values["duplicates.folders"] =
            $$"""[{"Location":"{{location}}","Label":"Google Drive: My Drive/Photos"}]""";

        var vm = NewWindow();

        Assert.Equal([location], vm.Folders);
        Assert.Equal("Google Drive: My Drive/Photos", LocationLabels.Get(location));
    }

    [Fact]
    public void A_Google_Drive_folder_is_saved_with_its_label()
    {
        var location = DriveLocations.Folder("remembered-account", Guid.NewGuid().ToString("N"));
        var vm = NewWindow();
        vm.AddDriveFolder(location, "Google Drive: My Drive/Trips", asMaster: true);

        Assert.Contains("Google Drive: My Drive/Trips", _settings.Values["duplicates.masterFolders"]);
        Assert.Equal([location], NewWindow().MasterFolders);
    }

    [Fact]
    public async Task A_remembered_folder_that_is_gone_is_kept_and_the_scan_says_why()
    {
        var gone = _temp.PathOf("Gone");
        _settings.Values["duplicates.folders"] = System.Text.Json.JsonSerializer.Serialize(new[] { new { Location = gone } });
        var vm = NewWindow();
        Assert.Equal([gone], vm.Folders);

        await vm.ScanCommand.ExecuteAsync(null);

        Assert.False(vm.CurrentScan?.IsComplete);
        Assert.Contains(vm.Issues, issue => issue.Contains(gone, StringComparison.Ordinal));
    }

    [Fact]
    public void A_damaged_setting_starts_with_empty_lists()
    {
        _settings.Values["duplicates.folders"] = "not json";
        _settings.Values["duplicates.masterFolders"] = "{\"no\": \"array\"}";

        var vm = NewWindow();

        Assert.Empty(vm.Folders);
        Assert.Empty(vm.MasterFolders);
    }

    [Fact]
    public async Task Scan_results_and_marks_are_not_remembered()
    {
        _temp.WriteImage("Pictures/a.jpg", seed: 1);
        _temp.WriteImage("Archive/a.jpg", seed: 1);
        var vm = NewWindow();
        vm.Folders.Add(_temp.Root);
        await vm.ScanCommand.ExecuteAsync(null);
        vm.Groups.Single().Files[0].IsMarked = true;

        var again = NewWindow();

        Assert.Equal([_temp.Root], again.Folders);
        Assert.Empty(again.Groups);
        Assert.Null(again.CurrentScan);
    }

    // ---- The open tab -----------------------------------------------------------------------------------

    [Fact]
    public void The_open_tab_is_opened_again_after_a_restart()
    {
        var vm = NewWindow(NewSort());
        vm.SelectedTabIndex = 2; // Sort photos

        Assert.Equal("sort", _settings.Values["window.tab"]);
        Assert.Equal(2, NewWindow(NewSort()).SelectedTabIndex);
    }

    [Fact]
    public void A_remembered_tab_that_is_not_shown_now_opens_Find_duplicates()
    {
        _settings.Values["window.tab"] = "sort";

        Assert.Equal(1, NewWindow(sort: null).SelectedTabIndex); // no Sort photos tab, no phone import
    }

    // ---- Sort photos: the selected folder and the open folders ----------------------------------------

    private SortViewModel NewSort() => new(new PhotoSorter(), new NoFolderPicker(), new ThumbnailLoader(), _settings);

    private async Task<SortViewModel> OpenSortAsync()
    {
        _settings.Values["sort.library"] = _temp.PathOf("Photos");
        var sort = NewSort();
        await sort.InitializeAsync();
        return sort;
    }

    private static SortFolderViewModel SortFolder(SortViewModel vm, string name) =>
        vm.AllFolders.Single(f => f.Name == name);

    [Fact]
    public async Task Sort_photos_opens_the_folder_and_the_open_folders_of_the_last_run()
    {
        Directory.CreateDirectory(_temp.PathOf("Photos/2024/Summer"));
        Directory.CreateDirectory(_temp.PathOf("Photos/2025/Winter"));
        Directory.CreateDirectory(_temp.PathOf("Photos/Kids"));
        var vm = await OpenSortAsync();
        SortFolder(vm, "2024").IsExpanded = true;
        vm.SelectedFolder = SortFolder(vm, "Summer");
        SortFolder(vm, "2025").IsExpanded = true; // opened after the last selection: saved when the app closes
        vm.RememberView();

        var again = await OpenSortAsync();

        Assert.Equal(_temp.PathOf("Photos/2024/Summer"), again.SelectedFolder?.Path);
        Assert.True(SortFolder(again, "2024").IsExpanded);
        Assert.True(SortFolder(again, "2025").IsExpanded);
        Assert.False(SortFolder(again, "Kids").IsExpanded);
    }

    [Fact]
    public async Task A_remembered_folder_that_is_gone_selects_the_photo_folder()
    {
        Directory.CreateDirectory(_temp.PathOf("Photos/Old"));
        var vm = await OpenSortAsync();
        vm.SelectedFolder = SortFolder(vm, "Old");
        Directory.Delete(_temp.PathOf("Photos/Old"));

        var again = await OpenSortAsync();

        Assert.Equal(_temp.PathOf("Photos"), again.SelectedFolder?.Path);
    }

    [Fact]
    public async Task A_remembered_path_outside_the_photo_folder_is_not_used()
    {
        Directory.CreateDirectory(_temp.PathOf("Photos/Kids"));
        Directory.CreateDirectory(_temp.PathOf("Elsewhere"));
        _settings.Values["sort.view:" + _temp.PathOf("Photos")] = """{"Selected":"..\\..\\Elsewhere","Expanded":["../Elsewhere"]}""";

        var vm = await OpenSortAsync();

        Assert.Equal(_temp.PathOf("Photos"), vm.SelectedFolder?.Path);
    }

    [Fact]
    public async Task A_damaged_Sort_photos_setting_opens_the_photo_folder()
    {
        Directory.CreateDirectory(_temp.PathOf("Photos/Kids"));
        _settings.Values["sort.view:" + _temp.PathOf("Photos")] = "{";

        var vm = await OpenSortAsync();

        Assert.Equal(_temp.PathOf("Photos"), vm.SelectedFolder?.Path);
    }

    // ---- The window's size and position -----------------------------------------------------------------

    private static readonly (PixelRect, double)[] OneScreen = [(new PixelRect(0, 0, 1920, 1040), 1.0)];

    [Fact]
    public void The_window_placement_is_saved_and_read_back()
    {
        var placement = new WindowPlacement(-1800, 120, 1234.5, 800, Maximized: true);

        Assert.Equal(placement, WindowPlacement.Parse(placement.ToString()));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("1;2;3")]
    [InlineData("a;2;300;400;normal")]
    [InlineData("1;2;0;400;normal")]
    [InlineData("1;2;300;400;huge")]
    public void A_damaged_window_placement_is_ignored(string? text) => Assert.Null(WindowPlacement.Parse(text));

    [Fact]
    public void A_window_on_a_screen_keeps_its_position()
    {
        var placement = new WindowPlacement(100, 50, 1100, 760, Maximized: false);

        Assert.Equal(new PixelRect(0, 0, 1920, 1040), placement.FindScreen(OneScreen));
    }

    [Fact]
    public void A_window_on_a_monitor_that_was_removed_does_not_keep_its_position()
    {
        // Saved on a second monitor to the left, which is no longer connected.
        var placement = new WindowPlacement(-1500, 100, 1100, 760, Maximized: false);

        Assert.Null(placement.FindScreen(OneScreen));
    }

    [Fact]
    public void A_window_whose_title_bar_is_almost_off_screen_does_not_keep_its_position()
    {
        Assert.Null(new WindowPlacement(1900, 100, 1100, 760, Maximized: false).FindScreen(OneScreen));
        Assert.Null(new WindowPlacement(100, 1030, 1100, 760, Maximized: false).FindScreen(OneScreen));
    }

    [Fact]
    public void A_window_on_the_second_screen_keeps_its_position_there()
    {
        var second = new PixelRect(1920, 0, 2560, 1400);
        var placement = new WindowPlacement(2000, 100, 1100, 760, Maximized: false);

        Assert.Equal(second, placement.FindScreen([.. OneScreen, (second, 1.5)]));
    }

    [Fact]
    public void A_window_larger_than_the_screen_is_made_to_fit()
    {
        var placement = new WindowPlacement(0, 0, 2400, 1600, Maximized: false);

        Assert.Equal((1280, 693.33), Round(placement.FitTo(new PixelRect(0, 0, 1920, 1040), 1.5)));
        Assert.Equal((1100, 760), new WindowPlacement(0, 0, 1100, 760, false).FitTo(new PixelRect(0, 0, 1920, 1040), 1.0));
    }

    private static (double, double) Round((double Width, double Height) size) => (Math.Round(size.Width, 2), Math.Round(size.Height, 2));

    private sealed class NoFolderPicker : IFolderPicker
    {
        public Task<FolderPickResult> PickFoldersAsync(string title, bool allowMultiple) =>
            Task.FromResult(new FolderPickResult([], 0));
    }

    private sealed class Settings : ISettingsStore
    {
        public Dictionary<string, string> Values { get; } = [];

        public string? GetSetting(string key) => Values.GetValueOrDefault(key);

        public void SetSetting(string key, string value) => Values[key] = value;
    }
}
