using Avalonia.Data.Converters;
using Avalonia.Media;
using PhotoSift.Desktop.ViewModels;

namespace PhotoSift.Desktop.Services;

/// <summary>The colors of a file's state in the import list: green when the destination has it, red when it failed.</summary>
public static class ImportStateBrushes
{
    /// <summary>Readable on light and dark backgrounds.</summary>
    private static readonly IBrush Failed = new SolidColorBrush(Color.Parse("#D13438"));

    /// <summary>A light red tint behind a failed file's row; see-through, so it works in both themes.</summary>
    private static readonly IBrush FailedRow = new SolidColorBrush(Color.Parse("#2ED13438"));

    public static IValueConverter Text { get; } = new FuncValueConverter<ImportFileState, IBrush?>(state => state switch
    {
        ImportFileState.InDestination or ImportFileState.Copied => Brushes.SeaGreen,
        ImportFileState.Failed => Failed,
        _ => null,
    });

    public static IValueConverter Row { get; } =
        new FuncValueConverter<bool, IBrush?>(failed => failed ? FailedRow : Brushes.Transparent);

    public static IValueConverter Weight { get; } =
        new FuncValueConverter<bool, FontWeight>(failed => failed ? FontWeight.SemiBold : FontWeight.Normal);
}
