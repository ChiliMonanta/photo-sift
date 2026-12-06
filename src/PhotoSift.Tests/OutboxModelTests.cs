using System.Text.Json;
using PhotoSift.Core;
using PhotoSift.Core.Organize;
using PhotoSift.Core.Storage;

namespace PhotoSift.Tests;

/// <summary>
/// The Outbox's model with storage targets (docs/storage-adapters.md §6.2): one kind of item for every target, views per
/// root, and Outboxes saved by the version before targets read and saved in the new form.
/// </summary>
public sealed class OutboxModelTests : IDisposable
{
    private readonly TempFolder _temp = new();
    private readonly Settings _settings = new();
    private readonly string _library;
    private readonly StorageRoot _local;
    private readonly StorageRoot _drive = GoogleDriveStorageTarget.RootFor("12345", "root-id", "My Drive/Photos");

    public OutboxModelTests()
    {
        _library = PathUtil.Normalize(_temp.PathOf("Photos"));
        _local = LocalStorageTarget.RootFor(_library);
    }

    public void Dispose() => _temp.Dispose();

    private string Key => "organize.outbox:" + _library;

    private string Photo(string name) => PathUtil.Normalize(_temp.PathOf($"Inbox/{name}"));

    private static string Json(string value) => JsonSerializer.Serialize(value);

    /// <summary>An Outbox as the version before targets saved it: moves (MoveTo) and Drive uploads (DriveRoot) apart.</summary>
    private void SaveOldOutbox()
    {
        _settings.Values[Key] =
            "{\"Items\":[" +
            $"{{\"LocalPath\":{Json(Photo("a.jpg"))},\"DriveFolder\":\"\",\"Status\":0,\"Md5\":null,\"Approved\":false,\"MoveTo\":{Json(_temp.PathOf("Photos/2024/Summer"))},\"DriveRoot\":null}}," +
            $"{{\"LocalPath\":{Json(Photo("b.jpg"))},\"DriveFolder\":\"\",\"Status\":0,\"Md5\":null,\"Approved\":false,\"MoveTo\":{Json(_temp.PathOf("Elsewhere"))},\"DriveRoot\":null}}," +
            $"{{\"LocalPath\":{Json(Photo("c.jpg"))},\"DriveFolder\":\"2024/Summer\",\"Status\":0,\"Md5\":null,\"Approved\":true,\"MoveTo\":null,\"DriveRoot\":\"root-id\"}}," +
            $"{{\"LocalPath\":{Json(Photo("d.jpg"))},\"DriveFolder\":\"\",\"Status\":1,\"Md5\":\"ABCDEF\",\"Approved\":false,\"MoveTo\":null,\"DriveRoot\":\"root-id\"}}" +
            "],\"PlannedFolders\":[\"root-id\\u001f2025\",\"root-id\\u001f2025/Trips\"]}";
    }

    [Fact]
    public void A_move_saved_before_targets_goes_to_the_same_folder_on_this_computer()
    {
        SaveOldOutbox();

        var outbox = new Outbox(_settings, _library);

        var inLibrary = outbox.Find(Photo("a.jpg"))!;
        Assert.Equal(new OutboxItem(Photo("a.jpg"), "local", _library, "2024/Summer"), inLibrary);
        Assert.Equal(PathUtil.Normalize(_temp.PathOf("Photos/2024/Summer")), Outbox.LocalFolderOf(inLibrary));

        var outside = outbox.Find(Photo("b.jpg"))!; // a folder outside the photo folder is its own root
        Assert.Equal("local", outside.TargetId);
        Assert.Equal(PathUtil.Normalize(_temp.PathOf("Elsewhere")), outside.RootId);
        Assert.Equal("", outside.RelativeFolder);
        Assert.Equal(2, outbox.ItemsForTarget("local").Count);
    }

    [Fact]
    public void A_Drive_upload_saved_before_targets_keeps_its_folder_status_contents_and_approval()
    {
        SaveOldOutbox();

        var outbox = new Outbox(_settings, _library);

        Assert.Equal(new OutboxItem(Photo("c.jpg"), "gdrive", "root-id", "2024/Summer", Approved: true), outbox.Find(Photo("c.jpg")));
        var uploaded = outbox.Find(Photo("d.jpg"))!;
        Assert.Equal(OutboxStatus.Done, uploaded.Status);
        Assert.Equal(ContentHash.Md5("abcdef"), uploaded.Hash);
        Assert.Equal([Photo("c.jpg")], outbox.WaitingFor(_drive).Select(i => i.LocalPath));
        Assert.Equal([Photo("c.jpg")], outbox.PausedFor(_drive).Select(i => i.LocalPath));
        Assert.Equal([Photo("d.jpg")], outbox.DoneFor(_drive).Select(i => i.LocalPath));
        Assert.Equal(["2025", "2025/Trips"], outbox.PlannedFolders(_drive).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void An_Outbox_read_in_the_old_form_is_saved_in_the_new_form_only()
    {
        SaveOldOutbox();
        var outbox = new Outbox(_settings, _library);

        outbox.Place([Photo("e.jpg")], _local, "2025"); // any change saves

        var saved = _settings.Values[Key];
        Assert.Contains("\"TargetId\"", saved);
        Assert.DoesNotContain("MoveTo", saved);
        Assert.DoesNotContain("DriveRoot", saved);
        Assert.DoesNotContain("\"Md5\"", saved);
        Assert.Contains("gdrive\\u001Froot-id\\u001F2025", saved, StringComparison.OrdinalIgnoreCase);

        var again = new Outbox(_settings, _library);
        Assert.Equal(outbox.Items, again.Items);
        Assert.Equal(outbox.PlannedFolders(_drive).Order(StringComparer.Ordinal), again.PlannedFolders(_drive).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void Photos_are_queued_for_a_root_and_seen_per_root()
    {
        var outbox = new Outbox(_settings, _library);
        var otherDrive = _drive with { RootId = "other-id" };

        outbox.Place([Photo("a.jpg")], _local, "2024");
        outbox.Place([Photo("b.jpg"), Photo("c.jpg")], _drive, "2024/Summer");
        outbox.Place([Photo("d.jpg")], otherDrive, "");
        outbox.MarkApproved([Photo("b.jpg")]);
        outbox.MarkDone([(Photo("c.jpg"), ContentHash.Md5("aa"))]);
        outbox.AddPlannedFolder(_drive, "2024/Summer");

        Assert.Equal([Photo("a.jpg")], outbox.ItemsFor(_local).Select(i => i.LocalPath));
        Assert.Equal([Photo("b.jpg")], outbox.WaitingFor(_drive).Select(i => i.LocalPath));
        Assert.Equal([Photo("b.jpg")], outbox.PausedFor(_drive).Select(i => i.LocalPath));
        Assert.Equal([Photo("c.jpg")], outbox.DoneFor(_drive).Select(i => i.LocalPath));
        Assert.Equal([Photo("d.jpg")], outbox.OtherRoots("gdrive", _drive).Select(i => i.LocalPath));
        Assert.Equal(3, outbox.OtherRoots("gdrive", null).Count); // no Drive folder chosen: all of Drive's wait
        Assert.Equal(["2024/Summer"], outbox.PlannedFolders(_drive));
        Assert.Empty(outbox.PlannedFolders(otherDrive));

        outbox.Place([Photo("b.jpg")], _local, ""); // sorted once: queued again replaces
        Assert.Equal(2, outbox.ItemsFor(_local).Count);
        Assert.False(outbox.Find(Photo("b.jpg"))!.Approved);

        var again = new Outbox(_settings, _library);
        Assert.Equal(outbox.Items, again.Items);
    }

    [Fact]
    public void Moves_into_a_folder_that_is_renamed_or_moved_follow_it()
    {
        var outbox = new Outbox(_settings, _library);
        outbox.Place([Photo("a.jpg")], _local, "2024/Summer");
        outbox.Place([Photo("b.jpg")], _drive, "2024/Summer");

        outbox.FolderMoved(_temp.PathOf("Photos/2024"), _temp.PathOf("Photos/Year 2024"));

        Assert.Equal("Year 2024/Summer", outbox.Find(Photo("a.jpg"))!.RelativeFolder);
        Assert.Equal("2024/Summer", outbox.Find(Photo("b.jpg"))!.RelativeFolder); // Drive folders are not on this computer

        outbox.FolderMoved(_temp.PathOf("Inbox"), _temp.PathOf("Sorted")); // the photos themselves moved
        Assert.NotNull(outbox.Find(PathUtil.Normalize(_temp.PathOf("Sorted/a.jpg"))));
        Assert.Null(outbox.Find(Photo("a.jpg")));
    }

    private sealed class Settings : ISettingsStore
    {
        public Dictionary<string, string> Values { get; } = [];

        public string? GetSetting(string key) => Values.GetValueOrDefault(key);

        public void SetSetting(string key, string value) => Values[key] = value;
    }
}
