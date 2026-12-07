using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PhotoSift.Core.Metadata;

namespace PhotoSift.Desktop.ViewModels;

/// <summary>
/// The info bar under the photos in Sort photos: size, dimensions, when and where the focused photo was
/// taken, and its camera (or, with several selected, how many, their total size and dates). The details
/// are read from the start of each file when it is first shown here, off the UI thread.
/// </summary>
public sealed partial class SortViewModel
{
    private const string InfoSetting = "sort.info";

    /// <summary>More selected photos than this: the summary leaves out their dates (reading them all would take long).</summary>
    public const int MaxPhotosForDates = 500;

    // Coordinates, links and lengths use a fixed format (a decimal point, so they can be pasted into map
    // services); dates and times follow the system's settings.
    private static readonly CultureInfo Culture = CultureInfo.InvariantCulture;

    private readonly Func<Uri, Task<bool>>? _openLink;
    private int _infoUpdate;

    /// <summary>The ⓘ button: shows or hides the info bar (remembered).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsInfoBarVisible))]
    public partial bool ShowInfo { get; set; } = true;

    partial void OnShowInfoChanged(bool value)
    {
        _settings?.SetSetting(InfoSetting, value ? "on" : "off");
        UpdateInfo();
    }

    /// <summary>The info bar shows when it is turned on and the folder has photos.</summary>
    public bool IsInfoBarVisible => ShowInfo && HasPhotos;

    partial void OnHasPhotosChanged(bool value) => OnPropertyChanged(nameof(IsInfoBarVisible));

    [ObservableProperty]
    public partial string InfoText { get; private set; } = string.Empty;

    /// <summary>Where the photo in the info bar was taken, for its Map link; null when unknown (or several are selected).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasMap))]
    [NotifyCanExecuteChangedFor(nameof(OpenMapCommand))]
    public partial GeoPosition? MapPosition { get; private set; }

    public bool HasMap => MapPosition is not null;

    /// <summary>Opens the position on OpenStreetMap in the web browser (only when the user clicks Map).</summary>
    [RelayCommand(CanExecute = nameof(HasMap))]
    private async Task OpenMapAsync()
    {
        if (MapPosition is not { } position)
        {
            return;
        }

        try
        {
            if (_openLink is null || !await _openLink(MapUri(position)))
            {
                StatusText = "The map could not be opened in the web browser.";
            }
        }
        catch (Exception ex)
        {
            StatusText = $"The map could not be opened in the web browser: {ex.Message}";
        }
    }

    /// <summary>An OpenStreetMap link with a marker at <paramref name="position"/>.</summary>
    public static Uri MapUri(GeoPosition position)
    {
        var lat = position.Latitude.ToString("0.######", Culture);
        var lon = position.Longitude.ToString("0.######", Culture);
        return new Uri($"https://www.openstreetmap.org/?mlat={lat}&mlon={lon}#map=16/{lat}/{lon}");
    }

    /// <summary>Shows the details of the focused photo, or a summary of the selection when several are selected.</summary>
    private void UpdateInfo() => _ = UpdateInfoAsync();

    private Task UpdateInfoAsync()
    {
        var update = ++_infoUpdate;
        if (!ShowInfo)
        {
            return Task.CompletedTask;
        }

        var selected = Photos.Where(p => p.IsSelected).ToList();
        if (selected.Count > 1)
        {
            return ShowSummaryAsync(selected, update);
        }

        if ((FocusedPhoto ?? selected.FirstOrDefault()) is { } photo)
        {
            return ShowDetailsAsync(photo, update);
        }

        InfoText = Photos.Count > 0 ? "Select a photo to see its size, when and where it was taken, and its camera." : string.Empty;
        MapPosition = null;
        return Task.CompletedTask;
    }

    private async Task ShowDetailsAsync(SortPhotoViewModel photo, int update)
    {
        if (photo.IsDriveOnly)
        {
            InfoText = $"{photo.FileName} · {Formatting.FileSize(photo.Size)} · Only in Google Drive · " +
                       $"Modified {photo.LastWriteUtc.ToLocalTime():yyyy-MM-dd HH:mm}";
            MapPosition = null;
            return;
        }

        if (photo.Details is null)
        {
            InfoText = $"{photo.FileName} · {Formatting.FileSize(photo.Size)} · Reading details…";
            MapPosition = null;
        }

        var details = await photo.GetDetailsAsync();
        if (update != _infoUpdate)
        {
            return; // another photo was chosen meanwhile
        }

        InfoText = Describe(photo, details);
        MapPosition = details.Metadata.Position;
    }

    private async Task ShowSummaryAsync(IReadOnlyList<SortPhotoViewModel> selected, int update)
    {
        var size = Formatting.FileSize(selected.Sum(p => p.Size));
        var head = $"{selected.Count:N0} selected · {size}";
        MapPosition = null;
        if (selected.Count > MaxPhotosForDates)
        {
            InfoText = head;
            return;
        }

        if (selected.Any(p => p.Details is null))
        {
            InfoText = head + " · Reading dates…";
        }

        var details = await Task.WhenAll(selected.Select(p => p.GetDetailsAsync()));
        if (update != _infoUpdate)
        {
            return;
        }

        var known = details.Where(d => !d.Taken.IsUncertain).Select(d => ShownTime(d.Taken)).ToList();
        var unknown = details.Length - known.Count;
        InfoText = head +
                   (known.Count > 0 ? $" · Taken {DateRange(known.Min(), known.Max())}" : string.Empty) +
                   (unknown > 0 ? $" · {unknown:N0} without a known date" : string.Empty);
    }

    /// <summary>A video's length: "0:12", "12:05", or "1:02:05".</summary>
    internal static string FormatDuration(TimeSpan duration) =>
        duration.TotalHours >= 1 ? duration.ToString(@"h\:mm\:ss", Culture) : duration.ToString(@"m\:ss", Culture);

    /// <summary>The info line for one photo; parts that are not known are left out.</summary>
    internal static string Describe(SortPhotoViewModel photo, PhotoDetails details)
    {
        var metadata = details.Metadata;
        var parts = new List<string> { photo.FileName, Formatting.FileSize(photo.Size) };
        if (metadata is { Width: { } width, Height: { } height })
        {
            parts.Add($"{width}×{height}");
        }

        if (metadata.Duration is { } duration)
        {
            parts.Add(FormatDuration(duration));
        }

        parts.Add(DescribeTime(details.Taken));
        if (metadata.Camera is { } camera)
        {
            parts.Add(camera);
        }

        if (metadata.Position is { } position)
        {
            parts.Add(DescribePosition(position));
        }

        if (details.Problem is { } problem)
        {
            parts.Add($"Details could not be read: {problem}");
        }

        return string.Join(" · ", parts);
    }

    /// <summary>
    /// The time to show: converted to this computer's time zone when the photo's offset from UTC is known
    /// (so all photos read in the time the user is in now); otherwise the clock time the camera wrote.
    /// </summary>
    private static DateTime ShownTime(CaptureTime time) =>
        time.Instant is { } instant ? TimeZoneInfo.ConvertTime(instant, TimeZoneInfo.Local).DateTime : time.DateTime;

    private static string DescribeTime(CaptureTime time)
    {
        // The system's short date and time, e.g. "2025-06-12 14:03" (Swedish) or "6/12/2025 2:03 PM" (US English).
        var text = time.HasTimeOfDay
            ? ShownTime(time).ToString("g", CultureInfo.CurrentCulture)
            : time.DateTime.ToString("d", CultureInfo.CurrentCulture);
        return time.Source switch
        {
            CaptureTimeSource.FileName => $"Taken {text} (from the file name)",
            CaptureTimeSource.FileModified => $"Modified {text} (when it was taken is unknown)",
            _ => $"Taken {text}",
        };
    }

    /// <summary>"59.3293° N, 18.0686° E".</summary>
    internal static string DescribePosition(GeoPosition position) =>
        string.Create(Culture, $"{Math.Abs(position.Latitude):0.0000}° {(position.Latitude < 0 ? "S" : "N")}, " +
                               $"{Math.Abs(position.Longitude):0.0000}° {(position.Longitude < 0 ? "W" : "E")}");

    /// <summary>
    /// The days from <paramref name="first"/> to <paramref name="last"/> in the system's short date format,
    /// e.g. "2025-06-12 – 2025-06-14" (Swedish); one date when they are on the same day.
    /// </summary>
    public static string DateRange(DateTime first, DateTime last)
    {
        var culture = CultureInfo.CurrentCulture;
        return first.Date == last.Date
            ? first.ToString("d", culture)
            : $"{first.ToString("d", culture)} – {last.ToString("d", culture)}";
    }
}

/// <summary>What the info bar shows about one photo: its metadata, when it was taken (with fallbacks), or why it could not be read.</summary>
public sealed record PhotoDetails(MediaMetadata Metadata, CaptureTime Taken, string? Problem)
{
    /// <summary>Reads the start of the file; a file that cannot be read gives its modified date and the reason.</summary>
    public static PhotoDetails Read(string path, DateTime lastWriteUtc)
    {
        MediaMetadata metadata;
        string? problem = null;
        try
        {
            metadata = MediaMetadataReader.Read(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            metadata = MediaMetadata.Empty;
            problem = ex.Message;
        }

        return new PhotoDetails(metadata, MediaMetadataReader.CaptureTimeOf(metadata, Path.GetFileName(path), lastWriteUtc), problem);
    }
}
