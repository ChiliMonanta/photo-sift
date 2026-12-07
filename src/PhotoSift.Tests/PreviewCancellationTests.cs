using PhotoSift.Core.Scanning;
using PhotoSift.Core.Sources;
using PhotoSift.Desktop.Services;

namespace PhotoSift.Tests;

/// <summary>Previews no longer wanted (another folder was opened) give up their turn, so the ones wanted now come first.</summary>
public sealed class PreviewCancellationTests
{
    [Fact]
    public async Task Canceled_previews_stop_and_free_their_place_for_the_ones_wanted_now()
    {
        var source = new SlowPreviews();
        var loader = new ThumbnailLoader(new FileSources(source), maxRemoteConcurrency: 2);
        using var oldFolder = new CancellationTokenSource();

        // The old folder: two previews downloading (never finishing by themselves), more waiting for a turn.
        var old = Enumerable.Range(1, 5).Select(i => loader.LoadAsync([source.File($"old-{i}")], oldFolder.Token)).ToList();
        await source.Started.WaitAsync(TimeSpan.FromSeconds(5));

        oldFolder.Cancel(); // another folder was opened
        var now = await loader.LoadAsync([source.File("new-1")]).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal("no preview (test)", now.Problem);
        foreach (var task in old)
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
        }

        Assert.Equal(2, source.OldRequested); // the waiting ones never asked Google Drive
    }

    private sealed class SlowPreviews : IFileSource, IThumbnailProvider
    {
        private readonly TaskCompletionSource _twoStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _oldRequested;

        public Task Started => _twoStarted.Task;

        public int OldRequested => Volatile.Read(ref _oldRequested);

        public string Id => "slow-previews";

        public ScannedFile File(string name) => new($"slow:{name}", 1, DateTime.UnixEpoch, name) { SourceId = Id, DisplayPath = name };

        public async Task<ThumbnailData> GetThumbnailAsync(ScannedFile file, int size, CancellationToken cancellationToken)
        {
            if (!file.DisplayPath.StartsWith("old-", StringComparison.Ordinal))
            {
                return ThumbnailData.Unavailable("no preview (test)");
            }

            if (Interlocked.Increment(ref _oldRequested) == 2)
            {
                _twoStarted.TrySetResult();
            }

            await Task.Delay(Timeout.Infinite, cancellationToken); // a slow download: only a cancel ends it
            throw new InvalidOperationException("not reached");
        }

        public bool Owns(string location) => location.StartsWith("slow:", StringComparison.Ordinal);

        public IAsyncEnumerable<SourceFile> EnumerateAsync(IReadOnlyList<string> folders, IScanSink sink, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<string> GetHashAsync(SourceFile file, IScanSink sink, CancellationToken cancellationToken) => throw new NotSupportedException();

        public bool IsInFolder(ScannedFile file, string folder) => false;

        public Task<string?> VerifyAsync(ScannedFile file, CancellationToken cancellationToken) => throw new NotSupportedException();

        public string? TrashUnavailableReason => "test";

        public Task MoveToTrashAsync(ScannedFile file, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
