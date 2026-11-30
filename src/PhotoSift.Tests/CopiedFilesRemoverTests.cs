using System.Runtime.CompilerServices;
using Microsoft.Data.Sqlite;
using PhotoSift.Core.Import;
using PhotoSift.Desktop.Services;
using PhotoSift.Desktop.ViewModels;

namespace PhotoSift.Tests;

public sealed class CopiedFilesRemoverTests : IDisposable
{
    private static readonly DateTime Taken = new(2025, 5, 1, 10, 0, 0, DateTimeKind.Utc);

    private readonly TempFolder _temp = new();
    private readonly ImportJournal _journal;
    private readonly PhotoImporter _importer;
    private readonly CopiedFilesRemover _remover;
    private readonly MemoryPhone _phone = new();

    public CopiedFilesRemoverTests()
    {
        _journal = new ImportJournal(_temp.PathOf("journal.db"));
        _importer = new PhotoImporter(_journal, freeSpaceOf: _ => null);
        _remover = new CopiedFilesRemover(_journal);
        _phone.Add("DCIM/Camera/IMG_1.jpg", seed: 1, Taken);
        _phone.Add("DCIM/Camera/IMG_2.jpg", seed: 2, Taken.AddHours(1));
        _phone.Add("DCIM/Camera/VID_3.mp4", seed: 3, Taken.AddHours(2));
    }

    public void Dispose()
    {
        _journal.Dispose();
        _temp.Dispose();
    }

    private string Copy(string name) => _temp.PathOf($"Pictures/Pixel 8/DCIM/Camera/{name}");

    private async Task ImportAllAsync()
    {
        var plan = await _importer.PlanAsync(_phone, _temp.PathOf("Pictures"));
        var report = await _importer.RunAsync(plan);
        Assert.Equal(plan.ToCopy.Count, report.CopiedCount);
    }

    private static IEnumerable<string> Names(RemovalPlan plan) => plan.ToRemove.Select(f => f.Item.FileName).Order();

    [Fact]
    public async Task Imported_files_with_verified_copies_are_removed_and_new_files_are_kept()
    {
        await ImportAllAsync();
        _phone.Add("DCIM/Camera/IMG_4.jpg", seed: 4, Taken.AddDays(1));

        var plan = await _remover.PlanAsync(_phone);

        Assert.Equal(["IMG_1.jpg", "IMG_2.jpg", "VID_3.mp4"], Names(plan));
        Assert.Equal(1, plan.NotImported);
        Assert.Empty(plan.Kept);
        Assert.Equal(Copy("IMG_1.jpg"), plan.ToRemove.Single(f => f.Item.FileName == "IMG_1.jpg").CopyPath);

        var report = await _remover.RunAsync(plan);

        Assert.Equal(3, report.Removed);
        Assert.Empty(report.Problems);
        Assert.Equal(["DCIM/Camera/IMG_4.jpg"], _phone.Paths);
        Assert.True(File.Exists(Copy("IMG_1.jpg")));
    }

    [Fact]
    public async Task A_changed_or_moved_copy_keeps_the_file_on_the_phone()
    {
        await ImportAllAsync();
        var changed = File.ReadAllBytes(Copy("IMG_1.jpg"));
        changed[100] ^= 0xFF;
        File.WriteAllBytes(Copy("IMG_1.jpg"), changed); // same size, other contents
        File.Move(Copy("IMG_2.jpg"), _temp.PathOf("Pictures/IMG_2.jpg"));

        var plan = await _remover.PlanAsync(_phone);

        Assert.Equal(["VID_3.mp4"], Names(plan));
        Assert.Contains(plan.Kept, k => k.StartsWith("DCIM/Camera/IMG_1.jpg: its copy at") && k.Contains("has changed since it was copied"));
        Assert.Contains(plan.Kept, k => k.StartsWith("DCIM/Camera/IMG_2.jpg: its copy is no longer at"));
    }

    [Fact]
    public async Task A_file_changed_on_the_phone_since_it_was_copied_is_kept()
    {
        await ImportAllAsync();
        _phone.Add("DCIM/Camera/IMG_1.jpg", seed: 1, Taken.AddMinutes(5)); // edited later: another date
        _phone.Add("DCIM/Camera/IMG_2.jpg", seed: 22, Taken.AddHours(1), length: 5000); // another size

        var plan = await _remover.PlanAsync(_phone);

        Assert.Equal(["VID_3.mp4"], Names(plan));
        Assert.Contains(plan.Kept, k => k.StartsWith("DCIM/Camera/IMG_1.jpg: it changed on the source") && k.Contains("another date"));
        Assert.Contains(plan.Kept, k => k.StartsWith("DCIM/Camera/IMG_2.jpg: it changed on the source") && k.Contains("another size"));
    }

    [Fact]
    public async Task A_file_the_phone_shows_in_another_folder_is_matched_by_name_and_size()
    {
        await ImportAllAsync();
        _phone.Move("DCIM/Camera/IMG_1.jpg", "DCIM/202505_a/IMG_1.jpg");

        var plan = await _remover.PlanAsync(_phone);

        Assert.Equal(["IMG_1.jpg", "IMG_2.jpg", "VID_3.mp4"], Names(plan));
    }

    [Fact]
    public async Task A_same_named_file_in_another_folder_is_not_proven_by_another_files_copy()
    {
        await ImportAllAsync();
        // Same name and size as IMG_1, but the original IMG_1 is still on the phone: never copied.
        _phone.Add("Pictures/IMG_1.jpg", seed: 99, Taken);

        var plan = await _remover.PlanAsync(_phone);

        Assert.DoesNotContain(plan.ToRemove, f => f.Item.RelativePath == "Pictures/IMG_1.jpg");
        Assert.Equal(1, plan.NotImported);
    }

    [Fact]
    public async Task A_copy_that_disappears_after_the_check_keeps_the_file()
    {
        await ImportAllAsync();
        var plan = await _remover.PlanAsync(_phone);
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
        var plan = await _remover.PlanAsync(_phone);
        _phone.Disconnected = true;

        var report = await _remover.RunAsync(plan);

        Assert.Equal(0, report.Removed);
        Assert.Equal(3, report.Problems.Count);
        Assert.Contains("Check that the phone is connected", report.StopReason);
        Assert.Equal(4, _phone.Paths.Count);
    }

    [Fact]
    public void An_older_journal_gets_the_new_column_and_keeps_its_entries()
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
                """;
            command.ExecuteNonQuery();
        }

        using var journal = new ImportJournal(path);
        var entry = Assert.Single(journal.GetEntries("phone:x").Values);
        Assert.Null(entry.SourceModifiedUtc);
        Assert.Equal("abc", entry.Md5);

        journal.MarkDone("phone:x", new ImportItem("k", "DCIM/b.jpg", 5, Taken), "C:\\b.jpg", "def");
        Assert.Equal(Taken, journal.GetEntries("phone:x")["DCIM/b.jpg"].SourceModifiedUtc);
    }

    [Fact]
    public async Task Folder_sources_move_removed_files_to_the_trash()
    {
        var card = _temp.PathOf("Card");
        _temp.WriteImage("Card/DCIM/IMG_1.jpg", seed: 1);
        var trash = new FakeTrashService();
        using var source = new FolderImportSource(card, trash);
        var plan = await _importer.PlanAsync(source, _temp.PathOf("Pictures"));
        await _importer.RunAsync(plan);

        var removal = await _remover.PlanAsync(source);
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

    [Fact]
    public async Task The_tab_finds_copied_files_asks_and_then_removes_them()
    {
        _temp.WriteImage("Card/DCIM/IMG_1.jpg", seed: 1);
        _temp.WriteImage("Card/DCIM/IMG_2.jpg", seed: 2);
        var trash = new FakeTrashService();
        var picker = new Picker();
        using var vm = new ImportViewModel(_importer, _journal, new NoPhones(), picker, _remover, trash);
        picker.Next = [_temp.PathOf("Pictures")];
        await vm.ChangeDestinationCommand.ExecuteAsync(null);
        picker.Next = [_temp.PathOf("Card")];
        await vm.AddFolderSourceCommand.ExecuteAsync(null);
        await vm.StartCommand.ExecuteAsync(null);
        _temp.WriteImage("Card/DCIM/IMG_3.jpg", seed: 3);

        await vm.FindCopiedCommand.ExecuteAsync(null);
        Assert.StartsWith("2 copied files can be removed (", vm.SummaryText);
        Assert.EndsWith("· 1 not imported yet", vm.SummaryText);
        Assert.False(vm.IsConfirmingRemoval);
        Assert.Empty(trash.Trashed);

        await vm.RemoveCopiedCommand.ExecuteAsync(null);
        Assert.True(vm.IsConfirmingRemoval);
        Assert.StartsWith("Move 2 file(s) (", vm.RemovalConfirmationText);
        vm.CancelRemovalCommand.Execute(null);
        Assert.Equal("Nothing was removed.", vm.StatusText);
        Assert.Empty(trash.Trashed);

        await vm.RemoveCopiedCommand.ExecuteAsync(null);
        await vm.ConfirmRemovalCommand.ExecuteAsync(null);

        Assert.Equal("2 file(s) moved to the trash.", vm.StatusText);
        Assert.Equal(2, trash.Trashed.Count);
        Assert.True(File.Exists(_temp.PathOf("Card/DCIM/IMG_3.jpg")));
    }

    [Fact]
    public async Task The_tab_warns_that_phone_files_are_deleted_for_good()
    {
        await ImportAllAsync();
        using var vm = new ImportViewModel(_importer, _journal, new OnePhone(_phone), new Picker(), _remover);
        await vm.RefreshPhonesCommand.ExecuteAsync(null);

        await vm.RemoveCopiedCommand.ExecuteAsync(null);

        Assert.True(vm.IsConfirmingRemoval);
        Assert.StartsWith("Permanently delete 3 file(s) (", vm.RemovalConfirmationText);
        Assert.EndsWith("Files deleted from a phone cannot be restored.", vm.RemovalConfirmationText);
        Assert.Equal(3, _phone.Paths.Count);

        await vm.ConfirmRemovalCommand.ExecuteAsync(null);
        Assert.Equal("3 file(s) deleted from Pixel 8.", vm.StatusText);
        Assert.Empty(_phone.Paths);
    }

    [Fact]
    public async Task With_the_option_Start_copy_asks_then_copies_and_deletes_the_verified_files_from_the_phone()
    {
        using var vm = await PhoneTabAsync();
        vm.RemoveAfterCopy = true;

        await vm.StartCommand.ExecuteAsync(null);
        Assert.True(vm.IsConfirmingCopy);
        Assert.Contains("deleted from the phone", vm.CopyConfirmationText);
        Assert.Contains("cannot be restored", vm.CopyConfirmationText);
        Assert.False(File.Exists(Copy("IMG_1.jpg")));

        vm.CancelCopyCommand.Execute(null);
        Assert.Equal("Nothing was copied or removed.", vm.StatusText);
        Assert.Equal(3, _phone.Paths.Count);

        await vm.StartCommand.ExecuteAsync(null);
        await vm.ConfirmCopyCommand.ExecuteAsync(null);

        Assert.Equal("Import finished: 3 copied. 3 file(s) deleted from Pixel 8.", vm.StatusText);
        Assert.True(File.Exists(Copy("IMG_1.jpg")));
        Assert.Empty(_phone.Paths);
    }

    [Fact]
    public async Task With_the_option_files_copied_earlier_are_deleted_too_and_new_unselected_files_are_kept()
    {
        await ImportAllAsync();
        _phone.Add("DCIM/Camera/IMG_4.jpg", seed: 4, Taken.AddDays(1));
        _phone.Add("DCIM/Camera/IMG_5.jpg", seed: 5, Taken.AddDays(2));
        using var vm = await PhoneTabAsync();
        vm.RemoveAfterCopy = true;
        await vm.CheckCommand.ExecuteAsync(null);
        vm.Files.Single(f => f.FileName == "IMG_4.jpg").IsSelected = false;

        await vm.StartCommand.ExecuteAsync(null);
        await vm.ConfirmCopyCommand.ExecuteAsync(null);

        Assert.Equal("Import finished: 1 copied. 4 file(s) deleted from Pixel 8.", vm.StatusText);
        Assert.Equal(["DCIM/Camera/IMG_4.jpg"], _phone.Paths);
    }

    [Fact]
    public async Task With_the_option_and_nothing_new_the_copied_files_are_still_deleted()
    {
        await ImportAllAsync();
        using var vm = await PhoneTabAsync();
        vm.RemoveAfterCopy = true;

        await vm.StartCommand.ExecuteAsync(null);
        await vm.ConfirmCopyCommand.ExecuteAsync(null);

        Assert.Equal("Everything on this source is already imported. 3 file(s) deleted from Pixel 8.", vm.StatusText);
        Assert.Empty(_phone.Paths);
    }

    [Fact]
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
        var vm = new ImportViewModel(_importer, _journal, new OnePhone(_phone), picker, _remover);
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

        public List<string> Paths => _files.Keys.Order(StringComparer.Ordinal).ToList();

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

        public Task<Stream> OpenReadAsync(ImportItem item, CancellationToken cancellationToken) =>
            Task.FromResult<Stream>(new MemoryStream(_files[item.Key].Bytes, writable: false));

        public Task RemoveAsync(ImportItem item, CancellationToken cancellationToken)
        {
            if (Disconnected)
            {
                throw new IOException("The device is not connected (simulated).");
            }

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
