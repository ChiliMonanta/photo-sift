namespace PhotoSift.Core.Deletion;

/// <summary>
/// Moves a file to the operating system's trash. Implementations must never delete
/// permanently, and must throw if the file could not be moved to the trash.
/// </summary>
public interface ITrashService
{
    Task MoveToTrashAsync(string path, CancellationToken cancellationToken = default);

    /// <summary>
    /// Moves several files to the trash in one go: much faster than one at a time, above all on macOS and Linux,
    /// where each call starts a process. It may leave some of them in place, with or without throwing, so the caller
    /// checks each file afterwards (and tries one that is still there on its own, with
    /// <see cref="MoveToTrashAsync"/>, to learn why). It must never delete permanently.
    /// </summary>
    async Task MoveManyToTrashAsync(IReadOnlyList<string> paths, CancellationToken cancellationToken = default)
    {
        foreach (var path in paths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await MoveToTrashAsync(path, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Left in place: the caller sees it is still there and tries it on its own.
            }
        }
    }
}
