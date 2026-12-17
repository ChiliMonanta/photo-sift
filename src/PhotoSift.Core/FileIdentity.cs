using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace PhotoSift.Core;

/// <summary>
/// Which physical file a path names, so one file reached by two paths is never taken for two copies of a photo (one
/// moved to the trash as a "duplicate" of the other would take both). Paths differ for one file when a folder is
/// reached through a junction, a symbolic link, a <c>subst</c> drive letter, or (Windows) a hard link.
/// </summary>
/// <remarks>
/// Windows: the volume serial number and file ID (<c>GetFileInformationByHandle</c>), which covers every kind of link
/// and drive letter. macOS and Linux: the path with every symbolic link resolved (<c>realpath</c>); a Linux bind mount
/// (one folder mounted in two places) is not recognized there. When the identity cannot be read, the path is used.
/// </remarks>
public static partial class FileIdentity
{
    /// <summary>A key equal for two paths of the same file (compare with <see cref="PathUtil.Comparer"/>); null when unknown.</summary>
    public static string? Of(string path)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                return WindowsId(path);
            }

            if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
            {
                return RealPath(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DllNotFoundException or EntryPointNotFoundException)
        {
        }

        return null;
    }

    /// <summary>The key of a file, or its normalized path when its identity cannot be read.</summary>
    public static string KeyOf(string path) => Of(path) ?? PathUtil.Normalize(path);

    /// <summary>True when both paths name the same file: the same path, or another path to it.</summary>
    public static bool Same(string a, string b) =>
        PathUtil.Comparer.Equals(PathUtil.Normalize(a), PathUtil.Normalize(b)) ||
        (Of(a) is { } x && Of(b) is { } y && PathUtil.Comparer.Equals(x, y));

    [SupportedOSPlatform("windows")]
    private static string? WindowsId(string path)
    {
        using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return GetFileInformationByHandle(handle, out var info)
            ? $"{info.VolumeSerialNumber:x8}:{info.FileIndexHigh:x8}{info.FileIndexLow:x8}"
            : null;
    }

    private static string? RealPath(string path)
    {
        // A buffer of its own (PATH_MAX is 4096 on Linux, 1024 on macOS): older macOS realpath needs one.
        var buffer = Marshal.AllocHGlobal(8192);
        try
        {
            var bytes = Encoding.UTF8.GetBytes(Path.GetFullPath(path) + "\0");
            var result = OperatingSystem.IsMacOS() ? RealPathMac(bytes, buffer) : RealPathLinux(bytes, buffer);
            return result == IntPtr.Zero ? null : Marshal.PtrToStringUTF8(buffer);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ByHandleFileInformation
    {
        // FILETIMEs are two 32-bit halves each (4-byte aligned, so not longs).
        public uint FileAttributes;
        public uint CreationTimeLow, CreationTimeHigh;
        public uint LastAccessTimeLow, LastAccessTimeHigh;
        public uint LastWriteTimeLow, LastWriteTimeHigh;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetFileInformationByHandle(SafeFileHandle file, out ByHandleFileInformation information);

    [LibraryImport("libc.so.6", EntryPoint = "realpath")]
    private static partial IntPtr RealPathLinux(byte[] path, IntPtr resolved);

    [LibraryImport("/usr/lib/libSystem.dylib", EntryPoint = "realpath")]
    private static partial IntPtr RealPathMac(byte[] path, IntPtr resolved);
}
