using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace PhotoSift.Core.Metadata;

/// <summary>What a video's header says about when and where it was recorded.</summary>
/// <param name="CreatedUtc">The creation time in the movie header (<c>mvhd</c>), which is UTC.</param>
/// <param name="CreatedLocal">Apple's <c>com.apple.quicktime.creationdate</c>: local time with its offset.</param>
/// <param name="Width">The video track's width as shown (turned when the track is rotated a quarter).</param>
internal sealed record VideoData(DateTime? CreatedUtc, DateTimeOffset? CreatedLocal, GeoPosition? Position,
    TimeSpan? Duration = null, int? Width = null, int? Height = null, string? Make = null, string? Model = null);

/// <summary>
/// Reads the creation time and location of MP4 and QuickTime (MOV) videos, which are ISO base media files
/// made of nested boxes. Only the header boxes are read (the movie box, its user data and metadata); media
/// data is skipped without reading it. The file is untrusted: every box must fit inside its parent, the
/// nesting depth and number of boxes are limited, and only small boxes are read into memory.
/// </summary>
internal static partial class IsoMediaReader
{
    private const int MaxBoxes = 10_000;
    private const int MaxDepth = 6;
    private const int MaxSmallBox = 64 * 1024;

    // Brands of still images in the same container format (HEIC/AVIF): not videos.
    private static readonly HashSet<string> ImageBrands = new(StringComparer.Ordinal)
    {
        "heic", "heix", "heim", "heis", "mif1", "msf1", "avif", "avis",
    };

    // QuickTime files from older cameras may start without an ftyp box.
    private static readonly HashSet<string> QuickTimeFirstBoxes = new(StringComparer.Ordinal)
    {
        "moov", "mdat", "wide", "free", "skip", "pnot",
    };

    private static readonly DateTime Epoch1904 = new(1904, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>Whether the first bytes of a file look like an MP4/MOV video.</summary>
    public static bool LooksLikeVideo(ReadOnlySpan<byte> head)
    {
        if (head.Length < 12)
        {
            return false;
        }

        var type = Encoding.Latin1.GetString(head.Slice(4, 4));
        return type == "ftyp" ? !ImageBrands.Contains(Encoding.Latin1.GetString(head.Slice(8, 4))) : QuickTimeFirstBoxes.Contains(type);
    }

    /// <summary>Reads a seekable MP4/MOV stream; null when it has no movie header.</summary>
    public static VideoData? Read(Stream stream)
    {
        var walker = new BoxWalker(stream);
        var moov = walker.Children(0, stream.Length).FirstOrDefault(b => b.Type == "moov");
        if (moov is null)
        {
            return null;
        }

        DateTime? createdUtc = null;
        TimeSpan? duration = null;
        (int Width, int Height)? size = null;
        string? make = null;
        string? model = null;
        DateTimeOffset? createdLocal = null;
        GeoPosition? appleLocation = null;
        GeoPosition? userDataLocation = null;

        foreach (var box in walker.Children(moov.PayloadStart, moov.End))
        {
            switch (box.Type)
            {
                case "mvhd":
                    var header = walker.Payload(box, 32, allowLonger: true);
                    createdUtc ??= ReadMovieHeader(header);
                    duration ??= ReadDuration(header);
                    break;
                case "trak":
                    // The first track with a picture size is the video track (sound tracks have none).
                    if (size is null && walker.Children(box.PayloadStart, box.End).FirstOrDefault(b => b.Type == "tkhd") is { } trackHeader)
                    {
                        size = ReadTrackSize(walker.Payload(trackHeader, 128));
                    }

                    break;
                case "udta":
                    userDataLocation ??= ReadUserDataLocation(walker, box);
                    break;
                case "meta":
                    var items = ReadAppleMetadata(walker, box);
                    if (items.TryGetValue("com.apple.quicktime.creationdate", out var date))
                    {
                        createdLocal ??= ParseAppleDate(date);
                    }

                    if (items.TryGetValue("com.apple.quicktime.location.ISO6709", out var location))
                    {
                        appleLocation ??= ParseIso6709(location);
                    }

                    make ??= items.GetValueOrDefault("com.apple.quicktime.make");
                    model ??= items.GetValueOrDefault("com.apple.quicktime.model");

                    break;
            }
        }

        return new VideoData(createdUtc, createdLocal, appleLocation ?? userDataLocation, duration, size?.Width, size?.Height, make, model);
    }

    /// <summary>The creation time in an <c>mvhd</c> box: seconds since 1904 (UTC); zero means not set.</summary>
    private static DateTime? ReadMovieHeader(byte[]? payload)
    {
        if (payload is not { Length: >= 12 })
        {
            return null;
        }

        var seconds = payload[0] == 1
            ? (payload.Length >= 12 ? BinaryPrimitives.ReadUInt64BigEndian(payload.AsSpan(4)) : 0)
            : BinaryPrimitives.ReadUInt32BigEndian(payload.AsSpan(4));
        if (seconds == 0 || seconds > (ulong)(DateTime.MaxValue - Epoch1904).TotalSeconds)
        {
            return null;
        }

        var created = Epoch1904.AddSeconds(seconds);
        return created.Year >= 1970 ? created : null;
    }

    /// <summary>The length in an <c>mvhd</c> box: a duration in units of its time scale (units per second).</summary>
    private static TimeSpan? ReadDuration(byte[]? payload)
    {
        // Version 0: created, modified, time scale, duration (4 bytes each). Version 1: 8, 8, 4, 8.
        var (scaleAt, durationAt, durationSize) = payload is { Length: > 0 } && payload[0] == 1 ? (20, 24, 8) : (12, 16, 4);
        if (payload is null || payload.Length < durationAt + durationSize)
        {
            return null;
        }

        var scale = BinaryPrimitives.ReadUInt32BigEndian(payload.AsSpan(scaleAt));
        var units = durationSize == 8
            ? BinaryPrimitives.ReadUInt64BigEndian(payload.AsSpan(durationAt))
            : BinaryPrimitives.ReadUInt32BigEndian(payload.AsSpan(durationAt));
        if (scale == 0 || units == 0 || units == (durationSize == 8 ? ulong.MaxValue : uint.MaxValue))
        {
            return null; // Not set, or "unknown".
        }

        var seconds = (double)units / scale;
        return seconds < TimeSpan.FromDays(7).TotalSeconds ? TimeSpan.FromSeconds(seconds) : null;
    }

    /// <summary>
    /// A track's picture size from its <c>tkhd</c> box (16.16 fixed point, at its end), turned when its matrix
    /// rotates it a quarter (phones filming upright).
    /// </summary>
    private static (int Width, int Height)? ReadTrackSize(byte[]? payload)
    {
        // Version 0 is 84 bytes, version 1 is 96; the matrix (9 x 4 bytes) comes just before width and height.
        var sizeAt = payload is { Length: > 0 } && payload[0] == 1 ? 88 : 76;
        if (payload is null || payload.Length < sizeAt + 8)
        {
            return null;
        }

        var width = (int)(BinaryPrimitives.ReadUInt32BigEndian(payload.AsSpan(sizeAt)) >> 16);
        var height = (int)(BinaryPrimitives.ReadUInt32BigEndian(payload.AsSpan(sizeAt + 4)) >> 16);
        if (width == 0 || height == 0)
        {
            return null;
        }

        var matrixAt = sizeAt - 36;
        var a = BinaryPrimitives.ReadInt32BigEndian(payload.AsSpan(matrixAt));
        var d = BinaryPrimitives.ReadInt32BigEndian(payload.AsSpan(matrixAt + 16));
        return a == 0 && d == 0 ? (height, width) : (width, height);
    }

    /// <summary>The <c>©xyz</c> location in the user data box (Android and older Apple videos).</summary>
    private static GeoPosition? ReadUserDataLocation(BoxWalker walker, Box userData)
    {
        foreach (var box in walker.Children(userData.PayloadStart, userData.End))
        {
            if (box.Type == "©xyz" && walker.Payload(box, MaxSmallBox) is { Length: >= 4 } payload)
            {
                // A 16-bit length and language, then the text.
                var length = Math.Min(BinaryPrimitives.ReadUInt16BigEndian(payload), payload.Length - 4);
                return ParseIso6709(Encoding.UTF8.GetString(payload, 4, length));
            }
        }

        return null;
    }

    /// <summary>
    /// QuickTime metadata (<c>moov/meta</c>): a <c>keys</c> box with names, and an <c>ilst</c> box whose items
    /// refer to them by number. Returns the text values by name.
    /// </summary>
    private static Dictionary<string, string> ReadAppleMetadata(BoxWalker walker, Box meta)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);

        // In MP4 files meta is a "full box" with four bytes of version and flags first; in QuickTime it is not.
        var start = meta.PayloadStart;
        if (walker.Payload(meta, 4, allowLonger: true) is { } first && BinaryPrimitives.ReadUInt32BigEndian(first) == 0)
        {
            start += 4;
        }

        var children = walker.Children(start, meta.End).ToList();
        var keysBox = children.FirstOrDefault(b => b.Type == "keys");
        var listBox = children.FirstOrDefault(b => b.Type == "ilst");
        if (keysBox is null || listBox is null || walker.Payload(keysBox, MaxSmallBox) is not { Length: >= 8 } keys)
        {
            return values;
        }

        // Version and flags, a count, then each key: size, namespace, name.
        var names = new List<string>();
        var count = BinaryPrimitives.ReadUInt32BigEndian(keys.AsSpan(4));
        for (var at = 8; names.Count < count && at <= keys.Length - 8;)
        {
            var size = (int)Math.Min(BinaryPrimitives.ReadUInt32BigEndian(keys.AsSpan(at)), int.MaxValue);
            if (size < 8 || size > keys.Length - at)
            {
                break;
            }

            names.Add(Encoding.UTF8.GetString(keys, at + 8, size - 8));
            at += size;
        }

        foreach (var item in walker.Children(listBox.PayloadStart, listBox.End))
        {
            // Each item's box type is the 1-based number of its key.
            var index = (int)Math.Min(item.Code, int.MaxValue) - 1;
            if (index < 0 || index >= names.Count || values.ContainsKey(names[index]))
            {
                continue;
            }

            var data = walker.Children(item.PayloadStart, item.End).FirstOrDefault(b => b.Type == "data");
            // A type indicator (1 = UTF-8 text) and a locale, then the value.
            if (data is not null && walker.Payload(data, MaxSmallBox) is { Length: > 8 } value &&
                BinaryPrimitives.ReadUInt32BigEndian(value) == 1)
            {
                values[names[index]] = Encoding.UTF8.GetString(value, 8, value.Length - 8);
            }
        }

        return values;
    }

    /// <summary>"2025-06-12T14:03:22+0200" (also with "+02:00", fractions, or "Z").</summary>
    internal static DateTimeOffset? ParseAppleDate(string value)
    {
        var match = AppleDatePattern().Match(value.Trim());
        if (!match.Success ||
            !DateTime.TryParseExact(match.Groups["time"].Value, "yyyy'-'MM'-'dd'T'HH':'mm':'ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var local))
        {
            return null;
        }

        var offset = TimeSpan.Zero;
        if (match.Groups["sign"].Success)
        {
            var hours = int.Parse(match.Groups["hours"].Value, CultureInfo.InvariantCulture);
            var minutes = int.Parse(match.Groups["minutes"].Value, CultureInfo.InvariantCulture);
            if (hours > 14 || minutes > 59)
            {
                return null;
            }

            offset = new TimeSpan(hours, minutes, 0);
            if (match.Groups["sign"].Value == "-")
            {
                offset = -offset;
            }
        }

        return local.Year >= 1970 ? new DateTimeOffset(local, offset) : null;
    }

    /// <summary>An ISO 6709 position in decimal degrees, as phones write it: "+59.3293+018.0686/" (an altitude may follow).</summary>
    internal static GeoPosition? ParseIso6709(string value)
    {
        var match = Iso6709Pattern().Match(value.Trim());
        return match.Success &&
               double.TryParse(match.Groups["lat"].Value, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var latitude) &&
               double.TryParse(match.Groups["lon"].Value, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var longitude)
            ? GeoPosition.Create(latitude, longitude)
            : null;
    }

    [GeneratedRegex(@"^(?<time>\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2})(?:\.\d+)?(?:Z|(?<sign>[+-])(?<hours>\d{2}):?(?<minutes>\d{2}))$")]
    private static partial Regex AppleDatePattern();

    [GeneratedRegex(@"^(?<lat>[+-]\d{1,2}(?:\.\d+)?)(?<lon>[+-]\d{1,3}(?:\.\d+)?)")]
    private static partial Regex Iso6709Pattern();

    /// <summary>A box: its type, where its contents start, and where it ends.</summary>
    private sealed record Box(uint Code, long PayloadStart, long End)
    {
        public string Type { get; } = Encoding.Latin1.GetString(
        [
            (byte)(Code >> 24), (byte)(Code >> 16), (byte)(Code >> 8), (byte)Code,
        ]);
    }

    /// <summary>Walks boxes within bounds, counting every box read so a hostile file cannot make it run long.</summary>
    private sealed class BoxWalker(Stream stream)
    {
        private int _boxes;
        private int _depth;

        public IEnumerable<Box> Children(long start, long end)
        {
            if (++_depth > MaxDepth)
            {
                _depth--;
                yield break;
            }

            try
            {
                var at = start;
                end = Math.Min(end, stream.Length);
                while (at <= end - 8 && ++_boxes <= MaxBoxes)
                {
                    if (StreamBytes.TryReadAt(stream, at, 8) is not { } header)
                    {
                        yield break;
                    }

                    long size = BinaryPrimitives.ReadUInt32BigEndian(header);
                    var code = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(4));
                    var headerSize = 8L;
                    if (size == 1)
                    {
                        // A 64-bit size follows the type.
                        if (StreamBytes.TryReadAt(stream, at + 8, 8) is not { } large)
                        {
                            yield break;
                        }

                        var largeSize = BinaryPrimitives.ReadUInt64BigEndian(large);
                        size = largeSize > long.MaxValue ? -1 : (long)largeSize;
                        headerSize = 16;
                    }
                    else if (size == 0)
                    {
                        size = end - at; // The box runs to the end of its parent.
                    }

                    if (size < headerSize || size > end - at)
                    {
                        yield break; // Damaged or truncated: nothing after it can be trusted.
                    }

                    yield return new Box(code, at + headerSize, at + size);
                    at += size;
                }
            }
            finally
            {
                _depth--;
            }
        }

        /// <summary>A box's contents if they are at most <paramref name="max"/> bytes (or, with <paramref name="allowLonger"/>, their start).</summary>
        public byte[]? Payload(Box box, int max, bool allowLonger = false)
        {
            var length = box.End - box.PayloadStart;
            if (length > max)
            {
                if (!allowLonger)
                {
                    return null;
                }

                length = max;
            }

            return StreamBytes.TryReadAt(stream, box.PayloadStart, (int)length);
        }
    }
}
