using System.Buffers.Binary;
using System.Text;

namespace PhotoSift.Core.Metadata;

// The box structure shared by MP4/MOV videos and HEIC photos (ISO base media files): untrusted input,
// so every box must fit inside its parent and the number and depth of boxes are limited.

/// <summary>A box: its type, where its contents start, and where it ends.</summary>
internal sealed record Box(uint Code, long PayloadStart, long End)
{
    public string Type { get; } = Encoding.Latin1.GetString(
    [
        (byte)(Code >> 24), (byte)(Code >> 16), (byte)(Code >> 8), (byte)Code,
    ]);
}

/// <summary>Walks boxes within bounds, counting every box read so a hostile file cannot make it run long.</summary>
internal sealed class BoxWalker(Stream stream)
{
    private const int MaxBoxes = 10_000;
    private const int MaxDepth = 6;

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
