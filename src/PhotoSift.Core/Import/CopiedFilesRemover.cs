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

    /// <summary>Files on the source that were never imported; they are kept.</summary>
    public required int NotImported { get; init; }

    /// <summary>Imported files that are kept because their copy could not be verified, with the reason.</summary>
    public required IReadOnlyList<string> Kept { get; init; }

    public long BytesToRemove => ToRemove.Sum(f => f.Item.Size);
}

public sealed record RemovalReport(int Removed, IReadOnlyList<string> Problems, bool WasCanceled, string? StopReason);

/// <summary>
/// Removes files from a phone (or folder) after they were imported, to free space on it. A file is
/// removed only when PhotoSift copied it and the copy is verified:
/// <list type="bullet">
/// <item>the import journal records that PhotoSift copied this file, with its size, date and MD5;</item>
/// <item>the file on the source still has that size and date, so it has not changed since;</item>
/// <item>the copy is still where it was imported to, and its MD5 is the one recorded when it was
/// copied (the MD5 of the data read from the source).</item>
/// </list>
/// Everything else is kept and reported. Phones have no trash over USB, so files removed from a
/// phone are gone for good; folders move them to the OS trash.
/// </summary>
public sealed class CopiedFilesRemover(ImportJournal journal, IFileHasher? hasher = null)
{
    /// <summary>A source date this close to the recorded one counts as the same (file systems round dates).</summary>
    private static readonly TimeSpan DateTolerance = TimeSpan.FromSeconds(2);

    private const int MaxFailuresInARow = 3;

    private readonly IFileHasher _hasher = hasher ?? new Md5FileHasher();

    public async Task<RemovalPlan> PlanAsync(
        IRemovableImportSource source, IProgress<string>? status = null, CancellationToken cancellationToken = default)
    {
        var entries = journal.GetEntries(source.Id).Values.Where(e => e.Status == JournalStatus.Done).ToList();
        var byPath = entries.ToDictionary(e => e.RelativePath, StringComparer.Ordinal);

        status?.Report("Reading the list of photos and videos…");
        var items = new List<ImportItem>();
        await foreach (var item in source.EnumerateAsync(null, cancellationToken).ConfigureAwait(false))
        {
            if (MediaFormats.IsSupported(item.FileName))
            {
                items.Add(item);
            }
        }

        // Each copy proves at most one file on the source. First by the same path; then, for a file
        // the source now shows in another folder (an iPhone regroups its month folders), by a unique
        // copy with the same name and size whose own path is no longer on the source.
        var onSource = items.Select(i => i.RelativePath).ToHashSet(StringComparer.Ordinal);
        var used = new HashSet<JournalEntry>();
        var matches = new List<(ImportItem Item, JournalEntry Entry)>();
        var kept = new List<string>();
        var notImported = 0;
        foreach (var item in items)
        {
            if (byPath.TryGetValue(item.RelativePath, out var entry))
            {
                used.Add(entry);
                matches.Add((item, entry));
            }
        }

        foreach (var item in items.Where(i => !byPath.ContainsKey(i.RelativePath)))
        {
            var candidates = entries
                .Where(e => !used.Contains(e) && !onSource.Contains(e.RelativePath) && e.Size == item.Size &&
                            FileName(e.RelativePath) == item.FileName)
                .ToList();
            if (candidates.Count == 1)
            {
                used.Add(candidates[0]);
                matches.Add((item, candidates[0]));
            }
            else if (candidates.Count > 1)
            {
                kept.Add($"{item.RelativePath}: several copies have this name and size, so which one belongs to it is unclear.");
            }
            else
            {
                notImported++;
            }
        }

        var toRemove = new List<RemovableFile>();
        var checkedCount = 0;
        foreach (var (item, entry) in matches)
        {
            cancellationToken.ThrowIfCancellationRequested();
            status?.Report($"Checking the copies on this computer… {++checkedCount:N0} of {matches.Count:N0}");
            if (await VerifyAsync(item, entry, cancellationToken).ConfigureAwait(false) is { } reason)
            {
                kept.Add($"{item.RelativePath}: {reason}");
            }
            else
            {
                toRemove.Add(new RemovableFile(item, entry.DestinationPath!));
            }
        }

        return new RemovalPlan { Source = source, ToRemove = toRemove, NotImported = notImported, Kept = kept };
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
        var failuresInARow = 0;
        var problems = new List<string>();
        foreach (var file in plan.ToRemove)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return new RemovalReport(removed, problems, WasCanceled: true, null);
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
                failuresInARow = 0;
                removedSoFar?.Report(removed);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return new RemovalReport(removed, problems, WasCanceled: true, null);
            }
            catch (Exception ex)
            {
                problems.Add($"{file.Item.RelativePath}: could not be removed: {ex.Message}");
                if (++failuresInARow >= MaxFailuresInARow)
                {
                    return new RemovalReport(removed, problems, WasCanceled: false,
                        "Three files in a row could not be removed. Check that the phone is connected and unlocked.");
                }
            }
        }

        return new RemovalReport(removed, problems, WasCanceled: false, null);
    }

    /// <summary>Null when the copy is verified; otherwise why the file is kept.</summary>
    private async Task<string?> VerifyAsync(ImportItem item, JournalEntry entry, CancellationToken cancellationToken)
    {
        if (entry.Size != item.Size)
        {
            return "it changed on the source since it was copied (another size), so it is kept.";
        }

        if (entry.SourceModifiedUtc is { } recorded && item.ModifiedUtc is { } now &&
            (recorded.ToUniversalTime() - now.ToUniversalTime()).Duration() > DateTolerance)
        {
            return "it changed on the source since it was copied (another date), so it is kept.";
        }

        if (entry.DestinationPath is not { } copyPath || entry.Md5 is not { } md5)
        {
            return "there is no record of its copy, so it is kept.";
        }

        var copy = new FileInfo(copyPath);
        if (!copy.Exists)
        {
            return $"its copy is no longer at {copyPath} (moved or deleted), so it is kept.";
        }

        if (copy.Length != item.Size)
        {
            return $"its copy at {copyPath} has changed, so it is kept.";
        }

        try
        {
            var actual = await _hasher.ComputeHashAsync(copyPath, cancellationToken).ConfigureAwait(false);
            return string.Equals(actual, md5, StringComparison.OrdinalIgnoreCase)
                ? null
                : $"its copy at {copyPath} has changed since it was copied, so it is kept.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"its copy at {copyPath} could not be read ({ex.Message}), so it is kept.";
        }
    }

    private static string FileName(string relativePath) => relativePath[(relativePath.LastIndexOf('/') + 1)..];
}
