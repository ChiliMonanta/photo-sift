using System.Text;

namespace PhotoSift.Desktop.ViewModels;

/// <summary>
/// A kind of problem in a result window: the same text whether it is 1 file or 3,000, so the window stays short.
/// </summary>
/// <param name="Title">What went wrong, for a count: <c>n => $"{n:N0} photo(s) could not be uploaded"</c>.</param>
/// <param name="WhereNow">Where the files are now, and what to do.</param>
public sealed record ProblemKind(Func<int, string> Title, string WhereNow);

/// <summary>One kind of problem as the window shows it: how many and what, why (the most common reasons), where they are now.</summary>
public sealed record ProblemGroup(string Title, string Why, string WhereNow);

/// <summary>
/// What a run did, for its result window: the key results ("Moved 12 · Uploaded 40"), notes (paused, stopped), and
/// the problems by kind with their reasons. File by file only in <see cref="LogText"/>, for Copy log.
/// </summary>
public sealed class ResultLog
{
    /// <summary>How many reasons a problem kind shows, the most common first; the others are counted.</summary>
    public const int ReasonsShown = 3;

    private readonly List<(string Label, int Count)> _counts = [];
    private readonly List<(ProblemKind Kind, List<string> Reasons)> _problems = [];
    private readonly List<string> _notes = [];
    private readonly List<string> _infos = [];
    private readonly StringBuilder _log = new();

    /// <summary>Counts a result ("Moved"), shown in the key results in the order first counted; with a line for the log.</summary>
    public void Count(string label, string? logLine = null, int count = 1)
    {
        var at = _counts.FindIndex(c => c.Label == label);
        if (at < 0)
        {
            _counts.Add((label, count));
        }
        else
        {
            _counts[at] = (label, _counts[at].Count + count);
        }

        if (logLine is not null)
        {
            _log.AppendLine(logLine);
        }
    }

    /// <summary>A file (or, without a path, something else) with a problem of this kind, and why.</summary>
    public void Problem(ProblemKind kind, string? path, string reason)
    {
        var at = _problems.FindIndex(p => ReferenceEquals(p.Kind, kind));
        if (at < 0)
        {
            _problems.Add((kind, []));
            at = _problems.Count - 1;
        }

        var why = reason.Trim().TrimEnd('.');
        _problems[at].Reasons.Add(why);
        _log.AppendLine($"Problem: {kind.Title(1)}: {(path is null ? string.Empty : path + ": ")}{why}.");
    }

    /// <summary>Something the window says as it is (e.g. the upload was paused); in the log too.</summary>
    public void Note(string note)
    {
        _notes.Add(note);
        _log.AppendLine(note);
    }

    /// <summary>
    /// Something worth knowing that needs nothing done (e.g. folders created in Drive, photos Drive had already); shown
    /// in the result, and in the log, but a result with only these closes by itself.
    /// </summary>
    public void Info(string info)
    {
        _infos.Add(info);
        _log.AppendLine(info);
    }

    public int ProblemCount => _problems.Sum(p => p.Reasons.Count);

    public IReadOnlyList<string> Notes => _notes;

    public IReadOnlyList<string> Infos => _infos;

    /// <summary>Nothing went wrong and nothing stopped: no problems and no notes (paused, stopped, failed).</summary>
    public bool IsClean => ProblemCount == 0 && _notes.Count == 0;

    /// <summary>"Moved 12 · Uploaded 40 · Problems 2", or <paramref name="nothing"/> when nothing was counted.</summary>
    public string KeyResults(string nothing)
    {
        var parts = _counts.Select(c => $"{c.Label} {c.Count:N0}").ToList();
        if (ProblemCount > 0)
        {
            parts.Add($"Problems {ProblemCount:N0}");
        }

        return parts.Count == 0 ? nothing : string.Join(" · ", parts);
    }

    /// <summary>The problems by kind, in the order they first happened.</summary>
    public IReadOnlyList<ProblemGroup> Groups() =>
        _problems.Select(p => new ProblemGroup(p.Kind.Title(p.Reasons.Count), Why(p.Reasons), p.Kind.WhereNow)).ToList();

    /// <summary>The whole log, file by file with full paths: what Copy log copies.</summary>
    public string LogText => _log.ToString();

    /// <summary>"Why: Changed since the upload (2) · Could not be read (1)", the most common first, then "and N other reasons".</summary>
    public static string Why(IEnumerable<string> reasons)
    {
        var counted = reasons.GroupBy(r => r, StringComparer.Ordinal)
            .Select(g => (Reason: g.Key, Count: g.Count()))
            .OrderByDescending(r => r.Count)
            .ToList();
        var shown = string.Join(" · ", counted.Take(ReasonsShown).Select(r => $"{r.Reason} ({r.Count:N0})"));
        var others = counted.Count - ReasonsShown;
        return "Why: " + shown + (others > 0 ? $" · and {others:N0} other reason(s) (see Copy log)" : string.Empty);
    }
}
