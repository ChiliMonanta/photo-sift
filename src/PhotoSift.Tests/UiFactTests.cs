namespace PhotoSift.Tests;

/// <summary><see cref="UiFactAttribute"/>: a test and everything it awaits run on one thread, as in the app.</summary>
public sealed class UiFactTests
{
    [UiFact]
    public async Task Awaits_continue_on_the_test_thread()
    {
        var thread = Environment.CurrentManagedThreadId;

        await Task.Run(() => Thread.Sleep(5));
        Assert.Equal(thread, Environment.CurrentManagedThreadId);

        await Task.Delay(5);
        Assert.Equal(thread, Environment.CurrentManagedThreadId);
    }

    [UiFact]
    public async Task Work_started_without_waiting_runs_between_the_test_steps_never_at_the_same_time()
    {
        var thread = Environment.CurrentManagedThreadId;
        var list = new List<int>();
        var others = Enumerable.Range(0, 20).Select(async i =>
        {
            await Task.Run(() => Thread.Sleep(1));
            Assert.Equal(thread, Environment.CurrentManagedThreadId);
            list.Add(i);
        }).ToList();

        for (var i = 0; i < 50 && list.Count < 20; i++)
        {
            foreach (var _ in list)
            {
                Thread.Sleep(0); // enumerating while the other work is pending never sees the list change
            }

            await Task.Delay(2);
        }

        await Task.WhenAll(others);
        Assert.Equal(20, list.Count);
    }
}
