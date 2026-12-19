using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;

namespace PhotoSift.Desktop.ViewModels;

/// <summary>The steps a run of Organize's queue can have, in the order they run.</summary>
public enum RunStepKind
{
    Check,
    Move,
    Upload,
    Trash,
    Read,
}

/// <summary>Where a step of the run is: still to come, running now, done, done with problems, or not started (stopped).</summary>
public enum RunStepState
{
    Waiting,
    Active,
    Done,
    Warning,
    NotStarted,
}

/// <summary>
/// One step in the run dialog's list: "3 · Upload 40 photo(s) to Google Drive / Photos", with what it did when done
/// ("39 uploaded · 1 failed · 0:42"). The step running now shows its progress (a bar, or a text that changes).
/// </summary>
public sealed partial class RunStepViewModel(RunStepKind kind, int number, string title) : ObservableObject
{
    private readonly Stopwatch _time = new();

    public RunStepKind Kind { get; } = kind;

    public int Number { get; } = number;

    [ObservableProperty]
    public partial string Title { get; set; } = title;

    /// <summary>When done, what it did ("12 moved · 0:02"); before, what it will do at most ("up to 40").</summary>
    [ObservableProperty]
    public partial string Detail { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsWaiting), nameof(IsActive), nameof(IsDone), nameof(IsWarning), nameof(IsNotStarted), nameof(IsFinished))]
    public partial RunStepState State { get; private set; }

    public bool IsWaiting => State == RunStepState.Waiting;

    public bool IsActive => State == RunStepState.Active;

    public bool IsDone => State == RunStepState.Done;

    public bool IsWarning => State == RunStepState.Warning;

    public bool IsNotStarted => State == RunStepState.NotStarted;

    /// <summary>Done, with or without problems, or not started: shown quieter than the steps to come.</summary>
    public bool IsFinished => State is RunStepState.Done or RunStepState.Warning or RunStepState.NotStarted;

    // The progress of the step running now (the dialog shows it in this step's row).

    [ObservableProperty]
    public partial double ProgressValue { get; set; }

    [ObservableProperty]
    public partial double ProgressMaximum { get; set; } = 1;

    /// <summary>No count to show: the bar moves without one (the text under it changes).</summary>
    [ObservableProperty]
    public partial bool IsIndeterminate { get; set; } = true;

    /// <summary>"17 of 40 photo(s) left · 82 MB of 186 MB · 2.4 MB/s · about 45 s left", or what is read now.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasProgressText))]
    public partial string ProgressText { get; set; } = string.Empty;

    public bool HasProgressText => ProgressText.Length > 0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCurrentFile))]
    public partial string CurrentFile { get; set; } = string.Empty;

    public bool HasCurrentFile => CurrentFile.Length > 0;

    public void Start()
    {
        State = RunStepState.Active;
        Detail = string.Empty;
        _time.Restart();
    }

    /// <summary>Done: what it did, with how long it took; <paramref name="problems"/> marks it with ⚠.</summary>
    public void Finish(string detail, bool problems = false)
    {
        _time.Stop();
        var took = _time.Elapsed >= TimeSpan.FromSeconds(1) ? Duration(_time.Elapsed) : string.Empty;
        Detail = string.Join(" · ", new[] { detail, took }.Where(s => s.Length > 0));
        State = problems ? RunStepState.Warning : RunStepState.Done;
        ProgressText = string.Empty;
        CurrentFile = string.Empty;
    }

    /// <summary>Not started (the run stopped before it); its photos stay in the Outbox.</summary>
    public void Skip()
    {
        State = RunStepState.NotStarted;
        Detail = "not started";
    }

    /// <summary>"0:42", "12:05", "1:02:05".</summary>
    public static string Duration(TimeSpan time) =>
        time.TotalHours >= 1 ? time.ToString(@"h\:mm\:ss") : time.ToString(@"m\:ss");
}
