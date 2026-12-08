using System.Net;
using System.Text;
using PhotoSift.Core;
using PhotoSift.Core.Updates;
using PhotoSift.Desktop.ViewModels;

namespace PhotoSift.Tests;

/// <summary>A new version on GitHub is told in a bar; nothing is downloaded, and without GitHub the app works the same.</summary>
public sealed class UpdateCheckTests
{
    private readonly FakeGitHub _github = new();
    private readonly Settings _settings = new();
    private readonly List<Uri> _opened = [];
    private DateTimeOffset _now = new(2026, 12, 8, 12, 0, 0, TimeSpan.Zero);

    // ---- Versions ----------------------------------------------------------------------------

    [Theory]
    [InlineData("1.2.3", "1.2.4", -1)]
    [InlineData("1.2.3", "v1.10.0", -1)]
    [InlineData("2.0.0", "1.9.9", 1)]
    [InlineData("1.2.3-rc.1", "1.2.3", -1)] // a pre-release comes before its release
    [InlineData("v1.2.3", "1.2.3", 0)]
    public void Versions_compare_as_releases_are_numbered(string a, string b, int expected)
    {
        Assert.Equal(expected, Math.Sign(ReleaseVersion.Parse(a)!.CompareTo(ReleaseVersion.Parse(b))));
    }

    [Theory]
    [InlineData("unknown")]
    [InlineData("1.2")]
    [InlineData("1.2.3; rm -rf")]
    [InlineData("")]
    public void Anything_but_a_version_number_is_not_one(string text) => Assert.Null(ReleaseVersion.Parse(text));

    // ---- The check -----------------------------------------------------------------------------

    [Fact]
    public async Task A_newer_release_is_found_with_its_page_built_from_the_version_not_from_the_answer()
    {
        _github.Answer("""{"tag_name":"v1.3.0","draft":false,"prerelease":false,"html_url":"https://evil.example/download"}""");

        var found = Assert.IsType<UpdateCheck.NewVersion>(await Checker("1.2.0").CheckAsync());

        Assert.Equal("1.3.0", found.Version.ToString());
        Assert.Equal("https://github.com/ChiliMonanta/photo-sift/releases/tag/v1.3.0", found.Page.AbsoluteUri);
        var request = Assert.Single(_github.Requests);
        Assert.Equal(ProjectLinks.LatestReleaseApi, request.RequestUri!.AbsoluteUri);
        Assert.Equal("PhotoSift/1.2.0", request.Headers.UserAgent.ToString()); // the program, nothing personal
    }

    [Theory]
    [InlineData("1.3.0")]
    [InlineData("1.4.0")]
    public async Task The_same_or_a_newer_version_is_up_to_date(string current)
    {
        _github.Answer("""{"tag_name":"v1.3.0"}""");

        Assert.IsType<UpdateCheck.UpToDate>(await Checker(current).CheckAsync());
    }

    [Fact]
    public async Task A_pre_release_is_never_offered()
    {
        _github.Answer("""{"tag_name":"v2.0.0-rc.1","prerelease":true}""");

        Assert.IsType<UpdateCheck.UpToDate>(await Checker("1.2.0").CheckAsync());
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, "No published release")]
    [InlineData(HttpStatusCode.Forbidden, "GitHub answered 403")]
    public async Task An_error_answer_is_a_failed_check(HttpStatusCode status, string reason)
    {
        _github.Answer("{}", status);

        Assert.Contains(reason, Assert.IsType<UpdateCheck.Failed>(await Checker("1.2.0").CheckAsync()).Reason);
    }

    [Fact]
    public async Task No_network_garbage_or_no_answer_in_time_is_a_failed_check_never_an_exception()
    {
        _github.Fail = new HttpRequestException("No such host is known.");
        Assert.Contains("could not be reached", Assert.IsType<UpdateCheck.Failed>(await Checker("1.2.0").CheckAsync()).Reason);

        _github.Fail = null;
        _github.Answer("<html>not json</html>");
        Assert.IsType<UpdateCheck.Failed>(await Checker("1.2.0").CheckAsync());

        _github.Hang = true;
        var slow = new UpdateChecker(new HttpClient(_github), "1.2.0", TimeSpan.FromMilliseconds(50));
        Assert.Contains("did not answer in time", Assert.IsType<UpdateCheck.Failed>(await slow.CheckAsync()).Reason);
    }

    // ---- The bar and About ----------------------------------------------------------------------

    [Fact]
    public async Task At_startup_a_newer_version_shows_the_bar_and_Download_opens_its_release_page()
    {
        _github.Answer("""{"tag_name":"v1.3.0"}""");
        var updates = Updates("1.2.0");

        await updates.StartAsync();

        Assert.True(updates.IsUpdateAvailable);
        Assert.Equal("PhotoSift 1.3.0 is available (you have 1.2.0).", updates.UpdateText);
        await updates.DownloadCommand.ExecuteAsync(null);
        Assert.Equal("https://github.com/ChiliMonanta/photo-sift/releases/tag/v1.3.0", Assert.Single(_opened).AbsoluteUri);
    }

    [Fact]
    public async Task When_GitHub_cannot_be_reached_nothing_is_shown_and_the_next_start_tries_again()
    {
        _github.Fail = new HttpRequestException("No such host is known.");
        var updates = Updates("1.2.0");

        await updates.StartAsync();

        Assert.False(updates.IsUpdateAvailable);
        Assert.Empty(updates.CheckStatus); // no message for a check nobody asked for
        Assert.Null(_settings.GetSetting("updates.lastCheck")); // tried again at the next start

        _github.Fail = null;
        _github.Answer("""{"tag_name":"v1.3.0"}""");
        var next = Updates("1.2.0");
        await next.StartAsync();
        Assert.True(next.IsUpdateAvailable);
    }

    [Fact]
    public async Task GitHub_is_asked_at_most_once_a_day_and_a_version_found_is_shown_without_asking_again()
    {
        _github.Answer("""{"tag_name":"v1.3.0"}""");
        await Updates("1.2.0").StartAsync();

        _now = _now.AddHours(5);
        var later = Updates("1.2.0");
        await later.StartAsync();

        Assert.Single(_github.Requests); // not due again yet
        Assert.True(later.IsUpdateAvailable); // remembered from the check before

        _now = _now.AddDays(1);
        await Updates("1.2.0").StartAsync();
        Assert.Equal(2, _github.Requests.Count);
    }

    [Fact]
    public async Task A_skipped_version_is_not_shown_again_but_the_next_one_is()
    {
        _github.Answer("""{"tag_name":"v1.3.0"}""");
        var updates = Updates("1.2.0");
        await updates.StartAsync();
        updates.SkipVersionCommand.Execute(null);
        Assert.False(updates.IsUpdateAvailable);

        _now = _now.AddDays(2);
        var again = Updates("1.2.0");
        await again.StartAsync();
        Assert.False(again.IsUpdateAvailable);

        _now = _now.AddDays(2);
        _github.Answer("""{"tag_name":"v1.4.0"}""");
        var next = Updates("1.2.0");
        await next.StartAsync();
        Assert.True(next.IsUpdateAvailable);
        Assert.Contains("1.4.0", next.UpdateText);
    }

    [Fact]
    public async Task Turned_off_or_a_development_build_never_asks_GitHub_by_itself()
    {
        _github.Answer("""{"tag_name":"v1.3.0"}""");
        var off = Updates("1.2.0");
        off.AutoCheck = false;
        await Updates("1.2.0").StartAsync(); // the setting is remembered
        await Updates("0.0.0-dev").StartAsync();

        Assert.Empty(_github.Requests);
        Assert.Equal("false", _settings.GetSetting("updates.auto"));
    }

    [Fact]
    public async Task Check_for_updates_says_what_it_found_also_when_GitHub_cannot_be_reached()
    {
        var updates = Updates("1.3.0");

        _github.Answer("""{"tag_name":"v1.3.0"}""");
        await updates.CheckNowCommand.ExecuteAsync(null);
        Assert.Equal("You have the latest version (1.3.0).", updates.CheckStatus);

        _github.Fail = new HttpRequestException("No such host is known.");
        await updates.CheckNowCommand.ExecuteAsync(null);
        Assert.StartsWith("Could not check for updates. GitHub could not be reached", updates.CheckStatus);
        Assert.False(updates.IsUpdateAvailable);
    }

    [Fact]
    public async Task About_links_go_only_to_PhotoSift_on_GitHub()
    {
        var updates = Updates("1.2.0");

        await updates.OpenRepositoryCommand.ExecuteAsync(null);
        await updates.OpenReleasesCommand.ExecuteAsync(null);
        await updates.OpenIssuesCommand.ExecuteAsync(null);

        Assert.Equal(
            ["https://github.com/ChiliMonanta/photo-sift", "https://github.com/ChiliMonanta/photo-sift/releases", "https://github.com/ChiliMonanta/photo-sift/issues"],
            _opened.Select(u => u.AbsoluteUri.TrimEnd('/')));
    }

    private UpdateChecker Checker(string current) => new(new HttpClient(_github), current);

    private UpdatesViewModel Updates(string current) =>
        new(Checker(current), current, _settings, link =>
        {
            _opened.Add(link);
            return Task.FromResult(true);
        }, () => _now);

    private sealed class FakeGitHub : HttpMessageHandler
    {
        private string _body = "{}";
        private HttpStatusCode _status = HttpStatusCode.OK;

        public List<HttpRequestMessage> Requests { get; } = [];

        public Exception? Fail { get; set; }

        public bool Hang { get; set; }

        public void Answer(string json, HttpStatusCode status = HttpStatusCode.OK)
        {
            _body = json;
            _status = status;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            if (Hang)
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }

            if (Fail is { } fail)
            {
                throw fail;
            }

            return new HttpResponseMessage(_status) { Content = new StringContent(_body, Encoding.UTF8, "application/json") };
        }
    }

    private sealed class Settings : ISettingsStore
    {
        private readonly Dictionary<string, string> _values = [];

        public string? GetSetting(string key) => _values.GetValueOrDefault(key);

        public void SetSetting(string key, string value) => _values[key] = value;
    }
}
