using System.Text.Json;

namespace PhotoSift.Core.Organize;

/// <summary>Where a photo placed in a Google Drive folder stands.</summary>
public enum OutboxStatus
{
    /// <summary>Placed in a Drive folder; not uploaded yet.</summary>
    Waiting,

    /// <summary>Uploaded, and Drive confirmed its contents (MD5).</summary>
    Uploaded,
}

/// <summary>A photo on this computer placed in a Google Drive folder.</summary>
/// <param name="LocalPath">The photo on this computer.</param>
/// <param name="DriveFolder">The Drive folder, below the paired folder ("2024/Summer"; "" for the paired folder itself).</param>
/// <param name="Md5">Once uploaded: its contents as Drive confirmed them.</param>
/// <param name="Approved">
/// Waiting, and approved for uploading in a review: an upload of it started and was paused or cut off (e.g. the
/// computer was turned off). It is resumed without a new review.
/// </param>
public sealed record OutboxItem(
    string LocalPath, string DriveFolder, OutboxStatus Status = OutboxStatus.Waiting, string? Md5 = null, bool Approved = false);

/// <summary>
/// The Outbox in Organize: photos placed in Google Drive folders, to be uploaded when the user clicks Upload, and
/// Drive folders created in Organize that are not in Drive yet (planned). Nothing in Drive changes until then.
/// Remembered per Google account and paired Drive folder, so placing can go on another day.
/// </summary>
public sealed class Outbox
{
    private const string SettingPrefix = "organize.outbox:";

    private readonly ISettingsStore? _settings;
    private readonly string _key;
    private readonly Dictionary<string, OutboxItem> _items = new(PathUtil.Comparer);
    private readonly HashSet<string> _plannedFolders = new(StringComparer.OrdinalIgnoreCase);

    // The Outbox is read while photos are listed in the background, and changed on the UI thread.
    private readonly Lock _lock = new();

    public Outbox(ISettingsStore? settings, string accountId, string driveFolderId)
    {
        _settings = settings;
        _key = $"{SettingPrefix}{accountId}:{driveFolderId}";
        Load();
    }

    /// <summary>The photos placed, in the order they were placed.</summary>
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

    public IReadOnlyList<OutboxItem> Waiting => Items.Where(i => i.Status == OutboxStatus.Waiting).ToList();

    public IReadOnlyList<OutboxItem> Uploaded => Items.Where(i => i.Status == OutboxStatus.Uploaded).ToList();

    /// <summary>Waiting photos of an upload that was paused or cut off: resumed without a new review.</summary>
    public IReadOnlyList<OutboxItem> Paused => Items.Where(i => i is { Status: OutboxStatus.Waiting, Approved: true }).ToList();

    /// <summary>Drive folders created in Organize that are not in Drive yet ("2025/Ski trip"); created on upload.</summary>
    public IReadOnlyCollection<string> PlannedFolders
    {
        get
        {
            lock (_lock)
            {
                return _plannedFolders.ToList();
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

    /// <summary>Places photos in a Drive folder (again, when already placed: the new folder wins, and it waits again).</summary>
    public void Place(IEnumerable<string> localPaths, string driveFolder)
    {
        lock (_lock)
        {
            foreach (var path in localPaths.Select(PathUtil.Normalize))
            {
                _items.Remove(path); // placed again: it goes to the end, as newly placed
                _items[path] = new OutboxItem(path, driveFolder);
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

    /// <summary>A folder renamed or moved on this computer by PhotoSift: the places of its photos follow.</summary>
    public void FolderMoved(string from, string to)
    {
        from = PathUtil.Normalize(from);
        to = PathUtil.Normalize(to);
        Moved(Items.Select(i => i.LocalPath).Where(k => PathUtil.IsInFolder(k, from)).Select(k => (k, to + k[from.Length..])).ToList());
    }

    /// <summary>Uploaded, with the contents Drive confirmed.</summary>
    public void MarkUploaded(IEnumerable<(string LocalPath, string Md5)> uploaded)
    {
        lock (_lock)
        {
            foreach (var (localPath, md5) in uploaded)
            {
                var path = PathUtil.Normalize(localPath);
                if (_items.TryGetValue(path, out var item))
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
                if (_items.TryGetValue(path, out var item) && item.Status == OutboxStatus.Waiting)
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
            if (driveFolder.Length > 0 && _plannedFolders.Add(driveFolder))
            {
                Save();
            }
        }
    }

    /// <summary>Forgets planned folders (e.g. Drive has them now, or an empty one was deleted).</summary>
    public void RemovePlannedFolders(IEnumerable<string> driveFolders)
    {
        lock (_lock)
        {
            var changed = false;
            foreach (var folder in driveFolders.ToList())
            {
                changed |= _plannedFolders.Remove(folder);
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
