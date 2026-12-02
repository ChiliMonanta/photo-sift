using System.Buffers.Binary;

namespace PhotoSift.Core.Metadata;

/// <summary>Small bounds-checked helpers for reading metadata from untrusted files.</summary>
internal static class StreamBytes
{
    /// <summary>Fills <paramref name="buffer"/>; false at the end of the stream.</summary>
    public static bool TryRead(Stream stream, Span<byte> buffer)
    {
        try
        {
            stream.ReadExactly(buffer);
            return true;
        }
        catch (EndOfStreamException)
        {
            return false;
        }
    }

    /// <summary>Reads <paramref name="count"/> bytes at <paramref name="position"/>; null if they are not all there.</summary>
    public static byte[]? TryReadAt(Stream stream, long position, int count)
    {
        if (position < 0 || count < 0 || position > stream.Length - count)
        {
            return null;
        }

        var buffer = new byte[count];
        stream.Position = position;
        return TryRead(stream, buffer) ? buffer : null;
    }

    /// <summary>Skips <paramref name="count"/> bytes; false if the stream ends first.</summary>
    public static bool TrySkip(Stream stream, long count)
    {
        if (stream.CanSeek)
        {
            if (count > stream.Length - stream.Position)
            {
                return false;
            }

            stream.Position += count;
            return true;
        }

        Span<byte> scratch = stackalloc byte[4096];
        while (count > 0)
        {
            var read = stream.Read(scratch[..(int)Math.Min(count, scratch.Length)]);
            if (read == 0)
            {
                return false;
            }

            count -= read;
        }

        return true;
    }

    public static ushort U16(ReadOnlySpan<byte> bytes, int offset, bool littleEndian) =>
        littleEndian ? BinaryPrimitives.ReadUInt16LittleEndian(bytes[offset..]) : BinaryPrimitives.ReadUInt16BigEndian(bytes[offset..]);

    public static uint U32(ReadOnlySpan<byte> bytes, int offset, bool littleEndian) =>
        littleEndian ? BinaryPrimitives.ReadUInt32LittleEndian(bytes[offset..]) : BinaryPrimitives.ReadUInt32BigEndian(bytes[offset..]);
}
