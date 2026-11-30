using PhotoSift.Core.Deletion;
using PhotoSift.Core.Hashing;
using PhotoSift.Core.Import;

namespace PhotoSift.Core.Upload;

/// <param name="Kept">Files that stay on this computer, with the reason.</param>
public sealed record LocalRemovalReport(int Moved, long BytesMoved, IReadOnlyList<string> Kept);

/// <summary>The local files whose contents are in Google Drive, found without moving anything.</summary>
/// <param name="Kept">Files that would stay on this computer, with the reason.</param>
public sealed record LocalRemovalCheck(IReadOnlyList<ImportItem> InDrive, IReadOnlyList<string> Kept)
{
    public long Bytes => InDrive.Sum(f => f.Size);
}

/// <summary>
/// Moves the local photos and videos of an upload whose contents are in Google Drive to the OS
/// trash, to free space on this computer. Each file is hashed again (not from the cache) right
/// before it is moved, and moved only if Drive has a file with that MD5 in the Drive folder of the
/// upload (<see cref="UploadPlan.IsInDrive"/>). Files that failed, were not uploaded, or changed
/// are kept; folders and other files are left as they are.
/// </summary>
public sealed class UploadedFilesRemover(ITrashService trash, IFileHasher? hasher = null)
{
    private readonly IFileHasher _hasher = hasher ?? new Md5FileHasher();

    /// <summary>Checks and moves in one pass, e.g. right after an upload the user already confirmed.</summary>
    public async Task<LocalRemovalReport> RemoveAsync(
        UploadPlan plan, IProgress<string>? status = null, CancellationToken cancellationToken = default) =>
        await MoveAsync(plan, await ListAsync(plan, cancellationToken).ConfigureAwait(false), status, cancellationToken)
            .ConfigureAwait(false);

    /// <summary>Finds the files that can be moved, without moving anything (to ask the user first).</summary>
    public async Task<LocalRemovalCheck> CheckAsync(
        UploadPlan plan, IProgress<string>? status = null, CancellationToken cancellationToken = default)
    {
        var files = await ListAsync(plan, cancellationToken).ConfigureAwait(false);
        var inDrive = new List<ImportItem>();
        var kept = new List<string>();
        var done = 0;
        foreach (var file in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            status?.Report($"Checking the local files… {++done:N0} of {files.Count:N0}");
            if (await WhyKeptAsync(plan, file, cancellationToken).ConfigureAwait(false) is { } reason)
            {
                kept.Add($"{file.RelativePath}: {reason}");
            }
            else
            {
                inDrive.Add(file);
            }
        }

        return new LocalRemovalCheck(inDrive, kept);
    }

    /// <summary>Moves <paramref name="files"/> to the trash, each checked again right before.</summary>
    public async Task<LocalRemovalReport> MoveAsync(
        UploadPlan plan, IReadOnlyList<ImportItem> files, IProgress<string>? status = null, CancellationToken cancellationToken = default)
    {
        int moved = 0, done = 0;
        long bytes = 0;
        var kept = new List<string>();
        foreach (var file in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            status?.Report($"Moving uploaded files to the trash… {++done:N0} of {files.Count:N0}");
            try
            {
                if (await WhyKeptAsync(plan, file, cancellationToken).ConfigureAwait(false) is { } reason)
                {
                    kept.Add($"{file.RelativePath}: {reason}");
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

    private static async Task<List<ImportItem>> ListAsync(UploadPlan plan, CancellationToken cancellationToken)
    {
        var files = new List<ImportItem>();
        await foreach (var item in new FolderImportSource(plan.LocalFolder).EnumerateAsync(null, cancellationToken).ConfigureAwait(false))
        {
            files.Add(item);
        }

        return files;
    }

    /// <summary>Null when the file's contents (hashed now) are in Drive; otherwise why it is kept.</summary>
    private async Task<string?> WhyKeptAsync(UploadPlan plan, ImportItem file, CancellationToken cancellationToken)
    {
        if (file.Size == 0)
        {
            return "the file is empty, so it is not uploaded and is kept.";
        }

        try
        {
            var md5 = await _hasher.ComputeHashAsync(file.Key, cancellationToken).ConfigureAwait(false);
            return plan.IsInDrive(md5) ? null : "it is not in Google Drive (not uploaded, failed, or changed), so it is kept.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"it could not be read ({ex.Message}), so it is kept.";
        }
    }
}
