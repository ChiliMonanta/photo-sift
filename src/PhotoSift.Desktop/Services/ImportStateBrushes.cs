using System.Globalization;
using Avalonia;
using Avalonia.Data.Converters;
using Avalonia.Media;
using PhotoSift.Desktop.ViewModels;

namespace PhotoSift.Desktop.Services;

/// <summary>
/// The colors of a file's state in the import list: green when the destination has it, amber when it probably has it,
/// red when it failed, and the normal text color otherwise.
/// </summary>
public static class ImportStateBrushes
{
    /// <summary>Readable on light and dark backgrounds.</summary>
    private static readonly IBrush Failed = new SolidColorBrush(Color.Parse("#D13438"));

    /// <summary>Probably in the destination (same name and size elsewhere): not confirmed, so not green. Readable in both themes.</summary>
    private static readonly IBrush Probable = new SolidColorBrush(Color.Parse("#C27C0E"));

    /// <summary>A light red tint behind a failed file's row; see-through, so it works in both themes.</summary>
    private static readonly IBrush FailedRow = new SolidColorBrush(Color.Parse("#2ED13438"));

    /// <summary>
    /// The state's text color. States without a color of their own leave the text color as it is (unset, not null: a
    /// null brush draws nothing, which hid "Not copied").
    /// </summary>
    public static IValueConverter Text { get; } = new StateTextConverter();

    /// <summary>The brush for a state; null for the normal text color.</summary>
    public static IBrush? For(ImportFileState state) => state switch
    {
        ImportFileState.InDestination or ImportFileState.Copied => Brushes.SeaGreen,
        ImportFileState.ProbablyInDestination => Probable,
        ImportFileState.Failed => Failed,
        _ => null,
    };

    public static IValueConverter Row { get; } =
        new FuncValueConverter<bool, IBrush?>(failed => failed ? FailedRow : Brushes.Transparent);

    public static IValueConverter Weight { get; } =
        new FuncValueConverter<bool, FontWeight>(failed => failed ? FontWeight.SemiBold : FontWeight.Normal);

    private sealed class StateTextConverter : IValueConverter
    {
        public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
            value is ImportFileState state && For(state) is { } brush ? brush : AvaloniaProperty.UnsetValue;

        public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
            throw new NotSupportedException();
    }
}
