using PhotoSift.Desktop.Services;

namespace PhotoSift.Tests;

/// <summary>Previews are turned the way a photo's EXIF orientation says, as File Explorer and Google Drive show it.</summary>
public class ExifOrientationTests
{
    // A 3 × 2 image as stored:
    //   1 2 3
    //   4 5 6
    private static readonly uint[] Stored = [1, 2, 3, 4, 5, 6];

    [Theory]
    [InlineData(1, new uint[] { 1, 2, 3, 4, 5, 6 })] // as stored
    [InlineData(2, new uint[] { 3, 2, 1, 6, 5, 4 })] // mirrored left to right
    [InlineData(3, new uint[] { 6, 5, 4, 3, 2, 1 })] // upside down
    [InlineData(4, new uint[] { 4, 5, 6, 1, 2, 3 })] // mirrored top to bottom
    [InlineData(5, new uint[] { 1, 4, 2, 5, 3, 6 })] // mirrored along the diagonal (2 × 3)
    [InlineData(6, new uint[] { 4, 1, 5, 2, 6, 3 })] // a quarter to the right (2 × 3), as iPhones store upright photos
    [InlineData(7, new uint[] { 6, 3, 5, 2, 4, 1 })] // mirrored along the other diagonal (2 × 3)
    [InlineData(8, new uint[] { 3, 6, 2, 5, 1, 4 })] // a quarter to the left (2 × 3)
    public void Pixels_are_turned_and_mirrored_for_each_orientation(int orientation, uint[] expected)
    {
        Assert.Equal(expected, ExifOrientation.Apply(Stored, 3, 2, orientation));
        Assert.Equal(orientation is >= 5, ExifOrientation.SwapsSides(orientation));
    }
}
