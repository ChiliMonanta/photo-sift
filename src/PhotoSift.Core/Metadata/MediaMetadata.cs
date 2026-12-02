namespace PhotoSift.Core.Metadata;

/// <summary>Where a <see cref="CaptureTime"/> came from, most reliable first.</summary>
public enum CaptureTimeSource
{
    /// <summary>The photo's EXIF capture time.</summary>
    Exif,

    /// <summary>The creation time stored in a video (MP4/MOV).</summary>
    VideoMetadata,

    /// <summary>A date in the file name, such as <c>IMG_20250612_140322.jpg</c>.</summary>
    FileName,

    /// <summary>The file's last modified date; often the date it was copied, not taken.</summary>
    FileModified,
}

/// <summary>When a photo or video was taken.</summary>
/// <param name="DateTime">
/// The clock time where it was taken (<see cref="DateTimeKind.Unspecified"/>). Video times that are stored only in UTC,
/// and modified dates, are given in the local time zone used for reading.
/// </param>
/// <param name="Offset">The offset from UTC of <paramref name="DateTime"/>, when known.</param>
/// <param name="Source">Where the time came from.</param>
/// <param name="HasTimeOfDay">False when only the date is known (some file names); the time is then midnight.</param>
public sealed record CaptureTime(DateTime DateTime, TimeSpan? Offset, CaptureTimeSource Source, bool HasTimeOfDay = true)
{
    /// <summary>The exact moment, when the offset is known.</summary>
    public DateTimeOffset? Instant => Offset is { } offset ? new DateTimeOffset(DateTime, offset) : null;

    /// <summary>The modified date is only a guess at when the file was taken.</summary>
    public bool IsUncertain => Source == CaptureTimeSource.FileModified;
}

/// <summary>A position in degrees (WGS 84), north and east positive.</summary>
public readonly record struct GeoPosition(double Latitude, double Longitude)
{
    /// <summary>A valid position; 0,0 is what some devices write when they have no fix, so it counts as none.</summary>
    internal static GeoPosition? Create(double latitude, double longitude) =>
        double.IsFinite(latitude) && double.IsFinite(longitude) &&
        Math.Abs(latitude) <= 90 && Math.Abs(longitude) <= 180 &&
        (latitude != 0 || longitude != 0)
            ? new GeoPosition(latitude, longitude)
            : null;
}

/// <summary>What could be read from a photo's or video's contents. Both parts are optional.</summary>
public sealed record MediaMetadata(CaptureTime? Taken, GeoPosition? Position)
{
    public static MediaMetadata Empty { get; } = new(null, null);
}
