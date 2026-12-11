namespace PhotoSift.Core.Import;

/// <summary>How a percentage of the files to import is chosen.</summary>
public enum ImportSampleKind
{
    /// <summary>The most recently changed files.</summary>
    Newest,

    /// <summary>Files spread evenly over time, from the oldest to the newest.</summary>
    SpreadOverTime,
}

/// <summary>Chooses part of the files to import, e.g. to try an import on 10 % of the photos first.</summary>
public static class ImportSelection
{
    /// <summary>
    /// Picks <paramref name="percent"/> % of <paramref name="items"/> (at least one when there are
    /// any, rounded up). Files without a date count as the oldest.
    /// </summary>
    public static IReadOnlyList<ImportItem> Sample(IReadOnlyList<ImportItem> items, double percent, ImportSampleKind kind)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(percent);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(percent, 100);
        if (items.Count == 0)
        {
            return [];
        }

        var count = Math.Clamp((int)Math.Ceiling(items.Count * percent / 100), 1, items.Count);
        var byDate = items
            .OrderBy(i => i.ModifiedUtc ?? DateTime.MinValue)
            .ThenBy(i => i.RelativePath, StringComparer.Ordinal)
            .ToList();

        if (kind == ImportSampleKind.Newest)
        {
            return byDate.Skip(byDate.Count - count).ToList();
        }

        // The middle file of each of `count` equal slices of the timeline.
        var picked = new List<ImportItem>(count);
        for (var slice = 0; slice < count; slice++)
        {
            picked.Add(byDate[(int)((slice + 0.5) * byDate.Count / count)]);
        }

        return picked;
    }
}

/// <summary>Which kinds of files the import list shows (and so which can be copied).</summary>
public enum ImportMediaFilter
{
    PhotosAndVideos,
    PhotosOnly,
    VideosOnly,
}

public static class ImportMediaFilterExtensions
{
    public static bool Matches(this ImportMediaFilter filter, ImportItem item) => filter switch
    {
        ImportMediaFilter.PhotosOnly => !MediaFormats.IsVideo(item.FileName),
        ImportMediaFilter.VideosOnly => MediaFormats.IsVideo(item.FileName),
        _ => true,
    };
}
