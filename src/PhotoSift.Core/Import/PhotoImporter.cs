using System.Diagnostics;
using System.Security.Cryptography;
using PhotoSift.Core.Hashing;

namespace PhotoSift.Core.Import;

/// <summary>
/// Copies photos and videos from a phone (or folder) to the computer, safely and resumably.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>Nothing on the source is changed or deleted, unless asked for: then each file is removed from the source
/// right after its own copy is verified, before the next file is copied. So a cancel, a pulled cable or a full disk
/// leaves every file either on the source, or verified on the computer and removed; never removed without a copy.
/// Only the files of the plan (the selected ones) are removed.</item>
/// <item>Each file is written to a <c>.photosift-partial</c> file first. It gets its real name only after
/// its size matches the source and the data on disk has the same MD5 as the data read. So an
/// interrupted copy (cancel, crash, power loss, pulled cable) never leaves a broken file under a real name.</item>
/// <item>There is no record of earlier imports: a file is already copied when the destination has a file at its
/// path (or a numbered name of it, "IMG_1 (2).jpg") with the same size. Those files are not read again. A file with
/// the same name and size elsewhere in the destination (any subfolder) is probably copied; its contents are compared
/// when it is copied.</item>
/// <item>The next plan removes partial files that a cut-off copy left behind; those files are then copied again.</item>
/// <item>A different file with the same name gets a new name ("IMG_1 (2).jpg"); a file with the same contents
/// anywhere in the destination folder, whatever its name or subfolder, means the file is not copied twice (see
/// <see cref="DestinationIndex"/>). An iPhone JPEG that differs from it only in Apple's Live Photo ID (written anew
/// each time the iPhone sends it, see <see cref="AppleContentId"/>) counts as identical.</item>
/// <item>The copies keep the source's folder structure under a folder named after the source, and its modification dates.</item>
/// </list>
/// </remarks>
public sealed class PhotoImporter(Func<string, long?>? freeSpaceOf = null)
{
    public const string PartialSuffix = ".photosift-partial";

    /// <summary>
    /// After this many failed files in a row, the import stops when no file is known to be readable to check whether
    /// the source still responds (otherwise it stops as soon as that check fails).
    /// </summary>
    public const int MaxFailuresInARow = 3;

    /// <summary>Space kept free on the destination drive, on top of the files to copy.</summary>
    public const long FreeSpaceMargin = 200L * 1024 * 1024;

    private const int BufferSize = 1024 * 1024;
    private static readonly TimeSpan ProgressInterval = TimeSpan.FromMilliseconds(250);

    private readonly Md5FileHasher _hasher = new();
    private readonly Func<string, long?> _freeSpaceOf = freeSpaceOf ?? AvailableFreeSpace;

    /// <summary>
    /// Lists what to copy: removes partial files of copies that were cut off, skips files the destination has
    /// already (same path and size), finds files probably in it elsewhere (same name and size in another folder; they
    /// are still copied, which compares their contents), and checks that the destination has room for the rest.
    /// No file contents are read.
    /// </summary>
    public async Task<ImportPlan> PlanAsync(
        IImportSource source, string destinationRoot, IProgress<int>? found = null, CancellationToken cancellationToken = default)
    {
        destinationRoot = Path.GetFullPath(destinationRoot);
        var sourceFolder = Path.Combine(destinationRoot, SafeName(source.DisplayName));
        var interrupted = RemovePartialFiles(sourceFolder);
        var index = await Task.Run(
                () => DestinationIndex.Build(destinationRoot, ExcludedFolder(source), _hasher, cancellationToken), cancellationToken)
            .ConfigureAwait(false);

        var files = new List<ImportItem>();
        var toCopy = new List<ImportItem>();
        var inDestination = new HashSet<string>(StringComparer.Ordinal);
        var probably = new Dictionary<string, string>(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        await foreach (var item in source.EnumerateAsync(found, cancellationToken).ConfigureAwait(false))
        {
            if (!MediaFormats.IsSupported(item.FileName) || !seen.Add(item.RelativePath))
            {
                continue;
            }

            files.Add(item);
            if (FindCopy(sourceFolder, item) is not null)
            {
                inDestination.Add(item.RelativePath);
            }
            else
            {
                if (index.FindByNameAndSize(item.FileName, item.Size) is { } elsewhere)
                {
                    probably[item.RelativePath] = elsewhere;
                }

                toCopy.Add(item);
            }
        }

        return new ImportPlan
        {
            Source = source,
            DestinationRoot = destinationRoot,
            Files = files,
            ToCopy = toCopy,
            InDestination = inDestination,
            ProbablyInDestination = probably,
            AlreadyCopied = inDestination.Count,
            Interrupted = interrupted,
            DestinationProblems = index.Problems,
            Problem = CheckDestination(source, destinationRoot, BytesNeeded(toCopy, probably)),
        };
    }

    /// <summary>
    /// The same plan, but copying exactly <paramref name="selected"/> (files of the plan, also ones the destination
    /// has; others are ignored). The destination is checked again, since fewer files may fit where all did not.
    /// </summary>
    public ImportPlan Narrow(ImportPlan plan, IEnumerable<ImportItem> selected)
    {
        var keep = selected.Select(i => i.RelativePath).ToHashSet(StringComparer.Ordinal);
        var toCopy = plan.Files.Where(i => keep.Contains(i.RelativePath)).ToList();
        return new ImportPlan
        {
            Source = plan.Source,
            DestinationRoot = plan.DestinationRoot,
            Files = plan.Files,
            ToCopy = toCopy,
            InDestination = plan.InDestination,
            ProbablyInDestination = plan.ProbablyInDestination,
            AlreadyCopied = plan.AlreadyCopied,
            Interrupted = plan.Interrupted,
            DestinationProblems = plan.DestinationProblems,
            Problem = CheckDestination(plan.Source, plan.DestinationRoot, BytesNeeded(toCopy, plan.ProbablyInDestination)),
        };
    }

    /// <summary>
    /// The room the files need: files probably in the destination already are left out (a disk that fills up anyway
    /// stops the copy and says so).
    /// </summary>
    private static long BytesNeeded(IEnumerable<ImportItem> toCopy, IReadOnlyDictionary<string, string> probably) =>
        toCopy.Where(i => !probably.ContainsKey(i.RelativePath)).Sum(i => i.Size);

    /// <summary>The folder imported from, when it is a folder: left out of the destination's files, so no file is its own copy.</summary>
    internal static string? ExcludedFolder(IImportSource source) => (source as FolderImportSource)?.Folder;

    /// <param name="removeFromSource">
    /// Remove each copied file from the source as soon as its copy is verified (a phone deletes it for good, a folder
    /// moves it to the trash). The source must be an <see cref="IRemovableImportSource"/> that can remove files.
    /// </param>
    /// <param name="fileDone">Each file's outcome, as soon as it is done (copied and, if asked for, removed).</param>
    public async Task<ImportReport> RunAsync(
        ImportPlan plan, IProgress<ImportProgress>? progress = null, CancellationToken cancellationToken = default,
        bool removeFromSource = false, IProgress<ImportOutcome>? fileDone = null)
    {
        if (plan.Problem is not null)
        {
            throw new InvalidOperationException(plan.Problem);
        }

        IRemovableImportSource? removeFrom = null;
        if (removeFromSource)
        {
            removeFrom = plan.Source as IRemovableImportSource ?? throw new InvalidOperationException("Files cannot be removed from this source.");
            if (removeFrom.RemoveUnavailableReason is { } unavailable)
            {
                throw new InvalidOperationException(unavailable);
            }
        }

        var sourceFolder = Path.Combine(plan.DestinationRoot, SafeName(plan.Source.DisplayName));

        // The destination is listed again (it may have changed since Check); files are hashed only when a copied file
        // has their size, and the copies made are added, so two identical files on the source give one copy.
        var index = await Task.Run(
                () => DestinationIndex.Build(plan.DestinationRoot, ExcludedFolder(plan.Source), _hasher),
                CancellationToken.None)
            .ConfigureAwait(false);
        var outcomes = new List<ImportOutcome>();
        var totalBytes = plan.BytesToCopy;
        var stopwatch = Stopwatch.StartNew();
        var lastReport = TimeSpan.Zero;
        long finishedBytes = 0;
        var failuresInARow = 0;
        var removeFailuresInARow = 0;
        var canceled = false;
        string? stopReason = null;

        void Report(string? current, long currentFileBytes, bool force)
        {
            if (progress is null || (!force && stopwatch.Elapsed - lastReport < ProgressInterval))
            {
                return;
            }

            lastReport = stopwatch.Elapsed;
            var copied = finishedBytes + currentFileBytes;
            var seconds = stopwatch.Elapsed.TotalSeconds;
            progress.Report(new ImportProgress(
                plan.ToCopy.Count,
                outcomes.Count(o => o.Status != ImportStatus.Failed),
                outcomes.Count(o => o.Status == ImportStatus.Failed),
                totalBytes,
                copied,
                current,
                seconds > 0.5 ? copied / seconds : 0,
                outcomes.Count(o => o.RemovedFromSource)));
        }

        foreach (var item in plan.ToCopy)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                canceled = true;
                break;
            }

            Report(item.RelativePath, 0, force: true);
            ImportOutcome outcome;
            try
            {
                outcome = await ImportOneAsync(
                        plan.Source, item, sourceFolder, index, bytes => Report(item.RelativePath, bytes, force: false), cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                canceled = true;
                break;
            }

            if (removeFrom is not null && outcome.Status != ImportStatus.Failed)
            {
                // The copy is verified: remove this file now, before the next one is copied. A removal that has
                // started is finished even when Cancel is clicked, so the file's state is always known.
                outcome = await RemoveCopiedAsync(removeFrom, outcome).ConfigureAwait(false);
            }

            outcomes.Add(outcome);
            finishedBytes += item.Size;
            fileDone?.Report(outcome);

            if (outcome.RemoveProblem is not null && ++removeFailuresInARow >= MaxFailuresInARow)
            {
                stopReason = $"{MaxFailuresInARow} files in a row were copied but could not be removed from {plan.Source.DisplayName}, " +
                             "so the import stopped. Check that the phone is connected and unlocked (a locked phone stops sending files; for long imports set Auto-Lock to Never), then continue the import.";
                break;
            }

            if (outcome.RemovedFromSource)
            {
                removeFailuresInARow = 0;
            }

            if (outcome.Status != ImportStatus.Failed || item.Size == 0)
            {
                failuresInARow = 0; // an empty file fails without reading anything: it says nothing about the source
                continue;
            }

            if (outcome.DiskFull)
            {
                stopReason = "The destination drive is full. Free up space and continue the import.";
                break;
            }

            // A file can be bad while the source keeps sending the others. But an iPhone that fails to convert a file
            // stops sending any file until it is plugged in again, so the import stops as soon as the source no longer
            // sends a file it sent before. Without such a file, it stops after a few failures in a row.
            failuresInARow++;
            var readable = outcomes.LastOrDefault(o => o.Status != ImportStatus.Failed && !o.RemovedFromSource)?.Item
                           ?? plan.Files.FirstOrDefault(i => i.Size > 0 && plan.InDestination.Contains(i.RelativePath));
            var responds = readable is not null
                ? await CanReadAsync(plan.Source, readable, cancellationToken).ConfigureAwait(false)
                : failuresInARow < MaxFailuresInARow;
            if (responds)
            {
                continue;
            }

            if (cancellationToken.IsCancellationRequested)
            {
                canceled = true;
                break;
            }

            stopReason = plan.Source.IsApple
                ? ImportHints.StoppedIPhone
                : (readable is not null
                      ? $"{plan.Source.DisplayName} stopped sending files, so the import stopped. "
                      : $"{MaxFailuresInARow} files in a row could not be copied, so the import stopped. ") +
                  "Check that the phone is connected and unlocked (a locked phone stops sending files; for long imports set Auto-Lock to Never), then continue the import.";
            break;
        }

        Report(null, 0, force: true);
        return new ImportReport(outcomes, canceled, stopReason, plan.ToCopy.Count - outcomes.Count) { DestinationProblems = index.Problems };
    }

    /// <summary>
    /// Removes a file whose copy was just verified from the source. The copy must still be there with its size; a
    /// file copied now is first made durable (its new name too), so a power cut right after cannot lose it.
    /// </summary>
    private static async Task<ImportOutcome> RemoveCopiedAsync(IRemovableImportSource source, ImportOutcome outcome)
    {
        var item = outcome.Item;
        try
        {
            var copy = new FileInfo(outcome.DestinationPath!);
            if (!copy.Exists || copy.Length != item.Size)
            {
                return outcome with { RemoveProblem = $"its copy at {outcome.DestinationPath} changed or is gone, so it is kept on {source.DisplayName}." };
            }

            if (outcome.Status == ImportStatus.Copied)
            {
                MakeDurable(copy.FullName);
            }

            await source.RemoveAsync(item, CancellationToken.None).ConfigureAwait(false);
            return outcome with { RemovedFromSource = true };
        }
        catch (Exception ex)
        {
            return outcome with { RemoveProblem = $"copied, but could not be removed from {source.DisplayName}: {ex.Message}" };
        }
    }

    /// <summary>The first line of an error message: some messages carry a stack trace after it.</summary>
    private static string FirstLine(string message)
    {
        var line = message.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
        return string.IsNullOrEmpty(line) ? "unknown error." : line;
    }

    /// <summary>Whether the source still sends the start of a file it sent before: it is connected and responding.</summary>
    private static async Task<bool> CanReadAsync(IImportSource source, ImportItem item, CancellationToken cancellationToken)
    {
        try
        {
            await using var input = await source.OpenReadAsync(item, cancellationToken).ConfigureAwait(false);
            var buffer = new byte[64 * 1024];
            return item.Size == 0 || await input.ReadAsync(buffer, cancellationToken).ConfigureAwait(false) > 0;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>Writes the file and its entry (the rename) to the disk, not only to the OS cache.</summary>
    private static void MakeDurable(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
        file.Flush(flushToDisk: true);
    }

    /// <summary>
    /// Where a file is copied: the source's folder structure below a folder named after the source.
    /// Names are made safe for the file system, and ".." can never leave the destination.
    /// </summary>
    public static string DestinationPathFor(string sourceFolder, string relativePath)
    {
        var segments = relativePath.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(SafeName).ToArray();
        return segments.Length == 0
            ? throw new ArgumentException("The file has no name.", nameof(relativePath))
            : Path.Combine([sourceFolder, .. segments]);
    }

    /// <summary>
    /// The copy of <paramref name="item"/> in the destination: the file at its path, or at a numbered name of it
    /// ("IMG_1 (2).jpg", given when another file had the name), with the same size. Null when there is none.
    /// </summary>
    /// <param name="sourceFolder">The folder named after the source, below the destination.</param>
    public static string? FindCopy(string sourceFolder, ImportItem item)
    {
        string path;
        try
        {
            path = DestinationPathFor(sourceFolder, item.RelativePath);
        }
        catch (ArgumentException)
        {
            return null;
        }

        foreach (var candidate in NameAndNumberedNames(path))
        {
            var file = new FileInfo(candidate);
            if (!file.Exists)
            {
                return null; // numbered names are given in order, so there are no more
            }

            if (file.Length == item.Size)
            {
                return candidate;
            }
        }

        return null;
    }

    /// <summary>The path, then "name (2).ext", "name (3).ext", … (without end).</summary>
    private static IEnumerable<string> NameAndNumberedNames(string path)
    {
        yield return path;
        var directory = Path.GetDirectoryName(path)!;
        var name = Path.GetFileNameWithoutExtension(path);
        var extension = Path.GetExtension(path);
        for (var n = 2; ; n++)
        {
            yield return Path.Combine(directory, $"{name} ({n}){extension}");
        }
    }

    /// <summary>A valid file or folder name on every OS; never "." or "..".</summary>
    public static string SafeName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars().Concat(['<', '>', ':', '"', '/', '\\', '|', '?', '*']).ToHashSet();
        var safe = new string(name.Select(c => invalid.Contains(c) || char.IsControl(c) ? '_' : c).ToArray()).Trim().TrimEnd('.');
        return safe.Length == 0 || safe.All(c => c == '.') ? "_" : safe;
    }

    private async Task<ImportOutcome> ImportOneAsync(
        IImportSource source, ImportItem item, string sourceFolder, DestinationIndex index, Action<long> onBytes,
        CancellationToken cancellationToken)
    {
        string destination;
        try
        {
            destination = DestinationPathFor(sourceFolder, item.RelativePath);
        }
        catch (ArgumentException ex)
        {
            return new ImportOutcome(item, ImportStatus.Failed, null, ex.Message);
        }

        var partial = destination + PartialSuffix;
        try
        {
            if (item.Size == 0)
            {
                throw new ImportFileException("The file is empty (0 bytes) on the source, so there is nothing to copy.");
            }

            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);

            var (md5, bytes) = await CopyToPartialAsync(source, item, partial, onBytes, cancellationToken).ConfigureAwait(false);
            if (bytes != item.Size)
            {
                throw new ImportFileException(
                    $"The source sent {bytes:N0} bytes, but the file is {item.Size:N0} bytes. The copy was discarded." +
                    (source.IsApple
                        ? " The iPhone could not convert it while copying (Settings > Photos > Transfer to Mac or PC: Automatic); with \"Keep Originals\" it sends the original."
                        : string.Empty));
            }

            var onDisk = await _hasher.ComputeHashesAsync(partial, cancellationToken).ConfigureAwait(false);
            if (!string.Equals(onDisk.Md5, md5, StringComparison.OrdinalIgnoreCase))
            {
                throw new ImportFileException("The copy on disk does not match the data read from the source. The copy was discarded.");
            }

            // Any file of this size in the destination may hold this very file already, under any name and in any
            // subfolder (its own name and numbered names first): the same bytes, or for an iPhone JPEG the same bytes
            // except Apple's Live Photo ID, which the iPhone writes anew each time it sends it.
            var ownNames = NameAndNumberedNames(destination).TakeWhile(File.Exists).ToList();
            if (await index.FindSameAsync(onDisk, bytes, ownNames, cancellationToken).ConfigureAwait(false) is { } same)
            {
                File.Delete(partial);
                return new ImportOutcome(item, ImportStatus.AlreadyThere, same, null) { Md5 = md5 };
            }

            var final = File.Exists(destination) ? UniquePath(destination) : destination;
            File.Move(partial, final);
            if (item.ModifiedUtc is { } modified)
            {
                File.SetLastWriteTimeUtc(final, modified);
            }

            index.Add(final, bytes, onDisk);
            return new ImportOutcome(item, ImportStatus.Copied, final, null) { Md5 = md5 };
        }
        catch (Exception ex)
        {
            // Never leave an incomplete copy behind. If the partial file cannot be removed now, the next plan removes it.
            TryDelete(partial);

            if (ex is OperationCanceledException && cancellationToken.IsCancellationRequested)
            {
                throw;
            }

            var diskFull = IsDiskFull(ex);
            if (!diskFull && item.Size > 0)
            {
                source.ReadFailed();
            }

            var reason = ex switch
            {
                ImportFileException => ex.Message,
                _ when diskFull => "The destination drive is full.",
                _ => $"Could not copy: {FirstLine(ex.Message)}",
            };
            return new ImportOutcome(item, ImportStatus.Failed, null, reason) { DiskFull = diskFull };
        }
    }

    private static async Task<(string Md5, long Bytes)> CopyToPartialAsync(
        IImportSource source, ImportItem item, string partial, Action<long> onBytes, CancellationToken cancellationToken)
    {
        using var md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        var buffer = new byte[BufferSize];
        long total = 0;

        await using var input = await source.OpenReadAsync(item, cancellationToken).ConfigureAwait(false);
        await using var output = new FileStream(
            partial, FileMode.Create, FileAccess.Write, FileShare.None, BufferSize, FileOptions.Asynchronous);
        int read;
        while ((read = await input.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
        {
            md5.AppendData(buffer, 0, read);
            await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            total += read;
            onBytes(total);
        }

        // Make sure the data is on the disk, not only in the OS cache, before the file is renamed.
        await output.FlushAsync(cancellationToken).ConfigureAwait(false);
        output.Flush(flushToDisk: true);
        return (Convert.ToHexStringLower(md5.GetHashAndReset()), total);
    }

    /// <summary>
    /// Removes the partial files of copies that were cut off last time (PhotoSift's own files, never a user's) and
    /// returns the files they were for, below <paramref name="sourceFolder"/> ("DCIM/Camera/IMG_1.jpg").
    /// </summary>
    private static List<string> RemovePartialFiles(string sourceFolder)
    {
        var interrupted = new List<string>();
        if (!Directory.Exists(sourceFolder))
        {
            return interrupted;
        }

        IEnumerable<string> partials;
        try
        {
            partials = Directory.GetFiles(sourceFolder, "*" + PartialSuffix, SearchOption.AllDirectories);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return interrupted;
        }

        foreach (var partial in partials)
        {
            TryDelete(partial);
            interrupted.Add(Path.GetRelativePath(sourceFolder, partial[..^PartialSuffix.Length]).Replace(Path.DirectorySeparatorChar, '/'));
        }

        return interrupted;
    }

    private string? CheckDestination(IImportSource source, string destinationRoot, long bytesToCopy)
    {
        // The copies go in a folder named after the source: it must neither be in the folder imported from, nor be it
        // or hold it (a folder right in the destination, e.g. Pictures\Card into Pictures), or files would be their own copies.
        var copiesFolder = Path.Combine(destinationRoot, SafeName(source.DisplayName));
        if (source is FolderImportSource folder &&
            (PathUtil.IsInFolder(copiesFolder, folder.Folder) || PathUtil.Comparer.Equals(PathUtil.Normalize(copiesFolder), folder.Folder) ||
             PathUtil.IsInFolder(folder.Folder, copiesFolder)))
        {
            return "Choose a destination outside the folder you import from.";
        }

        var free = _freeSpaceOf(destinationRoot);
        if (bytesToCopy > 0 && free is { } available && available < bytesToCopy + FreeSpaceMargin)
        {
            return $"Not enough free space: the files need {SizeText.Format(bytesToCopy)}, " +
                   $"and the destination has {SizeText.Format(available)} free.";
        }

        return null;
    }

    private static string UniquePath(string path)
    {
        var directory = Path.GetDirectoryName(path)!;
        var name = Path.GetFileNameWithoutExtension(path);
        var extension = Path.GetExtension(path);
        for (var n = 2; ; n++)
        {
            var candidate = Path.Combine(directory, $"{name} ({n}){extension}");
            if (!File.Exists(candidate) && !File.Exists(candidate + PartialSuffix))
            {
                return candidate;
            }
        }
    }


    /// <summary>ERROR_DISK_FULL / ERROR_HANDLE_DISK_FULL on Windows, ENOSPC elsewhere. Messages are localized, so codes are used.</summary>
    private static bool IsDiskFull(Exception ex) =>
        ex is IOException && (ex.HResult & 0xFFFF) is 0x70 or 0x27 || ex is IOException { HResult: 28 };

    /// <summary>Deletes the file if it exists; false if it could not be deleted.</summary>
    private static bool TryDelete(string path)
    {
        try
        {
            File.Delete(path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static long? AvailableFreeSpace(string path)
    {
        try
        {
            return new DriveInfo(Path.GetPathRoot(path)!).AvailableFreeSpace;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private sealed class ImportFileException(string message) : Exception(message);
}

public static class SizeText
{
    public static string Format(long bytes) => bytes switch
    {
        >= 1L << 30 => $"{bytes / (double)(1L << 30):0.0} GB",
        >= 1L << 20 => $"{bytes / (double)(1L << 20):0.0} MB",
        _ => $"{bytes / 1024.0:0} KB",
    };
}
