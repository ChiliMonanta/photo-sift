using PhotoSift.Core;
using PhotoSift.Core.Import;
using PhotoSift.Desktop.Services;
using PhotoSift.Desktop.ViewModels;

namespace PhotoSift.Tests;

public sealed class ImportViewModelTests : IDisposable
{
    private readonly TempFolder _temp = new();
    private readonly SettingsDatabase _journal;
    private readonly ImportViewModel _vm;
    private readonly FakePicker _picker = new();
    private readonly FakePhones _phones;

    public ImportViewModelTests()
    {
        _temp.WriteImage("Phone/DCIM/Camera/IMG_1.jpg", seed: 1);
        _temp.WriteBytes("Phone/DCIM/Camera/VID_1.mp4", [1, 2, 3, 4]);
        _journal = new SettingsDatabase(_temp.PathOf("journal.db"));
        _phones = new FakePhones(_temp.PathOf("Phone"));
        _vm = new ImportViewModel(new PhotoImporter(freeSpaceOf: _ => null), _journal, _phones, _picker);
        _picker.Next = [_temp.PathOf("Pictures")];
        _vm.ChangeDestinationCommand.Execute(null);
    }

    public void Dispose()
    {
        _vm.Dispose();
        _journal.Dispose();
        _temp.Dispose();
    }

    [Fact]
    public async Task A_found_phone_is_selected_and_copied_and_a_second_check_shows_its_files_in_the_destination()
    {
        await _vm.RefreshPhonesCommand.ExecuteAsync(null);
        Assert.Equal("Pixel 8 (Google Pixel 8)", _vm.SelectedSource?.Label);

        await _vm.CheckCommand.ExecuteAsync(null);
        Assert.StartsWith("2 files on the source (", _vm.SummaryText);
        Assert.Contains(" · 0 in the destination folder · 2 not copied (", _vm.SummaryText);
        Assert.All(_vm.Files, f => Assert.Equal("Not copied", f.StateText));
        Assert.All(_vm.Files, f => Assert.False(f.IsSelected));

        _vm.SelectAllCommand.Execute(null);
        await _vm.StartCommand.ExecuteAsync(null);
        Assert.Equal("Import finished: 2 copied.", _vm.StatusText);
        Assert.True(File.Exists(_temp.PathOf("Pictures/Pixel 8/DCIM/Camera/IMG_1.jpg")));
        Assert.True(File.Exists(_temp.PathOf("Pictures/Pixel 8/DCIM/Camera/VID_1.mp4")));
        Assert.All(_vm.Files, f => Assert.Equal("Copied", f.StateText)); // the list stays, with each file's state
        Assert.All(_vm.Files, f => Assert.False(f.IsSelected));

        await _vm.CheckCommand.ExecuteAsync(null);
        Assert.Equal("Everything on this source is already in the destination folder.", _vm.StatusText);
        Assert.Equal(2, _vm.Files.Count); // still listed, not hidden
        Assert.All(_vm.Files, f => Assert.Equal("In destination", f.StateText));
        Assert.All(_vm.Files, f => Assert.False(f.IsSelected));
        Assert.Contains(" · 2 in the destination folder · 0 not copied (", _vm.SummaryText);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Failed_files_of_an_iPhone_show_how_to_get_the_originals(bool iPhone)
    {
        _phones.Apple = iPhone;
        _phones.Unreadable.Add("DCIM/Camera/VID_1.mp4");
        await _vm.RefreshPhonesCommand.ExecuteAsync(null);
        await _vm.CheckCommand.ExecuteAsync(null);
        _vm.SelectAllCommand.Execute(null);

        await _vm.StartCommand.ExecuteAsync(null);

        Assert.StartsWith("Import finished: 1 copied, 1 failed.", _vm.StatusText);
        Assert.Equal(iPhone, _vm.StatusText.Contains("Keep Originals", StringComparison.Ordinal));
        Assert.Equal(iPhone, _vm.Problems.Contains(ImportHints.IPhoneFailed));
    }

    [Fact]
    public async Task An_iPhone_that_converts_shows_a_notice_and_Photos_only_copies_only_the_photos()
    {
        _phones.Apple = true;
        await _vm.RefreshPhonesCommand.ExecuteAsync(null);
        await _vm.CheckCommand.ExecuteAsync(null);
        Assert.Equal(ImportHints.ConvertingIPhone, _vm.SourceNotice);
        Assert.Equal(ImportHints.ConvertingIPhoneTitle, _vm.SourceNoticeTitle); // always shown
        Assert.Equal(ImportHints.ConvertingIPhoneDetails, _vm.SourceNoticeDetails); // can be folded away

        _vm.ShowPhotosOnlyCommand.Execute(null);

        Assert.Equal(ImportMediaFilter.PhotosOnly, _vm.MediaFilter.Filter);
        Assert.Equal(["IMG_1.jpg"], _vm.Files.Select(f => f.FileName));
        Assert.StartsWith("0 of 1 files selected", _vm.SelectionText); // changing the filter unticks everything
        Assert.EndsWith(" · 1 videos not shown (filter: Photos only)", _vm.SummaryText);

        _vm.SelectAllCommand.Execute(null);
        await _vm.StartCommand.ExecuteAsync(null);

        Assert.Equal("Import finished: 1 copied.", _vm.StatusText);
        Assert.True(File.Exists(_temp.PathOf("Pictures/Pixel 8/DCIM/Camera/IMG_1.jpg")));
        Assert.False(File.Exists(_temp.PathOf("Pictures/Pixel 8/DCIM/Camera/VID_1.mp4")));

        await _vm.CheckCommand.ExecuteAsync(null); // every Check starts with all files shown
        Assert.Equal(ImportMediaFilter.PhotosAndVideos, _vm.MediaFilter.Filter);
        Assert.Equal(2, _vm.Files.Count);
    }

    [Theory]
    [InlineData(true, false, false)] // an iPhone set to Keep Originals lists HEIC photos
    [InlineData(true, true, true)] // with Automatic it lists them as JPG
    [InlineData(false, true, false)] // only iPhones convert
    public async Task The_notice_is_shown_only_for_an_iPhone_that_lists_no_HEIC(bool iPhone, bool jpgOnly, bool notice)
    {
        if (!jpgOnly)
        {
            _temp.WriteBytes("Phone/DCIM/Camera/IMG_2.HEIC", [5, 6, 7]);
        }

        _phones.Apple = iPhone;
        await _vm.RefreshPhonesCommand.ExecuteAsync(null);
        await _vm.CheckCommand.ExecuteAsync(null);

        Assert.Equal(notice, _vm.HasSourceNotice);
    }

    [Fact]
    public async Task Changing_the_filter_unticks_every_file_also_when_switching_back()
    {
        await _vm.RefreshPhonesCommand.ExecuteAsync(null);
        await _vm.CheckCommand.ExecuteAsync(null);
        _vm.MediaFilter = _vm.MediaFilters.Single(f => f.Filter == ImportMediaFilter.PhotosOnly);
        _vm.SelectAllCommand.Execute(null);

        _vm.MediaFilter = _vm.MediaFilters.Single(f => f.Filter == ImportMediaFilter.PhotosAndVideos);

        Assert.Equal(2, _vm.Files.Count);
        Assert.All(_vm.Files, f => Assert.False(f.IsSelected));
        Assert.False(_vm.StartCommand.CanExecute(null));
    }

    [Fact]
    public async Task Videos_only_shows_and_copies_only_the_videos_of_any_source()
    {
        await _vm.RefreshPhonesCommand.ExecuteAsync(null);
        await _vm.CheckCommand.ExecuteAsync(null);

        _vm.MediaFilter = _vm.MediaFilters.Single(f => f.Filter == ImportMediaFilter.VideosOnly);
        _vm.SelectAllCommand.Execute(null);
        await _vm.StartCommand.ExecuteAsync(null);

        Assert.Equal(["VID_1.mp4"], _vm.Files.Select(f => f.FileName));
        Assert.EndsWith(" · 1 photos not shown (filter: Videos only)", _vm.SummaryText);
        Assert.True(File.Exists(_temp.PathOf("Pictures/Pixel 8/DCIM/Camera/VID_1.mp4")));
        Assert.False(File.Exists(_temp.PathOf("Pictures/Pixel 8/DCIM/Camera/IMG_1.jpg")));
    }

    [Theory]
    [InlineData("Apple Inc.", true)]
    [InlineData("Google", false)]
    [InlineData(null, false)]
    public void Apple_devices_are_recognized(string? manufacturer, bool apple) =>
        Assert.Equal(apple, ImportHints.IsApple(manufacturer));

    [Fact]
    public void The_destination_is_remembered()
    {
        using var again = new ImportViewModel(new PhotoImporter(), _journal, new FakePhones(_temp.Root), _picker);

        Assert.Equal(_temp.PathOf("Pictures"), again.DestinationFolder);
    }

    [Fact]
    public async Task Folders_can_be_imported_from()
    {
        _picker.Next = [_temp.PathOf("Phone")];
        await _vm.AddFolderSourceCommand.ExecuteAsync(null);
        await _vm.CheckCommand.ExecuteAsync(null);
        _vm.SelectAllCommand.Execute(null);

        await _vm.StartCommand.ExecuteAsync(null);

        Assert.Equal($"Folder: {_temp.PathOf("Phone")}", _vm.SelectedSource?.Label);
        Assert.True(File.Exists(_temp.PathOf("Pictures/Phone/DCIM/Camera/IMG_1.jpg")));
    }

    private sealed class FakePhones(string folder) : IPhoneProvider
    {
        public string? UnavailableReason => null;

        public bool Apple { get; set; }

        public HashSet<string> Unreadable { get; } = new(StringComparer.Ordinal);

        public Task<IReadOnlyList<PhoneInfo>> GetPhonesAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<PhoneInfo>>([new PhoneInfo("usb#1", "Pixel 8", "Google Pixel 8")]);

        public Task<IImportSource> OpenAsync(PhoneInfo phone, CancellationToken cancellationToken) =>
            Task.FromResult<IImportSource>(new NamedSource(new FolderImportSource(folder), phone.Name, Apple, Unreadable));
    }

    /// <summary>A folder that presents itself as a named phone (an iPhone or not), with files that cannot be read.</summary>
    private sealed class NamedSource(FolderImportSource inner, string name, bool apple, IReadOnlySet<string> unreadable) : IImportSource
    {
        public string Id => "phone:" + name;

        public string DisplayName => name;

        public IAsyncEnumerable<ImportItem> EnumerateAsync(IProgress<int>? found, CancellationToken cancellationToken) =>
            inner.EnumerateAsync(found, cancellationToken);

        public bool IsApple => apple;

        public Task<Stream> OpenReadAsync(ImportItem item, CancellationToken cancellationToken) =>
            unreadable.Contains(item.RelativePath)
                ? throw new IOException("A device attached to the system is not functioning (simulated).")
                : inner.OpenReadAsync(item, cancellationToken);

        public void Dispose() => inner.Dispose();
    }

    private sealed class FakePicker : IFolderPicker
    {
        public IReadOnlyList<string> Next { get; set; } = [];

        public Task<FolderPickResult> PickFoldersAsync(string title, bool allowMultiple) =>
            Task.FromResult(new FolderPickResult(Next, 0));
    }
}
