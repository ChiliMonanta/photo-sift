namespace PhotoSift.Core.Storage;

/// <summary>A photo on this computer looked for in a target by its contents.</summary>
/// <param name="Hash">Its contents in the target's kind of hash; null when it could not be read.</param>
/// <param name="Folder">The target's folder with the same contents ("2024/Summer"), or null when the target has none.</param>
public sealed record MatchedFile(string Path, ContentHash? Hash, string? Folder)
{
    public bool IsInTarget => Folder is not null;
}

/// <summary>Photos on this computer looked for in a target, with the ones that could not be read.</summary>
public sealed class StorageMatch
{
    public Dictionary<string, MatchedFile> Files { get; } = new(PathUtil.Comparer);

    public List<string> Problems { get; } = [];
}

/// <summary>
/// Looks for photos on this computer in a target's listing, by contents (docs/storage-adapters.md §6.3): each is read and
/// hashed in the target's kind of hash (every time: no hash is cached) and found with <see cref="StorageListing.FolderOf"/>. Only for
/// targets whose listing includes hashes.
/// </summary>
public static class StorageMirror
{
    /// <param name="hashed">Receives (photos checked, photos in all) while the photos are hashed.</param>
    public static async Task<StorageMatch> MatchAsync(
        IReadOnlyList<FileInfo> files,
        StorageListing listing,
        IContentHasher hasher,
        IProgress<(int Done, int Total)>? hashed = null,
        CancellationToken cancellationToken = default)
    {
        var match = new StorageMatch();
        var done = 0;
        foreach (var file in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var hash = await HashAsync(file, hasher, listing.Root, match.Problems, cancellationToken).ConfigureAwait(false);
            hashed?.Report((++done, files.Count));
            match.Files[file.FullName] = new MatchedFile(file.FullName, hash, hash is { } h ? listing.FolderOf(h) : null);
        }

        return match;
    }

    private static async Task<ContentHash?> HashAsync(
        FileInfo file, IContentHasher hasher, StorageRoot root, List<string> problems, CancellationToken cancellationToken)
    {
        try
        {
            return await hasher.ComputeAsync(file.FullName, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            problems.Add($"{file.FullName}: could not be read, so it is not known whether it is in {root.DisplayPath}: {ex.Message}");
            return null;
        }
    }
}
