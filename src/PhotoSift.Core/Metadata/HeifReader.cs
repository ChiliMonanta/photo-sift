using System.Buffers.Binary;

namespace PhotoSift.Core.Metadata;

/// <summary>A HEIC/HEIF photo's EXIF data (if any) and its size as shown (if its primary image has one).</summary>
internal sealed record HeifData(ExifData? Exif, int? Width, int? Height);

/// <summary>
/// Reads HEIC/HEIF photos (iPhone and many Android phones; also AVIF), which use the same box structure as
/// MP4. The photo is made of "items": the primary image (<c>pitm</c>) and an <c>Exif</c> item, described in
/// <c>iinf</c>, located by <c>iloc</c> (in the file or in an <c>idat</c> box), and with properties such as
/// the size (<c>ispe</c>) and rotation (<c>irot</c>) linked by <c>ipma</c>. The EXIF data is the same TIFF
/// structure as in JPEG files. Only the <c>meta</c> box and the EXIF bytes are read; the image data is not.
/// </summary>
internal static class HeifReader
{
    private const int MaxBoxPayload = 1 << 20;
    private const int MaxExif = 1 << 20;
    private const int MaxItems = 10_000;
    private const int MaxExtents = 64;

    /// <summary>Reads a seekable HEIF stream; null when it has no <c>meta</c> box.</summary>
    public static HeifData? Read(Stream stream)
    {
        var walker = new BoxWalker(stream);
        var meta = walker.Children(0, stream.Length).FirstOrDefault(b => b.Type == "meta");
        if (meta is null || meta.End - meta.PayloadStart < 4)
        {
            return null;
        }

        // meta is a full box: version and flags come first.
        var boxes = walker.Children(meta.PayloadStart + 4, meta.End).ToList();
        byte[]? Payload(string type) => boxes.FirstOrDefault(b => b.Type == type) is { } box ? walker.Payload(box, MaxBoxPayload) : null;

        var primary = ReadPrimaryItem(Payload("pitm"));
        var exifItem = ReadItemTypes(walker, boxes.FirstOrDefault(b => b.Type == "iinf"))
            .FirstOrDefault(i => i.Type == "Exif").Id;
        var locations = ReadLocations(Payload("iloc"));

        ExifData? exif = null;
        if (exifItem != 0 && locations.TryGetValue(exifItem, out var location) &&
            ReadItem(stream, location, boxes.FirstOrDefault(b => b.Type == "idat")) is { } exifBytes)
        {
            exif = ParseExifItem(exifBytes);
        }

        var size = primary is { } id && boxes.FirstOrDefault(b => b.Type == "iprp") is { } properties
            ? ReadSize(walker, properties, id)
            : null;
        return new HeifData(exif, size?.Width, size?.Height);
    }

    /// <summary>The primary image's item number (<c>pitm</c>: 16 bits in version 0, 32 in later ones).</summary>
    private static uint? ReadPrimaryItem(byte[]? payload) => payload switch
    {
        { Length: >= 6 } when payload[0] == 0 => BinaryPrimitives.ReadUInt16BigEndian(payload.AsSpan(4)),
        { Length: >= 8 } => BinaryPrimitives.ReadUInt32BigEndian(payload.AsSpan(4)),
        _ => null,
    };

    /// <summary>Each item's number and type (<c>infe</c> boxes inside <c>iinf</c>; versions 2 and 3).</summary>
    private static List<(uint Id, string Type)> ReadItemTypes(BoxWalker walker, Box? itemInfo)
    {
        var items = new List<(uint, string)>();
        if (itemInfo is null || walker.Payload(itemInfo, 8, allowLonger: true) is not { Length: >= 6 } head)
        {
            return items;
        }

        // Version and flags, then the entry count (16 bits in version 0, 32 later); the entries follow as boxes.
        var entriesAt = itemInfo.PayloadStart + 4 + (head[0] == 0 ? 2 : 4);
        foreach (var entry in walker.Children(entriesAt, itemInfo.End))
        {
            if (items.Count >= MaxItems)
            {
                break;
            }

            if (entry.Type != "infe" || walker.Payload(entry, 16, allowLonger: true) is not { Length: >= 12 } infe || infe[0] < 2)
            {
                continue; // Versions 0 and 1 (no item type) are not used for photos.
            }

            // Version 2: item number (16 bits); version 3: 32 bits. Then a protection index and the item type.
            var (id, typeAt) = infe[0] == 2
                ? ((uint)BinaryPrimitives.ReadUInt16BigEndian(infe.AsSpan(4)), 8)
                : (BinaryPrimitives.ReadUInt32BigEndian(infe.AsSpan(4)), 10);
            if (infe.Length >= typeAt + 4)
            {
                items.Add((id, System.Text.Encoding.Latin1.GetString(infe, typeAt, 4)));
            }
        }

        return items;
    }

    /// <summary>Where an item's bytes are: in the file (method 0) or in the <c>idat</c> box (method 1), in one or more pieces.</summary>
    private sealed record ItemLocation(int ConstructionMethod, List<(long Offset, long Length)> Extents);

    /// <summary>The item locations in an <c>iloc</c> box (versions 0, 1 and 2); damaged entries end the list.</summary>
    private static Dictionary<uint, ItemLocation> ReadLocations(byte[]? payload)
    {
        var locations = new Dictionary<uint, ItemLocation>();
        if (payload is not { Length: >= 8 })
        {
            return locations;
        }

        var version = payload[0];
        var offsetSize = payload[4] >> 4;
        var lengthSize = payload[4] & 0x0F;
        var baseOffsetSize = payload[5] >> 4;
        var indexSize = version is 1 or 2 ? payload[5] & 0x0F : 0;
        if (!ValidSize(offsetSize) || !ValidSize(lengthSize) || !ValidSize(baseOffsetSize) || !ValidSize(indexSize))
        {
            return locations;
        }

        var at = 6;
        if (!TryRead(payload, ref at, version < 2 ? 2 : 4, out var itemCount))
        {
            return locations;
        }

        for (var i = 0UL; i < Math.Min(itemCount, (ulong)MaxItems); i++)
        {
            ulong method = 0;
            if (!TryRead(payload, ref at, version < 2 ? 2 : 4, out var id) ||
                (version is 1 or 2 && !TryRead(payload, ref at, 2, out method)) ||
                !TryRead(payload, ref at, 2, out _) || // data reference index
                !TryRead(payload, ref at, baseOffsetSize, out var baseOffset) ||
                !TryRead(payload, ref at, 2, out var extentCount) || extentCount > MaxExtents)
            {
                break;
            }

            var extents = new List<(long, long)>();
            for (var e = 0UL; e < extentCount; e++)
            {
                if (!TryRead(payload, ref at, indexSize, out _) ||
                    !TryRead(payload, ref at, offsetSize, out var offset) ||
                    !TryRead(payload, ref at, lengthSize, out var length))
                {
                    return locations;
                }

                if (baseOffset + offset is var start && start <= long.MaxValue && length <= long.MaxValue)
                {
                    extents.Add(((long)start, (long)length));
                }
            }

            locations.TryAdd((uint)id, new ItemLocation((int)(method & 0x0F), extents));
        }

        return locations;
    }

    private static bool ValidSize(int size) => size is 0 or 4 or 8;

    /// <summary>Reads a big-endian number of <paramref name="size"/> bytes (0 gives 0); false past the end.</summary>
    private static bool TryRead(byte[] data, ref int at, int size, out ulong value)
    {
        value = 0;
        if (size < 0 || at > data.Length - size)
        {
            return false;
        }

        for (var i = 0; i < size; i++)
        {
            value = (value << 8) | data[at + i];
        }

        at += size;
        return true;
    }

    /// <summary>An item's bytes, joined from its pieces; null when they are missing, empty, or too large.</summary>
    private static byte[]? ReadItem(Stream stream, ItemLocation location, Box? itemData)
    {
        long origin;
        long limit;
        switch (location.ConstructionMethod)
        {
            case 0:
                (origin, limit) = (0, stream.Length);
                break;
            case 1 when itemData is not null:
                (origin, limit) = (itemData.PayloadStart, itemData.End);
                break;
            default:
                return null; // Method 2 (built from other items) is not used for EXIF.
        }

        var total = location.Extents.Sum(e => Math.Min(e.Length, MaxExif + 1L));
        if (location.Extents.Count == 0 || total is 0 or > MaxExif)
        {
            return null;
        }

        var bytes = new byte[total];
        var filled = 0;
        foreach (var (offset, length) in location.Extents)
        {
            if (length == 0 || offset > limit - origin || length > limit - origin - offset ||
                StreamBytes.TryReadAt(stream, origin + offset, (int)length) is not { } piece)
            {
                return null;
            }

            piece.CopyTo(bytes, filled);
            filled += piece.Length;
        }

        return bytes;
    }

    /// <summary>
    /// An EXIF item: a 4-byte offset to the TIFF header (counted after those 4 bytes), usually skipping
    /// "Exif\0\0"; some writers put "Exif\0\0" first without counting it.
    /// </summary>
    private static ExifData? ParseExifItem(byte[] item)
    {
        if (item.Length < 4)
        {
            return null;
        }

        var skip = BinaryPrimitives.ReadUInt32BigEndian(item);
        if (skip > (uint)(item.Length - 4))
        {
            return null;
        }

        var tiff = item.AsSpan(4 + (int)skip);
        if (tiff.StartsWith("Exif\0\0"u8))
        {
            tiff = tiff[6..];
        }

        return ExifReader.ParseTiff(tiff);
    }

    /// <summary>
    /// The primary image's size as shown: its <c>ispe</c> property (width and height), turned when its
    /// <c>irot</c> property rotates it a quarter. Properties are listed in <c>ipco</c> and linked to items,
    /// by their 1-based position, in <c>ipma</c>.
    /// </summary>
    private static (int Width, int Height)? ReadSize(BoxWalker walker, Box properties, uint item)
    {
        var children = walker.Children(properties.PayloadStart, properties.End).ToList();
        if (children.FirstOrDefault(b => b.Type == "ipco") is not { } container ||
            children.FirstOrDefault(b => b.Type == "ipma") is not { } associationsBox ||
            walker.Payload(associationsBox, MaxBoxPayload) is not { Length: >= 8 } associations)
        {
            return null;
        }

        var propertyBoxes = walker.Children(container.PayloadStart, container.End).ToList();
        var version = associations[0];
        var wideIndexes = (associations[3] & 1) != 0;
        var at = 4;
        if (!TryRead(associations, ref at, 4, out var entryCount))
        {
            return null;
        }

        for (var i = 0UL; i < Math.Min(entryCount, (ulong)MaxItems); i++)
        {
            if (!TryRead(associations, ref at, version < 1 ? 2 : 4, out var id) || !TryRead(associations, ref at, 1, out var count))
            {
                return null;
            }

            var indexes = new List<int>();
            for (var a = 0UL; a < count; a++)
            {
                if (!TryRead(associations, ref at, wideIndexes ? 2 : 1, out var value))
                {
                    return null;
                }

                indexes.Add((int)(value & (wideIndexes ? 0x7FFFu : 0x7Fu))); // the top bit marks "essential"
            }

            if (id == item)
            {
                return SizeFrom(walker, propertyBoxes, indexes);
            }
        }

        return null;
    }

    private static (int Width, int Height)? SizeFrom(BoxWalker walker, List<Box> properties, List<int> indexes)
    {
        (int Width, int Height)? size = null;
        var quarterTurn = false;
        foreach (var index in indexes.Where(i => i >= 1 && i <= properties.Count))
        {
            var property = properties[index - 1];
            if (property.Type == "ispe" && walker.Payload(property, 16) is { Length: >= 12 } ispe)
            {
                // Version and flags, then width and height.
                var width = BinaryPrimitives.ReadUInt32BigEndian(ispe.AsSpan(4));
                var height = BinaryPrimitives.ReadUInt32BigEndian(ispe.AsSpan(8));
                if (width is > 0 and <= int.MaxValue && height is > 0 and <= int.MaxValue)
                {
                    size ??= ((int)width, (int)height);
                }
            }
            else if (property.Type == "irot" && walker.Payload(property, 16) is { Length: >= 1 } irot)
            {
                quarterTurn = (irot[0] & 3) is 1 or 3; // counter-clockwise quarter turns
            }
        }

        return size is { } s && quarterTurn ? (s.Height, s.Width) : size;
    }
}
