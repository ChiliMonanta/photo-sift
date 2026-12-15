using System.Collections.Concurrent;
using PhotoSift.Core.Deletion;
using PhotoSift.Core.Hashing;

namespace PhotoSift.Tests;

/// <summary>A temporary folder with generated test images. Deleted on dispose.</summary>
public sealed class TempFolder : IDisposable
{
    public TempFolder()
    {
        Root = Path.Combine(Path.GetTempPath(), "PhotoSift.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Root);
    }

    public string Root { get; }

    public string PathOf(string relativePath) => Path.GetFullPath(Path.Combine(Root, relativePath));

    /// <summary>Writes a generated fake image whose contents are determined by <paramref name="seed"/>.</summary>
    public string WriteImage(string relativePath, int seed, int length = 4096)
    {
        var bytes = new byte[length];
        new Random(seed).NextBytes(bytes);
        // Fake JPEG start-of-image marker; content is otherwise random.
        bytes[0] = 0xFF;
        bytes[1] = 0xD8;
        return WriteBytes(relativePath, bytes);
    }

    public string WriteBytes(string relativePath, byte[] bytes)
    {
        var path = PathOf(relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(Root, recursive: true);
        }
        catch (IOException)
        {
            // Best effort cleanup of the temp folder.
        }
    }
}

public sealed class CountingHasher(IFileHasher inner) : IFileHasher
{
    private int _calls;

    public int Calls => Volatile.Read(ref _calls);

    public Task<string> ComputeHashAsync(string path, CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _calls);
        return inner.ComputeHashAsync(path, cancellationToken);
    }
}

/// <summary>Simulates unreadable files by throwing for the given paths.</summary>
public sealed class FailingHasher(IFileHasher inner, params string[] failingPaths) : IFileHasher
{
    public Task<string> ComputeHashAsync(string path, CancellationToken cancellationToken = default) =>
        failingPaths.Contains(path, StringComparer.OrdinalIgnoreCase)
            ? throw new UnauthorizedAccessException("Access denied (simulated).")
            : inner.ComputeHashAsync(path, cancellationToken);
}

/// <summary>Records trashed paths and removes the temp file to simulate a move to the trash.</summary>
public sealed class FakeTrashService : ITrashService
{
    public ConcurrentQueue<string> Trashed { get; } = new();

    public HashSet<string> FailFor { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Called before each file is moved to the trash (e.g. to cancel meanwhile).</summary>
    public Action<string>? BeforeTrash { get; set; }

    public Task MoveToTrashAsync(string path, CancellationToken cancellationToken = default)
    {
        BeforeTrash?.Invoke(path);
        if (FailFor.Contains(path))
        {
            throw new IOException("Trash is not available (simulated).");
        }

        if (Directory.Exists(path))
        {
            Directory.Delete(path, recursive: true); // test folders only
        }
        else
        {
            File.Delete(path);
        }

        Trashed.Enqueue(path);
        return Task.CompletedTask;
    }
}

/// <summary>Helpers for Organize: sorted photos are queued, and move (or upload) when the queue runs.</summary>
public static class SortQueueExtensions
{
    /// <summary>Runs the queue as the user does: Run queue… (the review), then Run.</summary>
    public static async Task RunQueueAsync(this PhotoSift.Desktop.ViewModels.SortViewModel vm)
    {
        await vm.ReviewUploadCommand.ExecuteAsync(null);
        await vm.StartUploadCommand.ExecuteAsync(null);
        await vm.PhotosTask;
        await vm.DriveTask;
    }
}

/// <summary>
/// Generated JPEG bytes laid out as an iPhone writes them: an EXIF segment whose maker note is Apple's ("Apple iOS")
/// with the Live Photo ID (tag 0x0011), then random "image data". Not a real picture; only the layout matters.
/// </summary>
public static class AppleJpeg
{
    public const string IdA = "79CCF3F1-B833-4EB0-BF91-4B2F8FA31824";
    public const string IdB = "9F02D2BF-7D81-4CDC-92F6-F98008C3AB2B";

    /// <param name="maker">The maker note's signature; anything but "Apple iOS\0" is another maker's.</param>
    public static byte[] Bytes(int seed, string id, int length = 4096, string maker = "Apple iOS\0")
    {
        var tiff = new List<byte>();
        void U16(int v) => tiff.AddRange([(byte)(v >> 8), (byte)v]);
        void U32(int v) => tiff.AddRange([(byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v]);

        // TIFF header (big-endian), IFD0 at 8 with one entry: the EXIF IFD at 26.
        tiff.AddRange("MM"u8.ToArray());
        U16(42);
        U32(8);
        U16(1);
        U16(0x8769); U16(4); U32(1); U32(26);
        U32(0);

        // The EXIF IFD at 26 with one entry: the maker note at 44.
        var idBytes = System.Text.Encoding.ASCII.GetBytes(id + "\0");
        var noteLength = 44 + idBytes.Length;
        U16(1);
        U16(0x927C); U16(7); U32(noteLength); U32(44);
        U32(0);

        // The maker note at 44: signature, version, "MM", an IFD with two entries (offsets from the note's start).
        tiff.AddRange(System.Text.Encoding.ASCII.GetBytes(maker.PadRight(10, '\0')[..10]));
        tiff.AddRange([0, 1]);
        tiff.AddRange("MM"u8.ToArray());
        U16(2);
        U16(0x0001); U16(9); U32(1); U32(14);
        U16(0x0011); U16(2); U32(idBytes.Length); U32(44);
        U32(0);
        tiff.AddRange(idBytes);

        var app1 = new List<byte> { 0xFF, 0xD8, 0xFF, 0xE1 };
        var segmentLength = 2 + 6 + tiff.Count;
        app1.AddRange([(byte)(segmentLength >> 8), (byte)segmentLength]);
        app1.AddRange("Exif\0\0"u8.ToArray());
        app1.AddRange(tiff);

        var rest = new byte[Math.Max(16, length - app1.Count)];
        new Random(seed).NextBytes(rest);
        rest[0] = 0xFF; // the next segment: the start of the image data
        rest[1] = 0xDA;
        return [.. app1, .. rest];
    }
}
