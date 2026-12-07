using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace PhotoSift.Desktop.Platform;

/// <summary>A decoded video frame: 32-bit BGRA pixels, top row first, already turned as the video is shown.</summary>
public sealed record VideoFrame(byte[] Pixels, int Width, int Height);

/// <summary>
/// Reads one frame of a video with Windows' own video system (Media Foundation), the way video players do, with the
/// codecs Windows has (for iPhone video: HEVC Video Extensions from Microsoft). Used when File Explorer's thumbnail
/// service gives no picture, as for iPhone HDR video (HEVC 10-bit, Dolby Vision) on Windows 10. Only Microsoft's code
/// runs; the video is only read. Media Foundation scales the frame and converts it to ordinary 8-bit colors.
/// </summary>
[SupportedOSPlatform("windows")]
public static class MediaFoundationFrames
{
    private const uint MfVersion = 0x00020070;
    private const uint MfStartupLite = 1; // no sockets: local files only
    private const uint FirstVideoStream = 0xFFFFFFFC;
    private const uint AllStreams = 0xFFFFFFFE;
    private const uint EndOfStream = 0x2;
    private const uint StreamError = 0x1;

    private static readonly Guid EnableAdvancedVideoProcessing = new("0f81da2c-b537-4672-a8b2-a681b17307a3");
    private static readonly Guid MajorType = new("48eba18e-f8c9-4687-bf11-0a74c9f96a8f");
    private static readonly Guid Subtype = new("f7e34c9a-42e8-4714-b74b-cb29d72c35e5");
    private static readonly Guid FrameSize = new("1652c33d-d6b2-4012-b834-72030849a37d");
    private static readonly Guid DefaultStride = new("644b4e48-1e02-4516-b0eb-c01ca9d49ac6");
    private static readonly Guid VideoRotation = new("c380465d-2271-428c-9b83-ecea3b4a85c1");
    private static readonly Guid MediaTypeVideo = new("73646976-0000-0010-8000-00aa00389b71");
    private static readonly Guid FormatRgb32 = new("00000016-0000-0010-8000-00aa00389b71");

    private static readonly Lazy<int> Started = new(() => MFStartup(MfVersion, MfStartupLite));

    /// <summary>
    /// The first frame of the video at <paramref name="path"/>, at most <paramref name="size"/> pixels wide and high.
    /// Throws <see cref="IOException"/> with why when Windows cannot read it (e.g. no decoder for its format).
    /// </summary>
    public static VideoFrame ReadFrame(string path, int size)
    {
        Check(Started.Value, "Windows' video system could not be started");

        IMFAttributes? attributes = null;
        IMFSourceReader? reader = null;
        IMFMediaType? native = null;
        IMFMediaType? output = null;
        IMFMediaType? current = null;
        IMFSample? sample = null;
        IMFMediaBuffer? buffer = null;
        try
        {
            Check(MFCreateAttributes(out attributes, 1), "Windows could not read the video");
            Check(attributes!.SetUINT32(EnableAdvancedVideoProcessing, 1), "Windows could not read the video");
            Check(MFCreateSourceReaderFromURL(Path.GetFullPath(path), attributes, out reader), "Windows could not open the video");
            reader!.SetStreamSelection(AllStreams, false);
            Check(reader.SetStreamSelection(FirstVideoStream, true), "the file has no video");

            Check(reader.GetNativeMediaType(FirstVideoStream, 0, out native), "the file has no video");
            Check(native!.GetUINT64(FrameSize, out var nativeSize), "Windows could not read the video's size");
            var (nativeWidth, nativeHeight) = ((int)(nativeSize >> 32), (int)(nativeSize & 0xFFFFFFFF));
            var rotation = native.GetUINT32(VideoRotation, out var degrees) == 0 ? (int)degrees : 0;

            // 8-bit BGRA, scaled down by Media Foundation (sizes even, as video formats want them).
            var scale = Math.Min(1.0, (double)size / Math.Max(nativeWidth, nativeHeight));
            var width = Math.Max(2, (int)(nativeWidth * scale) & ~1);
            var height = Math.Max(2, (int)(nativeHeight * scale) & ~1);
            Check(MFCreateMediaType(out output), "Windows could not read the video");
            output!.SetGUID(MajorType, MediaTypeVideo);
            output.SetGUID(Subtype, FormatRgb32);
            output.SetUINT64(FrameSize, ((ulong)(uint)width << 32) | (uint)height);
            if (reader.SetCurrentMediaType(FirstVideoStream, IntPtr.Zero, output) != 0)
            {
                output.DeleteItem(FrameSize); // full size, when the video processor cannot scale this one
                Check(reader.SetCurrentMediaType(FirstVideoStream, IntPtr.Zero, output),
                    "Windows has no decoder for this video's format (for iPhone videos: HEVC Video Extensions from the Microsoft Store)");
            }

            Check(reader.GetCurrentMediaType(FirstVideoStream, out current), "Windows could not read the video");
            Check(current!.GetUINT64(FrameSize, out var outSize), "Windows could not read the video's size");
            (width, height) = ((int)(outSize >> 32), (int)(outSize & 0xFFFFFFFF));
            var stride = current.GetUINT32(DefaultStride, out var rawStride) == 0 ? unchecked((int)rawStride) : width * 4;

            for (var attempt = 0; sample is null && attempt < 30; attempt++)
            {
                Check(reader.ReadSample(FirstVideoStream, 0, out _, out var flags, out _, out sample), "Windows could not decode the video");
                if ((flags & (EndOfStream | StreamError)) != 0)
                {
                    break;
                }
            }

            if (sample is null)
            {
                throw new IOException("Windows found no picture in the video");
            }

            Check(sample.ConvertToContiguousBuffer(out buffer), "Windows could not decode the video");
            Check(buffer!.Lock(out var data, out _, out var length), "Windows could not decode the video");
            try
            {
                var rowBytes = width * 4;
                if (length < (long)Math.Abs(stride) * (height - 1) + rowBytes)
                {
                    throw new IOException("Windows returned an incomplete picture");
                }

                var pixels = new byte[rowBytes * height];
                for (var row = 0; row < height; row++)
                {
                    // A negative stride means the rows are stored bottom-up.
                    var source = stride >= 0 ? row * stride : (height - 1 - row) * -stride;
                    Marshal.Copy(data + source, pixels, row * rowBytes, rowBytes);
                }

                for (var i = 3; i < pixels.Length; i += 4)
                {
                    pixels[i] = 255; // RGB32 leaves the fourth byte undefined: the picture is opaque
                }

                return Turn(new VideoFrame(pixels, width, height), rotation);
            }
            finally
            {
                buffer.Unlock();
            }
        }
        finally
        {
            Release(buffer);
            Release(sample);
            Release(current);
            Release(output);
            Release(native);
            Release(reader);
            Release(attributes);
        }
    }

    /// <summary>A frame turned clockwise by <paramref name="degrees"/> (phones record upright video sideways and say so).</summary>
    public static VideoFrame Turn(VideoFrame frame, int degrees)
    {
        var orientation = (((degrees % 360) + 360) % 360) switch
        {
            90 => 6,
            180 => 3,
            270 => 8,
            _ => 1,
        };
        if (orientation == 1)
        {
            return frame;
        }

        var pixels = new uint[frame.Width * frame.Height];
        Buffer.BlockCopy(frame.Pixels, 0, pixels, 0, frame.Pixels.Length);
        var turned = Services.ExifOrientation.Apply(pixels, frame.Width, frame.Height, orientation);
        var bytes = new byte[frame.Pixels.Length];
        Buffer.BlockCopy(turned, 0, bytes, 0, bytes.Length);
        return Services.ExifOrientation.SwapsSides(orientation)
            ? new VideoFrame(bytes, frame.Height, frame.Width)
            : new VideoFrame(bytes, frame.Width, frame.Height);
    }

    private static void Check(int hresult, string what)
    {
        if (hresult < 0)
        {
            throw new IOException($"{what} (0x{unchecked((uint)hresult):X8})");
        }
    }

    private static void Release(object? com)
    {
        if (com is not null)
        {
            Marshal.ReleaseComObject(com);
        }
    }

    [DllImport("mfplat.dll")]
    private static extern int MFStartup(uint version, uint flags);

    [DllImport("mfplat.dll")]
    private static extern int MFCreateAttributes(out IMFAttributes? attributes, uint initialSize);

    [DllImport("mfplat.dll")]
    private static extern int MFCreateMediaType(out IMFMediaType? mediaType);

    [DllImport("mfreadwrite.dll", CharSet = CharSet.Unicode)]
    private static extern int MFCreateSourceReaderFromURL(string url, IMFAttributes attributes, out IMFSourceReader? reader);

    // COM interfaces as Windows lays them out. A derived interface repeats its base's methods first (COM interop has
    // no inheritance); methods not used here are placeholders that only keep each method's place.
    [ComImport]
    [Guid("2cd2d921-c447-44a7-a13c-4adabfc247e3")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMFAttributes
    {
        void GetItem();
        void GetItemType();
        void CompareItem();
        void Compare();

        [PreserveSig]
        int GetUINT32([MarshalAs(UnmanagedType.LPStruct)] Guid key, out uint value);

        [PreserveSig]
        int GetUINT64([MarshalAs(UnmanagedType.LPStruct)] Guid key, out ulong value);

        void GetDouble();
        void GetGUID();
        void GetStringLength();
        void GetString();
        void GetAllocatedString();
        void GetBlobSize();
        void GetBlob();
        void GetAllocatedBlob();
        void GetUnknown();
        void SetItem();

        [PreserveSig]
        int DeleteItem([MarshalAs(UnmanagedType.LPStruct)] Guid key);

        void DeleteAllItems();

        [PreserveSig]
        int SetUINT32([MarshalAs(UnmanagedType.LPStruct)] Guid key, uint value);

        [PreserveSig]
        int SetUINT64([MarshalAs(UnmanagedType.LPStruct)] Guid key, ulong value);

        void SetDouble();

        [PreserveSig]
        int SetGUID([MarshalAs(UnmanagedType.LPStruct)] Guid key, [MarshalAs(UnmanagedType.LPStruct)] Guid value);

        void SetString();
        void SetBlob();
        void SetUnknown();
        void LockStore();
        void UnlockStore();
        void GetCount();
        void GetItemByIndex();
        void CopyAllItems();
    }

    [ComImport]
    [Guid("44ae0fa8-ea31-4109-8d2e-4cae4997c555")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMFMediaType
    {
        void GetItem();
        void GetItemType();
        void CompareItem();
        void Compare();

        [PreserveSig]
        int GetUINT32([MarshalAs(UnmanagedType.LPStruct)] Guid key, out uint value);

        [PreserveSig]
        int GetUINT64([MarshalAs(UnmanagedType.LPStruct)] Guid key, out ulong value);

        void GetDouble();
        void GetGUID();
        void GetStringLength();
        void GetString();
        void GetAllocatedString();
        void GetBlobSize();
        void GetBlob();
        void GetAllocatedBlob();
        void GetUnknown();
        void SetItem();

        [PreserveSig]
        int DeleteItem([MarshalAs(UnmanagedType.LPStruct)] Guid key);

        void DeleteAllItems();

        [PreserveSig]
        int SetUINT32([MarshalAs(UnmanagedType.LPStruct)] Guid key, uint value);

        [PreserveSig]
        int SetUINT64([MarshalAs(UnmanagedType.LPStruct)] Guid key, ulong value);

        void SetDouble();

        [PreserveSig]
        int SetGUID([MarshalAs(UnmanagedType.LPStruct)] Guid key, [MarshalAs(UnmanagedType.LPStruct)] Guid value);

        void SetString();
        void SetBlob();
        void SetUnknown();
        void LockStore();
        void UnlockStore();
        void GetCount();
        void GetItemByIndex();
        void CopyAllItems();

        // IMFMediaType
        void GetMajorType();
        void IsCompressedFormat();
        void IsEqual();
        void GetRepresentation();
        void FreeRepresentation();
    }

    [ComImport]
    [Guid("c40a00f2-b93a-4d80-ae8c-5a1c634f58e4")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMFSample
    {
        void GetItem();
        void GetItemType();
        void CompareItem();
        void Compare();
        void GetUINT32();
        void GetUINT64();
        void GetDouble();
        void GetGUID();
        void GetStringLength();
        void GetString();
        void GetAllocatedString();
        void GetBlobSize();
        void GetBlob();
        void GetAllocatedBlob();
        void GetUnknown();
        void SetItem();
        void DeleteItem();
        void DeleteAllItems();
        void SetUINT32();
        void SetUINT64();
        void SetDouble();
        void SetGUID();
        void SetString();
        void SetBlob();
        void SetUnknown();
        void LockStore();
        void UnlockStore();
        void GetCount();
        void GetItemByIndex();
        void CopyAllItems();

        // IMFSample
        void GetSampleFlags();
        void SetSampleFlags();
        void GetSampleTime();
        void SetSampleTime();
        void GetSampleDuration();
        void SetSampleDuration();
        void GetBufferCount();
        void GetBufferByIndex();

        [PreserveSig]
        int ConvertToContiguousBuffer(out IMFMediaBuffer? buffer);

        void AddBuffer();
        void RemoveBufferByIndex();
        void RemoveAllBuffers();
        void GetTotalLength();
        void CopyToBuffer();
    }

    [ComImport]
    [Guid("045fa593-8799-42b8-bc8d-8968c6453507")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMFMediaBuffer
    {
        [PreserveSig]
        int Lock(out IntPtr buffer, out int maxLength, out int currentLength);

        [PreserveSig]
        int Unlock();

        void GetCurrentLength();
        void SetCurrentLength();
        void GetMaxLength();
    }

    [ComImport]
    [Guid("70ae66f2-c809-4e4f-8915-bdcb406b7993")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMFSourceReader
    {
        void GetStreamSelection();

        [PreserveSig]
        int SetStreamSelection(uint streamIndex, [MarshalAs(UnmanagedType.Bool)] bool selected);

        [PreserveSig]
        int GetNativeMediaType(uint streamIndex, uint typeIndex, out IMFMediaType? mediaType);

        [PreserveSig]
        int GetCurrentMediaType(uint streamIndex, out IMFMediaType? mediaType);

        [PreserveSig]
        int SetCurrentMediaType(uint streamIndex, IntPtr reserved, IMFMediaType mediaType);

        void SetCurrentPosition();

        [PreserveSig]
        int ReadSample(uint streamIndex, uint controlFlags, out uint actualStreamIndex, out uint streamFlags, out long timestamp, out IMFSample? sample);

        void Flush();
        void GetServiceForStream();
        void GetPresentationAttribute();
    }
}
