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
        _vm = new ImportViewModel(new PhotoImporter(freeSpaceOf: _ => null) { RetryDelay = TimeSpan.Zero }, _journal, _phones, _picker);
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
    public async Task Failed_files_of_an_iPhone_show_how_to_get_photos_kept_only_in_iCloud(bool iPhone)
    {
        _phones.Hint = iPhone ? ImportHints.IPhone : null;
        _phones.Unreadable.Add("DCIM/Camera/VID_1.mp4");
        await _vm.RefreshPhonesCommand.ExecuteAsync(null);
        await _vm.CheckCommand.ExecuteAsync(null);

        await _vm.StartCommand.ExecuteAsync(null);

        Assert.StartsWith("Import finished: 1 copied, 1 failed.", _vm.StatusText);
        Assert.Equal(iPhone, _vm.StatusText.Contains("Download and Keep Originals", StringComparison.Ordinal));
        Assert.Equal(iPhone, _vm.Problems.Contains(ImportHints.IPhone));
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

        await _vm.StartCommand.ExecuteAsync(null);

        Assert.Equal($"Folder: {_temp.PathOf("Phone")}", _vm.SelectedSource?.Label);
        Assert.True(File.Exists(_temp.PathOf("Pictures/Phone/DCIM/Camera/IMG_1.jpg")));
    }

    private sealed class FakePhones(string folder) : IPhoneProvider
    {
        public string? UnavailableReason => null;

        public string? Hint { get; set; }

        public HashSet<string> Unreadable { get; } = new(StringComparer.Ordinal);

        public Task<IReadOnlyList<PhoneInfo>> GetPhonesAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<PhoneInfo>>([new PhoneInfo("usb#1", "Pixel 8", "Google Pixel 8")]);

        public Task<IImportSource> OpenAsync(PhoneInfo phone, CancellationToken cancellationToken) =>
            Task.FromResult<IImportSource>(new NamedSource(new FolderImportSource(folder), phone.Name, Hint, Unreadable));
    }

    /// <summary>A folder that presents itself as a named phone, with a failure hint and files that cannot be read.</summary>
    private sealed class NamedSource(FolderImportSource inner, string name, string? hint, IReadOnlySet<string> unreadable) : IImportSource
    {
        public string Id => "phone:" + name;

        public string DisplayName => name;

        public IAsyncEnumerable<ImportItem> EnumerateAsync(IProgress<int>? found, CancellationToken cancellationToken) =>
            inner.EnumerateAsync(found, cancellationToken);

        public string? FailureHint => hint;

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
