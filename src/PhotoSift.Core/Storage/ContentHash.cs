using PhotoSift.Core.Caching;
using PhotoSift.Core.Hashing;

namespace PhotoSift.Core.Storage;

/// <summary>A kind of content hash a storage target compares by.</summary>
public enum HashKind
{
    /// <summary>MD5, as lowercase hex (Google Drive's <c>md5Checksum</c>, PhotoSift's own hashes).</summary>
    Md5,

    // Later: QuickXor (OneDrive), DropboxContentHash, Crc64Nvme and S3Etag (AWS S3).
}

/// <summary>
/// A file's contents as a target identifies them: the kind of hash and its value. Two hashes are equal when they are of
/// the same kind and their values are equal ignoring case (hex digits may come in either case).
/// </summary>
public readonly record struct ContentHash(HashKind Kind, string Value)
{
    /// <summary>An MD5 hash, kept as lowercase hex.</summary>
    public static ContentHash Md5(string value) => new(HashKind.Md5, value.ToLowerInvariant());

    public bool Equals(ContentHash other) =>
        Kind == other.Kind && string.Equals(Value, other.Value, StringComparison.OrdinalIgnoreCase);

    public override int GetHashCode() => HashCode.Combine(Kind, StringComparer.OrdinalIgnoreCase.GetHashCode(Value ?? string.Empty));

    public override string ToString() => $"{Kind}:{Value}";
}

/// <summary>Computes one kind of content hash of a local file, to compare it with what a target reports.</summary>
public interface IContentHasher
{
    HashKind Kind { get; }

    Task<ContentHash> ComputeAsync(string localPath, CancellationToken cancellationToken);
}

/// <summary>MD5 of a local file, by an <see cref="IFileHasher"/> (by default <see cref="Md5FileHasher"/>).</summary>
public sealed class Md5ContentHasher(IFileHasher? hasher = null) : IContentHasher
{
    private readonly IFileHasher _hasher = hasher ?? new Md5FileHasher();

    public HashKind Kind => HashKind.Md5;

    public async Task<ContentHash> ComputeAsync(string localPath, CancellationToken cancellationToken) =>
        ContentHash.Md5(await _hasher.ComputeHashAsync(localPath, cancellationToken).ConfigureAwait(false));
}

/// <summary>
/// The hash cache by kind of hash. It holds MD5 only for now; another kind is added (with the kind in the cache's
/// key) together with the first target that needs it, so call sites already say which kind they mean.
/// </summary>
public static class HashCacheExtensions
{
    /// <summary>The cached hash of an unchanged file (same size and date), or null.</summary>
    public static ContentHash? TryGet(this IHashCache cache, HashKind kind, string path, long size, DateTime lastWriteUtc)
    {
        EnsureSupported(kind);
        return cache.TryGet(path, size, lastWriteUtc) is { } md5 ? ContentHash.Md5(md5) : null;
    }

    public static void Set(this IHashCache cache, string path, long size, DateTime lastWriteUtc, ContentHash hash)
    {
        EnsureSupported(hash.Kind);
        cache.Set(path, size, lastWriteUtc, hash.Value);
    }

    private static void EnsureSupported(HashKind kind)
    {
        if (kind != HashKind.Md5)
        {
            throw new NotSupportedException($"The hash cache holds MD5 only, not {kind}.");
        }
    }
}
