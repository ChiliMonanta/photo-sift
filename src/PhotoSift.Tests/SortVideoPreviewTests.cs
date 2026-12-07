using System.Collections.Concurrent;
using Avalonia.Media.Imaging;
using PhotoSift.Core;
using PhotoSift.Core.Sorting;
using PhotoSift.Desktop.Services;
using PhotoSift.Desktop.ViewModels;

namespace PhotoSift.Tests;

/// <summary>Previews of videos (from the operating system) and opening files in the system's app, in Sort photos.</summary>
public sealed class SortVideoPreviewTests : IDisposable
{
    private readonly TempFolder _temp = new();
    private readonly FakeSystemThumbnails _system = new();
    private readonly FakeLauncher _launcher = new();
    private SortViewModel _vm = null!;

    public SortVideoPreviewTests()
    {
        _temp.WriteImage("Photos/Inbox/A.jpg", seed: 1);
        _temp.WriteImage("Photos/Inbox/B.mp4", seed: 2);
        _temp.WriteImage("Photos/Inbox/C.heic", seed: 3);
    }

    public void Dispose() => _temp.Dispose();

    private async Task OpenAsync(ISystemThumbnails? system)
    {
        var picker = new Picker { Next = [_temp.PathOf("Photos")] };
        _vm = new SortViewModel(new PhotoSorter(), picker, new ThumbnailLoader(system: system), new Settings(), launcher: _launcher);
        await _vm.AddPhotoFolderCommand.ExecuteAsync(null);
        _vm.SelectedFolder = _vm.AllFolders.Single(f => f.Name == "Inbox");
        for (var i = 0; i < 100 && _vm.Photos.Count < 3; i++)
        {
            await Task.Delay(10);
        }

        Assert.Equal(3, _vm.Photos.Count);
    }

    private SortPhotoViewModel Photo(string name) => _vm.Photos.Single(p => p.FileName == name);

    private static async Task<string> StatusAsync(SortPhotoViewModel photo)
    {
        _ = photo.Thumbnail; // starts loading, as when the tile is shown
        for (var i = 0; i < 200 && photo.ThumbnailStatus == "Loading…"; i++)
        {
            await Task.Delay(10);
        }

        return photo.ThumbnailStatus;
    }

    [UiFact]
    public async Task Videos_and_formats_PhotoSift_cannot_decode_ask_the_system_for_a_preview()
    {
        await OpenAsync(_system);

        Assert.True(Photo("B.mp4").IsVideo);
        Assert.False(Photo("A.jpg").IsVideo);

        // The system has no preview here: the tile says "Video", as before.
        Assert.Equal("Video", await StatusAsync(Photo("B.mp4")));
        await StatusAsync(Photo("C.heic"));
        await StatusAsync(Photo("A.jpg"));

        Assert.Contains(_temp.PathOf("Photos/Inbox/B.mp4"), _system.Asked);
        Assert.Contains(_temp.PathOf("Photos/Inbox/C.heic"), _system.Asked);
        Assert.DoesNotContain(_temp.PathOf("Photos/Inbox/A.jpg"), _system.Asked); // decoded by PhotoSift itself
        Assert.All(_system.Sizes, size => Assert.Equal(192, size));
    }

    [UiFact]
    public async Task Without_system_previews_videos_say_Video_and_other_formats_say_why()
    {
        await OpenAsync(system: null);

        Assert.Equal("Video", await StatusAsync(Photo("B.mp4")));
        Assert.Equal("Preview is not available for this format.", await StatusAsync(Photo("C.heic")));
        Assert.False(Photo("B.mp4").HasThumbnail);
    }

    [UiFact]
    public async Task A_failing_system_preview_is_reported_not_hidden()
    {
        var loader = new ThumbnailLoader(system: new FakeSystemThumbnails { Fail = true });

        var result = await loader.LoadFileAsync(_temp.PathOf("Photos/Inbox/C.heic"));

        Assert.Null(result.Bitmap);
        Assert.Equal("Preview could not be generated: no codec", result.Problem);
    }

    [UiFact]
    public async Task Double_click_or_Enter_opens_the_file_in_the_system_app()
    {
        await OpenAsync(_system);

        await _vm.OpenPhotoAsync(Photo("B.mp4"));

        Assert.Equal([_temp.PathOf("Photos/Inbox/B.mp4")], _launcher.Opened);
    }

    [UiFact]
    public async Task When_the_file_cannot_be_opened_the_status_line_says_so()
    {
        await OpenAsync(_system);

        _launcher.Result = false;
        await _vm.OpenPhotoAsync(Photo("B.mp4"));
        Assert.Equal("\"B.mp4\" could not be opened. Is there an app set for this file type?", _vm.StatusText);

        File.Delete(_temp.PathOf("Photos/Inbox/A.jpg"));
        await _vm.OpenPhotoAsync(Photo("A.jpg"));
        Assert.StartsWith("\"A.jpg\" is no longer there.", _vm.StatusText);
        Assert.Single(_launcher.Opened); // the missing file was not handed to the system
    }

    private sealed class FakeSystemThumbnails : ISystemThumbnails
    {
        public ConcurrentBag<string> Asked { get; } = [];

        public ConcurrentBag<int> Sizes { get; } = [];

        public bool Fail { get; init; }

        public Task<Bitmap?> GetAsync(string path, int size, CancellationToken cancellationToken = default)
        {
            Asked.Add(path);
            Sizes.Add(size);
            return Fail ? throw new InvalidOperationException("no codec") : Task.FromResult<Bitmap?>(null);
        }
    }

    [UiFact]
    public async Task A_video_without_a_preview_says_why_when_the_system_tells()
    {
        await OpenAsync(new ReasonThumbnails("the file is only in the cloud, not on this computer"));

        Assert.Equal($"Video{Environment.NewLine}No preview: the file is only in the cloud, not on this computer.", await StatusAsync(Photo("B.mp4")));
    }

    [UiFact]
    public void Windows_preview_errors_are_explained()
    {
        Assert.Equal("the file is only in the cloud, not on this computer", PhotoSift.Desktop.Platform.WindowsPreviewErrors.Reason(unchecked((int)0x8004B204)));
        Assert.Equal("Windows' preview service is not responding (restarting the computer often helps)", PhotoSift.Desktop.Platform.WindowsPreviewErrors.Reason(unchecked((int)0x8004B202)));
        Assert.Equal("Windows could not make a preview (0x80001234)", PhotoSift.Desktop.Platform.WindowsPreviewErrors.Reason(unchecked((int)0x80001234)));
    }

    private sealed class ReasonThumbnails(string reason) : ISystemThumbnails
    {
        public Task<Bitmap?> GetAsync(string path, int size, CancellationToken cancellationToken = default) =>
            Task.FromException<Bitmap?>(new IOException(reason));
    }

    [UiFact]
    public async Task A_video_on_this_computer_has_a_play_button_with_its_length()
    {
        // A generated 10-second movie header (600 units a second).
        _temp.WriteBytes("Photos/Inbox/B.mp4", MediaMetadataTests.Mp4.File("mp42",
            MediaMetadataTests.Mp4.Box("moov", MediaMetadataTests.Mp4.MovieHeader(DateTime.UtcNow, timeScale: 600, duration: 6000))));
        await OpenAsync(_system);
        var video = Photo("B.mp4");

        await StatusAsync(video);
        for (var i = 0; i < 200 && !video.HasDuration; i++)
        {
            await Task.Delay(10);
        }

        Assert.True(video.CanPlay);
        Assert.Equal("0:10", video.DurationText);
        Assert.Equal("Play in your video player", video.PlayToolTip);
        Assert.False(Photo("A.jpg").CanPlay);

        await _vm.OpenPhotoAsync(video); // what the button does, as double-click
        Assert.Equal([video.Path], _launcher.Opened);
    }

    [UiFact]
    public async Task The_system_launcher_never_starts_anything_but_a_photo_or_video()
    {
        // Programs, scripts and other files are refused before anything is started.
        var program = _temp.WriteBytes("Photos/Inbox/setup.exe", [0x4D, 0x5A]);
        var script = _temp.WriteBytes("Photos/Inbox/run.bat", [0x40]);
        var launcher = new FileLauncher();

        Assert.False(await launcher.OpenAsync(program));
        Assert.False(await launcher.OpenAsync(script));
        Assert.False(await launcher.OpenAsync(_temp.PathOf("Photos/Inbox/missing.mov")));
    }

    private sealed class FakeLauncher : IFileLauncher
    {
        public List<string> Opened { get; } = [];

        public bool Result { get; set; } = true;

        public Task<bool> OpenAsync(string path)
        {
            Opened.Add(path);
            return Task.FromResult(Result);
        }
    }

    private sealed class Picker : IFolderPicker
    {
        public IReadOnlyList<string> Next { get; set; } = [];

        public Task<FolderPickResult> PickFoldersAsync(string title, bool allowMultiple) =>
            Task.FromResult(new FolderPickResult(Next, 0));
    }

    private sealed class Settings : ISettingsStore
    {
        private readonly Dictionary<string, string> _values = [];

        public string? GetSetting(string key) => _values.GetValueOrDefault(key);

        public void SetSetting(string key, string value) => _values[key] = value;
    }
}
