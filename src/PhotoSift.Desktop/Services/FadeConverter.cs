using Avalonia.Data.Converters;

namespace PhotoSift.Desktop.Services;

/// <summary>Faded when true (e.g. a folder only in Google Drive in the Organize tree), fully shown otherwise.</summary>
public static class FadeConverter
{
    public static IValueConverter Instance { get; } = new FuncValueConverter<bool, double>(faded => faded ? 0.55 : 1.0);
}
