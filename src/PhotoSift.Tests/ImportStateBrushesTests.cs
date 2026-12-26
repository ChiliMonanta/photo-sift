using System.Globalization;
using Avalonia;
using Avalonia.Media;
using PhotoSift.Desktop.Services;
using PhotoSift.Desktop.ViewModels;

namespace PhotoSift.Tests;

public sealed class ImportStateBrushesTests
{
    /// <summary>
    /// A null brush draws nothing, which once hid "Not copied" and "Probably in destination" in the list: every state
    /// gets a brush, or leaves the text color unset.
    /// </summary>
    [Theory]
    [InlineData(ImportFileState.NotCopied)]
    [InlineData(ImportFileState.InDestination)]
    [InlineData(ImportFileState.ProbablyInDestination)]
    [InlineData(ImportFileState.Copied)]
    [InlineData(ImportFileState.Failed)]
    [InlineData(ImportFileState.Removed)]
    public void Every_state_is_drawn_in_a_visible_color(ImportFileState state)
    {
        var color = ImportStateBrushes.Text.Convert(state, typeof(IBrush), null, CultureInfo.InvariantCulture);

        Assert.NotNull(color);
        Assert.True(color is IBrush || color == AvaloniaProperty.UnsetValue);
    }

    [Fact]
    public void Probably_in_destination_has_its_own_color()
    {
        Assert.NotNull(ImportStateBrushes.For(ImportFileState.ProbablyInDestination));
        Assert.NotEqual(ImportStateBrushes.For(ImportFileState.InDestination), ImportStateBrushes.For(ImportFileState.ProbablyInDestination));
        Assert.Null(ImportStateBrushes.For(ImportFileState.NotCopied)); // the normal text color
    }
}
