namespace PhotoSift.Core.Metadata;

/// <summary>
/// Reads when and where a photo or video was taken, and its size, camera and length, from its contents:
/// EXIF and the frame header in JPEG files, the EXIF item and image properties of HEIC/HEIF photos, the
/// header of PNG files (size only), and the movie header and metadata of MP4/MOV videos. Only the start of a
/// file (and the header boxes of HEIC and videos) is read. Other formats (WebP, RAW, …) give
/// <see cref="MediaMetadata.Empty"/> for now.
/// Damaged or unexpected contents never throw; they give empty or partial metadata. A file that cannot be
/// opened or read throws the usual I/O exceptions, so callers can report it.
/// </summary>
public static class MediaMetadataReader
{
    /// <summary>Reads the metadata of the file at <paramref name="path"/>.</summary>
    /// <param name="localZone">The time zone for video times stored only in UTC (default: this computer's).</param>
    public static MediaMetadata Read(string path, TimeZoneInfo? localZone = null)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufferSize: 4096, FileOptions.RandomAccess);
        return Read(stream, localZone);
    }

    /// <summary>Reads the metadata of a seekable stream, from its start.</summary>
    public static MediaMetadata Read(Stream stream, TimeZoneInfo? localZone = null)
    {
        if (!stream.CanSeek)
        {
            throw new ArgumentException("The stream must be seekable.", nameof(stream));
        }

        var head = StreamBytes.TryReadAt(stream, 0, (int)Math.Min(24, stream.Length)) ?? [];
        stream.Position = 0;

        if (head is [0xFF, 0xD8, ..])
        {
            if (ExifReader.ReadJpeg(stream) is not { } jpeg)
            {
                return MediaMetadata.Empty;
            }

            var exif = jpeg.Exif;
            var quarterTurn = exif?.Orientation is >= 5 and <= 8;
            return new MediaMetadata(
                exif?.Taken is { } taken ? new CaptureTime(taken, exif.Offset, CaptureTimeSource.Exif) : null,
                exif?.Position,
                quarterTurn ? jpeg.Height : jpeg.Width,
                quarterTurn ? jpeg.Width : jpeg.Height,
                MediaMetadata.CameraName(exif?.Make, exif?.Model));
        }

        if (IsoMediaReader.LooksLikeHeif(head))
        {
            // The size already accounts for the rotation (irot), so the EXIF orientation is not applied again.
            return HeifReader.Read(stream) is { } heif
                ? new MediaMetadata(
                    heif.Exif?.Taken is { } heifTaken ? new CaptureTime(heifTaken, heif.Exif.Offset, CaptureTimeSource.Exif) : null,
                    heif.Exif?.Position,
                    heif.Width,
                    heif.Height,
                    MediaMetadata.CameraName(heif.Exif?.Make, heif.Exif?.Model))
                : MediaMetadata.Empty;
        }

        if (ExifReader.ReadPngSize(head) is { } png)
        {
            return new MediaMetadata(null, null, png.Width, png.Height);
        }

        if (IsoMediaReader.LooksLikeVideo(head) && IsoMediaReader.Read(stream) is { } video)
        {
            return new MediaMetadata(VideoTime(video, localZone ?? TimeZoneInfo.Local), video.Position,
                video.Width, video.Height, MediaMetadata.CameraName(video.Make, video.Model), video.Duration);
        }

        return MediaMetadata.Empty;
    }

    /// <summary>
    /// The EXIF orientation (1-8) of a JPEG stream positioned at its start: how the stored image must be turned or
    /// mirrored to be shown as the camera meant. 1 (shown as stored) when there is none, or for other formats.
    /// Only the segments before the image data are read; the stream is left where reading stopped.
    /// </summary>
    public static int ReadOrientation(Stream stream)
    {
        var start = stream.Position;
        Span<byte> head = stackalloc byte[2];
        if (!StreamBytes.TryRead(stream, head) || head is not [0xFF, 0xD8])
        {
            return 1;
        }

        stream.Position = start;
        return ExifReader.ReadJpeg(stream)?.Exif?.Orientation is int orientation and >= 1 and <= 8 ? orientation : 1;
    }

    /// <summary>
    /// When the file at <paramref name="path"/> was taken: from its metadata, else a date in its name, else
    /// its last modified date (marked <see cref="CaptureTime.IsUncertain"/>).
    /// </summary>
    public static CaptureTime GetCaptureTime(string path, TimeZoneInfo? localZone = null) =>
        CaptureTimeOf(Read(path, localZone), Path.GetFileName(path), File.GetLastWriteTimeUtc(path), localZone);

    /// <summary>
    /// When a file was taken, from metadata already read: the metadata's time, else a date in
    /// <paramref name="fileName"/>, else <paramref name="modifiedUtc"/> (marked <see cref="CaptureTime.IsUncertain"/>).
    /// </summary>
    public static CaptureTime CaptureTimeOf(MediaMetadata metadata, string fileName, DateTime modifiedUtc, TimeZoneInfo? localZone = null)
    {
        if (metadata.Taken is { } taken)
        {
            return taken;
        }

        if (FileNameDates.FromFileName(fileName) is { } fromName)
        {
            return fromName;
        }

        modifiedUtc = DateTime.SpecifyKind(modifiedUtc, DateTimeKind.Utc);
        var zone = localZone ?? TimeZoneInfo.Local;
        var local = TimeZoneInfo.ConvertTimeFromUtc(modifiedUtc, zone);
        return new CaptureTime(DateTime.SpecifyKind(local, DateTimeKind.Unspecified), zone.GetUtcOffset(modifiedUtc), CaptureTimeSource.FileModified);
    }

    /// <summary>Apple's local creation date when there is one; otherwise the UTC header time in the local zone.</summary>
    private static CaptureTime? VideoTime(VideoData video, TimeZoneInfo zone)
    {
        if (video.CreatedLocal is { } created)
        {
            return new CaptureTime(created.DateTime, created.Offset, CaptureTimeSource.VideoMetadata);
        }

        if (video.CreatedUtc is { } utc)
        {
            var local = TimeZoneInfo.ConvertTimeFromUtc(utc, zone);
            return new CaptureTime(DateTime.SpecifyKind(local, DateTimeKind.Unspecified), zone.GetUtcOffset(utc), CaptureTimeSource.VideoMetadata);
        }

        return null;
    }
}
