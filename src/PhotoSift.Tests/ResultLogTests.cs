using PhotoSift.Desktop.ViewModels;

namespace PhotoSift.Tests;

/// <summary>Result windows: the key results and the problems by kind; file by file only in the log.</summary>
public sealed class ResultLogTests
{
    private static readonly ProblemKind NotUploaded = new(n => $"{n:N0} photo(s) could not be uploaded", "They are still waiting in the Outbox.");
    private static readonly ProblemKind Kept = new(n => $"{n:N0} uploaded photo(s) were kept on this computer", "They are in the Outbox.");

    [Fact]
    public void Key_results_count_each_result_in_the_order_first_seen_then_the_problems()
    {
        var log = new ResultLog();
        log.Count("Moved", "Moved: a");
        log.Count("Uploaded", "Uploaded: b");
        log.Count("Moved", "Moved: c");
        log.Problem(NotUploaded, @"C:\Inbox\d.jpg", "Timed out");

        Assert.Equal("Moved 2 · Uploaded 1 · Problems 1", log.KeyResults("Nothing"));
        Assert.Equal("Nothing", new ResultLog().KeyResults("Nothing"));
    }

    [Fact]
    public void Problems_are_grouped_by_kind_with_the_most_common_reasons_and_no_file_names()
    {
        var log = new ResultLog();
        for (var i = 0; i < 3; i++)
        {
            log.Problem(NotUploaded, $@"C:\Inbox\{i}.jpg", "The connection to Google Drive timed out.");
        }

        log.Problem(Kept, @"C:\Inbox\x.jpg", "Changed since the upload");
        log.Problem(NotUploaded, @"C:\Inbox\y.jpg", "Storage full");

        var groups = log.Groups();
        Assert.Equal(2, groups.Count);
        Assert.Equal("4 photo(s) could not be uploaded", groups[0].Title);
        Assert.Equal("Why: The connection to Google Drive timed out (3) · Storage full (1)", groups[0].Why);
        Assert.Equal("They are still waiting in the Outbox.", groups[0].WhereNow);
        Assert.Equal("1 uploaded photo(s) were kept on this computer", groups[1].Title);
        Assert.DoesNotContain(groups, g => g.Why.Contains(@"C:\Inbox"));
        Assert.Contains(@"C:\Inbox\y.jpg: Storage full.", log.LogText); // Copy log: the file and its reason
    }

    [Fact]
    public void Only_the_most_common_reasons_are_shown_and_the_others_are_counted()
    {
        var reasons = new[] { "A", "A", "A", "B", "B", "C", "D", "E" };

        Assert.Equal("Why: A (3) · B (2) · C (1) · and 2 other reason(s) (see Copy log)", ResultLog.Why(reasons));
    }

    [Fact]
    public void Notes_are_shown_as_they_are_and_logged()
    {
        var log = new ResultLog();
        log.Note("Paused: 12 photo(s) are not uploaded yet.");

        Assert.Equal(["Paused: 12 photo(s) are not uploaded yet."], log.Notes);
        Assert.Contains("Paused: 12 photo(s) are not uploaded yet.", log.LogText);
    }
}
