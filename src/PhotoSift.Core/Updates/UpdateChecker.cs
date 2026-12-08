using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PhotoSift.Core.Updates;

/// <summary>PhotoSift's pages on GitHub. Links the app opens are only these, never ones from an answer it read.</summary>
public static class ProjectLinks
{
    public const string Repository = "https://github.com/ChiliMonanta/photo-sift";

    /// <summary>GitHub's answer for the latest published release (drafts and pre-releases are left out by GitHub).</summary>
    public const string LatestReleaseApi = "https://api.github.com/repos/ChiliMonanta/photo-sift/releases/latest";

    public static Uri RepositoryPage { get; } = new(Repository);

    public static Uri Releases { get; } = new(Repository + "/releases");

    public static Uri Issues { get; } = new(Repository + "/issues");

    /// <summary>A release's page, where its files and what is new are: built from the version, as the release workflow tags it (v1.2.3).</summary>
    public static Uri Release(ReleaseVersion version) => new($"{Repository}/releases/tag/v{version}");
}

/// <summary>A version as releases are tagged: 1.2.3, or 1.2.3-rc.1 (a pre-release, older than 1.2.3).</summary>
public sealed partial record ReleaseVersion(int Major, int Minor, int Patch, string? PreRelease) : IComparable<ReleaseVersion>
{
    /// <summary>"1.2.3", "v1.2.3" or "1.2.3-rc.1"; null for anything else (e.g. "unknown").</summary>
    public static ReleaseVersion? Parse(string? text)
    {
        var match = Pattern().Match(text?.Trim() ?? string.Empty);
        if (!match.Success ||
            !int.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var major) ||
            !int.TryParse(match.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var minor) ||
            !int.TryParse(match.Groups[3].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var patch))
        {
            return null;
        }

        return new ReleaseVersion(major, minor, patch, match.Groups[4].Success ? match.Groups[4].Value : null);
    }

    /// <summary>A build made on a computer or by CI, not a release (0.0.0-dev, 0.0.0-ci.12).</summary>
    public bool IsDevelopmentBuild => Major == 0 && Minor == 0 && Patch == 0;

    public int CompareTo(ReleaseVersion? other)
    {
        if (other is null)
        {
            return 1;
        }

        var core = (Major, Minor, Patch).CompareTo((other.Major, other.Minor, other.Patch));
        if (core != 0)
        {
            return core;
        }

        // A pre-release comes before its release: 1.2.3-rc.1 < 1.2.3.
        return (PreRelease, other.PreRelease) switch
        {
            (null, null) => 0,
            (null, _) => 1,
            (_, null) => -1,
            _ => string.CompareOrdinal(PreRelease, other.PreRelease),
        };
    }

    public override string ToString() => $"{Major}.{Minor}.{Patch}" + (PreRelease is null ? string.Empty : "-" + PreRelease);

    [GeneratedRegex(@"^v?(\d{1,6})\.(\d{1,6})\.(\d{1,6})(?:-([0-9A-Za-z.-]{1,40}))?$")]
    private static partial Regex Pattern();
}

/// <summary>What a check found.</summary>
public abstract record UpdateCheck
{
    private UpdateCheck()
    {
    }

    /// <summary>This version is the latest published one (or newer).</summary>
    public sealed record UpToDate(ReleaseVersion Latest) : UpdateCheck;

    /// <summary>A newer version is published; <see cref="Page"/> is its release page on GitHub.</summary>
    public sealed record NewVersion(ReleaseVersion Version, Uri Page) : UpdateCheck;

    /// <summary>GitHub could not be asked, or its answer could not be read; why, for a check the user asked for.</summary>
    public sealed record Failed(string Reason) : UpdateCheck;
}

/// <summary>
/// Asks GitHub for PhotoSift's latest published release and compares it with this version. Only GitHub's API is
/// asked, with "PhotoSift/version" as the program and no personal data; nothing is downloaded or installed. Never
/// throws for network problems: a failed check is a <see cref="UpdateCheck.Failed"/>, and the app works the same.
/// </summary>
public sealed class UpdateChecker(HttpClient http, string currentVersion, TimeSpan? timeout = null)
{
    /// <summary>How long GitHub may take to answer before the check gives up.</summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(10);

    public ReleaseVersion? Current { get; } = ReleaseVersion.Parse(currentVersion);

    public async Task<UpdateCheck> CheckAsync(CancellationToken cancellationToken = default)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(timeout ?? DefaultTimeout);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, ProjectLinks.LatestReleaseApi);
            request.Headers.UserAgent.Add(new ProductInfoHeaderValue("PhotoSift", Current?.ToString() ?? "unknown"));
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, limit.Token).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return new UpdateCheck.Failed("No published release was found on GitHub.");
            }

            if (!response.IsSuccessStatusCode)
            {
                return new UpdateCheck.Failed($"GitHub answered {(int)response.StatusCode} {response.ReasonPhrase}.");
            }

            await using var body = await response.Content.ReadAsStreamAsync(limit.Token).ConfigureAwait(false);
            using var json = await JsonDocument.ParseAsync(body, cancellationToken: limit.Token).ConfigureAwait(false);
            var root = json.RootElement;
            var tag = root.TryGetProperty("tag_name", out var name) && name.ValueKind == JsonValueKind.String ? name.GetString() : null;
            if (ReleaseVersion.Parse(tag) is not { } latest)
            {
                return new UpdateCheck.Failed("GitHub's latest release has no version number PhotoSift understands.");
            }

            var notPublished = IsTrue(root, "draft") || IsTrue(root, "prerelease"); // GitHub leaves these out; checked anyway
            return notPublished || latest.PreRelease is not null || (Current is { } current && current.CompareTo(latest) >= 0)
                ? new UpdateCheck.UpToDate(latest)
                : new UpdateCheck.NewVersion(latest, ProjectLinks.Release(latest)); // the page from the version, never a link in the answer
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new UpdateCheck.Failed("GitHub did not answer in time.");
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or IOException)
        {
            return new UpdateCheck.Failed($"GitHub could not be reached: {ex.Message}");
        }
    }

    private static bool IsTrue(JsonElement root, string property) =>
        root.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.True;
}
