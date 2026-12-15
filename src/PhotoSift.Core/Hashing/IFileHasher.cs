namespace PhotoSift.Core.Hashing;

public interface IFileHasher
{
    /// <summary>Computes the content hash of a file as a lowercase hexadecimal string.</summary>
    Task<string> ComputeHashAsync(string path, CancellationToken cancellationToken = default);

    /// <summary>
    /// The MD5 and, for an iPhone JPEG, the MD5 without Apple's Live Photo ID (see <see cref="AppleContentId"/>).
    /// Hashers that only compute the MD5 give no second hash: their files are then only compared by MD5.
    /// </summary>
    async Task<ContentHashes> ComputeHashesAsync(string path, CancellationToken cancellationToken = default) =>
        new(await ComputeHashAsync(path, cancellationToken).ConfigureAwait(false), null);
}
