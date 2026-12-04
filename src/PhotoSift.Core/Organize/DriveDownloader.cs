using PhotoSift.Core.GoogleDrive;
using PhotoSift.Core.Hashing;

namespace PhotoSift.Core.Organize;

/// <summary>How a download is going.</summary>
public sealed record DownloadProgress(int TotalFiles, int DoneFiles, long TotalBytes, long DoneBytes, string? CurrentFile);

/// <param name="Downloaded">The new local files.</param>
/// <param name="AlreadyHere">Files skipped because a file with the same name and contents is in the folder already.</param>
/// <param name="Problems">Files not downloaded, with the reason.</param>
public sealed record DownloadReport(IReadOnlyList<string> Downloaded, int AlreadyHere, IReadOnlyList<string> Problems, bool WasCanceled)
{
    public long Bytes { get; init; }
}

/// <summary>
/// Organize, stage 4: copies photos from Google Drive into a local folder. Each file is written to a temporary
/// file in that folder, checked against Drive's MD5, given Drive's modification date, and only then renamed to
/// its name. An existing file is never replaced: a different file with the same name gets a numbered name
/// ("IMG_1 (1).jpg"), and a file with the same name and contents means the photo is here already. Files go one
/// at a time; a cancel stops after removing the unfinished temporary file.
/// </summary>
public sealed class DriveDownloader(IFileHasher? hasher = null)
{
    /// <summary>The ending of the temporary file a download is written to until it is complete and verified.</summary>
    public const string TemporaryExtension = ".photosift-download";

    private readonly IFileHasher _hasher = hasher ?? new Md5FileHasher();

    public async Task<DownloadReport> DownloadAsync(
        IDriveApi api,
        string folder,
        IReadOnlyList<DriveItem> files,
        IProgress<DownloadProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var downloaded = new List<string>();
        var problems = new List<string>();
        var alreadyHere = 0;
        var totalBytes = files.Sum(f => f.Size ?? 0);
        long doneBytes = 0, bytes = 0;
        var done = 0;
        if (!Directory.Exists(folder))
        {
            return new DownloadReport([], 0, [$"{folder} does not exist, so nothing was downloaded."], WasCanceled: false);
        }

        foreach (var file in files)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return new DownloadReport(downloaded, alreadyHere, problems, WasCanceled: true) { Bytes = bytes };
            }

            progress?.Report(new DownloadProgress(files.Count, done, totalBytes, doneBytes, file.Name));
            var before = doneBytes;
            var fileProgress = progress is null
                ? null
                : new SyncProgress<long>(n => progress.Report(new DownloadProgress(files.Count, done, totalBytes, before + n, file.Name)));
            try
            {
                switch (await DownloadOneAsync(api, folder, file, fileProgress, cancellationToken).ConfigureAwait(false))
                {
                    case { } path:
                        downloaded.Add(path);
                        bytes += file.Size ?? 0;
                        break;
                    default:
                        alreadyHere++;
                        break;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return new DownloadReport(downloaded, alreadyHere, problems, WasCanceled: true) { Bytes = bytes };
            }
            catch (Exception ex) when (ex is DriveApiException or IOException or UnauthorizedAccessException or HttpRequestException
                                           or DownloadMismatchException)
            {
                problems.Add($"{file.Name}: not downloaded: {ex.Message}");
            }

            done++;
            doneBytes = before + (file.Size ?? 0);
        }

        progress?.Report(new DownloadProgress(files.Count, done, totalBytes, doneBytes, null));
        return new DownloadReport(downloaded, alreadyHere, problems, WasCanceled: false) { Bytes = bytes };
    }

    /// <summary>The new file's path, or null when the folder has this photo already (same name and contents).</summary>
    private async Task<string?> DownloadOneAsync(
        IDriveApi api, string folder, DriveItem file, IProgress<long>? progress, CancellationToken cancellationToken)
    {
        if (file.Md5Checksum is not { Length: > 0 } driveMd5)
        {
            throw new DownloadMismatchException("Google Drive has no checksum for it, so a copy could not be verified.");
        }

        var name = SafeFileName(file.Name);
        var temporary = Path.Combine(folder, $".{Guid.NewGuid():N}{TemporaryExtension}");
        try
        {
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                await api.DownloadFileAsync(file.Id, stream, progress, cancellationToken).ConfigureAwait(false);
            }

            // The copy is read back from the disk, so what is checked is what was written.
            var md5 = await _hasher.ComputeHashAsync(temporary, cancellationToken).ConfigureAwait(false);
            if (!string.Equals(md5, driveMd5, StringComparison.OrdinalIgnoreCase))
            {
                throw new DownloadMismatchException("the downloaded copy did not match Google Drive's checksum.");
            }

            File.SetLastWriteTimeUtc(temporary, DateTime.SpecifyKind(file.ModifiedUtc, DateTimeKind.Utc));
            var stem = Path.GetFileNameWithoutExtension(name);
            var extension = Path.GetExtension(name);
            for (var n = 0; ; n++)
            {
                var target = Path.Combine(folder, n == 0 ? name : $"{stem} ({n}){extension}");
                if (File.Exists(target))
                {
                    if (string.Equals(await HashOrNullAsync(target, cancellationToken).ConfigureAwait(false), md5,
                            StringComparison.OrdinalIgnoreCase))
                    {
                        return null; // the same photo is here already
                    }

                    continue;
                }

                if (Directory.Exists(target))
                {
                    continue;
                }

                try
                {
                    File.Move(temporary, target, overwrite: false);
                    return target;
                }
                catch (IOException) when (File.Exists(target) || Directory.Exists(target))
                {
                    // Created meanwhile: the next number.
                }
            }
        }
        finally
        {
            // PhotoSift's own unfinished or unused temporary file, never a user's file.
            try
            {
                File.Delete(temporary);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Left behind; its name says what it is.
            }
        }
    }

    private async Task<string?> HashOrNullAsync(string path, CancellationToken cancellationToken)
    {
        try
        {
            return await _hasher.ComputeHashAsync(path, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// A Drive name as a file name that works on every system: characters Windows does not allow (and path
    /// separators) become "_", trailing dots and spaces are dropped, and an empty name becomes "photo".
    /// </summary>
    public static string SafeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars().Concat(['<', '>', ':', '"', '/', '\\', '|', '?', '*']).ToHashSet();
        var safe = new string(name.Select(c => invalid.Contains(c) || char.IsControl(c) ? '_' : c).ToArray()).TrimEnd('.', ' ');
        return safe.Length == 0 || safe.Trim('.').Length == 0 ? "photo" : safe;
    }

    private sealed class DownloadMismatchException(string message) : Exception(message);

    /// <summary>Reports on the calling thread right away (not posted to a sync context, which would reorder reports).</summary>
    private sealed class SyncProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }
}
