using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PhotoSift.Core;
using PhotoSift.Core.Updates;

namespace PhotoSift.Desktop.ViewModels;

/// <summary>
/// Telling the user a new version is out, and About PhotoSift. Nothing is downloaded or installed: Download opens the
/// release page on GitHub. The automatic check runs in the background at most once a day (not for builds made on a
/// computer or by CI); when GitHub cannot be reached, nothing is shown and the app works the same.
/// </summary>
public sealed partial class UpdatesViewModel : ObservableObject
{
    private const string AutoCheckSetting = "updates.auto";
    private const string LastCheckSetting = "updates.lastCheck";
    private const string LatestSetting = "updates.latest";
    private const string SkippedSetting = "updates.skipped";

    /// <summary>The automatic check runs at most this often.</summary>
    public static readonly TimeSpan CheckInterval = TimeSpan.FromDays(1);

    private readonly UpdateChecker? _checker;
    private readonly ISettingsStore? _settings;
    private readonly Func<Uri, Task<bool>>? _openLink;
    private readonly Func<DateTimeOffset> _now;
    private readonly ReleaseVersion? _current;
    private ReleaseVersion? _available;

    public UpdatesViewModel(UpdateChecker? checker, string currentVersion, ISettingsStore? settings = null,
        Func<Uri, Task<bool>>? openLink = null, Func<DateTimeOffset>? now = null)
    {
        _checker = checker;
        _settings = settings;
        _openLink = openLink;
        _now = now ?? (() => DateTimeOffset.UtcNow);
        CurrentVersion = currentVersion;
        _current = ReleaseVersion.Parse(currentVersion);
        AutoCheck = settings?.GetSetting(AutoCheckSetting) != "false"; // on unless turned off
    }

    public string CurrentVersion { get; }

    public string AboutTitle => $"PhotoSift {CurrentVersion}";

    public string RepositoryText => ProjectLinks.Repository.Replace("https://", string.Empty, StringComparison.Ordinal);

    /// <summary>Check for updates automatically: once a day, in the background. Remembered.</summary>
    [ObservableProperty]
    public partial bool AutoCheck { get; set; }

    partial void OnAutoCheckChanged(bool value) => _settings?.SetSetting(AutoCheckSetting, value ? "true" : "false");

    /// <summary>The bar at the top of the window: a newer version is out.</summary>
    [ObservableProperty]
    public partial bool IsUpdateAvailable { get; private set; }

    /// <summary>"PhotoSift 1.3.0 is available (you have 1.2.0)."</summary>
    [ObservableProperty]
    public partial string UpdateText { get; private set; } = string.Empty;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CheckNowCommand))]
    public partial bool IsChecking { get; private set; }

    /// <summary>What Check for updates found (in About); empty until it is clicked.</summary>
    [ObservableProperty]
    public partial string CheckStatus { get; private set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsAboutOpen { get; private set; }

    /// <summary>
    /// At startup: shows a newer version found before (unless skipped), then, when the automatic check is on and due,
    /// asks GitHub in the background. A failed check shows nothing and is tried again at the next start.
    /// </summary>
    public async Task StartAsync()
    {
        if (ReleaseVersion.Parse(_settings?.GetSetting(LatestSetting)) is { } known)
        {
            Offer(known, evenIfSkipped: false);
        }

        if (_checker is null || !AutoCheck || _current is null or { IsDevelopmentBuild: true } || !IsDue())
        {
            return;
        }

        UpdateCheck found;
        try
        {
            found = await _checker.CheckAsync();
        }
        catch (Exception)
        {
            return; // never in the way: the check is only a convenience
        }

        Remember(found);
        if (found is UpdateCheck.NewVersion newer)
        {
            Offer(newer.Version, evenIfSkipped: false);
        }
    }

    /// <summary>Check for updates (in About): asks GitHub now and says what it found, also when it could not be reached.</summary>
    [RelayCommand(CanExecute = nameof(CanCheckNow))]
    private async Task CheckNowAsync()
    {
        if (_checker is null)
        {
            CheckStatus = "Checking for updates is not available in this build.";
            return;
        }

        IsChecking = true;
        CheckStatus = "Checking GitHub for a newer version…";
        try
        {
            var found = await _checker.CheckAsync();
            Remember(found);
            switch (found)
            {
                case UpdateCheck.NewVersion newer:
                    Offer(newer.Version, evenIfSkipped: true); // asked for: shown even if skipped before
                    CheckStatus = $"PhotoSift {newer.Version} is available. Download opens its page on GitHub.";
                    break;
                case UpdateCheck.UpToDate latest:
                    CheckStatus = _current is { IsDevelopmentBuild: true }
                        ? $"This is a development build. The latest release is {latest.Latest}."
                        : $"You have the latest version ({CurrentVersion}).";
                    break;
                case UpdateCheck.Failed failed:
                    CheckStatus = $"Could not check for updates. {failed.Reason}";
                    break;
            }
        }
        finally
        {
            IsChecking = false;
        }
    }

    private bool CanCheckNow() => !IsChecking;

    /// <summary>Download: opens the new version's release page on GitHub, where its files and what is new are.</summary>
    [RelayCommand]
    private Task DownloadAsync() =>
        _available is { } version ? OpenAsync(ProjectLinks.Release(version)) : OpenAsync(ProjectLinks.Releases);

    /// <summary>Skip this version: no bar for it again; the next version is shown.</summary>
    [RelayCommand]
    private void SkipVersion()
    {
        if (_available is { } version)
        {
            _settings?.SetSetting(SkippedSetting, version.ToString());
        }

        IsUpdateAvailable = false;
    }

    /// <summary>✕ on the bar: hides it until PhotoSift is started again.</summary>
    [RelayCommand]
    private void Dismiss() => IsUpdateAvailable = false;

    [RelayCommand]
    private void OpenAbout()
    {
        CheckStatus = string.Empty;
        IsAboutOpen = true;
    }

    [RelayCommand]
    private void CloseAbout() => IsAboutOpen = false;

    [RelayCommand]
    private Task OpenRepository() => OpenAsync(ProjectLinks.RepositoryPage);

    [RelayCommand]
    private Task OpenReleases() => OpenAsync(ProjectLinks.Releases);

    [RelayCommand]
    private Task OpenIssues() => OpenAsync(ProjectLinks.Issues);

    private async Task OpenAsync(Uri link)
    {
        try
        {
            if (_openLink is null || !await _openLink(link))
            {
                CheckStatus = $"The web browser could not be opened. The page is {link}";
            }
        }
        catch (Exception ex)
        {
            CheckStatus = $"The web browser could not be opened ({ex.Message}). The page is {link}";
        }
    }

    private void Offer(ReleaseVersion version, bool evenIfSkipped)
    {
        if (_current is null || version.CompareTo(_current) <= 0 ||
            (!evenIfSkipped && ReleaseVersion.Parse(_settings?.GetSetting(SkippedSetting)) is { } skipped && skipped.CompareTo(version) >= 0))
        {
            return;
        }

        _available = version;
        UpdateText = $"PhotoSift {version} is available (you have {CurrentVersion}).";
        IsUpdateAvailable = true;
    }

    private bool IsDue() =>
        !DateTimeOffset.TryParse(_settings?.GetSetting(LastCheckSetting), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var last) ||
        _now() - last >= CheckInterval;

    /// <summary>A check that reached GitHub: when (so the next automatic one waits a day), and the latest version.</summary>
    private void Remember(UpdateCheck found)
    {
        var latest = found switch
        {
            UpdateCheck.NewVersion newer => newer.Version,
            UpdateCheck.UpToDate same => same.Latest,
            _ => null,
        };
        if (latest is null)
        {
            return; // failed: tried again at the next start
        }

        _settings?.SetSetting(LastCheckSetting, _now().ToString("O", CultureInfo.InvariantCulture));
        _settings?.SetSetting(LatestSetting, latest.ToString());
    }
}
