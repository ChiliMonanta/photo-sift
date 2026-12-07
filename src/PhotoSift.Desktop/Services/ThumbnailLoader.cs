using System.Collections.Concurrent;
using Avalonia.Media.Imaging;
using PhotoSift.Core.Import;
using PhotoSift.Core.Metadata;
using PhotoSift.Core.Scanning;
using PhotoSift.Core.Sources;

namespace PhotoSift.Desktop.Services;

public sealed record ThumbnailResult(Bitmap? Bitmap, string? Problem);

/// <summary>The operating system's own previews, as its file manager shows them (e.g. a frame from a video).</summary>
public interface ISystemThumbnails
{
    /// <summary>A preview at most <paramref name="size"/> pixels wide and high, or null when the system has none for this file.</summary>
    Task<Bitmap?> GetAsync(string path, int size, CancellationToken cancellationToken = default);

    /// <summary>
    /// True when a video got no preview and the tool that could make one (FFmpeg) is not installed: the app then says
    /// how to install it (<see cref="VideoPreviewHelp"/>).
    /// </summary>
    bool LacksVideoTool => false;
}

/// <summary>
/// Loads one small thumbnail per duplicate group, as cheaply as possible:
/// <list type="number">
/// <item>decoded from a local copy, when there is one in a format the built-in decoder reads;</item>
/// <item>otherwise the operating system's own preview of a local copy, as its file manager shows it
/// (a frame from a video; HEIC where the system reads it);</item>
/// <item>otherwise downloaded from a source that provides previews (Google Drive), which also
/// covers HEIC/HEIF and RAW. At most <c>maxRemoteConcurrency</c> downloads run at once, and
/// downloaded thumbnails are kept in memory by content hash, so scanning again does not download them again.</item>
/// </list>
/// Groups are only asked for thumbnails when they are displayed.
/// </summary>
public sealed class ThumbnailLoader(
    FileSources? sources = null,
    int maxConcurrency = 3,
    int width = 192,
    int maxRemoteConcurrency = 2,
    int maxCachedRemote = 500,
    ISystemThumbnails? system = null)
{
    private static readonly HashSet<string> DecodableExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".jpe", ".jfif", ".png", ".webp",
    };

    private readonly SemaphoreSlim _gate = new(maxConcurrency);
    private readonly SemaphoreSlim _remoteGate = new(maxRemoteConcurrency);
    private readonly ConcurrentDictionary<string, Bitmap> _remoteCache = new(StringComparer.Ordinal);

    /// <summary>
    /// Raised (from any thread) when a video got no preview because FFmpeg is not installed, so the app can say how to
    /// install it (<see cref="VideoPreviewHelp"/>).
    /// </summary>
    public event Action? VideoToolMissing;

    /// <param name="cancellationToken">
    /// Canceled when the thumbnail is no longer wanted (e.g. another folder was opened): a thumbnail still waiting for
    /// its turn gives it up, and a download stops, so the ones wanted now come first. Throws <see cref="OperationCanceledException"/>.
    /// </param>
    public async Task<ThumbnailResult> LoadAsync(IReadOnlyList<ScannedFile> copies, CancellationToken cancellationToken = default)
    {
        var local = await LoadLocalAsync(copies.Where(f => f.IsLocal).Select(f => f.Path).ToList(), cancellationToken).ConfigureAwait(false);
        if (local.Bitmap is not null)
        {
            return local;
        }

        var remote = await LoadRemoteAsync(copies.Where(f => !f.IsLocal).ToList(), cancellationToken).ConfigureAwait(false);
        return remote ?? local;
    }

    /// <summary>A thumbnail of one local file; see <see cref="LoadAsync"/> for <paramref name="cancellationToken"/>.</summary>
    public Task<ThumbnailResult> LoadFileAsync(string path, CancellationToken cancellationToken = default) => LoadLocalAsync([path], cancellationToken);

    private async Task<ThumbnailResult> LoadLocalAsync(IReadOnlyList<string> paths, CancellationToken cancellationToken)
    {
        var decodable = paths.Where(p => DecodableExtensions.Contains(Path.GetExtension(p))).ToList();
        string? lastProblem = null;
        foreach (var path in decodable)
        {
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                cancellationToken.ThrowIfCancellationRequested(); // canceled while a slot was freed for it
                var bitmap = await Task.Run(() => DecodeTurned(path, width)).ConfigureAwait(false);
                return new ThumbnailResult(bitmap, null);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Try the next copy; the files are identical but one may be inaccessible.
                lastProblem = $"Preview could not be generated: {ex.Message}";
            }
            finally
            {
                _gate.Release();
            }
        }

        // Formats PhotoSift cannot decode itself, such as videos: ask the operating system.
        if (system is not null)
        {
            foreach (var path in paths.Except(decodable))
            {
                try
                {
                    if (await system.GetAsync(path, width, cancellationToken).ConfigureAwait(false) is { } bitmap)
                    {
                        return new ThumbnailResult(bitmap, null);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    lastProblem = ex is IOException ? $"No preview: {ex.Message}." : $"Preview could not be generated: {ex.Message}";
                }
            }
        }

        if (system is { LacksVideoTool: true } && paths.Any(MediaFormats.IsVideo))
        {
            VideoToolMissing?.Invoke();
            lastProblem = "No preview: see the note about FFmpeg above";
        }

        return new ThumbnailResult(null, lastProblem ?? (decodable.Count == 0 ? "Preview is not available for this format." : null));
    }

    /// <summary>
    /// Decodes a local photo <paramref name="size"/> pixels wide as shown, turned the way its EXIF orientation says
    /// (a photo stored sideways is decoded to that height, then turned).
    /// </summary>
    public static Bitmap DecodeTurned(string path, int size)
    {
        using var stream = File.OpenRead(path);
        int orientation;
        try
        {
            orientation = MediaMetadataReader.ReadOrientation(stream);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException)
        {
            orientation = 1; // Unreadable metadata: show the photo as stored.
        }

        stream.Position = 0;
        var decoded = ExifOrientation.SwapsSides(orientation)
            ? Bitmap.DecodeToHeight(stream, size, BitmapInterpolationMode.MediumQuality)
            : Bitmap.DecodeToWidth(stream, size, BitmapInterpolationMode.MediumQuality);
        return ExifOrientation.Apply(decoded, orientation);
    }

    /// <summary>Returns null when no copy comes from a source that provides previews.</summary>
    private async Task<ThumbnailResult?> LoadRemoteAsync(IReadOnlyList<ScannedFile> copies, CancellationToken cancellationToken)
    {
        var withProvider = copies
            .Select(f => (File: f, Provider: sources?.Get(f.SourceId) as IThumbnailProvider))
            .Where(c => c.Provider is not null)
            .ToList();
        if (withProvider.Count == 0)
        {
            return null;
        }

        if (_remoteCache.TryGetValue(withProvider[0].File.Hash, out var cached))
        {
            return new ThumbnailResult(cached, null);
        }

        string? lastProblem = null;
        foreach (var (file, provider) in withProvider)
        {
            await _remoteGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                cancellationToken.ThrowIfCancellationRequested(); // canceled while a slot was freed for it
                var data = await provider!.GetThumbnailAsync(file, width, cancellationToken).ConfigureAwait(false);
                if (data.Bytes is not { } bytes)
                {
                    lastProblem = data.Problem;
                    continue;
                }

                var bitmap = await Task.Run(() =>
                {
                    using var stream = new MemoryStream(bytes);
                    return Bitmap.DecodeToWidth(stream, width, BitmapInterpolationMode.MediumQuality);
                }).ConfigureAwait(false);
                if (_remoteCache.Count < maxCachedRemote)
                {
                    _remoteCache.TryAdd(file.Hash, bitmap);
                }

                return new ThumbnailResult(bitmap, null);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Try the next copy.
                lastProblem = $"The Google Drive preview could not be shown: {ex.Message}";
            }
            finally
            {
                _remoteGate.Release();
            }
        }

        return new ThumbnailResult(null, lastProblem ?? "No preview available from Google Drive.");
    }
}
