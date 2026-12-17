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

    [UiFact]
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

    [UiFact]
    public async Task Failed_files_stand_out_and_can_be_left_out_or_tried_again_until_the_next_check()
    {
        _temp.WriteImage("Phone/DCIM/Camera/IMG_2.jpg", seed: 2);
        _phones.Unreadable.Add("DCIM/Camera/VID_1.mp4");
        await _vm.RefreshPhonesCommand.ExecuteAsync(null);
        await _vm.CheckCommand.ExecuteAsync(null);
        Assert.False(_vm.HasFailedFiles); // the failed files' filter is hidden until something fails
        Row("IMG_1.jpg").IsSelected = true;
        Row("VID_1.mp4").IsSelected = true;

        await _vm.StartCommand.ExecuteAsync(null);

        var video = Row("VID_1.mp4");
        Assert.True(video.IsFailed);
        Assert.Equal("⚠ Failed", video.StateText);
        Assert.True(video.IsSelected); // still ticked, to try again
        Assert.True(_vm.HasFailedFiles);
        Assert.Contains(" · 1 not copied (", _vm.SummaryText); // IMG_2
        Assert.Contains(" · 1 failed (", _vm.SummaryText);
        Assert.Equal(["All files", "Without failed (2)", "Failed only (1)"], _vm.FailedFilters.Select(f => f.Label));

        // Go on with the rest: the failed file is not shown, so Select all and Start copy leave it out.
        _vm.FailedFilter = Filter(ImportFailedFilter.WithoutFailed);
        Assert.DoesNotContain(_vm.Files, f => f.IsFailed);
        Assert.All(_vm.Files, f => Assert.False(f.IsSelected)); // choosing a filter unticks everything
        Assert.EndsWith(" · 1 failed not shown (filter: Without failed)", _vm.SummaryText);
        _vm.SelectNotCopiedCommand.Execute(null);
        Assert.Equal(["IMG_2.jpg"], _vm.Files.Where(f => f.IsSelected).Select(f => f.FileName)); // not the hidden failed file
        _vm.SelectAllCommand.Execute(null);
        await _vm.StartCommand.ExecuteAsync(null);

        Assert.True(File.Exists(_temp.PathOf("Pictures/Pixel 8/DCIM/Camera/IMG_2.jpg")));
        Assert.False(File.Exists(_temp.PathOf("Pictures/Pixel 8/DCIM/Camera/VID_1.mp4")));
        Assert.EndsWith(" 1 failed file(s) were left out; choose Failed only to try them again.", _vm.StatusText);
        Assert.Equal(ImportFailedFilter.WithoutFailed, _vm.FailedFilter.Filter);
        Assert.Contains(" · 1 failed (", _vm.SummaryText); // counted while hidden

        // Try it again: only the failed file is shown. Once nothing has failed, the list shows all files again.
        _phones.Unreadable.Clear();
        _vm.FailedFilter = Filter(ImportFailedFilter.FailedOnly);
        Assert.Equal(["VID_1.mp4"], _vm.Files.Select(f => f.FileName));
        _vm.SelectAllCommand.Execute(null);
        await _vm.StartCommand.ExecuteAsync(null);

        Assert.True(File.Exists(_temp.PathOf("Pictures/Pixel 8/DCIM/Camera/VID_1.mp4")));
        Assert.False(_vm.HasFailedFiles);
        Assert.Equal(ImportFailedFilter.AllFiles, _vm.FailedFilter.Filter);
        Assert.Equal(3, _vm.Files.Count);
    }

    [UiFact]
    public async Task The_failed_files_filter_counts_and_hints_only_the_kind_of_files_shown()
    {
        _temp.WriteImage("Phone/DCIM/Camera/IMG_2.jpg", seed: 2);
        _phones.Unreadable.Add("DCIM/Camera/VID_1.mp4");
        await _vm.RefreshPhonesCommand.ExecuteAsync(null);
        await _vm.CheckCommand.ExecuteAsync(null);
        Row("VID_1.mp4").IsSelected = true;
        await _vm.StartCommand.ExecuteAsync(null);
        Assert.True(Row("VID_1.mp4").IsFailed);

        // Photos only: the failed video is not among the files, so Failed only would show none.
        _vm.MediaFilter = _vm.MediaFilters.Single(f => f.Filter == ImportMediaFilter.PhotosOnly);
        Assert.Equal(["All files", "Without failed (2)", "Failed only (0)"], _vm.FailedFilters.Select(f => f.Label));
        _vm.FailedFilter = Filter(ImportFailedFilter.WithoutFailed);
        Row("IMG_2.jpg").IsSelected = true;
        await _vm.StartCommand.ExecuteAsync(null);
        Assert.DoesNotContain("left out", _vm.StatusText); // the failed video is hidden by Photos only, not by Without failed

        // With All files, a run shows the same files: the list is not rebuilt (it keeps its place).
        _vm.FailedFilter = Filter(ImportFailedFilter.AllFiles);
        var rebuilt = 0;
        _vm.Files.CollectionChanged += (_, e) => rebuilt += e.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Reset ? 1 : 0;
        Row("IMG_1.jpg").IsSelected = true;
        await _vm.StartCommand.ExecuteAsync(null);
        Assert.Equal(0, rebuilt);
    }

    [UiFact]
    public async Task Files_that_fail_while_failed_files_are_hidden_are_shown_and_Check_forgets_failures()
    {
        _temp.WriteImage("Phone/DCIM/Camera/IMG_2.jpg", seed: 2);
        _phones.Unreadable.Add("DCIM/Camera/VID_1.mp4");
        await _vm.RefreshPhonesCommand.ExecuteAsync(null);
        await _vm.CheckCommand.ExecuteAsync(null);
        Row("VID_1.mp4").IsSelected = true;
        await _vm.StartCommand.ExecuteAsync(null);

        _phones.Unreadable.Add("DCIM/Camera/IMG_2.jpg");
        _vm.FailedFilter = Filter(ImportFailedFilter.WithoutFailed);
        Row("IMG_2.jpg").IsSelected = true;
        await _vm.StartCommand.ExecuteAsync(null);

        // A file that failed now is never hidden: the list shows all files, with it still ticked.
        Assert.Equal(ImportFailedFilter.AllFiles, _vm.FailedFilter.Filter);
        Assert.Equal(3, _vm.Files.Count);
        Assert.True(Row("IMG_2.jpg").IsSelected);
        Assert.Equal("Failed only (2)", _vm.FailedFilters[2].Label);

        await _vm.CheckCommand.ExecuteAsync(null); // no record is kept: a failed file is simply not copied

        Assert.False(_vm.HasFailedFiles);
        Assert.Equal("Not copied", Row("VID_1.mp4").StateText);
        Assert.Contains(" · 3 not copied (", _vm.SummaryText);
    }

    private ImportFileViewModel Row(string fileName) => _vm.Files.Single(f => f.FileName == fileName);

    private ImportFailedFilterOption Filter(ImportFailedFilter filter) => _vm.FailedFilters.Single(f => f.Filter == filter);

    [UiFact]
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

    [UiFact]
    public async Task Select_not_copied_selects_exactly_the_files_the_destination_does_not_have()
    {
        await _vm.RefreshPhonesCommand.ExecuteAsync(null);
        await _vm.CheckCommand.ExecuteAsync(null);
        Row("IMG_1.jpg").IsSelected = true;
        await _vm.StartCommand.ExecuteAsync(null);

        _vm.SelectNotCopiedCommand.Execute(null);

        Assert.Equal(["VID_1.mp4"], _vm.Files.Where(f => f.IsSelected).Select(f => f.FileName));

        _vm.SelectInDestinationCommand.Execute(null); // the opposite

        Assert.Equal(["IMG_1.jpg"], _vm.Files.Where(f => f.IsSelected).Select(f => f.FileName));
    }

    [UiFact]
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

    [UiFact]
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

    [UiFact]
    public void The_destination_is_remembered()
    {
        using var again = new ImportViewModel(new PhotoImporter(), _journal, new FakePhones(_temp.Root), _picker);

        Assert.Equal(_temp.PathOf("Pictures"), again.DestinationFolder);
    }

    [UiFact]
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
