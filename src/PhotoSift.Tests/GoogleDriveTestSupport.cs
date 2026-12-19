using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Web;
using PhotoSift.Core.GoogleDrive;
using PhotoSift.Core.GoogleDrive.Auth;

namespace PhotoSift.Tests;

/// <summary>An in-memory My Drive. The root folder has the id "root-id" and the alias "root".</summary>
public sealed class FakeDriveApi : IDriveApi
{
    public const string RootId = "root-id";

    private readonly Dictionary<string, DriveItem> _items = new(StringComparer.Ordinal);
    private int _nextId;

    public FakeDriveApi() =>
        _items[RootId] = new DriveItem(RootId, "My Drive", DriveItem.FolderMimeType, null, null, DateTime.UnixEpoch, []);

    public DriveAccount Account { get; set; } = new("12345", "user@example.com");

    public HashSet<string> FailListingFor { get; } = new(StringComparer.Ordinal);

    public int GetItemCalls { get; private set; }

    /// <summary>Every thumbnail link that was downloaded (or attempted).</summary>
    public List<string> ThumbnailRequests { get; } = [];

    /// <summary>Simulates a scope that does not allow thumbnails: every download is refused (403).</summary>
    public bool RefuseThumbnails { get; set; }

    /// <summary>Gives every file a new thumbnail link; the old links are refused, as when they expire.</summary>
    public void ExpireThumbnailLinks()
    {
        foreach (var item in _items.Values.Where(i => i.ThumbnailLink is not null).ToList())
        {
            _items[item.Id] = item with { ThumbnailLink = item.ThumbnailLink!.Replace("=s220", "x=s220") };
        }
    }

    public static byte[] ThumbnailBytesFor(string id) => [1, 2, (byte)id.Length];

    /// <summary>Drive's preview of a file added with contents is the file itself (for screenshots: a real picture).</summary>
    public bool ContentsAsThumbnails { get; set; }

    public string AddFolder(string name, string parentId = RootId) =>
        Add(new DriveItem(NewId(), name, DriveItem.FolderMimeType, null, null, DateTime.UnixEpoch, [parentId]));

    /// <summary>A folder that is not in My Drive (e.g. in a shared drive): it has no parent in this tree.</summary>
    public string AddForeignFolder(string name) =>
        Add(new DriveItem(NewId(), name, DriveItem.FolderMimeType, null, null, DateTime.UnixEpoch, []));

    public string AddFile(string name, string parentId, string? md5, long size = 4096, string mimeType = "image/jpeg", bool thumbnail = true)
    {
        var id = NewId();
        return Add(new DriveItem(id, name, mimeType, size, md5, new DateTime(2024, 5, 1, 0, 0, 0, DateTimeKind.Utc), [parentId],
            ThumbnailLink: thumbnail ? $"https://lh3.googleusercontent.com/drive-storage/{id}=s220" : null));
    }

    /// <summary>A file with real contents (its MD5 is computed), which can be downloaded.</summary>
    public string AddFile(string name, string parentId, byte[] contents, DateTime? modifiedUtc = null, string mimeType = "image/jpeg")
    {
        var id = AddFile(name, parentId, Convert.ToHexStringLower(MD5.HashData(contents)), contents.Length, mimeType);
        _contents[id] = contents;
        if (modifiedUtc is { } modified)
        {
            Update(id, i => i with { ModifiedUtc = modified });
        }

        return id;
    }

    /// <summary>Ids of every file downloaded (or attempted).</summary>
    public List<string> Downloads { get; } = [];

    /// <summary>Downloads of these files fail after half of the bytes arrived.</summary>
    public HashSet<string> FailDownloadFor { get; } = new(StringComparer.Ordinal);

    /// <summary>Downloads deliver other bytes than the file has, as if the data was damaged.</summary>
    public bool CorruptDownloads { get; set; }

    public async Task DownloadFileAsync(string id, Stream destination, IProgress<long>? progress, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            Downloads.Add(id);
        }

        if (!_contents.TryGetValue(id, out var bytes))
        {
            throw new DriveApiException(404, "File not found (simulated).");
        }

        if (CorruptDownloads)
        {
            bytes = [.. bytes.Take(bytes.Length - 1), (byte)(bytes[^1] ^ 0xff)];
        }

        if (FailDownloadFor.Contains(id))
        {
            await destination.WriteAsync(bytes.AsMemory(0, bytes.Length / 2), cancellationToken);
            throw new DriveApiException(500, "Internal error (simulated).");
        }

        cancellationToken.ThrowIfCancellationRequested();
        await destination.WriteAsync(bytes, cancellationToken);
        progress?.Report(bytes.Length);
    }

    public void Update(string id, Func<DriveItem, DriveItem> change) => _items[id] = change(_items[id]);

    public void Remove(string id) => _items.Remove(id);

    public Task<DriveAccount> GetAccountAsync(CancellationToken cancellationToken) => Task.FromResult(Account);

    public Task<DriveItem> GetItemAsync(string id, CancellationToken cancellationToken)
    {
        GetItemCalls++;
        return _items.TryGetValue(id == "root" ? RootId : id, out var item)
            ? Task.FromResult(item)
            : throw new DriveApiException(404, "File not found.");
    }

    public Task<byte[]> DownloadThumbnailAsync(string thumbnailLink, CancellationToken cancellationToken)
    {
        ThumbnailRequests.Add(thumbnailLink);
        var current = _items.Values.FirstOrDefault(i =>
            i.ThumbnailLink is { } link && DriveThumbnails.WithSize(link, 0) == DriveThumbnails.WithSize(thumbnailLink, 0));
        return RefuseThumbnails || current is null
            ? throw new DriveApiException(403, "Forbidden (simulated).")
            : Task.FromResult(ContentsAsThumbnails && _contents.TryGetValue(current.Id, out var contents) ? contents : ThumbnailBytesFor(current.Id));
    }

    /// <summary>Called before each listing (e.g. to change Drive right before it is asked).</summary>
    public Action? BeforeListing { get; set; }

    /// <summary>How many listings asked for files too (not folders only).</summary>
    public int FileListings { get; private set; }

    /// <summary>Called with each folder whose children are listed.</summary>
    public Action<string>? Listed { get; set; }

    public Task<IReadOnlyList<DriveItem>> ListChildrenAsync(string folderId, bool foldersOnly, CancellationToken cancellationToken)
    {
        if (!foldersOnly)
        {
            FileListings++;
        }

        BeforeListing?.Invoke();
        Listed?.Invoke(folderId);

        if (FailListingFor.Contains(folderId))
        {
            throw new DriveApiException(500, "Internal error (simulated).");
        }

        if (FailListingOnceFor.Remove(folderId))
        {
            throw new DriveApiException(429, "Rate limit exceeded (simulated).");
        }

        IReadOnlyList<DriveItem> Children() => _items.Values
            .Where(i => i.Parents.Contains(folderId) && !i.Trashed && (!foldersOnly || i.IsFolder))
            .OrderBy(i => i.Name, StringComparer.Ordinal)
            .ToList();

        return DuringListing is { } during ? AfterAsync() : Task.FromResult(Children());

        async Task<IReadOnlyList<DriveItem>> AfterAsync()
        {
            await during(folderId);
            return Children();
        }
    }

    /// <summary>Awaited while a folder's children are listed (e.g. to hold one, or to count how many are listed at once).</summary>
    public Func<string, Task>? DuringListing { get; set; }

    /// <summary>Folders whose listing fails once, as when Google asks to slow down (429), and then works.</summary>
    public HashSet<string> FailListingOnceFor { get; } = [];

    // ---- Uploads ----------------------------------------------------------------------------

    private readonly Dictionary<Uri, (DriveNewFile File, MemoryStream Data)> _sessions = [];
    private readonly Dictionary<string, byte[]> _contents = new(StringComparer.Ordinal);

    /// <summary>Offsets of every chunk received, in order.</summary>
    public List<long> ChunkOffsets { get; } = [];

    public List<DriveNewFile> StartedUploads { get; } = [];

    public List<string> Trashed { get; } = [];

    /// <summary>Called for each chunk with the chunk number (1-based); return an exception to fail it.</summary>
    /// <remarks>When <see cref="StoreFailedChunks"/> is true, the bytes still arrive, like a lost response.</remarks>
    public Func<int, Exception?>? FailChunk { get; set; }

    public bool StoreFailedChunks { get; set; }

    /// <summary>Makes Drive report another MD5 for uploaded files, as if the data was damaged.</summary>
    public bool CorruptUploads { get; set; }

    public Exception? FailStartUpload { get; set; }

    /// <summary>Called with a file's name once all its bytes have arrived (e.g. to change the local file after the upload).</summary>
    public Action<string>? Uploaded { get; set; }

    private int _chunks;

    // The uploader sends several files at the same time, so the upload calls must be safe to run together.
    private readonly object _gate = new();
    private int _chunksInFlight;

    /// <summary>A delay for each chunk, like the round trip to Google; lets uploads overlap in tests.</summary>
    public TimeSpan ChunkLatency { get; set; }

    /// <summary>The most chunks that were being sent at the same time.</summary>
    public int MostChunksAtOnce { get; private set; }

    /// <summary>
    /// Holds each chunk until this many are being sent at once (or 5 seconds pass), so a test can check how
    /// many the uploader sends together without depending on the speed of the machine. 0: no holding.
    /// </summary>
    public int HoldUntilChunksAtOnce { get; set; }

    public byte[] ContentOf(string id) => _contents[id];

    public IEnumerable<DriveItem> Items => _items.Values;

    public DriveItem? Find(string name) => _items.Values.SingleOrDefault(i => i.Name == name && !i.Trashed);

    /// <summary>The names from the root to an item, e.g. "My Drive/Photos/a.jpg".</summary>
    public string PathOf(string id)
    {
        var item = _items[id];
        return item.Parents.Count == 0 ? item.Name : PathOf(item.Parents[0]) + "/" + item.Name;
    }

    public void ExpireSessions() => _sessions.Clear();

    public Task<DriveItem> CreateFolderAsync(string name, string parentId, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            return Task.FromResult(_items[AddFolder(name, parentId)]);
        }
    }

    public Task<Uri> StartUploadAsync(DriveNewFile file, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (FailStartUpload is { } failure)
            {
                throw failure;
            }

            StartedUploads.Add(file);
            var session = new Uri($"https://www.googleapis.com/upload/drive/v3/files?uploadType=resumable&upload_id={Guid.NewGuid():N}");
            _sessions[session] = (file, new MemoryStream());
            return Task.FromResult(session);
        }
    }

    public async Task<DriveUploadStatus> UploadChunkAsync(
        Uri session, ReadOnlyMemory<byte> chunk, long offset, long totalSize, CancellationToken cancellationToken)
    {
        var inFlight = Interlocked.Increment(ref _chunksInFlight);
        try
        {
            lock (_gate)
            {
                MostChunksAtOnce = Math.Max(MostChunksAtOnce, inFlight);
            }

            if (ChunkLatency > TimeSpan.Zero)
            {
                await Task.Delay(ChunkLatency, cancellationToken);
            }

            for (var waited = 0; HoldUntilChunksAtOnce > 0 && MostChunksAtOnce < HoldUntilChunksAtOnce && waited < 5000; waited += 10)
            {
                await Task.Delay(10, cancellationToken);
            }

            cancellationToken.ThrowIfCancellationRequested();
            lock (_gate)
            {
                if (!_sessions.TryGetValue(session, out var upload))
                {
                    throw new DriveApiException(404, "Upload session not found (simulated).");
                }

                if (offset != upload.Data.Length)
                {
                    throw new DriveApiException(400, $"Expected offset {upload.Data.Length}, got {offset} (simulated).");
                }

                var failure = FailChunk?.Invoke(++_chunks);
                if (failure is not null && !StoreFailedChunks)
                {
                    throw failure;
                }

                ChunkOffsets.Add(offset);
                upload.Data.Write(chunk.Span);
                if (failure is not null)
                {
                    throw failure;
                }

                var status = StatusOf(session);
                if (status.File is { } done)
                {
                    Uploaded?.Invoke(done.Name);
                }

                return status;
            }
        }
        finally
        {
            Interlocked.Decrement(ref _chunksInFlight);
        }
    }

    public Task<DriveUploadStatus> GetUploadStatusAsync(Uri session, long totalSize, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            return _sessions.ContainsKey(session)
                ? Task.FromResult(StatusOf(session))
                : throw new DriveApiException(404, "Upload session not found (simulated).");
        }
    }

    public Task TrashAsync(string id, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (!_items[id].CanTrash)
            {
                throw new DriveApiException(403, "The user does not have sufficient permissions for this file (simulated).", "insufficientFilePermissions");
            }

            Trashed.Add(id);
            Update(id, i => i with { Trashed = true });
            return Task.CompletedTask;
        }
    }

    private DriveUploadStatus StatusOf(Uri session)
    {
        var (file, data) = _sessions[session];
        if (data.Length < file.Size)
        {
            return new DriveUploadStatus(data.Length, null);
        }

        var bytes = data.ToArray();
        var md5 = Convert.ToHexStringLower(MD5.HashData(bytes));
        var id = AddFile(file.Name, file.ParentId, CorruptUploads ? "0badc0de" + md5[8..] : md5, bytes.Length, file.MimeType ?? "application/octet-stream");
        _contents[id] = bytes;
        _sessions.Remove(session);
        return new DriveUploadStatus(bytes.Length, _items[id]);
    }

    private string NewId() => $"id{++_nextId}";

    private string Add(DriveItem item)
    {
        _items[item.Id] = item;
        return item.Id;
    }
}

public sealed class FakeDriveSession(FakeDriveApi api) : IDriveSession
{
    public bool IsConnected { get; set; } = true;

    public DriveAccount? Account => IsConnected ? api.Account : null;

    public IDriveApi? Api => IsConnected ? api : null;

    /// <summary>False for a read-only sign-in (the <c>drive.readonly</c> scope).</summary>
    public bool AllowsChanges { get; set; } = true;

    public bool CanUpload => IsConnected && AllowsChanges;
}

/// <summary>Answers HTTP requests with a function and records each request with its body.</summary>
public sealed class FakeHttpHandler(Func<HttpRequestMessage, string, HttpResponseMessage> respond) : HttpMessageHandler
{
    public List<(HttpRequestMessage Request, string Body)> Requests { get; } = [];

    public static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    /// <summary>Parses a form-encoded request body.</summary>
    public static Dictionary<string, string> Form(string body)
    {
        var parsed = HttpUtility.ParseQueryString(body);
        return parsed.AllKeys.OfType<string>().ToDictionary(k => k, k => parsed[k]!);
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
        lock (Requests)
        {
            Requests.Add((request, body));
        }

        return respond(request, body);
    }
}

public sealed class FakeTokenStore : ITokenStore
{
    public StoredDriveAccount? Saved { get; set; }

    public string? UnavailableReason { get; set; }

    public StoredDriveAccount? Load() => Saved;

    public void Save(StoredDriveAccount account) => Saved = account;

    public void Delete() => Saved = null;
}

public sealed class ManualTimeProvider : TimeProvider
{
    public DateTimeOffset Now { get; set; } = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

    public override DateTimeOffset GetUtcNow() => Now;
}

/// <summary>
/// Plays the user's browser: reads Google's authorization URL and sends requests to PhotoSift's
/// loopback redirect, optionally with a few bad requests first.
/// </summary>
public sealed class FakeBrowser
{
    private static readonly HttpClient Client = new(new SocketsHttpHandler { UseProxy = false });

    public Uri? OpenedUri { get; private set; }

    public Dictionary<string, string> AuthorizationQuery { get; private set; } = [];

    /// <summary>Query string the "browser" returns to the redirect URI, or null to use code=the-code with the right state.</summary>
    public Func<string, string>? RedirectQuery { get; set; }

    /// <summary>Requests sent before the real redirect, and the status codes PhotoSift answered with.</summary>
    public List<string> BadRequestPaths { get; } = [];

    public List<HttpStatusCode> BadRequestStatuses { get; } = [];

    public HttpStatusCode? RedirectStatus { get; private set; }

    public Task OpenAsync(Uri uri, CancellationToken cancellationToken)
    {
        OpenedUri = uri;
        AuthorizationQuery = FakeHttpHandler.Form(uri.Query.TrimStart('?'));
        var redirectUri = AuthorizationQuery["redirect_uri"];
        var state = AuthorizationQuery["state"];

        // Like a real browser, this happens after PhotoSift has started waiting.
        _ = Task.Run(async () =>
        {
            try
            {
                foreach (var path in BadRequestPaths)
                {
                    using var bad = await Client.GetAsync(redirectUri.TrimEnd('/') + path, cancellationToken);
                    BadRequestStatuses.Add(bad.StatusCode);
                }

                var query = RedirectQuery?.Invoke(state) ?? $"code=the-code&state={Uri.EscapeDataString(state)}";
                using var response = await Client.GetAsync($"{redirectUri}?{query}", cancellationToken);
                RedirectStatus = response.StatusCode;
            }
            catch (Exception ex)
            {
                Failure = ex;
            }
        }, cancellationToken);
        return Task.CompletedTask;
    }

    /// <summary>Set if a request to PhotoSift failed, e.g. because the connection was reset.</summary>
    public Exception? Failure { get; private set; }
}
