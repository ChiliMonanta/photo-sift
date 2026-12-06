using System.Text.Json;
using PhotoSift.Core.Storage;

namespace PhotoSift.Core.Organize;

/// <summary>Where a photo in the Outbox stands.</summary>
public enum OutboxStatus
{
    /// <summary>Queued: not moved or copied yet.</summary>
    Waiting,

    /// <summary>Copied to its target, which confirmed the contents (in Google Drive: ✓ Uploaded). Moved photos leave the Outbox instead.</summary>
    Done,
}

/// <summary>A photo on this computer in the Outbox: to be put in a folder of a storage target (moved there, or copied there).</summary>
/// <param name="LocalPath">The photo on this computer.</param>
/// <param name="TargetId">The storage target: "local" (a folder on this computer), "gdrive" (Google Drive).</param>
/// <param name="RootId">The target's root: on this computer the photo folder's path, in Drive the chosen folder's id.</param>
/// <param name="RelativeFolder">The folder below the root, with '/' between names; "" is the root itself.</param>
/// <param name="Hash">Once copied: the contents as the target confirmed them.</param>
/// <param name="Approved">
/// Waiting, and approved for copying in a review: a copy of it started and was paused or cut off (e.g. the computer was
/// turned off). It is resumed without a new review.
/// </param>
public sealed record OutboxItem(
    string LocalPath,
    string TargetId,
    string RootId,
    string RelativeFolder,
    OutboxStatus Status = OutboxStatus.Waiting,
    ContentHash? Hash = null,
    bool Approved = false)
{
    /// <summary>Whether it goes to this root of this target.</summary>
    public bool IsFor(StorageRoot root) => TargetId == root.TargetId && RootId == root.RootId;
}

/// <summary>
/// The Outbox in Organize: photos sorted into folders but not moved or copied yet. Each waits for a folder in one storage
/// target's root (docs/storage-adapters.md §6.2): a folder on this computer (moved there) or a Google Drive folder
/// (uploaded there). Nothing moves and nothing is sent until the user runs the queue. Also folders created in Organize
/// that a target creates only when photos go there (planned). Remembered per photo folder, so sorting can go on another day.
/// Outboxes saved by earlier versions (moves and Drive uploads kept apart) are read and saved in this form.
/// </summary>
public sealed class Outbox
{
    private const string SettingPrefix = "organize.outbox:";

    // Planned folders are kept with their target and root: "<target>\u001f<root>\u001f<path>".
    private const char Separator = '\u001f';

    private readonly ISettingsStore? _settings;
    private readonly string _key;
    private readonly string _library;
    private readonly Dictionary<string, OutboxItem> _items = new(PathUtil.Comparer);
    private readonly HashSet<string> _plannedFolders = new(StringComparer.OrdinalIgnoreCase);

    // The Outbox is read while photos are listed in the background, and changed on the UI thread.
    private readonly Lock _lock = new();

    /// <param name="library">
    /// What the Outbox is saved under: the photo folder of the version with one (older moves into it are read against
    /// it), or "" (an Outbox started since).
    /// </param>
    public Outbox(ISettingsStore? settings, string library)
    {
        _settings = settings;
        _library = library.Length == 0 ? string.Empty : PathUtil.Normalize(library);
        _key = SettingPrefix + _library;
        Load();
    }

    /// <summary>Every photo in the Outbox, in the order they were queued.</summary>
    public IReadOnlyList<OutboxItem> Items
    {
        get
        {
            lock (_lock)
            {
                return _items.Values.ToList();
            }
        }
    }

    /// <summary>The photos for one root of a target.</summary>
    public IReadOnlyList<OutboxItem> ItemsFor(StorageRoot root) => Items.Where(i => i.IsFor(root)).ToList();

    /// <summary>The photos waiting to go to one root of a target.</summary>
    public IReadOnlyList<OutboxItem> WaitingFor(StorageRoot root) => ItemsFor(root).Where(i => i.Status == OutboxStatus.Waiting).ToList();

    /// <summary>The photos copied to one root of a target (Drive: ✓ Uploaded).</summary>
    public IReadOnlyList<OutboxItem> DoneFor(StorageRoot root) => ItemsFor(root).Where(i => i.Status == OutboxStatus.Done).ToList();

    /// <summary>Waiting photos of a copy that was paused or cut off: resumed without a new review.</summary>
    public IReadOnlyList<OutboxItem> PausedFor(StorageRoot root) => WaitingFor(root).Where(i => i.Approved).ToList();

    /// <summary>The photos for a target, whatever its root.</summary>
    public IReadOnlyList<OutboxItem> ItemsForTarget(string targetId) => Items.Where(i => i.TargetId == targetId).ToList();

    /// <summary>
    /// The photos for a target's other roots than <paramref name="current"/> (e.g. another Drive folder than the one in
    /// the tree now, or every root when there is none): they stay queued and are not run.
    /// </summary>
    public IReadOnlyList<OutboxItem> OtherRoots(string targetId, StorageRoot? current) =>
        ItemsForTarget(targetId).Where(i => current is null || !i.IsFor(current)).ToList();

    /// <summary>Folders below a root created in Organize that the target creates only when photos go there ("2025/Ski trip").</summary>
    public IReadOnlyCollection<string> PlannedFolders(StorageRoot root)
    {
        lock (_lock)
        {
            var prefix = PlannedPrefix(root);
            return _plannedFolders.Where(p => p.StartsWith(prefix, StringComparison.Ordinal)).Select(p => p[prefix.Length..]).ToList();
        }
    }

    /// <summary>All planned folders, of every target and root.</summary>
    public int PlannedFolderCount
    {
        get
        {
            lock (_lock)
            {
                return _plannedFolders.Count;
            }
        }
    }

    public OutboxItem? Find(string localPath)
    {
        lock (_lock)
        {
            return _items.GetValueOrDefault(PathUtil.Normalize(localPath));
        }
    }

    public bool Contains(string localPath) => Find(localPath) is not null;

    /// <summary>Queues photos for a folder below a root. A photo is sorted once: this replaces where it went before.</summary>
    public void Place(IEnumerable<string> localPaths, StorageRoot root, string relativeFolder)
    {
        lock (_lock)
        {
            foreach (var path in localPaths.Select(PathUtil.Normalize))
            {
                _items.Remove(path); // queued again: it goes to the end, as newly queued
                _items[path] = new OutboxItem(path, root.TargetId, root.RootId, relativeFolder);
            }

            Save();
        }
    }

    /// <summary>Puts photos back as they were (e.g. to undo queuing them): an item, or null for not in the Outbox.</summary>
    public void Restore(IEnumerable<(string LocalPath, OutboxItem? Item)> before)
    {
        lock (_lock)
        {
            foreach (var (localPath, item) in before)
            {
                var path = PathUtil.Normalize(localPath);
                _items.Remove(path);
                if (item is not null)
                {
                    _items[path] = item;
                }
            }

            Save();
        }
    }

    /// <summary>Takes photos out of the Outbox (e.g. back to the Inbox); the files are not touched.</summary>
    public void Remove(IEnumerable<string> localPaths)
    {
        lock (_lock)
        {
            var changed = false;
            foreach (var path in localPaths.Select(PathUtil.Normalize))
            {
                changed |= _items.Remove(path);
            }

            if (changed)
            {
                Save();
            }
        }
    }

    /// <summary>Photos moved on this computer by PhotoSift: their places follow them.</summary>
    public void Moved(IEnumerable<(string From, string To)> moves)
    {
        lock (_lock)
        {
            var changed = false;
            foreach (var (from, to) in moves)
            {
                if (_items.Remove(PathUtil.Normalize(from), out var item))
                {
                    var path = PathUtil.Normalize(to);
                    _items[path] = item with { LocalPath = path };
                    changed = true;
                }
            }

            if (changed)
            {
                Save();
            }
        }
    }

    /// <summary>
    /// A folder renamed or moved on this computer by PhotoSift: its photos follow, and so do photos waiting to be moved
    /// into it (or a folder in it).
    /// </summary>
    public void FolderMoved(string from, string to)
    {
        from = PathUtil.Normalize(from);
        to = PathUtil.Normalize(to);
        string Follow(string path) =>
            PathUtil.Comparer.Equals(path, from) ? to : PathUtil.IsInFolder(path, from) ? to + path[from.Length..] : path;

        lock (_lock)
        {
            var changed = false;
            foreach (var item in _items.Values.ToList())
            {
                var moved = item with { LocalPath = Follow(item.LocalPath) };
                if (moved.TargetId == LocalStorageTarget.TargetId)
                {
                    moved = WithLocalFolder(moved, Follow(LocalFolderOf(moved)));
                }

                if (moved != item)
                {
                    _items.Remove(item.LocalPath);
                    _items[moved.LocalPath] = moved;
                    changed = true;
                }
            }

            if (changed)
            {
                Save();
            }
        }
    }

    /// <summary>For a photo waiting to be moved on this computer: the full path of the folder it goes to.</summary>
    public static string LocalFolderOf(OutboxItem item) =>
        PathUtil.Normalize(item.RelativeFolder.Length == 0
            ? item.RootId
            : Path.Combine([item.RootId, .. item.RelativeFolder.Split('/', StringSplitOptions.RemoveEmptyEntries)]));

    /// <summary>The same item going to <paramref name="folder"/>: below its root when it is in it, otherwise as a root of its own.</summary>
    private static OutboxItem WithLocalFolder(OutboxItem item, string folder)
    {
        var root = PathUtil.Normalize(item.RootId);
        folder = PathUtil.Normalize(folder);
        if (PathUtil.Comparer.Equals(folder, root))
        {
            return item with { RelativeFolder = string.Empty };
        }

        return PathUtil.IsInFolder(folder, root)
            ? item with { RelativeFolder = Path.GetRelativePath(root, folder).Replace(Path.DirectorySeparatorChar, '/') }
            : item with { RootId = folder, RelativeFolder = string.Empty };
    }

    /// <summary>Copied, with the contents the target confirmed.</summary>
    public void MarkDone(IEnumerable<(string LocalPath, ContentHash Hash)> copied)
    {
        lock (_lock)
        {
            foreach (var (localPath, hash) in copied)
            {
                var path = PathUtil.Normalize(localPath);
                if (_items.TryGetValue(path, out var item))
                {
                    _items[path] = item with { Status = OutboxStatus.Done, Hash = hash, Approved = false };
                }
            }

            Save();
        }
    }

    /// <summary>Photos approved in a review, as their copy starts (so it can be resumed after a pause or a restart).</summary>
    public void MarkApproved(IEnumerable<string> localPaths)
    {
        lock (_lock)
        {
            foreach (var path in localPaths.Select(PathUtil.Normalize))
            {
                if (_items.TryGetValue(path, out var item) && item.Status == OutboxStatus.Waiting)
                {
                    _items[path] = item with { Approved = true };
                }
            }

            Save();
        }
    }

    /// <summary>A copy ran to its end: photos left waiting (failed or skipped) go through a review again next time.</summary>
    public void ClearApproved()
    {
        lock (_lock)
        {
            foreach (var item in _items.Values.Where(i => i.Approved).ToList())
            {
                _items[item.LocalPath] = item with { Approved = false };
            }

            Save();
        }
    }

    /// <summary>Starts over: every photo is taken out and the planned folders are forgotten. Files and targets are not touched.</summary>
    public void Clear()
    {
        lock (_lock)
        {
            _items.Clear();
            _plannedFolders.Clear();
            Save();
        }
    }

    public void AddPlannedFolder(StorageRoot root, string relativeFolder)
    {
        lock (_lock)
        {
            if (relativeFolder.Length > 0 && _plannedFolders.Add(PlannedPrefix(root) + relativeFolder))
            {
                Save();
            }
        }
    }

    /// <summary>Forgets planned folders of a root (e.g. the target has them now, or an empty one was deleted).</summary>
    public void RemovePlannedFolders(StorageRoot root, IEnumerable<string> relativeFolders)
    {
        lock (_lock)
        {
            var changed = false;
            foreach (var folder in relativeFolders.ToList())
            {
                changed |= _plannedFolders.Remove(PlannedPrefix(root) + folder);
            }

            if (changed)
            {
                Save();
            }
        }
    }

    private static string PlannedPrefix(StorageRoot root) => $"{root.TargetId}{Separator}{root.RootId}{Separator}";

    private void Load()
    {
        if (_settings?.GetSetting(_key) is not { } json)
        {
            return;
        }

        try
        {
            if (JsonSerializer.Deserialize<Stored>(json) is not { } stored)
            {
                return;
            }

            foreach (var item in stored.Items ?? [])
            {
                if (item.LocalPath is { Length: > 0 } && FromStored(item) is { } loaded)
                {
                    _items[loaded.LocalPath] = loaded;
                }
            }

            foreach (var planned in stored.PlannedFolders ?? [])
            {
                // Before targets, planned folders were Drive's only: "<folder id>\u001f<path>".
                _plannedFolders.Add(planned.Count(c => c == Separator) == 1 ? $"{GoogleDriveStorageTarget.TargetId}{Separator}{planned}" : planned);
            }
        }
        catch (JsonException)
        {
            // A damaged setting starts with an empty Outbox; the photos themselves are not touched.
        }
    }

    /// <summary>A saved item as an Outbox item: in this form, or as saved before targets (moves and Drive uploads apart).</summary>
    private OutboxItem? FromStored(StoredItem stored)
    {
        var path = PathUtil.Normalize(stored.LocalPath!);
        var status = stored.Status ?? OutboxStatus.Waiting;
        var approved = stored.Approved ?? false;
        if (stored.TargetId is { Length: > 0 } targetId && stored.RootId is { } rootId)
        {
            return new OutboxItem(path, targetId, rootId, stored.RelativeFolder ?? string.Empty, status, stored.Hash, approved);
        }

        if (stored.MoveTo is { Length: > 0 } moveTo)
        {
            // A move on this computer: below the photo folder when it is in it, otherwise to that folder itself.
            var local = new OutboxItem(path, LocalStorageTarget.TargetId, _library, string.Empty, status, null, approved);
            return WithLocalFolder(local, moveTo);
        }

        return new OutboxItem(path, GoogleDriveStorageTarget.TargetId, stored.DriveRoot ?? string.Empty, stored.DriveFolder ?? string.Empty,
            status, stored.Md5 is { Length: > 0 } md5 ? ContentHash.Md5(md5) : null, approved);
    }

    private void Save() =>
        _settings?.SetSetting(_key, JsonSerializer.Serialize(new Stored(
            _items.Values.Select(i => new StoredItem(i.LocalPath, i.TargetId, i.RootId, i.RelativeFolder, i.Status, i.Hash, i.Approved)).ToList(),
            _plannedFolders.Order(StringComparer.OrdinalIgnoreCase).ToList()), SaveOptions));

    // The fields of the form before targets are only read, never written.
    private static readonly JsonSerializerOptions SaveOptions = new() { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };

    private sealed record Stored(List<StoredItem>? Items, List<string>? PlannedFolders);

    /// <summary>An item as saved: this form, plus the fields of the form before targets (only read).</summary>
    private sealed record StoredItem(
        string? LocalPath,
        string? TargetId,
        string? RootId,
        string? RelativeFolder,
        OutboxStatus? Status,
        ContentHash? Hash,
        bool? Approved,
        string? DriveFolder = null,
        string? Md5 = null,
        string? MoveTo = null,
        string? DriveRoot = null);
}
