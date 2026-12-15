using System.Buffers.Binary;
using System.Security.Cryptography;

namespace PhotoSift.Core.Hashing;

/// <summary>A file's MD5, and for an iPhone JPEG also its MD5 with Apple's Live Photo ID left out.</summary>
/// <param name="Md5">The MD5 of every byte (lowercase hex).</param>
/// <param name="AppleNeutral">
/// For a JPEG with Apple's Live Photo ID (see <see cref="AppleContentId"/>): the MD5 of the file with the 36
/// characters of that ID taken as zeros. Null for every other file (Android, cameras, HEIC, videos, …).
/// </param>
public sealed record ContentHashes(string Md5, string? AppleNeutral);

/// <summary>
/// The one field an iPhone writes anew each time it sends the same JPEG: the Live Photo ID ("content identifier",
/// tag 0x0011 in Apple's section of the EXIF maker note, a 36-character UUID). Importing a photo twice gives two
/// files that differ in those 36 bytes only. Two files of the same size whose bytes are all equal except that ID
/// are the same photo: same image data and same metadata, to the last byte.
/// </summary>
/// <remarks>
/// Deliberately narrow: only a JPEG whose EXIF has Apple's maker note ("Apple iOS"), with the ID where Apple puts
/// it, in the exact form Apple writes it. Every other file has no such ID and is only ever compared by its MD5.
/// </remarks>
public static class AppleContentId
{
    /// <summary>The EXIF of a JPEG is within its first 64 KB (one APP1 segment); a little more is read to be safe.</summary>
    public const int HeadSize = 128 * 1024;

    private const int IdLength = 36;
    private const ushort ContentIdTag = 0x0011;
    private static readonly byte[] AppleSignature = "Apple iOS\0"u8.ToArray();

    /// <summary>
    /// Where the Live Photo ID's 36 characters are in a JPEG that starts with <paramref name="head"/>, or null when
    /// the file has none (not a JPEG, no EXIF, no Apple maker note, or no ID in Apple's form).
    /// </summary>
    public static int? Find(ReadOnlySpan<byte> head)
    {
        try
        {
            return FindIn(head);
        }
        catch (ArgumentOutOfRangeException)
        {
            return null; // a cut-off or odd header: no ID
        }
    }

    /// <summary>Reads <paramref name="stream"/> to its end and returns its <see cref="ContentHashes"/>.</summary>
    /// <param name="onData">Called with every block read, in order (e.g. to write a copy at the same time).</param>
    public static async Task<(ContentHashes Hashes, long Length)> HashAsync(
        Stream stream, Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask>? onData = null, CancellationToken cancellationToken = default)
    {
        using var md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        var buffer = new byte[Math.Max(HeadSize, 1024 * 1024)];

        // The head first, whole, to find the ID before anything is hashed.
        var headLength = 0;
        int read;
        while (headLength < HeadSize && (read = await stream.ReadAsync(buffer.AsMemory(headLength, HeadSize - headLength), cancellationToken).ConfigureAwait(false)) > 0)
        {
            headLength += read;
        }

        var head = buffer.AsMemory(0, headLength);
        var at = Find(head.Span);
        using var neutral = at is null ? null : IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        md5.AppendData(head.Span);
        if (neutral is not null)
        {
            neutral.AppendData(head.Span[..at!.Value]);
            neutral.AppendData(new byte[IdLength]);
            neutral.AppendData(head.Span[(at.Value + IdLength)..]);
        }

        if (onData is not null && headLength > 0)
        {
            await onData(head, cancellationToken).ConfigureAwait(false);
        }

        long total = headLength;
        while ((read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
        {
            md5.AppendData(buffer, 0, read);
            neutral?.AppendData(buffer, 0, read);
            if (onData is not null)
            {
                await onData(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            }

            total += read;
        }

        return (new ContentHashes(Convert.ToHexStringLower(md5.GetHashAndReset()),
            neutral is null ? null : Convert.ToHexStringLower(neutral.GetHashAndReset())), total);
    }

    /// <summary>The <see cref="ContentHashes"/> of a file on this computer.</summary>
    public static async Task<ContentHashes> HashFileAsync(string path, CancellationToken cancellationToken = default)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        return (await HashAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false)).Hashes;
    }

    /// <summary>Whether two files are the same photo: the same bytes, or the same bytes except Apple's Live Photo ID.</summary>
    public static bool SamePhoto(ContentHashes a, ContentHashes b) =>
        string.Equals(a.Md5, b.Md5, StringComparison.OrdinalIgnoreCase) ||
        (a.AppleNeutral is not null && string.Equals(a.AppleNeutral, b.AppleNeutral, StringComparison.OrdinalIgnoreCase));

    private static int? FindIn(ReadOnlySpan<byte> data)
    {
        if (data.Length < 4 || data[0] != 0xFF || data[1] != 0xD8)
        {
            return null; // not a JPEG
        }

        // The segments before the image data; EXIF is an APP1 segment starting with "Exif\0\0".
        var pos = 2;
        while (pos + 4 <= data.Length && data[pos] == 0xFF)
        {
            var marker = data[pos + 1];
            if (marker == 0xDA || marker == 0xD9)
            {
                return null; // the image data starts: no EXIF
            }

            var length = BinaryPrimitives.ReadUInt16BigEndian(data[(pos + 2)..]);
            if (length < 2)
            {
                return null;
            }

            var end = pos + 2 + length;
            if (marker == 0xE1 && end <= data.Length && data.Slice(pos + 4, 6).SequenceEqual("Exif\0\0"u8))
            {
                return InExif(data[(pos + 10)..end], pos + 10);
            }

            pos = end;
        }

        return null;
    }

    /// <param name="tiff">The EXIF data from its TIFF header (offsets in it are from its start).</param>
    /// <param name="tiffStart">Where <paramref name="tiff"/> starts in the file.</param>
    private static int? InExif(ReadOnlySpan<byte> tiff, int tiffStart)
    {
        bool big;
        if (tiff[..2].SequenceEqual("MM"u8))
        {
            big = true;
        }
        else if (tiff[..2].SequenceEqual("II"u8))
        {
            big = false;
        }
        else
        {
            return null;
        }

        // IFD0 → the EXIF IFD (tag 0x8769) → the maker note (tag 0x927C).
        var exifIfd = Entry(tiff, (int)U32(tiff, 4, big), 0x8769, big);
        if (exifIfd is not { } exif)
        {
            return null;
        }

        var makerNote = Entry(tiff, (int)exif.Value, 0x927C, big);
        if (makerNote is not { } note || note.Count < 16 || (long)note.Value + note.Count > tiff.Length)
        {
            return null;
        }

        // Apple's maker note: "Apple iOS\0", a version, "MM", then an IFD; its offsets are from the note's start.
        var apple = tiff.Slice((int)note.Value, (int)note.Count);
        if (!apple[..AppleSignature.Length].SequenceEqual(AppleSignature) || !apple.Slice(12, 2).SequenceEqual("MM"u8))
        {
            return null;
        }

        var count = BinaryPrimitives.ReadUInt16BigEndian(apple[14..]);
        for (var i = 0; i < count; i++)
        {
            var entry = apple.Slice(16 + (i * 12), 12);
            if (BinaryPrimitives.ReadUInt16BigEndian(entry) != ContentIdTag)
            {
                continue;
            }

            // An ASCII string of 36 characters and its ending zero.
            if (BinaryPrimitives.ReadUInt16BigEndian(entry[2..]) != 2 || BinaryPrimitives.ReadUInt32BigEndian(entry[4..]) != IdLength + 1)
            {
                return null;
            }

            var offset = (int)BinaryPrimitives.ReadUInt32BigEndian(entry[8..]);
            if (offset < 0 || offset + IdLength + 1 > apple.Length)
            {
                return null;
            }

            var id = apple.Slice(offset, IdLength + 1);
            return IsUuid(id[..IdLength]) && id[IdLength] == 0 ? tiffStart + (int)note.Value + offset : null;
        }

        return null;
    }

    private static ushort U16(ReadOnlySpan<byte> d, int at, bool big) =>
        big ? BinaryPrimitives.ReadUInt16BigEndian(d[at..]) : BinaryPrimitives.ReadUInt16LittleEndian(d[at..]);

    private static uint U32(ReadOnlySpan<byte> d, int at, bool big) =>
        big ? BinaryPrimitives.ReadUInt32BigEndian(d[at..]) : BinaryPrimitives.ReadUInt32LittleEndian(d[at..]);

    /// <summary>The count and value (or offset) of <paramref name="tag"/> in the IFD at <paramref name="ifd"/>, or null.</summary>
    private static (uint Count, uint Value)? Entry(ReadOnlySpan<byte> tiff, int ifd, ushort tag, bool big)
    {
        if (ifd <= 0 || ifd > tiff.Length - 2)
        {
            return null;
        }

        var count = U16(tiff, ifd, big);
        for (var i = 0; i < count; i++)
        {
            var at = ifd + 2 + (i * 12);
            if (at + 12 > tiff.Length)
            {
                return null;
            }

            if (U16(tiff, at, big) == tag)
            {
                return (U32(tiff, at + 4, big), U32(tiff, at + 8, big));
            }
        }

        return null;
    }

    /// <summary>8-4-4-4-12 hexadecimal digits in upper case, as Apple writes it.</summary>
    private static bool IsUuid(ReadOnlySpan<byte> s)
    {
        for (var i = 0; i < s.Length; i++)
        {
            var c = s[i];
            var ok = i is 8 or 13 or 18 or 23 ? c == '-' : c is >= (byte)'0' and <= (byte)'9' or >= (byte)'A' and <= (byte)'F';
            if (!ok)
            {
                return false;
            }
        }

        return true;
    }
}
