using PhotoSift.Core.Deletion;
using PhotoSift.Core.Hashing;
using PhotoSift.Core.Import;

namespace PhotoSift.Core.Upload;

/// <param name="Kept">Files that stay on this computer, with the reason.</param>
public sealed record LocalRemovalReport(int Moved, long BytesMoved, IReadOnlyList<string> Kept);

/// <summary>
/// After an upload, moves the local photos and videos whose contents are in Google Drive to the
/// OS trash, to free space on this computer. Each file is hashed again right before it is moved,
/// and moved only if Drive has a file with that MD5 in the Drive folder of the upload. Files that
/// failed, were not uploaded, or changed are kept; folders and other files are left as they are.
/// </summary>
public sealed class UploadedFilesRemover(ITrashService trash, IFileHasher? hasher = null)
{
    private readonly IFileHasher _hasher = hasher ?? new Md5FileHasher();

    public async Task<LocalRemovalReport> RemoveAsync(
        UploadPlan plan, IProgress<string>? status = null, CancellationToken cancellationToken = default)
    {
        var files = new List<ImportItem>();
        await foreach (var item in new FolderImportSource(plan.LocalFolder).EnumerateAsync(null, cancellationToken).ConfigureAwait(false))
        {
            files.Add(item);
        }

        int moved = 0, done = 0;
        long bytes = 0;
        var kept = new List<string>();
        foreach (var file in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            status?.Report($"Moving uploaded files to the trash… {++done:N0} of {files.Count:N0}");
            if (file.Size == 0)
            {
                kept.Add($"{file.RelativePath}: the file is empty, so it is not uploaded and is kept.");
                continue;
            }

            try
            {
                // A fresh hash, not a cached one: the file must be exactly what Drive has.
                var md5 = await _hasher.ComputeHashAsync(file.Key, cancellationToken).ConfigureAwait(false);
                if (!plan.IsInDrive(md5))
                {
                    kept.Add($"{file.RelativePath}: it is not in Google Drive (not uploaded, failed, or changed), so it is kept.");
                    continue;
                }

                await trash.MoveToTrashAsync(file.Key, cancellationToken).ConfigureAwait(false);
                if (File.Exists(file.Key))
                {
                    kept.Add($"{file.RelativePath}: it could not be moved to the trash.");
                    continue;
                }

                moved++;
                bytes += file.Size;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                kept.Add($"{file.RelativePath}: {ex.Message}");
            }
        }

        return new LocalRemovalReport(moved, bytes, kept);
    }
}
