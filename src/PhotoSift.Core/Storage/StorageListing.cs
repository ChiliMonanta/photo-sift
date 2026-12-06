using PhotoSift.Core.Import;

namespace PhotoSift.Core.Storage;

/// <summary>
/// The folder a target is paired with in Organize.
/// </summary>
/// <param name="TargetId">The target: "local", "gdrive".</param>
/// <param name="AccountId">The account the root belongs to; null for a folder on this computer (Drive: the permission id).</param>
/// <param name="RootId">On this computer: the normalized absolute path. In Drive: the folder id.</param>
/// <param name="DisplayPath">For people, e.g. "My Drive/Photos" or "C:\Users\me\Pictures\Photos".</param>
public sealed record StorageRoot(string TargetId, string? AccountId, string RootId, string DisplayPath);

/// <summary>A photo or video in a target.</summary>
/// <param name="Id">On this computer: the full path. In Drive: the file id.</param>
/// <param name="RelativeFolder">Its folder below the root, with '/' between names; "" is the root.</param>
/// <param name="Hash">Its contents, when the target reports them while listing; null otherwise.</param>
/// <param name="ThumbnailLink">A preview the target makes (Drive), if any.</param>
public sealed record StorageEntry(
    string Id,
    string RelativeFolder,
    string Name,
    long Size,
    DateTime ModifiedUtc,
    ContentHash? Hash,
    string? ThumbnailLink = null);

/// <summary>A folder in a target's listing, with its own photos and videos (not its subfolders').</summary>
/// <param name="id">The target's id of the folder (Drive: the folder id), to read its files later; null when not known.</param>
public sealed class StorageFolder(string relativePath, string name, IReadOnlyList<StorageEntry> files, string? id = null)
{
    /// <summary>The target's id of the folder (Drive: the folder id); null when not known.</summary>
    public string? Id { get; } = id;

    /// <summary>Below the root, with '/' between names; "" is the root itself.</summary>
    public string RelativePath { get; } = relativePath;

    public string Name { get; } = name;

    public IReadOnlyList<StorageEntry> Files { get; } = files;
}

/// <summary>
/// A target's root read once, with all its subfolders (metadata only for remote targets). Folders are keyed by their
/// path below the root, ignoring case, as on Windows: folders whose names differ only by case are one.
/// </summary>
public sealed class StorageListing
{
    private readonly Dictionary<string, StorageFolder> _folders = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<ContentHash, string>? _folderByHash;

    /// <param name="folders">The root ("") and its subfolders; a folder given twice (also by case) adds its files to the first.</param>
    public StorageListing(StorageRoot root, DateTime readUtc, IEnumerable<StorageFolder> folders)
    {
        Root = root;
        ReadUtc = readUtc;
        foreach (var folder in folders)
        {
            _folders[folder.RelativePath] = _folders.TryGetValue(folder.RelativePath, out var first)
                ? new StorageFolder(first.RelativePath, first.Name, [.. first.Files, .. folder.Files], first.Id)
                : folder;
        }
    }

    public StorageRoot Root { get; }

    /// <summary>When it was read.</summary>
    public DateTime ReadUtc { get; }

    /// <summary>The folders by their path below the root, ignoring case ("" is the root).</summary>
    public IReadOnlyDictionary<string, StorageFolder> Folders => _folders;

    /// <summary>
    /// The folder (path below the root) of a file with these contents, anywhere in the root; with several, the first by
    /// path. Null when no file has them (files listed without a hash never match).
    /// </summary>
    public string? FolderOf(ContentHash hash)
    {
        _folderByHash ??= _folders.Values
            .OrderBy(f => f.RelativePath, StringComparer.OrdinalIgnoreCase)
            .SelectMany(f => f.Files.Where(e => e.Hash is not null).Select(e => (Hash: e.Hash!.Value, f.RelativePath)))
            .GroupBy(x => x.Hash)
            .ToDictionary(g => g.Key, g => g.First().RelativePath);
        return _folderByHash.GetValueOrDefault(hash);
    }
}

/// <summary>Which files storage targets show: photos and videos.</summary>
public static class StorageMedia
{
    /// <summary>
    /// A photo or video: by its name, as on this computer, or by its type (e.g. "image/heic") when the name has no
    /// known extension.
    /// </summary>
    public static bool IsMedia(string name, string? mimeType = null) =>
        MediaFormats.IsSupported(name) ||
        mimeType?.StartsWith("image/", StringComparison.Ordinal) == true ||
        mimeType?.StartsWith("video/", StringComparison.Ordinal) == true;
}
