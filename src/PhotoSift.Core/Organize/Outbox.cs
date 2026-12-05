using System.Text.Json;

namespace PhotoSift.Core.Organize;

/// <summary>Where a photo in the Outbox stands.</summary>
public enum OutboxStatus
{
    /// <summary>Queued: not moved or uploaded yet.</summary>
    Waiting,

    /// <summary>Uploaded, and Drive confirmed its contents (MD5).</summary>
    Uploaded,
}

/// <summary>A photo on this computer in the Outbox: to be moved to a folder on this computer, or uploaded to a Drive folder.</summary>
/// <param name="LocalPath">The photo on this computer.</param>
/// <param name="DriveFolder">For an upload: the Drive folder, below the Drive folder in the tree ("2024/Summer"; "" for that folder itself).</param>
/// <param name="Md5">Once uploaded: its contents as Drive confirmed them.</param>
/// <param name="Approved">
/// Waiting, and approved for uploading in a review: an upload of it started and was paused or cut off (e.g. the
/// computer was turned off). It is resumed without a new review.
/// </param>
/// <param name="MoveTo">For a move on this computer: the folder it goes to; null for an upload.</param>
/// <param name="DriveRoot">For an upload: the id of the Drive folder in the tree when it was placed.</param>
public sealed record OutboxItem(
    string LocalPath,
    string DriveFolder,
    OutboxStatus Status = OutboxStatus.Waiting,
    string? Md5 = null,
    bool Approved = false,
    string? MoveTo = null,
    string? DriveRoot = null)
{
    public bool IsMove => MoveTo is not null;
}

/// <summary>
/// The Outbox in Organize: photos sorted into folders but not moved or uploaded yet. Photos dropped on a folder on this
/// computer wait to be moved there; photos dropped on a Google Drive folder wait to be uploaded there. Nothing moves
/// and nothing is sent until the user runs the queue. Also Drive folders created in Organize that are not in Drive
/// yet (planned). Remembered per photo folder, so sorting can go on another day.
/// </summary>
public sealed class Outbox
{
    private const string SettingPrefix = "organize.outbox:";

    // Planned folders are kept with the Drive folder they belong to: "<id>\u001f<path>".
    private const char RootSeparator = '\u001f';

    private readonly ISettingsStore? _settings;
    private readonly string _key;
    private readonly Dictionary<string, OutboxItem> _items = new(PathUtil.Comparer);
    private readonly HashSet<string> _plannedFolders = new(StringComparer.OrdinalIgnoreCase);

    // The Outbox is read while photos are listed in the background, and changed on the UI thread.
    private readonly Lock _lock = new();

    public Outbox(ISettingsStore? settings, string library)
    {
        _settings = settings;
        _key = SettingPrefix + PathUtil.Normalize(library);
        Load();
    }

    /// <summary>The id of the Google Drive folder in the tree now (null without one): uploads are for it.</summary>
    public string? DriveRootId { get; set; }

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

    /// <summary>Photos waiting to be moved to a folder on this computer.</summary>
    public IReadOnlyList<OutboxItem> Moves => Items.Where(i => i.IsMove).ToList();

    /// <summary>Photos waiting to be uploaded to the Drive folder in the tree now.</summary>
    public IReadOnlyList<OutboxItem> Waiting =>
        Items.Where(i => i is { IsMove: false, Status: OutboxStatus.Waiting } && i.DriveRoot == DriveRootId).ToList();

    /// <summary>Photos uploaded to the Drive folder in the tree now.</summary>
    public IReadOnlyList<OutboxItem> Uploaded =>
        Items.Where(i => i is { IsMove: false, Status: OutboxStatus.Uploaded } && i.DriveRoot == DriveRootId).ToList();

    /// <summary>Photos placed in another Drive folder than the one in the tree now: not uploaded until it is chosen again.</summary>
    public IReadOnlyList<OutboxItem> OtherDrive => Items.Where(i => !i.IsMove && i.DriveRoot != DriveRootId).ToList();

    /// <summary>Waiting photos of an upload that was paused or cut off: resumed without a new review.</summary>
    public IReadOnlyList<OutboxItem> Paused => Waiting.Where(i => i.Approved).ToList();

    /// <summary>Drive folders created in Organize that are not in Drive yet ("2025/Ski trip"); created on upload.</summary>
    public IReadOnlyCollection<string> PlannedFolders
    {
        get
        {
            lock (_lock)
            {
                var prefix = (DriveRootId ?? string.Empty) + RootSeparator;
                return _plannedFolders.Where(p => p.StartsWith(prefix, StringComparison.Ordinal)).Select(p => p[prefix.Length..]).ToList();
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

    /// <summary>Queues photos for uploading to a Drive folder. A photo is sorted once: this replaces where it went before.</summary>
    public void Place(IEnumerable<string> localPaths, string driveFolder) =>
        Put(localPaths, path => new OutboxItem(path, driveFolder, DriveRoot: DriveRootId));

    /// <summary>Queues photos for moving to a folder on this computer. A photo is sorted once: this replaces where it went before.</summary>
    public void PlaceMove(IEnumerable<string> localPaths, string folder) =>
        Put(localPaths, path => new OutboxItem(path, string.Empty, MoveTo: PathUtil.Normalize(folder)));

    private void Put(IEnumerable<string> localPaths, Func<string, OutboxItem> item)
    {
        lock (_lock)
        {
            foreach (var path in localPaths.Select(PathUtil.Normalize))
            {
                _items.Remove(path); // queued again: it goes to the end, as newly queued
                _items[path] = item(path);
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

    /// <summary>A folder renamed or moved on this computer by PhotoSift: its photos and the moves into it follow.</summary>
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
                var moved = item with { LocalPath = Follow(item.LocalPath), MoveTo = item.MoveTo is { } target ? Follow(target) : null };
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

    /// <summary>Uploaded, with the contents Drive confirmed.</summary>
    public void MarkUploaded(IEnumerable<(string LocalPath, string Md5)> uploaded)
    {
        lock (_lock)
        {
            foreach (var (localPath, md5) in uploaded)
            {
                var path = PathUtil.Normalize(localPath);
                if (_items.TryGetValue(path, out var item) && !item.IsMove)
                {
                    _items[path] = item with { Status = OutboxStatus.Uploaded, Md5 = md5, Approved = false };
                }
            }

            Save();
        }
    }

    /// <summary>Photos approved in a review, as their upload starts (so it can be resumed after a pause or a restart).</summary>
    public void MarkApproved(IEnumerable<string> localPaths)
    {
        lock (_lock)
        {
            foreach (var path in localPaths.Select(PathUtil.Normalize))
            {
                if (_items.TryGetValue(path, out var item) && item is { IsMove: false, Status: OutboxStatus.Waiting })
                {
                    _items[path] = item with { Approved = true };
                }
            }

            Save();
        }
    }

    /// <summary>An upload ran to its end: photos left waiting (failed or skipped) go through a review again next time.</summary>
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

    /// <summary>Starts over: every photo is taken out and the planned folders are forgotten. Files and Drive are not touched.</summary>
    public void Clear()
    {
        lock (_lock)
        {
            _items.Clear();
            _plannedFolders.Clear();
            Save();
        }
    }

    public void AddPlannedFolder(string driveFolder)
    {
        lock (_lock)
        {
            if (driveFolder.Length > 0 && _plannedFolders.Add($"{DriveRootId}{RootSeparator}{driveFolder}"))
            {
                Save();
            }
        }
    }

    /// <summary>Forgets planned folders of the Drive folder in the tree (e.g. Drive has them now, or an empty one was deleted).</summary>
    public void RemovePlannedFolders(IEnumerable<string> driveFolders)
    {
        lock (_lock)
        {
            var changed = false;
            foreach (var folder in driveFolders.ToList())
            {
                changed |= _plannedFolders.Remove($"{DriveRootId}{RootSeparator}{folder}");
            }

            if (changed)
            {
                Save();
            }
        }
    }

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
                if (item.LocalPath is { Length: > 0 } && item.DriveFolder is not null)
                {
                    var path = PathUtil.Normalize(item.LocalPath);
                    _items[path] = item with { LocalPath = path };
                }
            }

            _plannedFolders.UnionWith(stored.PlannedFolders ?? []);
        }
        catch (JsonException)
        {
            // A damaged setting starts with an empty Outbox; the photos themselves are not touched.
        }
    }

    private void Save() =>
        _settings?.SetSetting(_key, JsonSerializer.Serialize(new Stored(_items.Values.ToList(), _plannedFolders.Order(StringComparer.OrdinalIgnoreCase).ToList())));

    private sealed record Stored(List<OutboxItem>? Items, List<string>? PlannedFolders);
}
