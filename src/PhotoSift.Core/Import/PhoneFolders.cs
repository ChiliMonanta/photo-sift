namespace PhotoSift.Core.Import;

/// <summary>
/// Which folders of a phone's storage are imported: what the phone's gallery shows ("what you see is what you get").
/// The whole storage is read, so photos saved by apps (WhatsApp under <c>Android/media</c>, <c>Download</c>,
/// Messenger under <c>Movies</c>) come too, except what the gallery leaves out:
/// <list type="bullet">
/// <item>hidden folders and files (a name starting with a dot, <see cref="ImportHints.IsHidden"/>);</item>
/// <item>a folder with a <c>.nomedia</c> file, and everything under it (Android's own way to keep a folder out of
/// the gallery; apps use it for caches, stickers and profile photos);</item>
/// <item><c>Android/data</c> and <c>Android/obb</c>, the apps' private storage;</item>
/// <item>WhatsApp's <c>Sent</c> folders (e.g. <c>WhatsApp Images/Sent</c>): copies of photos sent from the phone,
/// shrunk and stripped of most of their metadata by WhatsApp; the originals are in the camera roll.</item>
/// </list>
/// </summary>
public static class PhoneFolders
{
    /// <summary>The file that keeps a folder (and its subfolders) out of Android's gallery.</summary>
    public const string NoMediaFile = ".nomedia";

    /// <summary>
    /// The folder at <paramref name="pathBelowStorage"/> (its names below the storage, e.g. ["Android", "data"]) is
    /// not read at all, without looking at what it holds.
    /// </summary>
    public static bool IsSkipped(IReadOnlyList<string> pathBelowStorage)
    {
        var count = pathBelowStorage.Count;
        if (count == 0)
        {
            return false;
        }

        var name = pathBelowStorage[count - 1];
        if (ImportHints.IsHidden(name))
        {
            return true;
        }

        if (count == 2 && Is(pathBelowStorage[0], "Android") && (Is(name, "data") || Is(name, "obb")))
        {
            return true;
        }

        // WhatsApp/Media/WhatsApp Images/Sent, WhatsApp Business/Media/WhatsApp Business Video/Sent, …
        return count >= 3 && Is(name, "Sent") &&
               pathBelowStorage[count - 2].StartsWith("WhatsApp", StringComparison.OrdinalIgnoreCase) &&
               Is(pathBelowStorage[count - 3], "Media");
    }

    /// <summary>A folder holding a file with one of these names is left out with everything under it.</summary>
    public static bool HasNoMedia(IEnumerable<string> fileNames) => fileNames.Any(n => Is(n, NoMediaFile));

    /// <summary>
    /// Walks a storage the way a gallery shows it, calling <paramref name="onFile"/> with each photo or video and its
    /// path below the storage ('/' separators). <paramref name="list"/> lists a folder's folders and files.
    /// </summary>
    public static void Walk<TFolder, TFile>(
        TFolder storage,
        Func<TFolder, (IReadOnlyList<(string Name, TFolder Folder)> Folders, IReadOnlyList<(string Name, TFile File)> Files)> list,
        Action<TFile, string> onFile,
        CancellationToken cancellationToken)
    {
        var pending = new Stack<(TFolder Folder, string[] Path)>([(storage, [])]);
        while (pending.TryPop(out var current))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (folders, files) = list(current.Folder);
            if (HasNoMedia(files.Select(f => f.Name)))
            {
                continue;
            }

            foreach (var (name, file) in files)
            {
                if (!ImportHints.IsHidden(name) && MediaFormats.IsSupported(name))
                {
                    onFile(file, string.Join('/', [.. current.Path, name]));
                }
            }

            foreach (var (name, folder) in folders)
            {
                string[] path = [.. current.Path, name];
                if (!IsSkipped(path))
                {
                    pending.Push((folder, path));
                }
            }
        }
    }

    private static bool Is(string name, string expected) => string.Equals(name, expected, StringComparison.OrdinalIgnoreCase);
}
