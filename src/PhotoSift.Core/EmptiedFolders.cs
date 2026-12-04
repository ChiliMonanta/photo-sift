using PhotoSift.Core.Deletion;

namespace PhotoSift.Core;

/// <summary>
/// Moves folders that were left empty after files were moved out of them to the trash: only folders that held
/// a moved file (or such a folder), deepest first, so a folder emptied by removing its subfolders goes too.
/// Windows' own hidden files (<c>Thumbs.db</c>, <c>desktop.ini</c>) and macOS's <c>.DS_Store</c> do not count
/// as contents; they go to the trash with the folder.
/// </summary>
public static class EmptiedFolders
{
    /// <summary>Files that do not make a folder "not empty": created by the OS, not by the user.</summary>
    private static readonly HashSet<string> SystemFiles = new(StringComparer.OrdinalIgnoreCase) { "Thumbs.db", "desktop.ini", ".DS_Store" };

    /// <param name="top">The folder the moved files were in, at any depth; folders above it are never touched.</param>
    /// <param name="foldersOfMovedFiles">The folders the moved files were directly in.</param>
    /// <param name="includeTop">Whether <paramref name="top"/> itself goes when empty (also when nothing was moved from it).</param>
    /// <param name="keepFolders">Folders never moved to the trash, even when left empty.</param>
    /// <param name="kept">Receives why a folder was kept: what it still contains (only with <paramref name="reportNonEmpty"/>), or the error.</param>
    /// <returns>How many folders were moved to the trash.</returns>
    public static async Task<int> MoveToTrashAsync(
        ITrashService trash,
        string top,
        IEnumerable<string> foldersOfMovedFiles,
        bool includeTop,
        IEnumerable<string> keepFolders,
        List<string> kept,
        bool reportNonEmpty = true,
        CancellationToken cancellationToken = default)
    {
        top = PathUtil.Normalize(top);
        var keep = keepFolders.Select(PathUtil.Normalize).ToHashSet(PathUtil.Comparer);
        var candidates = new HashSet<string>(PathUtil.Comparer);
        if (includeTop)
        {
            candidates.Add(top);
        }

        foreach (var folder in foldersOfMovedFiles)
        {
            for (var f = PathUtil.Normalize(folder); PathUtil.Comparer.Equals(f, top) || PathUtil.IsInFolder(f, top); f = PathUtil.Normalize(Path.GetDirectoryName(f)!))
            {
                if (PathUtil.Comparer.Equals(f, top))
                {
                    if (includeTop)
                    {
                        candidates.Add(f);
                    }

                    break;
                }

                if (!candidates.Add(f))
                {
                    break; // the rest of the way up is already listed
                }
            }
        }

        var moved = 0;
        foreach (var folder in candidates.OrderByDescending(f => f.Length))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (keep.Contains(folder) || keep.Any(k => PathUtil.IsInFolder(k, folder)))
            {
                continue; // a folder to keep, or one that holds it
            }

            try
            {
                if (WhatIsLeft(folder) is { } left)
                {
                    if (left.Length > 0 && reportNonEmpty)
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
    /// is left, e.g. "notes.txt, .nomedia (hidden)", or an empty text when the folder is gone.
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
}
