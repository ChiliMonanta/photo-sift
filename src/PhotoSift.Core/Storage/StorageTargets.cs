namespace PhotoSift.Core.Storage;

/// <summary>The storage targets the app has (docs/storage-adapters.md §6.1): a folder on this computer, and Google Drive where it is supported.</summary>
public sealed class StorageTargets
{
    private readonly List<IStorageTarget> _all;

    public StorageTargets(params IEnumerable<IStorageTarget> targets)
    {
        _all = targets.ToList();
        if (_all.GroupBy(t => t.Id).FirstOrDefault(g => g.Count() > 1) is { } twice)
        {
            throw new ArgumentException($"Two storage targets have the id \"{twice.Key}\".", nameof(targets));
        }
    }

    public IReadOnlyList<IStorageTarget> All => _all;

    /// <summary>The target with this id (as stored in the Outbox), or null when the app has none.</summary>
    public IStorageTarget? Get(string id) => _all.FirstOrDefault(t => t.Id == id);
}

/// <summary>Paths below a root, as targets use them: '/' between names, "" for the root itself.</summary>
public static class StoragePaths
{
    /// <summary>The path of <paramref name="folder"/> below the folder <paramref name="root"/> on this computer.</summary>
    public static string RelativeFolderOf(string root, string folder)
    {
        var relative = Path.GetRelativePath(PathUtil.Normalize(root), PathUtil.Normalize(folder));
        return relative == "." ? string.Empty : relative.Replace(Path.DirectorySeparatorChar, '/');
    }
}
