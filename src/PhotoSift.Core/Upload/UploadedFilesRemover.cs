using PhotoSift.Core.Deletion;
using PhotoSift.Core.Hashing;
using PhotoSift.Core.Import;

namespace PhotoSift.Core.Upload;

/// <param name="Kept">Files (and folders) that stay on this computer, with the reason.</param>
/// <param name="FoldersMoved">Folders left empty by the move, moved to the trash too.</param>
/// <param name="FoldersKept">Folders that held moved files but stay, with the reason (what is left in them, or the error).</param>
public sealed record LocalRemovalReport(int Moved, long BytesMoved, IReadOnlyList<string> Kept, int FoldersMoved = 0,
    IReadOnlyList<string>? FoldersKept = null);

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
/// are kept, and other files (e.g. <c>.txt</c>, sidecar files) are left as they are.
/// Folders this move left empty are moved to the trash too, deepest first: only folders that held a
/// moved file (or such a folder), never a subfolder that was empty already, and never <c>keepFolder</c>.
/// The uploaded folder itself goes when it is empty, also when it was empty before (the user asked for it to
/// go). A folder that held moved files but is kept says why (what it still contains, or the error).
/// Windows' own hidden files (<c>Thumbs.db</c>, <c>desktop.ini</c>) and macOS's <c>.DS_Store</c> do not
/// count as contents; they go to the trash with the folder.
/// </summary>
public sealed class UploadedFilesRemover(ITrashService trash, IFileHasher? hasher = null)
{
    private readonly IFileHasher _hasher = hasher ?? new Md5FileHasher();

    /// <summary>Files that do not make a folder "not empty": created by the OS, not by the user.</summary>
    private static readonly HashSet<string> SystemFiles = new(StringComparer.OrdinalIgnoreCase) { "Thumbs.db", "desktop.ini", ".DS_Store" };

    /// <summary>Checks and moves in one pass, e.g. right after an upload the user already confirmed.</summary>
    /// <param name="keepFolder">A folder never moved to the trash, even when left empty (e.g. the folder shown in the Upload tab).</param>
    public async Task<LocalRemovalReport> RemoveAsync(
        UploadPlan plan, IProgress<string>? status = null, CancellationToken cancellationToken = default, string? keepFolder = null) =>
        await MoveAsync(plan, await ListAsync(plan, cancellationToken).ConfigureAwait(false), status, cancellationToken, keepFolder)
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

    /// <summary>
    /// Moves <paramref name="files"/> to the trash, each checked again right before; then the folders this
    /// left empty (except <paramref name="keepFolder"/>).
    /// </summary>
    public async Task<LocalRemovalReport> MoveAsync(
        UploadPlan plan, IReadOnlyList<ImportItem> files, IProgress<string>? status = null, CancellationToken cancellationToken = default,
        string? keepFolder = null)
    {
        int moved = 0, done = 0;
        long bytes = 0;
        var kept = new List<string>();
        var emptied = new List<string>();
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
                if (Path.GetDirectoryName(file.Key) is { } folder)
                {
                    emptied.Add(folder);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                kept.Add($"{file.RelativePath}: {ex.Message}");
            }
        }

        var foldersKept = new List<string>();
        var folders = await MoveEmptyFoldersAsync(plan.LocalFolder, emptied, keepFolder, foldersKept, cancellationToken).ConfigureAwait(false);
        return new LocalRemovalReport(moved, bytes, kept, folders, foldersKept);
    }

    /// <summary>
    /// Moves the folders that held moved files, and the folders above them up to the uploaded folder, to the
    /// trash when they are now empty; deepest first, so a folder emptied by removing its subfolders goes too.
    /// </summary>
    private async Task<int> MoveEmptyFoldersAsync(
        string uploadedFolder, List<string> foldersOfMovedFiles, string? keepFolder, List<string> kept, CancellationToken cancellationToken)
    {
        var top = PathUtil.Normalize(uploadedFolder);
        var candidates = new HashSet<string>(PathUtil.Comparer) { top }; // the uploaded folder itself, even if nothing moved
        foreach (var folder in foldersOfMovedFiles)
        {
            for (var f = PathUtil.Normalize(folder); PathUtil.Comparer.Equals(f, top) || PathUtil.IsInFolder(f, top); f = PathUtil.Normalize(Path.GetDirectoryName(f)!))
            {
                if (!candidates.Add(f) || PathUtil.Comparer.Equals(f, top))
                {
                    break; // the rest of the way up is already listed, or this is the top
                }
            }
        }

        var moved = 0;
        foreach (var folder in candidates.OrderByDescending(f => f.Length))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (keepFolder is not null && PathUtil.Comparer.Equals(folder, PathUtil.Normalize(keepFolder)))
            {
                continue;
            }

            try
            {
                if (WhatIsLeft(folder) is { } left)
                {
                    if (left.Length > 0)
                    {
                        kept.Add($"{DisplayName(top, folder)} (folder): kept, because it still contains {left}.");
                    }

                    continue;
                }

                await trash.MoveToTrashAsync(folder, cancellationToken).ConfigureAwait(false);
                if (Directory.Exists(folder))
                {
                    kept.Add($"{DisplayName(top, folder)} (folder): it is empty but could not be moved to the trash.");
                    continue;
                }

                moved++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                kept.Add($"{DisplayName(top, folder)} (folder): it is empty but could not be moved to the trash: {ex.Message}");
            }
        }

        return moved;
    }

    /// <summary>
    /// Null when the folder is empty (no subfolders, no files except the OS's own hidden files). Otherwise what
    /// is left, e.g. "notes.txt, .nomedia (hidden)", or an empty text when the folder is gone or cannot be read.
    /// </summary>
    private static string? WhatIsLeft(string folder)
    {
        try
        {
            if (!Directory.Exists(folder))
            {
                return string.Empty;
            }

            var left = new DirectoryInfo(folder).EnumerateFileSystemInfos()
                .Where(e => e is DirectoryInfo || !SystemFiles.Contains(e.Name))
                .Select(e => e.Name + (e is DirectoryInfo ? " (folder)" : string.Empty) +
                             (e.Attributes.HasFlag(FileAttributes.Hidden) ? " (hidden)" : string.Empty))
                .Take(4)
                .ToList();
            return left.Count switch
            {
                0 => null,
                4 => string.Join(", ", left.Take(3)) + " and more",
                _ => string.Join(", ", left),
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"something that could not be read ({ex.Message})";
        }
    }

    private static string DisplayName(string top, string folder) =>
        PathUtil.Comparer.Equals(folder, top)
            ? Path.GetFileName(top)
            : $"{Path.GetFileName(top)}/{Path.GetRelativePath(top, folder).Replace(Path.DirectorySeparatorChar, '/')}";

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
