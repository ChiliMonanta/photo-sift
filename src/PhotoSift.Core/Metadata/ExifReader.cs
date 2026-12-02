using System.Globalization;
using System.Text;

namespace PhotoSift.Core.Metadata;

/// <summary>The parts of an EXIF block PhotoSift uses.</summary>
/// <param name="Taken">The capture time as written by the camera (local clock time).</param>
/// <param name="Offset">The offset from UTC of <paramref name="Taken"/>, when the camera wrote one.</param>
/// <param name="Orientation">The EXIF orientation (1-8); 5-8 mean the image is shown turned a quarter.</param>
internal sealed record ExifData(DateTime? Taken, TimeSpan? Offset, GeoPosition? Position,
    string? Make = null, string? Model = null, int? Orientation = null);

/// <summary>A JPEG's EXIF data (if any) and its stored size in pixels (if its frame header was found).</summary>
internal sealed record JpegData(ExifData? Exif, int? Width, int? Height);

/// <summary>
/// Reads the capture time and GPS position from EXIF data: in JPEG files (an APP1 segment) and, for other
/// containers, from the TIFF structure itself. The data is untrusted: every offset and length is checked,
/// only the fixed IFD0 → Exif/GPS pointers are followed (so references cannot loop), and nothing is read
/// past the image data's start.
/// </summary>
internal static class ExifReader
{
    private const int MaxSegments = 256;
    private const int MaxIfdEntries = 1024;

    private const ushort TagMake = 0x010F;
    private const ushort TagModel = 0x0110;
    private const ushort TagOrientation = 0x0112;
    private const ushort TagDateTime = 0x0132;
    private const ushort TagExifIfd = 0x8769;
    private const ushort TagGpsIfd = 0x8825;
    private const ushort TagDateTimeOriginal = 0x9003;
    private const ushort TagDateTimeDigitized = 0x9004;
    private const ushort TagOffsetTime = 0x9010;
    private const ushort TagOffsetTimeOriginal = 0x9011;
    private const ushort TagOffsetTimeDigitized = 0x9012;
    private const ushort TagSubSecTime = 0x9290;
    private const ushort TagSubSecTimeOriginal = 0x9291;
    private const ushort TagSubSecTimeDigitized = 0x9292;
    private const ushort TagGpsTimeStamp = 0x0007;
    private const ushort TagGpsDateStamp = 0x001D;

    // A time zone worked out from the GPS time must be a whole quarter hour within this margin (the GPS
    // time is when the position was fixed, which can be a little before the photo).
    private static readonly TimeSpan GpsMargin = TimeSpan.FromMinutes(3);
    private const ushort TagGpsLatitudeRef = 0x0001;
    private const ushort TagGpsLatitude = 0x0002;
    private const ushort TagGpsLongitudeRef = 0x0003;
    private const ushort TagGpsLongitude = 0x0004;

    private static ReadOnlySpan<byte> ExifHeader => "Exif\0\0"u8;

    /// <summary>
    /// The EXIF data and size of a JPEG stream positioned at its start; null when it is not a JPEG. Reads the
    /// segments before the image data only (EXIF comes first, then the frame header with the size).
    /// </summary>
    public static JpegData? ReadJpeg(Stream stream)
    {
        Span<byte> two = stackalloc byte[2];
        if (!StreamBytes.TryRead(stream, two) || two[0] != 0xFF || two[1] != 0xD8)
        {
            return null;
        }

        ExifData? exif = null;
        for (var i = 0; i < MaxSegments; i++)
        {
            if (!StreamBytes.TryRead(stream, two) || two[0] != 0xFF)
            {
                return new JpegData(exif, null, null);
            }

            var marker = two[1];
            for (var fill = 0; marker == 0xFF; fill++)
            {
                // Markers may be preceded by any number of 0xFF fill bytes.
                if (fill > 64 || !StreamBytes.TryRead(stream, two[..1]))
                {
                    return new JpegData(exif, null, null);
                }

                marker = two[0];
            }

            if (marker is 0xD9 or 0xDA)
            {
                // End of image, or the image data starts: EXIF and the size always come before it.
                return new JpegData(exif, null, null);
            }

            if (marker is 0x01 or (>= 0xD0 and <= 0xD7))
            {
                continue; // Markers without a length.
            }

            if (!StreamBytes.TryRead(stream, two))
            {
                return new JpegData(exif, null, null);
            }

            var length = (two[0] << 8) | two[1];
            if (length < 2)
            {
                return new JpegData(exif, null, null);
            }

            var payloadLength = length - 2;
            if (marker == 0xE1 && exif is null && payloadLength > ExifHeader.Length)
            {
                var payload = new byte[payloadLength];
                if (!StreamBytes.TryRead(stream, payload))
                {
                    return new JpegData(exif, null, null);
                }

                if (payload.AsSpan().StartsWith(ExifHeader))
                {
                    exif = ParseTiff(payload.AsSpan(ExifHeader.Length));
                }

                continue; // Also another APP1 segment, such as XMP.
            }

            if (IsStartOfFrame(marker) && payloadLength >= 5)
            {
                // Precision, height, width.
                Span<byte> frame = stackalloc byte[5];
                if (!StreamBytes.TryRead(stream, frame))
                {
                    return new JpegData(exif, null, null);
                }

                var height = (frame[1] << 8) | frame[2];
                var width = (frame[3] << 8) | frame[4];
                return width > 0 && height > 0 ? new JpegData(exif, width, height) : new JpegData(exif, null, null);
            }

            if (!StreamBytes.TrySkip(stream, payloadLength))
            {
                return new JpegData(exif, null, null);
            }
        }

        return new JpegData(exif, null, null);
    }

    /// <summary>Start-of-frame markers (baseline, progressive, lossless, arithmetic); not DHT (C4), JPG (C8) or DAC (CC).</summary>
    private static bool IsStartOfFrame(byte marker) =>
        marker is >= 0xC0 and <= 0xCF && marker is not (0xC4 or 0xC8 or 0xCC);

    private static ReadOnlySpan<byte> PngSignature => [0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A];

    /// <summary>The size of a PNG from its first chunk (IHDR); null when it is not a PNG.</summary>
    public static (int Width, int Height)? ReadPngSize(ReadOnlySpan<byte> head)
    {
        // Signature (8), chunk length (4), "IHDR" (4), width (4), height (4).
        if (head.Length < 24 || !head.StartsWith(PngSignature) || !head.Slice(12, 4).SequenceEqual("IHDR"u8))
        {
            return null;
        }

        var width = StreamBytes.U32(head, 16, littleEndian: false);
        var height = StreamBytes.U32(head, 20, littleEndian: false);
        return width is > 0 and <= int.MaxValue && height is > 0 and <= int.MaxValue ? ((int)width, (int)height) : null;
    }

    /// <summary>Parses a TIFF structure (the body of an EXIF block); null when it is not one.</summary>
    public static ExifData? ParseTiff(ReadOnlySpan<byte> tiff)
    {
        if (tiff.Length < 8)
        {
            return null;
        }

        bool littleEndian;
        if (tiff[0] == 'I' && tiff[1] == 'I')
        {
            littleEndian = true;
        }
        else if (tiff[0] == 'M' && tiff[1] == 'M')
        {
            littleEndian = false;
        }
        else
        {
            return null;
        }

        var reader = new TiffReader(tiff, littleEndian);
        if (StreamBytes.U16(tiff, 2, littleEndian) != 42)
        {
            return null;
        }

        var ifd0 = reader.ReadIfd(StreamBytes.U32(tiff, 4, littleEndian));
        if (ifd0 is null)
        {
            return null;
        }

        var exif = ifd0.TryGetValue(TagExifIfd, out var exifPointer) && reader.Pointer(exifPointer) is { } exifOffset
            ? reader.ReadIfd(exifOffset)
            : null;
        var gps = ifd0.TryGetValue(TagGpsIfd, out var gpsPointer) && reader.Pointer(gpsPointer) is { } gpsOffset
            ? reader.ReadIfd(gpsOffset)
            : null;

        // The time the photo was taken; older or edited files may only have when it was digitized or saved.
        // Fractions of a second (SubSecTime…) keep bursts in order. The time zone, when the camera did not
        // write one, can be worked out from the GPS time, which is UTC.
        (DateTime? Taken, TimeSpan? Offset) time = (null, null);
        foreach (var (ifd, dateTag, offsetTag, subSecTag) in new[]
                 {
                     (exif, TagDateTimeOriginal, TagOffsetTimeOriginal, TagSubSecTimeOriginal),
                     (exif, TagDateTimeDigitized, TagOffsetTimeDigitized, TagSubSecTimeDigitized),
                     (ifd0, TagDateTime, TagOffsetTime, TagSubSecTime),
                 })
        {
            if (ifd is not null && ifd.TryGetValue(dateTag, out var dateEntry) && ParseDateTime(reader.Ascii(dateEntry)) is { } taken)
            {
                // OffsetTime and SubSecTime belong to IFD0's DateTime but are stored in the Exif IFD.
                var extras = offsetTag == TagOffsetTime ? exif : ifd;
                var offset = extras is not null && extras.TryGetValue(offsetTag, out var offsetEntry)
                    ? ParseOffset(reader.Ascii(offsetEntry))
                    : null;
                offset ??= gps is null ? null : OffsetFromGps(taken, GpsTime(reader, gps));
                var fraction = extras is not null && extras.TryGetValue(subSecTag, out var subSecEntry)
                    ? ParseSubSeconds(reader.Ascii(subSecEntry))
                    : TimeSpan.Zero;
                time = (taken + fraction, offset);
                break;
            }
        }

        var orientation = ifd0.TryGetValue(TagOrientation, out var orientationEntry) ? reader.Short(orientationEntry) : null;
        return new ExifData(time.Taken, time.Offset, gps is null ? null : ReadPosition(reader, gps),
            ifd0.TryGetValue(TagMake, out var make) ? reader.Ascii(make) : null,
            ifd0.TryGetValue(TagModel, out var model) ? reader.Ascii(model) : null,
            orientation is >= 1 and <= 8 ? orientation : null);
    }

    private static GeoPosition? ReadPosition(TiffReader reader, Dictionary<ushort, TiffEntry> gps)
    {
        if (!gps.TryGetValue(TagGpsLatitudeRef, out var latRef) || !gps.TryGetValue(TagGpsLatitude, out var lat) ||
            !gps.TryGetValue(TagGpsLongitudeRef, out var lonRef) || !gps.TryGetValue(TagGpsLongitude, out var lon))
        {
            return null; // Without the hemisphere a position could be on the wrong side of the world.
        }

        var latSign = reader.Ascii(latRef) switch { "N" => 1, "S" => -1, _ => 0 };
        var lonSign = reader.Ascii(lonRef) switch { "E" => 1, "W" => -1, _ => 0 };
        if (latSign == 0 || lonSign == 0 || reader.Degrees(lat) is not { } latitude || reader.Degrees(lon) is not { } longitude)
        {
            return null;
        }

        return GeoPosition.Create(latSign * latitude, lonSign * longitude);
    }

    /// <summary>"2025:06:12 14:03:22"; cameras without a set clock write zeros or blanks, which give null.</summary>
    internal static DateTime? ParseDateTime(string? value) =>
        value is { Length: >= 19 } &&
        DateTime.TryParseExact(value[..19], "yyyy':'MM':'dd HH':'mm':'ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var result) &&
        result.Year >= 1900
            ? result
            : null;

    /// <summary>The UTC time of the GPS fix: GPSDateStamp ("2025:06:12") and GPSTimeStamp (hours, minutes, seconds).</summary>
    private static DateTime? GpsTime(TiffReader reader, Dictionary<ushort, TiffEntry> gps)
    {
        if (!gps.TryGetValue(TagGpsDateStamp, out var dateEntry) || !gps.TryGetValue(TagGpsTimeStamp, out var timeEntry) ||
            reader.Ascii(dateEntry) is not { Length: >= 10 } dateText ||
            !DateTime.TryParseExact(dateText[..10], "yyyy':'MM':'dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ||
            reader.Rationals(timeEntry, 3) is not [var hours, var minutes, var seconds] ||
            hours is < 0 or >= 24 || minutes is < 0 or >= 60 || seconds is < 0 or >= 61)
        {
            return null;
        }

        return date.AddHours(Math.Floor(hours)).AddMinutes(Math.Floor(minutes)).AddSeconds(Math.Floor(seconds));
    }

    /// <summary>
    /// The camera's time zone from the difference between its clock and the GPS time (UTC): a whole quarter
    /// hour, within a few minutes, and at most 14 hours; otherwise unknown.
    /// </summary>
    internal static TimeSpan? OffsetFromGps(DateTime local, DateTime? utc)
    {
        if (utc is not { } gpsUtc)
        {
            return null;
        }

        var difference = local - gpsUtc;
        var quarters = Math.Round(difference.TotalMinutes / 15);
        var offset = TimeSpan.FromMinutes(quarters * 15);
        return (difference - offset).Duration() <= GpsMargin && offset.Duration() <= TimeSpan.FromHours(14) ? offset : null;
    }

    /// <summary>"123" → 0.123 s; "5" → 0.5 s. Anything else (or nothing) gives zero.</summary>
    internal static TimeSpan ParseSubSeconds(string? value)
    {
        var digits = value?.Trim();
        if (string.IsNullOrEmpty(digits) || !digits.All(char.IsAsciiDigit))
        {
            return TimeSpan.Zero;
        }

        digits = digits.Length > 7 ? digits[..7] : digits.PadRight(7, '0');
        return TimeSpan.FromTicks(long.Parse(digits, CultureInfo.InvariantCulture)); // 7 digits = 100 ns ticks
    }

    /// <summary>"+02:00" or "-05:30".</summary>
    internal static TimeSpan? ParseOffset(string? value)
    {
        if (value is not { Length: 6 } || value[0] is not ('+' or '-') || value[3] != ':' ||
            !int.TryParse(value.AsSpan(1, 2), NumberStyles.None, CultureInfo.InvariantCulture, out var hours) ||
            !int.TryParse(value.AsSpan(4, 2), NumberStyles.None, CultureInfo.InvariantCulture, out var minutes) ||
            hours > 14 || minutes > 59)
        {
            return null;
        }

        var offset = new TimeSpan(hours, minutes, 0);
        return value[0] == '-' ? -offset : offset;
    }

    /// <summary>One IFD entry: its type, value count, and where its value is in the TIFF data.</summary>
    private readonly record struct TiffEntry(ushort Type, uint Count, int ValueOffset);

    private readonly ref struct TiffReader(ReadOnlySpan<byte> data, bool littleEndian)
    {
        private readonly ReadOnlySpan<byte> _data = data;

        /// <summary>The entries of the IFD at <paramref name="offset"/>; entries that do not fit are left out.</summary>
        public Dictionary<ushort, TiffEntry>? ReadIfd(uint offset)
        {
            if (offset < 8 || offset > _data.Length - 2)
            {
                return null;
            }

            var start = (int)offset;
            var count = Math.Min((int)StreamBytes.U16(_data, start, littleEndian), MaxIfdEntries);
            var entries = new Dictionary<ushort, TiffEntry>();
            for (var i = 0; i < count; i++)
            {
                var at = start + 2 + (i * 12);
                if (at > _data.Length - 12)
                {
                    break; // Truncated: keep the entries that were complete.
                }

                var tag = StreamBytes.U16(_data, at, littleEndian);
                var type = StreamBytes.U16(_data, at + 2, littleEndian);
                var valueCount = StreamBytes.U32(_data, at + 4, littleEndian);
                var size = TypeSize(type) * (long)valueCount;
                if (size == 0 || size > _data.Length)
                {
                    continue;
                }

                long valueOffset = size <= 4 ? at + 8 : StreamBytes.U32(_data, at + 8, littleEndian);
                if (valueOffset + size > _data.Length)
                {
                    continue;
                }

                entries.TryAdd(tag, new TiffEntry(type, valueCount, (int)valueOffset));
            }

            return entries;
        }

        /// <summary>The offset a LONG or IFD pointer entry holds.</summary>
        public uint? Pointer(TiffEntry entry) =>
            entry.Type is 4 or 13 && entry.Count == 1 ? StreamBytes.U32(_data, entry.ValueOffset, littleEndian) : null;

        /// <summary>A single SHORT value.</summary>
        public int? Short(TiffEntry entry) =>
            entry.Type == 3 && entry.Count >= 1 ? StreamBytes.U16(_data, entry.ValueOffset, littleEndian) : null;

        /// <summary>An ASCII value up to its first NUL, trimmed.</summary>
        public string? Ascii(TiffEntry entry)
        {
            if (entry.Type is not (2 or 7))
            {
                return null;
            }

            var bytes = _data.Slice(entry.ValueOffset, (int)entry.Count);
            var end = bytes.IndexOf((byte)0);
            return Encoding.ASCII.GetString(end >= 0 ? bytes[..end] : bytes).Trim();
        }

        /// <summary>The first <paramref name="count"/> RATIONAL values; null when there are fewer or one divides by zero.</summary>
        public double[]? Rationals(TiffEntry entry, int count)
        {
            if (entry.Type != 5 || entry.Count < count)
            {
                return null;
            }

            var values = new double[count];
            for (var i = 0; i < count; i++)
            {
                var numerator = StreamBytes.U32(_data, entry.ValueOffset + (i * 8), littleEndian);
                var denominator = StreamBytes.U32(_data, entry.ValueOffset + (i * 8) + 4, littleEndian);
                if (denominator == 0)
                {
                    return null;
                }

                values[i] = (double)numerator / denominator;
            }

            return values;
        }

        /// <summary>Degrees, minutes and seconds (three RATIONALs) as degrees.</summary>
        public double? Degrees(TiffEntry entry)
        {
            if (entry.Type != 5 || entry.Count < 3)
            {
                return null;
            }

            var total = 0.0;
            var scale = 1.0;
            for (var i = 0; i < 3; i++, scale *= 60)
            {
                var numerator = StreamBytes.U32(_data, entry.ValueOffset + (i * 8), littleEndian);
                var denominator = StreamBytes.U32(_data, entry.ValueOffset + (i * 8) + 4, littleEndian);
                if (denominator == 0)
                {
                    if (numerator == 0 && i > 0)
                    {
                        continue; // 0/0 minutes or seconds: written as "not used" by some devices.
                    }

                    return null;
                }

                total += (double)numerator / denominator / scale;
            }

            return total;
        }

        private static int TypeSize(ushort type) => type switch
        {
            1 or 2 or 6 or 7 => 1, // BYTE, ASCII, SBYTE, UNDEFINED
            3 or 8 => 2, // SHORT, SSHORT
            4 or 9 or 11 or 13 => 4, // LONG, SLONG, FLOAT, IFD
            5 or 10 or 12 => 8, // RATIONAL, SRATIONAL, DOUBLE
            _ => 0, // Unknown types are skipped.
        };
    }
}
