using Avalonia.Data.Converters;
using Avalonia.Media;

namespace PhotoSift.Desktop.Services;

/// <summary>Green when true (e.g. a phone file the destination folder has), the normal text color otherwise.</summary>
public static class DoneBrushConverter
{
    public static IValueConverter Instance { get; } =
        new FuncValueConverter<bool, IBrush?>(done => done ? Brushes.SeaGreen : null);
}
