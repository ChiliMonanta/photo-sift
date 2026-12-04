using Avalonia.Data.Converters;
using Avalonia.Media;

namespace PhotoSift.Desktop.Services;

/// <summary>Semibold text when true (e.g. the Inbox row in the Organize tree), normal otherwise.</summary>
public static class BoldConverter
{
    public static IValueConverter Instance { get; } =
        new FuncValueConverter<bool, FontWeight>(bold => bold ? FontWeight.SemiBold : FontWeight.Normal);
}
