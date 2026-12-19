namespace PhotoSift.Tests;

/// <summary>
/// Tests that show the real window in a headless Avalonia session. Avalonia has one UI thread per process, so two
/// sessions at once (test classes run in parallel) take each other's dispatcher; these run alone, one at a time.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class HeadlessWindowCollection
{
    public const string Name = "Headless window";
}
