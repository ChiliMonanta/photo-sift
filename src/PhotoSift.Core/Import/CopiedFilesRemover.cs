using System.Security.Cryptography;
using PhotoSift.Core.Hashing;

namespace PhotoSift.Core.Import;

/// <summary>A file on the source whose copy on the computer was verified.</summary>
/// <param name="CopyPath">The verified copy on this computer.</param>
public sealed record RemovableFile(ImportItem Item, string CopyPath);

/// <summary>What removing copied files would do, worked out before anything is removed.</summary>
public sealed class RemovalPlan
{
    public required IRemovableImportSource Source { get; init; }

    /// <summary>Files whose copies were verified; only these are removed.</summary>
    public required IReadOnlyList<RemovableFile> ToRemove { get; init; }

    /// <summary>Files on the source with no copy in the destination (e.g. not selected); they are kept.</summary>
    public required int NotCopied { get; init; }

    /// <summary>Files with a copy that could not be verified, with the reason; they are kept.</summary>
    public required IReadOnlyList<string> Kept { get; init; }

    /// <summary>Folders or files in the destination that could not be listed or read, so they were not compared.</summary>
    public IReadOnlyList<string> DestinationProblems { get; init; } = [];

    public long BytesToRemove => ToRemove.Sum(f => f.Item.Size);
}

/// <param name="RemovedPaths">The paths on the source of the removed files.</param>
public sealed record RemovalReport(int Removed, IReadOnlyList<string> Problems, bool WasCanceled, string? StopReason)
{
    public IReadOnlyList<string> RemovedPaths { get; init; } = [];
}

/// <summary>
/// Removes files from a phone (or folder) after they were copied, to free space on it. There is no record of
/// earlier imports: a file is removed only when its copy in the destination folder is verified now:
/// <list type="bullet">
/// <item>copied in this run: the copy on disk matched the MD5 of the data read from the source, and it is still
/// there with the same size;</item>
/// <item>otherwise: the file is read from the source again, and a file in the destination folder (in any subfolder,
/// under any name) has the same size and the same MD5. Only files of the same size are compared, so a file is read
/// again only when the destination has one of its size. A file with the same name and size but other contents is
/// never a copy.</item>
/// </list>
/// An iPhone writes a new Live Photo ID into a JPEG each time it sends it (see <see cref="AppleContentId"/>), so for
/// such a file "the same MD5" means the same MD5 with that ID left out: every other byte must be identical.
/// Everything else is kept. Phones have no trash over USB, so files removed from a phone are gone for good;
/// folders move them to the OS trash.
/// </summary>
public sealed class CopiedFilesRemover(IFileHasher? hasher = null)
{
    private const int MaxFailuresInARow = 3;

    private readonly IFileHasher? _hasher = hasher;

    /// <param name="destinationRoot">The import destination; the copies are below its folder named after the source.</param>
    /// <param name="justCopied">The import that just ran, whose verified copies need not be read from the source again.</param>
    /// <param name="only">The paths on the source of the files to consider (e.g. the selected ones); null for all.</param>
    public async Task<RemovalPlan> PlanAsync(
        IRemovableImportSource source,
        string destinationRoot,
        ImportReport? justCopied = null,
        IProgress<string>? status = null,
        CancellationToken cancellationToken = default,
        IReadOnlySet<string>? only = null)
    {
        destinationRoot = Path.GetFullPath(destinationRoot);
        var sourceFolder = Path.Combine(destinationRoot, PhotoImporter.SafeName(source.DisplayName));
        var verified = (justCopied?.Outcomes ?? [])
            .Where(o => o.Status != ImportStatus.Failed && o is { DestinationPath: not null, Md5: not null })
            .ToDictionary(o => o.Item.RelativePath, o => o.DestinationPath!, StringComparer.Ordinal);

        status?.Report("Reading the list of photos and videos…");
        var items = new List<ImportItem>();
        await foreach (var item in source.EnumerateAsync(null, cancellationToken).ConfigureAwait(false))
        {
            if (MediaFormats.IsSupported(item.FileName) && (only is null || only.Contains(item.RelativePath)))
            {
                items.Add(item);
            }
        }

        status?.Report("Listing the photos and videos in the destination folder…");
        var index = await Task.Run(
                () => DestinationIndex.Build(destinationRoot, PhotoImporter.ExcludedFolder(source), _hasher, cancellationToken), cancellationToken)
            .ConfigureAwait(false);

        var toRemove = new List<RemovableFile>();
        var toRead = new List<ImportItem>();
        var kept = new List<string>();
        var notCopied = 0;
        foreach (var item in items)
        {
            if (verified.TryGetValue(item.RelativePath, out var copied))
            {
                var copy = new FileInfo(copied);
                if (copy.Exists && copy.Length == item.Size)
                {
                    toRemove.Add(new RemovableFile(item, copied));
                }
                else
                {
                    kept.Add($"{item.RelativePath}: its copy at {copied} changed or is gone, so it is kept.");
                }
            }
            else if (index.HasSize(item.Size) || PhotoImporter.FindCopy(sourceFolder, item) is not null)
            {
                toRead.Add(item);
            }
            else
            {
                notCopied++;
            }
        }

        // Copies from earlier: the file is read from the source again and compared with its copy.
        var done = 0;
        foreach (var item in toRead)
        {
            cancellationToken.ThrowIfCancellationRequested();
            status?.Report($"Comparing the files with their copies on this computer… {++done:N0} of {toRead.Count:N0}");
            switch (await FindCopyAsync(source, item, sourceFolder, index, cancellationToken).ConfigureAwait(false))
            {
                case (string copy, _):
                    toRemove.Add(new RemovableFile(item, copy));
                    break;
                case (null, string reason):
                    kept.Add($"{item.RelativePath}: {reason}");
                    break;
                default:
                    notCopied++; // only files of the same size with other contents: not a copy of it
                    break;
            }
        }

        return new RemovalPlan
        {
            Source = source, ToRemove = toRemove, NotCopied = notCopied, Kept = kept, DestinationProblems = index.Problems,
        };
    }

    /// <summary>Removes the files of <paramref name="plan"/>. Stops after three failures in a row (e.g. the phone was disconnected).</summary>
    public async Task<RemovalReport> RunAsync(
        RemovalPlan plan, IProgress<int>? removedSoFar = null, CancellationToken cancellationToken = default)
    {
        if (plan.Source.RemoveUnavailableReason is { } unavailable)
        {
            throw new InvalidOperationException(unavailable);
        }

        var removed = 0;
        var removedPaths = new List<string>();
        var failuresInARow = 0;
        var problems = new List<string>();
        foreach (var file in plan.ToRemove)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return new RemovalReport(removed, problems, WasCanceled: true, null) { RemovedPaths = removedPaths };
            }

            // The copy was verified when the plan was made; it must still be there now.
            var copy = new FileInfo(file.CopyPath);
            if (!copy.Exists || copy.Length != file.Item.Size)
            {
                problems.Add($"{file.Item.RelativePath}: the copy at {file.CopyPath} changed or is gone since the check, so the file is kept.");
                continue;
            }

            try
            {
                await plan.Source.RemoveAsync(file.Item, cancellationToken).ConfigureAwait(false);
                removed++;
                removedPaths.Add(file.Item.RelativePath);
                failuresInARow = 0;
                removedSoFar?.Report(removed);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return new RemovalReport(removed, problems, WasCanceled: true, null) { RemovedPaths = removedPaths };
            }
            catch (Exception ex)
            {
                problems.Add($"{file.Item.RelativePath}: could not be removed: {ex.Message}");
                if (++failuresInARow >= MaxFailuresInARow)
                {
                    return new RemovalReport(removed, problems, WasCanceled: false,
                        "Three files in a row could not be removed. Check that the phone is connected and unlocked.") { RemovedPaths = removedPaths };
                }
            }
        }

        return new RemovalReport(removed, problems, WasCanceled: false, null) { RemovedPaths = removedPaths };
    }

    /// <summary>
    /// The file in the destination with the same contents as the file on the source (for an iPhone JPEG: the same
    /// bytes except Apple's Live Photo ID, which the iPhone writes anew each time it sends the photo), in any subfolder
    /// and under any name; or why the file is kept; or neither when no file of its size has its contents and none has
    /// its name (it is simply not copied).
    /// </summary>
    private static async Task<(string? Copy, string? KeptBecause)> FindCopyAsync(
        IImportSource source, ImportItem item, string sourceFolder, DestinationIndex index, CancellationToken cancellationToken)
    {
        ContentHashes onSource;
        try
        {
            await using var input = await source.OpenReadAsync(item, cancellationToken).ConfigureAwait(false);
            onSource = (await AppleContentId.HashAsync(input, cancellationToken: cancellationToken).ConfigureAwait(false)).Hashes;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (null, $"it could not be read to compare it with its copy ({ex.Message}), so it is kept.");
        }

        var atItsPath = PhotoImporter.FindCopy(sourceFolder, item);
        if (await index.FindSameAsync(onSource, item.Size, atItsPath is null ? null : [atItsPath], cancellationToken).ConfigureAwait(false) is { } same)
        {
            return (same, null);
        }

        var sameName = atItsPath ?? index.FindByNameAndSize(item.FileName, item.Size);
        return sameName switch
        {
            null => (null, null),
            _ when index.CouldNotRead(sameName) => (null, $"its copy at {sameName} could not be read, so it is kept."),
            _ => (null, $"the file at {sameName} has the same name and size but other contents, so it is kept."),
        };
    }
}
