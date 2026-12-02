using PhotoSift.Core;
using PhotoSift.Core.Sorting;
using PhotoSift.Desktop.Services;
using PhotoSift.Desktop.ViewModels;

namespace PhotoSift.Tests;

/// <summary>The info bar in Sort photos: details of the focused photo, or a summary of the selection.</summary>
public sealed class SortInfoTests : IDisposable
{
    private readonly TempFolder _temp = new();
    private readonly Picker _picker = new();
    private readonly Settings _settings = new();
    private readonly List<Uri> _opened = [];
    private bool _linkOpens = true;

    public SortInfoTests()
    {
        var gps = MediaMetadataTests.Exif.Gps('N', 59, 19, 45.48, 'E', 18, 4, 6.96);
        var camera = new[] { MediaMetadataTests.Exif.Ascii(0x010F, "Google"), MediaMetadataTests.Exif.Ascii(0x0110, "Pixel 8") };
        _temp.WriteBytes("Photos/Inbox/A_trip.jpg", MediaMetadataTests.Jpeg(
            MediaMetadataTests.Exif.Build(true, MediaMetadataTests.Exif.Taken("2025:06:12 14:03:22", "+02:00"), gps, camera), frame: (4032, 3024)));
        _temp.WriteBytes("Photos/Inbox/B_later.jpg", MediaMetadataTests.Jpeg(
            MediaMetadataTests.Exif.Build(true, MediaMetadataTests.Exif.Taken("2025:06:14 09:00:00", null), gps: null), frame: (640, 480)));
        _temp.WriteImage("Photos/Inbox/IMG_20200101_101010.jpg", seed: 1);
        _temp.WriteImage("Photos/Inbox/scan.jpg", seed: 2);
        File.SetLastWriteTimeUtc(_temp.PathOf("Photos/Inbox/scan.jpg"), new DateTime(2021, 5, 6, 7, 8, 9, DateTimeKind.Utc));
    }

    public void Dispose() => _temp.Dispose();

    [Fact]
    public async Task A_photo_shows_its_size_date_camera_and_place_with_a_map_link()
    {
        var vm = await OpenAsync();

        vm.ClickPhoto(Photo(vm, "A_trip.jpg"), ctrl: false, shift: false);
        await WaitForInfoAsync(vm);

        Assert.Matches(@"^A_trip\.jpg · \d+ B · 4032×3024 · Taken 12 Jun 2025 14:03 \(UTC\+02:00\) · Google Pixel 8 · 59\.3293° N, 18\.0686° E$", vm.InfoText);
        Assert.True(vm.HasMap);

        await vm.OpenMapCommand.ExecuteAsync(null);
        var uri = Assert.Single(_opened);
        Assert.StartsWith("https://www.openstreetmap.org/?mlat=59.3293", uri.ToString());
    }

    [Fact]
    public async Task Without_metadata_the_date_comes_from_the_name_or_the_modified_date()
    {
        var vm = await OpenAsync();

        vm.ClickPhoto(Photo(vm, "IMG_20200101_101010.jpg"), ctrl: false, shift: false);
        await WaitForInfoAsync(vm);
        Assert.EndsWith("Taken 1 Jan 2020 10:10 (from the file name)", vm.InfoText);
        Assert.False(vm.HasMap);

        vm.ClickPhoto(Photo(vm, "scan.jpg"), ctrl: false, shift: false);
        await WaitForInfoAsync(vm);
        Assert.Contains("Modified ", vm.InfoText);
        Assert.EndsWith("(when it was taken is unknown)", vm.InfoText);
    }

    [Fact]
    public async Task Several_selected_photos_show_their_count_size_and_dates()
    {
        var vm = await OpenAsync();

        vm.SelectAllCommand.Execute(null);
        await WaitForInfoAsync(vm);

        Assert.Matches(@"^4 selected · [\d.,]+ KB · Taken 1 Jan 2020 – 14 Jun 2025 · 1 without a known date$", vm.InfoText);
        Assert.False(vm.HasMap);
    }

    [Fact]
    public async Task The_info_bar_can_be_turned_off_and_stays_off()
    {
        var vm = await OpenAsync();
        Assert.True(vm.IsInfoBarVisible);

        vm.ShowInfo = false;
        Assert.False(vm.IsInfoBarVisible);

        var again = new SortViewModel(new PhotoSorter(), _picker, new ThumbnailLoader(), _settings);
        Assert.False(again.ShowInfo);
    }

    [Fact]
    public async Task A_photo_that_cannot_be_read_says_why()
    {
        var vm = await OpenAsync();
        var photo = Photo(vm, "B_later.jpg");
        File.Delete(photo.Path);

        vm.ClickPhoto(photo, ctrl: false, shift: false);
        await WaitForInfoAsync(vm);

        Assert.Contains("Details could not be read:", vm.InfoText);
    }

    [Fact]
    public async Task A_map_that_cannot_be_opened_is_reported()
    {
        var vm = await OpenAsync();
        _linkOpens = false;
        vm.ClickPhoto(Photo(vm, "A_trip.jpg"), ctrl: false, shift: false);
        await WaitForInfoAsync(vm);

        await vm.OpenMapCommand.ExecuteAsync(null);

        Assert.Equal("The map could not be opened in the web browser.", vm.StatusText);
    }

    [Fact]
    public async Task Without_a_selection_the_bar_says_what_to_do()
    {
        var vm = await OpenAsync();

        Assert.Equal("Select a photo to see its size, when and where it was taken, and its camera.", vm.InfoText);
    }

    [Theory]
    [InlineData("2025-06-12 10:00", "2025-06-12 18:00", "12 Jun 2025")]
    [InlineData("2025-06-12 10:00", "2025-06-14 09:00", "12–14 Jun 2025")]
    [InlineData("2025-05-28 10:00", "2025-06-03 09:00", "28 May – 3 Jun 2025")]
    [InlineData("2024-12-28 10:00", "2025-01-03 09:00", "28 Dec 2024 – 3 Jan 2025")]
    public void Date_ranges_are_short(string first, string last, string expected)
    {
        var culture = System.Globalization.CultureInfo.InvariantCulture;
        Assert.Equal(expected, SortViewModel.DateRange(DateTime.Parse(first, culture), DateTime.Parse(last, culture)));
    }

    private async Task<SortViewModel> OpenAsync()
    {
        var vm = new SortViewModel(new PhotoSorter(), _picker, new ThumbnailLoader(), _settings, uri =>
        {
            _opened.Add(uri);
            return Task.FromResult(_linkOpens);
        });
        _picker.Next = [_temp.PathOf("Photos")];
        await vm.ChangeLibraryCommand.ExecuteAsync(null);
        var inbox = vm.AllFolders.Single(f => f.DisplayPath == "Photos/Inbox");
        vm.SelectedFolder = inbox;
        for (var i = 0; i < 100 && vm.Photos.Count != inbox.PhotoCount; i++)
        {
            await Task.Delay(10);
        }

        return vm;
    }

    private static SortPhotoViewModel Photo(SortViewModel vm, string name) => vm.Photos.Single(p => p.FileName == name);

    private static async Task WaitForInfoAsync(SortViewModel vm)
    {
        for (var i = 0; i < 200 && vm.InfoText.Contains("Reading", StringComparison.Ordinal); i++)
        {
            await Task.Delay(10);
        }

        await Task.Delay(20); // let a just-finished read update the bar
    }

    private sealed class Picker : IFolderPicker
    {
        public IReadOnlyList<string> Next { get; set; } = [];

        public Task<FolderPickResult> PickFoldersAsync(string title, bool allowMultiple) =>
            Task.FromResult(new FolderPickResult(Next, 0));
    }

    private sealed class Settings : ISettingsStore
    {
        public Dictionary<string, string> Values { get; } = [];

        public string? GetSetting(string key) => Values.GetValueOrDefault(key);

        public void SetSetting(string key, string value) => Values[key] = value;
    }
}
