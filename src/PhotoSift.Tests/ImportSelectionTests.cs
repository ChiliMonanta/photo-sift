using PhotoSift.Core;
using PhotoSift.Core.Import;
using PhotoSift.Desktop.Services;
using PhotoSift.Desktop.ViewModels;

namespace PhotoSift.Tests;

public sealed class ImportSelectionTests
{
    private static readonly DateTime Start = new(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>IMG_0 is the oldest, one day apart.</summary>
    private static List<ImportItem> Items(int count) =>
        Enumerable.Range(0, count)
            .Select(i => new ImportItem($"k{i}", $"DCIM/IMG_{i}.jpg", 100, Start.AddDays(i)))
            .Reverse() // The order of the source does not matter.
            .ToList();

    private static string[] Names(IEnumerable<ImportItem> items) => items.Select(i => i.FileName).Order().ToArray();

    [Fact]
    public void Newest_picks_the_most_recent_files()
    {
        var picked = ImportSelection.Sample(Items(20), 10, ImportSampleKind.Newest);

        Assert.Equal(["IMG_18.jpg", "IMG_19.jpg"], Names(picked));
    }

    [Fact]
    public void Spread_over_time_picks_files_from_the_whole_period()
    {
        var picked = ImportSelection.Sample(Items(20), 25, ImportSampleKind.SpreadOverTime);

        // The middle of five slices of four days each.
        Assert.Equal(["IMG_10.jpg", "IMG_14.jpg", "IMG_18.jpg", "IMG_2.jpg", "IMG_6.jpg"], Names(picked));
    }

    [Theory]
    [InlineData(ImportSampleKind.Newest)]
    [InlineData(ImportSampleKind.SpreadOverTime)]
    public void At_least_one_file_is_picked_and_the_count_is_rounded_up(ImportSampleKind kind)
    {
        Assert.Single(ImportSelection.Sample(Items(3), 5, kind));
        Assert.Equal(3, ImportSelection.Sample(Items(21), 10, kind).Count);
        Assert.Equal(21, ImportSelection.Sample(Items(21), 100, kind).Distinct().Count());
        Assert.Empty(ImportSelection.Sample([], 10, kind));
    }

    [Fact]
    public void Files_without_a_date_count_as_the_oldest()
    {
        List<ImportItem> items = [new("a", "a.jpg", 1, null), new("b", "b.jpg", 1, Start)];

        Assert.Equal(["b.jpg"], Names(ImportSelection.Sample(items, 50, ImportSampleKind.Newest)));
    }
}

public sealed class ImportFileSelectionViewModelTests : IDisposable
{
    private static readonly DateTime Start = new(2024, 6, 1, 12, 0, 0, DateTimeKind.Utc);

    private readonly TempFolder _temp = new();
    private readonly SettingsDatabase _journal;
    private long? _freeSpace;
    private readonly ImportViewModel _vm;

    public ImportFileSelectionViewModelTests()
    {
        // IMG_0 is the oldest; each file is 4 KiB.
        for (var i = 0; i < 10; i++)
        {
            var path = _temp.WriteImage($"Card/DCIM/IMG_{i}.jpg", seed: i);
            File.SetLastWriteTimeUtc(path, Start.AddDays(i));
        }

        _journal = new SettingsDatabase(_temp.PathOf("journal.db"));
        var picker = new FakePicker();
        _vm = new ImportViewModel(new PhotoImporter(freeSpaceOf: _ => _freeSpace), _journal, new NoPhones(), picker);
        picker.Next = [_temp.PathOf("Pictures")];
        _vm.ChangeDestinationCommand.Execute(null);
        picker.Next = [_temp.PathOf("Card")];
        _vm.AddFolderSourceCommand.Execute(null);
    }

    public void Dispose()
    {
        _vm.Dispose();
        _journal.Dispose();
        _temp.Dispose();
    }

    private string[] Copied() =>
        Directory.Exists(_temp.PathOf("Pictures/Card/DCIM"))
            ? Directory.GetFiles(_temp.PathOf("Pictures/Card/DCIM")).Select(f => Path.GetFileName(f)).Order().ToArray()
            : [];

    [Fact]
    public async Task Check_lists_the_new_files_newest_first_none_selected()
    {
        await _vm.CheckCommand.ExecuteAsync(null);

        Assert.True(_vm.HasFiles);
        Assert.Equal("IMG_9.jpg", _vm.Files[0].FileName);
        Assert.Equal("DCIM", _vm.Files[0].Folder);
        Assert.All(_vm.Files, f => Assert.False(f.IsSelected)); // the user chooses what to copy
        Assert.StartsWith("0 of 10 files selected", _vm.SelectionText);
        Assert.False(_vm.StartCommand.CanExecute(null));
        Assert.Empty(Copied());
    }

    [Fact]
    public async Task Only_the_checked_files_are_copied_and_a_new_check_shows_which_are_in_the_destination()
    {
        await _vm.CheckCommand.ExecuteAsync(null);

        _vm.Files.Single(f => f.FileName == "IMG_3.jpg").IsSelected = true;
        _vm.Files.Single(f => f.FileName == "IMG_7.jpg").IsSelected = true;
        Assert.StartsWith("2 of 10 files selected", _vm.SelectionText);
        await _vm.StartCommand.ExecuteAsync(null);

        Assert.Equal("Import finished: 2 copied.", _vm.StatusText);
        Assert.Equal(["IMG_3.jpg", "IMG_7.jpg"], Copied());
        Assert.Equal(10, _vm.Files.Count);
        Assert.Equal(ImportFileState.Copied, _vm.Files.Single(f => f.FileName == "IMG_3.jpg").State);
        Assert.Equal(ImportFileState.NotCopied, _vm.Files.Single(f => f.FileName == "IMG_4.jpg").State);

        await _vm.CheckCommand.ExecuteAsync(null);
        Assert.Equal(10, _vm.Files.Count);
        Assert.Equal(["IMG_3.jpg", "IMG_7.jpg"],
            _vm.Files.Where(f => f.State == ImportFileState.InDestination).Select(f => f.FileName).Order());
        Assert.Equal(0, _vm.SelectedCount); // every Check starts with nothing selected
        Assert.Contains(" · 2 in the destination folder · 8 not copied (", _vm.SummaryText);
    }

    [Fact]
    public async Task Files_with_their_name_and_size_elsewhere_are_probably_in_the_destination_and_their_contents_decide()
    {
        File.Copy(_temp.PathOf("Card/DCIM/IMG_1.jpg"), _temp.WriteBytes("Pictures/Sorted/IMG_1.jpg", []), overwrite: true);
        File.Copy(_temp.PathOf("Card/DCIM/IMG_2.jpg"), _temp.WriteBytes("Pictures/Card/DCIM/IMG_2.jpg", []), overwrite: true);
        var other = File.ReadAllBytes(_temp.PathOf("Card/DCIM/IMG_3.jpg"));
        other[^1] ^= 0xFF;
        _temp.WriteBytes("Pictures/Sorted/img_3.JPG", other); // same name (another case) and size, other contents

        await _vm.CheckCommand.ExecuteAsync(null);

        var probable = _vm.Files.Single(f => f.FileName == "IMG_1.jpg");
        Assert.Equal(ImportFileState.ProbablyInDestination, probable.State);
        Assert.Equal("Probably in destination", probable.StateText);
        Assert.Contains(_temp.PathOf("Pictures/Sorted/IMG_1.jpg"), probable.StateTip);
        Assert.Equal(ImportFileState.ProbablyInDestination, _vm.Files.Single(f => f.FileName == "IMG_3.jpg").State);
        Assert.Contains(" · 1 in the destination folder · 2 probably in the destination folder (8 KB) · 7 not copied (", _vm.SummaryText);

        _vm.SelectNotCopiedCommand.Execute(null); // the new files, and the probable ones to compare them
        Assert.Equal(9, _vm.SelectedCount);
        _vm.SelectInDestinationCommand.Execute(null);
        Assert.Equal(["IMG_1.jpg", "IMG_2.jpg", "IMG_3.jpg"], _vm.Files.Where(f => f.IsSelected).Select(f => f.FileName).Order());
        _vm.SamplePercent = 50;
        _vm.SelectSampleCommand.Execute(null); // only Not copied and Failed
        Assert.DoesNotContain(_vm.Files, f => f.IsSelected && f.State != ImportFileState.NotCopied);

        _vm.SelectInDestinationCommand.Execute(null);
        await _vm.StartCommand.ExecuteAsync(null);

        Assert.Equal("Import finished: 1 copied, 2 were already on the computer.", _vm.StatusText);
        Assert.Equal(["IMG_2.jpg", "IMG_3.jpg"], Copied()); // IMG_3 had other contents; IMG_1 is not saved twice
        Assert.Contains(_temp.PathOf("Pictures/Sorted/IMG_1.jpg"), _vm.Files.Single(f => f.FileName == "IMG_1.jpg").StateTip);
    }

    [Fact]
    public async Task A_percentage_selects_the_newest_files_or_files_spread_over_time()
    {
        await _vm.CheckCommand.ExecuteAsync(null);

        _vm.SamplePercent = 25;
        _vm.SampleKind = _vm.SampleKinds.Single(k => k.Kind == ImportSampleKind.Newest);
        _vm.SelectSampleCommand.Execute(null);
        Assert.Equal(["IMG_7.jpg", "IMG_8.jpg", "IMG_9.jpg"], _vm.Files.Where(f => f.IsSelected).Select(f => f.FileName).Order());

        _vm.SampleKind = _vm.SampleKinds.Single(k => k.Kind == ImportSampleKind.SpreadOverTime);
        _vm.SelectSampleCommand.Execute(null);
        Assert.Equal(["IMG_1.jpg", "IMG_5.jpg", "IMG_8.jpg"], _vm.Files.Where(f => f.IsSelected).Select(f => f.FileName).Order());

        await _vm.StartCommand.ExecuteAsync(null);
        Assert.Equal(["IMG_1.jpg", "IMG_5.jpg", "IMG_8.jpg"], Copied());
    }

    [Fact]
    public async Task When_all_files_do_not_fit_fewer_can_be_selected()
    {
        // Room for the margin and three files.
        _freeSpace = PhotoImporter.FreeSpaceMargin + 3 * 4096;
        await _vm.CheckCommand.ExecuteAsync(null);
        Assert.StartsWith("Not enough free space", _vm.StatusText);
        Assert.EndsWith("Select fewer files, or choose another destination.", _vm.StatusText);

        _vm.SelectAllCommand.Execute(null);
        await _vm.StartCommand.ExecuteAsync(null);
        Assert.StartsWith("Not enough free space", _vm.StatusText);
        Assert.Empty(Copied());
        Assert.Equal(10, _vm.Files.Count);

        _vm.SamplePercent = 25;
        _vm.SelectSampleCommand.Execute(null);
        await _vm.StartCommand.ExecuteAsync(null);

        Assert.Equal("Import finished: 3 copied.", _vm.StatusText);
        Assert.Equal(3, Copied().Length);
    }

    [Fact]
    public async Task A_late_progress_report_does_not_overwrite_the_final_status()
    {
        // Progress<T> posts its reports to the UI thread; here they run only after Check finished.
        var context = new LateProgressContext();
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(context);
        try
        {
            await _vm.CheckCommand.ExecuteAsync(null);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }

        var final = _vm.StatusText;
        Assert.StartsWith("Select the files to copy", final);
        Assert.NotEmpty(context.Deferred);
        context.RunDeferred();
        Assert.Equal(final, _vm.StatusText);
    }

    /// <summary>Runs posts at once, except progress reports, which are kept until <see cref="RunDeferred"/>.</summary>
    private sealed class LateProgressContext : SynchronizationContext
    {
        public List<(SendOrPostCallback Callback, object? State)> Deferred { get; } = [];

        public override void Post(SendOrPostCallback d, object? state)
        {
            if (d.Target is IProgress<int>)
            {
                Deferred.Add((d, state));
            }
            else
            {
                d(state);
            }
        }

        public void RunDeferred()
        {
            foreach (var (callback, state) in Deferred)
            {
                callback(state);
            }
        }
    }

    private sealed class NoPhones : IPhoneProvider
    {
        public string? UnavailableReason => null;

        public Task<IReadOnlyList<PhoneInfo>> GetPhonesAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<PhoneInfo>>([]);

        public Task<IImportSource> OpenAsync(PhoneInfo phone, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class FakePicker : IFolderPicker
    {
        public IReadOnlyList<string> Next { get; set; } = [];

        public Task<FolderPickResult> PickFoldersAsync(string title, bool allowMultiple) =>
            Task.FromResult(new FolderPickResult(Next, 0));
    }
}
