namespace PhotoSift.Core.Storage;

/// <summary>One photo to put in a folder below a target's root.</summary>
/// <param name="RelativeFolder">Below the root, with '/' between names; "" is the root.</param>
/// <param name="Approved">Approved in an earlier review (a paused upload), so it can be resumed.</param>
/// <param name="KeepOriginal">
/// On this computer: copy it, so the original stays where it is (its photo folder keeps its photos). Targets that copy
/// anyway (Drive) ignore it.
/// </param>
public sealed record TransferRequest(string LocalPath, string RelativeFolder, bool Approved, bool KeepOriginal = false);

/// <summary>A request as planned: its size, its contents when the target compares them, and how to resume it.</summary>
/// <param name="Resume">Adapter-private state for continuing an interrupted transfer (e.g. a Drive upload session); opaque to Organize.</param>
/// <param name="FoundIn">For a photo the target has already (<see cref="TransferPlan.AlreadyThere"/>): the folder below the root with its contents, as read for the plan.</param>
public sealed record TransferItem(TransferRequest Request, long Size, ContentHash? Hash, object? Resume = null, string? FoundIn = null);

/// <summary>A request that cannot be carried out, and why (missing, unreadable, empty, its folder gone).</summary>
public sealed record TransferProblem(TransferRequest Request, string Reason);

/// <summary>What a run would do, worked out before anything changes.</summary>
public sealed class TransferPlan
{
    public required StorageRoot Root { get; init; }

    /// <summary>The photos to move or send.</summary>
    public required IReadOnlyList<TransferItem> ToSend { get; init; }

    /// <summary>Photos whose contents are anywhere in the root already (where: <see cref="TransferItem.FoundIn"/>).</summary>
    public required IReadOnlyList<TransferItem> AlreadyThere { get; init; }

    /// <summary>Photos with the same contents as one in <see cref="ToSend"/>: sent once.</summary>
    public required IReadOnlyList<TransferItem> Identical { get; init; }

    /// <summary>Folders the run creates, below the root, parents first ("2025", "2025/Trips").</summary>
    public required IReadOnlyList<string> FoldersToCreate { get; init; }

    public required IReadOnlyList<TransferProblem> Problems { get; init; }

    public long BytesToSend => ToSend.Sum(i => i.Size);

    /// <summary>Adapter-private state (e.g. Drive's folder tree and API); opaque to Organize.</summary>
    internal object? State { get; init; }
}

public enum TransferStatus
{
    Done,

    Failed,

    /// <summary>Not moved or sent: the target has these contents already.</summary>
    SkippedAlreadyThere,
}

/// <summary>What happened to one photo.</summary>
/// <param name="Destination">On this computer: the new full path. In Drive: e.g. "Photos/2024/Summer/IMG_1 (2).jpg".</param>
/// <param name="Hash">The contents as verified at the destination (Drive: md5Checksum after the upload).</param>
public sealed record TransferOutcome(TransferItem Item, TransferStatus Status, string? Destination, ContentHash? Hash, string? Reason);

/// <summary>What a run did.</summary>
public sealed class TransferReport(IReadOnlyList<TransferOutcome> outcomes, bool wasCanceled, string? stopReason, int notStarted)
{
    public IReadOnlyList<TransferOutcome> Outcomes { get; } = outcomes;

    public bool WasCanceled { get; } = wasCanceled;

    /// <summary>Why the run stopped early without being canceled (e.g. storage full, sign-in expired), or null.</summary>
    public string? StopReason { get; } = stopReason;

    /// <summary>Photos not attempted because the run stopped; they stay queued.</summary>
    public int NotStarted { get; } = notStarted;

    public int DoneCount => Outcomes.Count(o => o.Status == TransferStatus.Done);

    public int FailedCount => Outcomes.Count(o => o.Status == TransferStatus.Failed);
}

/// <summary>How a run is going.</summary>
public sealed record TransferProgress(
    int TotalFiles,
    int DoneFiles,
    int FailedFiles,
    long TotalBytes,
    long DoneBytes,
    string? CurrentFile,
    double BytesPerSecond)
{
    public int FilesLeft => TotalFiles - DoneFiles - FailedFiles;
}

/// <summary>Why a target refused or failed.</summary>
public enum StorageErrorKind
{
    SignInRequired,

    Forbidden,

    NotFound,

    QuotaExceeded,

    /// <summary>Worth trying again later (network, server busy); adapters retry these themselves first.</summary>
    Transient,

    Other,
}

/// <summary>A target's error, translated from the provider's own (Organize sees only these and cancellations).</summary>
public sealed class StorageException(StorageErrorKind kind, string message, Exception? inner = null) : Exception(message, inner)
{
    public StorageErrorKind Kind { get; } = kind;
}
