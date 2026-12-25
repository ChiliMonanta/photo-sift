using System.Runtime.CompilerServices;
using PhotoSift.Core.Import;
#if WINDOWS
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using MediaDevices;
#endif

namespace PhotoSift.Desktop.Platform;

public static class PhoneProviderFactory
{
    public static IPhoneProvider Create()
    {
#if WINDOWS
        return new WindowsPhoneProvider();
#else
        return new UnsupportedPhoneProvider();
#endif
    }
}

public sealed class UnsupportedPhoneProvider : IPhoneProvider
{
    public string? UnavailableReason =>
        "Importing directly from phones is only available on Windows for now. You can import from a folder instead.";

    public Task<IReadOnlyList<PhoneInfo>> GetPhonesAsync(CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<PhoneInfo>>([]);

    public Task<IImportSource> OpenAsync(PhoneInfo phone, CancellationToken cancellationToken) =>
        throw new PlatformNotSupportedException(UnavailableReason);
}

#if WINDOWS
/// <summary>
/// Android phones (in "File transfer" mode) and iPhones (unlocked, "Trust this computer") through
/// Windows Portable Devices. Access is read-only, except for removing copied files, which connects
/// with write access only then.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsPhoneProvider : IPhoneProvider
{
    public string? UnavailableReason => null;

    public Task<IReadOnlyList<PhoneInfo>> GetPhonesAsync(CancellationToken cancellationToken) => Task.Run(() =>
    {
        var phones = new List<PhoneInfo>();
        foreach (var device in (MediaDeviceManager.Instance.GetDevices() ?? []))
        {
            cancellationToken.ThrowIfCancellationRequested();
            using (device)
            {
                try
                {
                    device.Connect(MediaDeviceAccess.GenericRead, MediaDeviceShare.Read, false);
                    var name = FirstNonEmpty(device.FriendlyName, device.Model, device.Description) ?? "Unknown device";
                    phones.Add(new PhoneInfo(device.DeviceId, name, FirstNonEmpty($"{device.Manufacturer} {device.Model}".Trim(), device.Description) ?? string.Empty));
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    phones.Add(new PhoneInfo(device.DeviceId, FirstNonEmpty(device.FriendlyName, device.Description) ?? "Unknown device",
                        "Could not be opened. Unlock the phone and allow access to its files."));
                }
                finally
                {
                    if (device.IsConnected)
                    {
                        device.Disconnect();
                    }
                }
            }
        }

        return (IReadOnlyList<PhoneInfo>)phones;
    }, cancellationToken);

    public Task<IImportSource> OpenAsync(PhoneInfo phone, CancellationToken cancellationToken) => Task.Run<IImportSource>(() =>
    {
        var device = (MediaDeviceManager.Instance.GetDevices() ?? []).FirstOrDefault(d => d.DeviceId == phone.DeviceId)
                     ?? throw new IOException($"{phone.Name} is no longer connected.");
        try
        {
            device.Connect(MediaDeviceAccess.GenericRead, MediaDeviceShare.Read, false);
            return new WindowsPhoneSource(device, phone.Name);
        }
        catch
        {
            device.Dispose();
            throw;
        }
    }, cancellationToken);

    internal static string? FirstNonEmpty(params string?[] values) => values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));
}

/// <summary>
/// The camera roll of one connected phone: the DCIM, Pictures and Movies folders of each storage
/// (e.g. "Internal shared storage", "SD card"), or the whole storage when it has none of them,
/// like an iPhone's "Internal Storage".
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class WindowsPhoneSource(MediaDevice device, string name) : IRemovableImportSource
{
    private static readonly string[] MediaFolders = ["DCIM", "Pictures", "Movies"];

    private bool _writable;
    private volatile bool _reconnect;

    // The file objects from the listing: opening by path would search the folder for every file.
    private readonly PhoneFileCache<MediaFileInfo> _files = new(folder =>
        device.GetDirectoryInfo(folder).EnumerateFiles().Select(f => (f.FullName, f)));

    // Manufacturer, model and serial number identify the phone across connections and USB ports.
    public string Id { get; } = "phone:" + string.Join("|",
        device.Manufacturer, device.Model, WindowsPhoneProvider.FirstNonEmpty(device.SerialNumber, device.DeviceId));

    public string DisplayName { get; } = name;

    public bool IsApple { get; } = ImportHints.IsApple(device.Manufacturer);

    public async IAsyncEnumerable<ImportItem> EnumerateAsync(IProgress<int>? found, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        // Device calls block, so the listing runs on a worker thread and is handed over in one piece.
        var items = await Task.Run(() => List(found, cancellationToken), cancellationToken).ConfigureAwait(false);
        foreach (var item in items)
        {
            yield return item;
        }
    }

    public async Task<Stream> OpenReadAsync(ImportItem item, CancellationToken cancellationToken)
    {
        try
        {
            var file = await Task.Run(() =>
            {
                if (_reconnect)
                {
                    Reconnect();
                }

                return _files.Find(item.Key) ?? throw new FileNotFoundException("The file is no longer on the phone.", item.Key);
            }, cancellationToken).ConfigureAwait(false);
            return await file.OpenReadAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (COMException ex)
        {
            _reconnect = true;
            throw new IOException(PhoneErrorText(ex.HResult), ex);
        }
    }

    public void ReadFailed() => _reconnect = true;

    /// <summary>
    /// After a read error, connect again with the same access as before: a phone that was unplugged and plugged in
    /// again (as an iPhone needs after a failed conversion) is reached only through a new connection.
    /// </summary>
    private void Reconnect()
    {
        if (device.IsConnected)
        {
            device.Disconnect();
        }

        device.Connect(
            _writable ? MediaDeviceAccess.GenericRead | MediaDeviceAccess.GenericWrite : MediaDeviceAccess.GenericRead,
            _writable ? MediaDeviceShare.Default : MediaDeviceShare.Read,
            false);
        _files.Clear();
        _reconnect = false;
    }

    /// <summary>A short text for the errors phones give when a file cannot be read, with the code for reference.</summary>
    internal static string PhoneErrorText(int hresult) => unchecked((uint)hresult) switch
    {
        0x8007001E => "the phone could not read the file (0x8007001E). On an iPhone this happens when it cannot convert the file while copying.",
        0x8007001F => "the phone is not working right now (0x8007001F). Check that it is unlocked.",
        0x80070005 => "the phone refused access (0x80070005). Unlock it and allow access to its files.",
        _ => $"the phone gave error 0x{hresult:X8}. PhotoSift connects to it again for the next file.",
    };

    public string? RemoveUnavailableReason => null;

    /// <summary>Phones have no trash over USB: removed files are gone for good.</summary>
    public bool RemovesPermanently => true;

    public Task RemoveAsync(ImportItem item, CancellationToken cancellationToken) => Task.Run(() =>
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_writable && _reconnect)
        {
            Reconnect();
        }

        if (!_writable)
        {
            // The import connects read-only; deleting needs write access, asked for only now.
            if (device.IsConnected)
            {
                device.Disconnect();
            }

            device.Connect(MediaDeviceAccess.GenericRead | MediaDeviceAccess.GenericWrite, MediaDeviceShare.Default, false);
            _files.Clear();
            _writable = true;
        }

        var file = _files.Find(item.Key);
        device.DeleteFile(item.Key);
        if (!IsGone(file, item.Key))
        {
            throw new IOException("The phone did not delete the file.");
        }
    }, cancellationToken);

    /// <summary>
    /// Whether a deleted file is gone. Asking its object is quick; searching for its path reads the whole folder,
    /// so that is done only when the object does not say that the file is missing.
    /// </summary>
    private bool IsGone(MediaFileInfo? file, string path)
    {
        try
        {
            file?.Refresh();
        }
        catch (FileNotFoundException)
        {
            return true;
        }
        catch (Exception ex) when (ex is COMException or IOException or NotSupportedException)
        {
            // The object cannot tell: search for the path below.
        }

        return !device.FileExists(path);
    }

    public void Dispose()
    {
        try
        {
            if (device.IsConnected)
            {
                device.Disconnect();
            }
        }
        finally
        {
            device.Dispose();
        }
    }

    private List<ImportItem> List(IProgress<int>? found, CancellationToken cancellationToken)
    {
        var items = new List<ImportItem>();
        _files.Clear();
        var root = device.GetRootDirectory();
        foreach (var storage in root.EnumerateDirectories())
        {
            // Android: DCIM, Pictures and Movies. An iPhone has no DCIM over USB; its "Internal Storage"
            // holds only photos and videos, in month folders such as "202505_a", so all of it is imported.
            var topFolders = storage.EnumerateDirectories().ToList();
            var mediaFolders = topFolders.Where(d => MediaFolders.Contains(d.Name, StringComparer.OrdinalIgnoreCase)).ToList();
            IEnumerable<MediaDirectoryInfo> foldersToImport = mediaFolders.Count > 0 ? mediaFolders : [storage];

            foreach (var folder in foldersToImport)
            {
                var pending = new Stack<MediaDirectoryInfo>([folder]);
                while (pending.TryPop(out var directory))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    foreach (var entry in directory.EnumerateFileSystemInfos())
                    {
                        if (entry is MediaDirectoryInfo subdirectory)
                        {
                            pending.Push(subdirectory);
                        }
                        else if (entry is MediaFileInfo file && MediaFormats.IsSupported(file.Name))
                        {
                            _files.Add(file.FullName, file);
                            items.Add(new ImportItem(
                                file.FullName,
                                file.FullName.TrimStart('\\').Replace('\\', '/'),
                                (long)file.Length,
                                ToUtc(file.LastWriteTime ?? file.DateAuthored ?? file.CreationTime)));
                            found?.Report(items.Count);
                        }
                    }
                }
            }
        }

        return items;
    }

    private static DateTime? ToUtc(DateTime? time) => time switch
    {
        null => null,
        { Kind: DateTimeKind.Utc } utc => utc,
        { } local => local.ToUniversalTime(),
    };
}
#endif
