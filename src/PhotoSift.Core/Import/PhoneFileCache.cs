namespace PhotoSift.Core.Import;

/// <summary>
/// Keeps a phone's file objects by their full path, so opening a file does not search for it again.
/// Looking a path up over USB reads every entry before it in its folder, which in a folder with
/// thousands of photos makes each file slower than the one before.
/// </summary>
/// <param name="listFolder">The files of one folder on the phone, by full path.</param>
public sealed class PhoneFileCache<T>(Func<string, IEnumerable<(string Path, T File)>> listFolder)
    where T : class
{
    private readonly Dictionary<string, T> _files = new(StringComparer.Ordinal);
    private readonly HashSet<string> _listedFolders = new(StringComparer.Ordinal);

    public void Add(string path, T file) => _files[path] = file;

    /// <summary>Forgets every file, e.g. after connecting again, when the old objects may no longer be valid.</summary>
    public void Clear()
    {
        _files.Clear();
        _listedFolders.Clear();
    }

    /// <summary>
    /// The file at <paramref name="path"/>. When it is not known, its whole folder is listed once, so the
    /// other files of that folder are found without listing it again. Null when the folder has no such file;
    /// a folder is listed at most once until <see cref="Clear"/>, so missing files do not list it again and again.
    /// </summary>
    public T? Find(string path)
    {
        if (_files.TryGetValue(path, out var file))
        {
            return file;
        }

        var folder = path[..Math.Max(path.LastIndexOf('\\'), 0)];
        if (folder.Length == 0)
        {
            folder = @"\";
        }

        if (!_listedFolders.Add(folder))
        {
            return null;
        }

        foreach (var (listedPath, listed) in listFolder(folder))
        {
            _files[listedPath] = listed;
        }

        return _files.GetValueOrDefault(path);
    }
}
