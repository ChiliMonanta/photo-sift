using System.Runtime.CompilerServices;
using Microsoft.Data.Sqlite;
using PhotoSift.Core;
using PhotoSift.Core.Import;
using PhotoSift.Desktop.Services;
using PhotoSift.Desktop.ViewModels;

namespace PhotoSift.Tests;

public sealed class CopiedFilesRemoverTests : IDisposable
{
    private static readonly DateTime Taken = new(2025, 5, 1, 10, 0, 0, DateTimeKind.Utc);

    private readonly TempFolder _temp = new();
    private readonly SettingsDatabase _settings;
    private readonly PhotoImporter _importer;
    private readonly CopiedFilesRemover _remover;
    private readonly MemoryPhone _phone = new();

    public CopiedFilesRemoverTests()
    {
        _settings = new SettingsDatabase(_temp.PathOf("settings.db"));
        _importer = new PhotoImporter(freeSpaceOf: _ => null);
        _remover = new CopiedFilesRemover();
        _phone.Add("DCIM/Camera/IMG_1.jpg", seed: 1, Taken);
        _phone.Add("DCIM/Camera/IMG_2.jpg", seed: 2, Taken.AddHours(1));
        _phone.Add("DCIM/Camera/VID_3.mp4", seed: 3, Taken.AddHours(2));
    }

    public void Dispose()
    {
        _settings.Dispose();
        _temp.Dispose();
    }

    private string Destination => _temp.PathOf("Pictures");

    private string Copy(string name) => _temp.PathOf($"Pictures/Pixel 8/DCIM/Camera/{name}");

    private async Task<ImportReport> ImportAllAsync()
    {
        var plan = await _importer.PlanAsync(_phone, Destination);
        var report = await _importer.RunAsync(plan);
        Assert.Equal(plan.ToCopy.Count, report.CopiedCount);
        return report;
    }

    private static IEnumerable<string> Names(RemovalPlan plan) => plan.ToRemove.Select(f => f.Item.FileName).Order();

    [Fact]
    public async Task Files_with_a_matching_copy_in_the_destination_are_removed_and_files_without_one_are_kept()
    {
        await ImportAllAsync();
        _phone.Add("DCIM/Camera/IMG_4.jpg", seed: 4, Taken.AddDays(1), length: 5000); // no file of its size: not read
        _phone.Reads.Clear();

        var plan = await _remover.PlanAsync(_phone, Destination);

        Assert.Equal(["IMG_1.jpg", "IMG_2.jpg", "VID_3.mp4"], Names(plan));
        Assert.Equal(1, plan.NotCopied);
        Assert.Empty(plan.Kept);
        Assert.Equal(Copy("IMG_1.jpg"), plan.ToRemove.Single(f => f.Item.FileName == "IMG_1.jpg").CopyPath);
        Assert.Equal(3, _phone.Reads.Count); // copied earlier: read again and compared

        var report = await _remover.RunAsync(plan);

        Assert.Equal(3, report.Removed);
        Assert.Empty(report.Problems);
        Assert.Equal(["DCIM/Camera/IMG_4.jpg"], _phone.Paths);
        Assert.True(File.Exists(Copy("IMG_1.jpg")));
    }

    [Fact]
    public async Task Files_copied_in_this_run_are_not_read_again()
    {
        var report = await ImportAllAsync();
        _phone.Reads.Clear();

        var plan = await _remover.PlanAsync(_phone, Destination, report);

        Assert.Equal(["IMG_1.jpg", "IMG_2.jpg", "VID_3.mp4"], Names(plan));
        Assert.Empty(_phone.Reads);
    }

    [Fact]
    public async Task A_copy_with_other_contents_or_deleted_keeps_the_file_on_the_phone()
    {
        await ImportAllAsync();
        var changed = File.ReadAllBytes(Copy("IMG_1.jpg"));
        changed[100] ^= 0xFF;
        File.WriteAllBytes(Copy("IMG_1.jpg"), changed); // same size, other contents
        File.Delete(Copy("IMG_2.jpg"));

        var plan = await _remover.PlanAsync(_phone, Destination);

        Assert.Equal(["VID_3.mp4"], Names(plan));
        Assert.Contains(plan.Kept, k => k.StartsWith("DCIM/Camera/IMG_1.jpg: the file at") && k.Contains("other contents"));
        Assert.Equal(1, plan.NotCopied); // IMG_2: no file with its contents in the destination
    }

    [Fact]
    public async Task A_copy_moved_or_renamed_anywhere_in_the_destination_counts_once_its_contents_match()
    {
        await ImportAllAsync();
        Directory.CreateDirectory(_temp.PathOf("Pictures/2025/May"));
        File.Move(Copy("IMG_1.jpg"), _temp.PathOf("Pictures/2025/May/IMG_1.jpg")); // e.g. sorted
        File.Move(Copy("IMG_2.jpg"), _temp.PathOf("Pictures/2025/May/Beach.jpg")); // sorted and renamed

        var plan = await _remover.PlanAsync(_phone, Destination);

        Assert.Equal(["IMG_1.jpg", "IMG_2.jpg", "VID_3.mp4"], Names(plan));
        Assert.Equal(_temp.PathOf("Pictures/2025/May/Beach.jpg"), plan.ToRemove.Single(f => f.Item.FileName == "IMG_2.jpg").CopyPath);
        Assert.Empty(plan.Kept);

        File.Delete(_temp.PathOf("Pictures/2025/May/Beach.jpg")); // gone right before removal: kept
        var report = await _remover.RunAsync(plan);

        Assert.Equal(2, report.Removed);
        Assert.Equal(["DCIM/Camera/IMG_2.jpg"], _phone.Paths);
    }

    [Fact]
    public async Task A_file_with_the_same_name_and_size_elsewhere_but_other_contents_is_never_removed()
    {
        await ImportAllAsync();
        Directory.CreateDirectory(_temp.PathOf("Pictures/Other"));
        var other = File.ReadAllBytes(Copy("IMG_1.jpg"));
        other[0] ^= 0xFF;
        File.WriteAllBytes(_temp.PathOf("Pictures/Other/IMG_1.jpg"), other);
        File.Delete(Copy("IMG_1.jpg"));

        var plan = await _remover.PlanAsync(_phone, Destination);

        Assert.DoesNotContain("IMG_1.jpg", Names(plan));
        Assert.Contains(plan.Kept, k => k.StartsWith("DCIM/Camera/IMG_1.jpg: the file at") && k.Contains("Other") && k.Contains("other contents"));
    }

    [Fact]
    public async Task A_copy_that_disappears_after_the_check_keeps_the_file()
    {
        await ImportAllAsync();
        var plan = await _remover.PlanAsync(_phone, Destination);
        File.Delete(Copy("IMG_2.jpg"));

        var report = await _remover.RunAsync(plan);

        Assert.Equal(2, report.Removed);
        Assert.Contains("DCIM/Camera/IMG_2.jpg", _phone.Paths);
        Assert.Single(report.Problems, p => p.Contains("changed or is gone since the check"));
    }

    [Fact]
    public async Task Removing_stops_after_three_failures_in_a_row()
    {
        _phone.Add("DCIM/Camera/IMG_5.jpg", seed: 5, Taken);
        await ImportAllAsync();
        var plan = await _remover.PlanAsync(_phone, Destination);
        _phone.Disconnected = true;

        var report = await _remover.RunAsync(plan);

        Assert.Equal(0, report.Removed);
        Assert.Equal(3, report.Problems.Count);
        Assert.Contains("Check that the phone is connected", report.StopReason);
        Assert.Equal(4, _phone.Paths.Count);
    }

    [Fact]
    public void The_settings_file_drops_the_old_import_record_and_keeps_the_settings()
    {
        var path = _temp.PathOf("old.db");
        using (var connection = new SqliteConnection($"Data Source={path};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText =
                """
                CREATE TABLE imported_files (source_id TEXT NOT NULL, relative_path TEXT NOT NULL, size INTEGER NOT NULL,
                    status INTEGER NOT NULL, destination_path TEXT, partial_path TEXT, md5 TEXT, updated_utc TEXT NOT NULL,
                    PRIMARY KEY (source_id, relative_path));
                INSERT INTO imported_files VALUES ('phone:x', 'DCIM/a.jpg', 10, 2, 'C:\a.jpg', NULL, 'abc', '2025-01-01');
                CREATE TABLE settings (key TEXT NOT NULL PRIMARY KEY, value TEXT NOT NULL);
                INSERT INTO settings VALUES ('import.destination', 'D:\Photos');
                """;
            command.ExecuteNonQuery();
        }

        using (var settings = new SettingsDatabase(path))
        {
            Assert.Equal("D:\\Photos", settings.GetSetting("import.destination"));
        }

        using var check = new SqliteConnection($"Data Source={path};Pooling=False");
        check.Open();
        using var tables = check.CreateCommand();
        tables.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE name = 'imported_files'";
        Assert.Equal(0L, tables.ExecuteScalar());
    }

    [Fact]
    public async Task Folder_sources_move_removed_files_to_the_trash()
    {
        var card = _temp.PathOf("Card");
        _temp.WriteImage("Card/DCIM/IMG_1.jpg", seed: 1);
        var trash = new FakeTrashService();
        using var source = new FolderImportSource(card, trash);
        var plan = await _importer.PlanAsync(source, Destination);
        await _importer.RunAsync(plan);

        var removal = await _remover.PlanAsync(source, Destination);
        Assert.False(removal.Source.RemovesPermanently);
        var report = await _remover.RunAsync(removal);

        Assert.Equal(1, report.Removed);
        Assert.Equal([_temp.PathOf("Card/DCIM/IMG_1.jpg")], trash.Trashed);
        Assert.True(File.Exists(_temp.PathOf("Pictures/Card/DCIM/IMG_1.jpg")));
    }

    [Fact]
    public async Task Without_a_trash_folder_sources_cannot_remove_files()
    {
        using var source = new FolderImportSource(_temp.Root);
        Assert.NotNull(source.RemoveUnavailableReason);
        await Assert.ThrowsAsync<InvalidOperationException>(() => source.RemoveAsync(new ImportItem(_temp.PathOf("x.jpg"), "x.jpg", 1, null), default));
    }

    // ---- The Import tab ----------------------------------------------------------------------

    [UiFact]
    public async Task With_the_option_Start_copy_asks_then_copies_and_deletes_the_verified_files_from_the_phone()
    {
        using var vm = await PhoneTabAsync();
        vm.RemoveAfterCopy = true;

        await vm.CheckCommand.ExecuteAsync(null);
        vm.SelectAllCommand.Execute(null);
        await vm.StartCommand.ExecuteAsync(null);
        Assert.True(vm.IsConfirmingCopy);
        Assert.StartsWith("Copy the 3 selected file(s) (", vm.CopyConfirmationText);
        Assert.Contains("delete each one from Pixel 8 as soon as its copy is verified", vm.CopyConfirmationText);
        Assert.Contains("Files that are not selected stay on the phone.", vm.CopyConfirmationText);
        Assert.Contains("cannot be restored", vm.CopyConfirmationText);
        Assert.False(File.Exists(Copy("IMG_1.jpg")));

        vm.CancelCopyCommand.Execute(null);
        Assert.False(vm.IsRunDialogVisible);
        Assert.Equal("Nothing was copied or removed.", vm.StatusText);
        Assert.Equal(3, _phone.Paths.Count);

        await vm.StartCommand.ExecuteAsync(null);
        await vm.ConfirmCopyCommand.ExecuteAsync(null);

        Assert.Equal("Import finished: 3 copied, 3 deleted from Pixel 8.", vm.StatusText);
        Assert.True(File.Exists(Copy("IMG_1.jpg")));
        Assert.Empty(_phone.Paths);
        Assert.Empty(vm.Files); // gone from the phone, so gone from the list
        Assert.EndsWith("· 3 removed from the source", vm.SummaryText);
    }

    [UiFact]
    public async Task With_the_option_only_the_selected_files_are_deleted_never_earlier_copies_or_unselected_files()
    {
        await ImportAllAsync();
        _phone.Add("DCIM/Camera/IMG_4.jpg", seed: 4, Taken.AddDays(1));
        _phone.Add("DCIM/Camera/IMG_5.jpg", seed: 5, Taken.AddDays(2));
        using var vm = await PhoneTabAsync();
        vm.RemoveAfterCopy = true;
        await vm.CheckCommand.ExecuteAsync(null);
        vm.Files.Single(f => f.FileName == "IMG_5.jpg").IsSelected = true;

        await vm.StartCommand.ExecuteAsync(null);
        Assert.StartsWith("Copy the 1 selected file(s) (", vm.CopyConfirmationText);
        await vm.ConfirmCopyCommand.ExecuteAsync(null);

        Assert.StartsWith("Import finished: 1 copied, 1 deleted from Pixel 8. 3 other file(s) on the source are already in the destination folder; " +
                          "to remove them too, click Select in destination, then Remove selected.", vm.StatusText);
        Assert.Equal(["DCIM/Camera/IMG_1.jpg", "DCIM/Camera/IMG_2.jpg", "DCIM/Camera/IMG_4.jpg", "DCIM/Camera/VID_3.mp4"], _phone.Paths);
        Assert.DoesNotContain(vm.Files, f => f.FileName == "IMG_5.jpg");
        Assert.Equal(ImportFileState.InDestination, vm.Files.Single(f => f.FileName == "IMG_1.jpg").State);
    }

    // ---- One file at a time --------------------------------------------------------------------

    [Fact]
    public async Task Each_file_is_removed_right_after_its_copy_is_verified_before_the_next_is_copied()
    {
        var plan = await _importer.PlanAsync(_phone, Destination);

        var report = await _importer.RunAsync(plan, removeFromSource: true);

        Assert.Equal(
            ["read DCIM/Camera/IMG_1.jpg", "remove DCIM/Camera/IMG_1.jpg",
             "read DCIM/Camera/IMG_2.jpg", "remove DCIM/Camera/IMG_2.jpg",
             "read DCIM/Camera/VID_3.mp4", "remove DCIM/Camera/VID_3.mp4"],
            _phone.Events);
        Assert.Equal(3, report.RemovedCount);
        Assert.Empty(_phone.Paths);
        Assert.True(File.Exists(Copy("VID_3.mp4")));
    }

    [Fact]
    public async Task Cancel_in_the_middle_leaves_copied_files_removed_and_the_rest_untouched()
    {
        using var cancel = new CancellationTokenSource();
        _phone.OnRemove = _ => cancel.Cancel(); // Cancel is clicked while the first file is being removed
        var plan = await _importer.PlanAsync(_phone, Destination);

        var report = await _importer.RunAsync(plan, cancellationToken: cancel.Token, removeFromSource: true);

        Assert.True(report.WasCanceled);
        var removed = Assert.Single(report.Outcomes);
        Assert.True(removed.RemovedFromSource); // the removal that had started was finished
        Assert.True(File.Exists(Copy("IMG_1.jpg")));
        Assert.Equal(["DCIM/Camera/IMG_2.jpg", "DCIM/Camera/VID_3.mp4"], _phone.Paths);
        Assert.False(File.Exists(Copy("IMG_2.jpg")));
    }

    [Fact]
    public async Task Files_that_cannot_be_removed_stay_on_the_phone_and_three_in_a_row_stop_the_import()
    {
        _phone.Add("DCIM/Camera/IMG_4.jpg", seed: 4, Taken.AddDays(1));
        _phone.Disconnected = true; // reading works, removing does not
        var plan = await _importer.PlanAsync(_phone, Destination);

        var report = await _importer.RunAsync(plan, removeFromSource: true);

        Assert.Equal(3, report.Outcomes.Count);
        Assert.All(report.Outcomes, o => Assert.Contains("could not be removed from Pixel 8", o.RemoveProblem));
        Assert.Equal(0, report.RemovedCount);
        Assert.Contains("could not be removed from Pixel 8, so the import stopped", report.StopReason);
        Assert.Equal(4, _phone.Paths.Count);
        Assert.True(File.Exists(Copy("IMG_2.jpg"))); // copied all the same
    }

    [UiFact]
    public async Task A_failed_removal_is_shown_under_Problems_and_the_file_stays_selectable()
    {
        _phone.FailRemoveOf = "DCIM/Camera/IMG_2.jpg";
        using var vm = await PhoneTabAsync();
        vm.RemoveAfterCopy = true;
        await vm.CheckCommand.ExecuteAsync(null);
        vm.SelectAllCommand.Execute(null);

        await vm.StartCommand.ExecuteAsync(null);
        await vm.ConfirmCopyCommand.ExecuteAsync(null);

        Assert.StartsWith("Import finished: 3 copied, 2 deleted from Pixel 8, 1 kept on the source (see Problems).", vm.StatusText);
        Assert.Equal(["DCIM/Camera/IMG_2.jpg"], _phone.Paths);
        Assert.Contains(vm.Problems, p => p.StartsWith("DCIM/Camera/IMG_2.jpg: copied, but could not be removed from Pixel 8"));
        Assert.Equal(ImportFileState.Copied, vm.Files.Single(f => f.FileName == "IMG_2.jpg").State);
    }

    [Fact]
    public async Task Removing_needs_a_source_that_can_remove_files()
    {
        _temp.WriteImage("Card/IMG_1.jpg", seed: 1);
        using var source = new FolderImportSource(_temp.PathOf("Card")); // no trash
        var plan = await _importer.PlanAsync(source, Destination);
        Assert.Null(plan.Problem);

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => _importer.RunAsync(plan, removeFromSource: true));
        Assert.Equal(source.RemoveUnavailableReason, refused.Message);
        Assert.False(File.Exists(_temp.PathOf("Pictures/Card/IMG_1.jpg"))); // nothing was copied either
    }

    [UiFact]
    public async Task Copying_runs_in_the_dialog_that_asked_and_shows_the_result_until_Close()
    {
        _phone.FailRemoveOf = "DCIM/Camera/IMG_2.jpg";
        using var vm = await PhoneTabAsync();
        vm.RemoveAfterCopy = true;
        await vm.CheckCommand.ExecuteAsync(null);
        vm.SelectAllCommand.Execute(null);
        var seen = new List<string>();
        var closed = 0;
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ImportViewModel.IsCopying) && vm.IsCopying)
            {
                seen.Add($"{vm.IsRunDialogVisible} {vm.RunTitle}");
            }

            if (e.PropertyName == nameof(ImportViewModel.IsRunDialogVisible) && !vm.IsRunDialogVisible)
            {
                closed++;
            }
        };

        await vm.StartCommand.ExecuteAsync(null);
        Assert.True(vm.IsRunDialogVisible); // the question is the dialog's first step
        Assert.True(vm.IsConfirmingCopy);
        await vm.ConfirmCopyCommand.ExecuteAsync(null);

        Assert.Equal(["True Copying from Pixel 8, removing each file once its copy is verified"], seen); // open while it runs
        Assert.Equal(0, closed); // from the question to the result without closing
        Assert.False(vm.IsConfirmingCopy);
        Assert.True(vm.IsRunDialogVisible); // then the result
        Assert.True(vm.IsShowingResult);
        Assert.Equal("Import result", vm.ResultTitle);
        Assert.StartsWith("Import finished: 3 copied, 2 deleted from Pixel 8", vm.StatusText);
        Assert.Contains(vm.RunProblems, p => p.StartsWith("DCIM/Camera/IMG_2.jpg: copied, but could not be removed"));

        vm.CloseResultCommand.Execute(null);
        Assert.False(vm.IsRunDialogVisible);
        Assert.NotEmpty(vm.Problems); // still under Problems on the tab
    }

    [UiFact]
    public async Task Removing_selected_files_runs_in_the_dialog_too()
    {
        await ImportAllAsync();
        using var vm = await PhoneTabAsync();
        await vm.CheckCommand.ExecuteAsync(null);
        vm.SelectInDestinationCommand.Execute(null);
        vm.RemoveSelectedCommand.Execute(null);
        Assert.True(vm.IsRunDialogVisible); // the question is the dialog's first step
        Assert.Equal("Delete from Pixel 8?", vm.RemoveSelectedTitle);
        Assert.Equal("Delete", vm.RemoveSelectedButtonText);
        var closed = 0;
        vm.PropertyChanged += (_, e) => closed += e.PropertyName == nameof(ImportViewModel.IsRunDialogVisible) && !vm.IsRunDialogVisible ? 1 : 0;

        await vm.ConfirmRemoveSelectedCommand.ExecuteAsync(null);

        Assert.Equal(0, closed); // from the question to the result without closing
        Assert.False(vm.IsConfirmingRemoveSelected);
        Assert.True(vm.IsShowingResult);
        Assert.Equal("Remove result", vm.ResultTitle);
        Assert.Equal("3 file(s) deleted from Pixel 8.", vm.StatusText);
        Assert.False(vm.HasRunProblems);
    }

    [UiFact]
    public async Task Start_copy_is_enabled_by_ticked_files_not_by_the_option()
    {
        using var vm = await PhoneTabAsync();
        Assert.False(vm.StartCommand.CanExecute(null)); // nothing listed yet
        Assert.True(vm.CheckCommand.CanExecute(null));

        vm.RemoveAfterCopy = true;
        Assert.False(vm.StartCommand.CanExecute(null));

        await vm.CheckCommand.ExecuteAsync(null);
        Assert.False(vm.StartCommand.CanExecute(null)); // nothing is ticked after Check

        vm.SelectAllCommand.Execute(null);
        Assert.True(vm.StartCommand.CanExecute(null));

        vm.SelectNoneCommand.Execute(null);
        Assert.False(vm.StartCommand.CanExecute(null));

        vm.Files[0].IsSelected = true;
        Assert.True(vm.StartCommand.CanExecute(null));
    }

    [UiFact]
    public async Task Select_in_destination_then_remove_selected_asks_first_and_deletes_them_from_the_phone()
    {
        await ImportAllAsync();
        _phone.Add("DCIM/Camera/IMG_4.jpg", seed: 4, Taken.AddDays(1));
        using var vm = await PhoneTabAsync();
        await vm.CheckCommand.ExecuteAsync(null);

        vm.SelectInDestinationCommand.Execute(null);
        Assert.Equal(["IMG_1.jpg", "IMG_2.jpg", "VID_3.mp4"], vm.Files.Where(f => f.IsSelected).Select(f => f.FileName).Order());
        Assert.Equal("Remove selected from Pixel 8…", vm.RemoveSelectedText);

        vm.RemoveSelectedCommand.Execute(null);
        Assert.True(vm.IsConfirmingRemoveSelected);
        Assert.StartsWith("Permanently delete 3 selected file(s) (", vm.RemoveSelectedConfirmationText);
        Assert.EndsWith("Files deleted from a phone cannot be restored.", vm.RemoveSelectedConfirmationText);
        vm.CancelRemoveSelectedCommand.Execute(null);
        Assert.Equal(4, _phone.Paths.Count);

        vm.RemoveSelectedCommand.Execute(null);
        await vm.ConfirmRemoveSelectedCommand.ExecuteAsync(null);

        Assert.Equal("3 file(s) deleted from Pixel 8.", vm.StatusText);
        Assert.Equal(["DCIM/Camera/IMG_4.jpg"], _phone.Paths);
        Assert.Equal(["IMG_4.jpg"], vm.Files.Select(f => f.FileName)); // the removed ones left the list
        Assert.EndsWith("· 3 removed from the source", vm.SummaryText);
        Assert.True(File.Exists(Copy("IMG_1.jpg")));
    }

    [UiFact]
    public async Task Removing_selected_files_keeps_the_ones_without_a_matching_copy()
    {
        await ImportAllAsync();
        _phone.Add("DCIM/Camera/IMG_4.jpg", seed: 4, Taken.AddDays(1)); // not copied
        var changed = File.ReadAllBytes(Copy("IMG_2.jpg"));
        changed[10] ^= 0xFF;
        File.WriteAllBytes(Copy("IMG_2.jpg"), changed); // same size, other contents
        using var vm = await PhoneTabAsync();
        await vm.CheckCommand.ExecuteAsync(null);
        vm.SelectAllCommand.Execute(null);

        vm.RemoveSelectedCommand.Execute(null);
        Assert.Contains("1 of them are not in the destination folder, so they will be kept unless a file there has the same contents.", vm.RemoveSelectedConfirmationText);
        await vm.ConfirmRemoveSelectedCommand.ExecuteAsync(null);

        Assert.Equal(["DCIM/Camera/IMG_2.jpg", "DCIM/Camera/IMG_4.jpg"], _phone.Paths);
        Assert.StartsWith("2 file(s) deleted from Pixel 8.", vm.StatusText);
        Assert.Contains("1 selected file(s) are not in the destination folder and were kept.", vm.StatusText);
        Assert.Contains("1 were kept because their copy did not match", vm.StatusText);
        Assert.Contains(vm.Problems, p => p.StartsWith("DCIM/Camera/IMG_2.jpg") && p.Contains("other contents"));
    }

    [UiFact]
    public async Task The_option_is_remembered_and_off_at_first()
    {
        using (var vm = await PhoneTabAsync())
        {
            Assert.False(vm.RemoveAfterCopy);
            vm.RemoveAfterCopy = true;
        }

        using var again = await PhoneTabAsync();
        Assert.True(again.RemoveAfterCopy);
    }

    private async Task<ImportViewModel> PhoneTabAsync()
    {
        var picker = new Picker { Next = [_temp.PathOf("Pictures")] };
        var vm = new ImportViewModel(_importer, _settings, new OnePhone(_phone), picker, _remover);
        await vm.ChangeDestinationCommand.ExecuteAsync(null);
        await vm.RefreshPhonesCommand.ExecuteAsync(null);
        return vm;
    }

    /// <summary>An in-memory phone whose files can be deleted (for good, like a real phone).</summary>
    private sealed class MemoryPhone : IRemovableImportSource
    {
        private readonly Dictionary<string, (byte[] Bytes, DateTime Modified)> _files = new(StringComparer.Ordinal);

        public string Id => "phone:Google|Pixel 8|ABC123";

        public string DisplayName => "Pixel 8";

        public bool Disconnected { get; set; }

        /// <summary>The files opened for reading, in order.</summary>
        public List<string> Reads { get; } = [];

        public List<string> Paths => _files.Keys.Order(StringComparer.Ordinal).ToList();

        /// <summary>"read path" and "remove path", in order.</summary>
        public List<string> Events { get; } = [];

        /// <summary>Called while a file is being removed (e.g. to click Cancel then).</summary>
        public Action<ImportItem>? OnRemove { get; set; }

        /// <summary>A file that cannot be removed (the phone refuses).</summary>
        public string? FailRemoveOf { get; set; }

        public string? RemoveUnavailableReason => null;

        public bool RemovesPermanently => true;

        public void Add(string path, int seed, DateTime modified, int length = 4096)
        {
            var bytes = new byte[length];
            new Random(seed).NextBytes(bytes);
            _files[path] = (bytes, modified);
        }

        public void Move(string from, string to)
        {
            _files[to] = _files[from];
            _files.Remove(from);
        }

        public async IAsyncEnumerable<ImportItem> EnumerateAsync(IProgress<int>? found, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            foreach (var (path, file) in _files.OrderBy(f => f.Key, StringComparer.Ordinal))
            {
                yield return new ImportItem(path, path, file.Bytes.Length, file.Modified);
            }

            await Task.CompletedTask;
        }

        public Task<Stream> OpenReadAsync(ImportItem item, CancellationToken cancellationToken)
        {
            Reads.Add(item.Key);
            Events.Add("read " + item.Key);
            return Task.FromResult<Stream>(new MemoryStream(_files[item.Key].Bytes, writable: false));
        }

        public Task RemoveAsync(ImportItem item, CancellationToken cancellationToken)
        {
            if (Disconnected || item.Key == FailRemoveOf)
            {
                throw new IOException("The device is not connected (simulated).");
            }

            OnRemove?.Invoke(item);
            Events.Add("remove " + item.Key);
            _files.Remove(item.Key);
            return Task.CompletedTask;
        }

        public void Dispose()
        {
        }
    }

    private sealed class OnePhone(MemoryPhone phone) : IPhoneProvider
    {
        public string? UnavailableReason => null;

        public Task<IReadOnlyList<PhoneInfo>> GetPhonesAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<PhoneInfo>>([new PhoneInfo("usb#1", "Pixel 8", "Google Pixel 8")]);

        public Task<IImportSource> OpenAsync(PhoneInfo info, CancellationToken cancellationToken) => Task.FromResult<IImportSource>(phone);
    }

    private sealed class NoPhones : IPhoneProvider
    {
        public string? UnavailableReason => null;

        public Task<IReadOnlyList<PhoneInfo>> GetPhonesAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<PhoneInfo>>([]);

        public Task<IImportSource> OpenAsync(PhoneInfo phone, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class Picker : IFolderPicker
    {
        public IReadOnlyList<string> Next { get; set; } = [];

        public Task<FolderPickResult> PickFoldersAsync(string title, bool allowMultiple) =>
            Task.FromResult(new FolderPickResult(Next, 0));
    }
}
