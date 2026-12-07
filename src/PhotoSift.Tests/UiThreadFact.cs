using System.Collections.Concurrent;
using System.ComponentModel;
using Xunit.Abstractions;
using Xunit.Sdk;

namespace PhotoSift.Tests;

/// <summary>
/// A test that runs on one thread, as view models do in the app: every <c>await</c> in the test and in the view model
/// continues on that thread, so background work started by the view model (loading details, reading Drive) only
/// touches its lists between the test's own steps, never at the same time. Without it, continuations run on any
/// pool thread and such tests fail now and then ("Collection was modified").
/// </summary>
[XunitTestCaseDiscoverer("PhotoSift.Tests.UiFactDiscoverer", "PhotoSift.Tests")]
[AttributeUsage(AttributeTargets.Method, AllowMultiple = false)]
public sealed class UiFactAttribute : FactAttribute;

public sealed class UiFactDiscoverer(IMessageSink diagnosticMessageSink) : IXunitTestCaseDiscoverer
{
    public IEnumerable<IXunitTestCase> Discover(ITestFrameworkDiscoveryOptions discoveryOptions, ITestMethod testMethod, IAttributeInfo factAttribute)
    {
        yield return new UiTestCase(diagnosticMessageSink, discoveryOptions.MethodDisplayOrDefault(),
            discoveryOptions.MethodDisplayOptionsOrDefault(), testMethod);
    }
}

public sealed class UiTestCase : XunitTestCase
{
    [EditorBrowsable(EditorBrowsableState.Never)]
    [Obsolete("Called by the de-serializer; should only be called by deriving classes for de-serialization purposes")]
    public UiTestCase()
    {
    }

    public UiTestCase(IMessageSink diagnosticMessageSink, TestMethodDisplay defaultMethodDisplay, TestMethodDisplayOptions defaultMethodDisplayOptions, ITestMethod testMethod)
        : base(diagnosticMessageSink, defaultMethodDisplay, defaultMethodDisplayOptions, testMethod)
    {
    }

    public override Task<RunSummary> RunAsync(IMessageSink diagnosticMessageSink, IMessageBus messageBus, object[] constructorArguments,
        ExceptionAggregator aggregator, CancellationTokenSource cancellationTokenSource) =>
        SingleThreadContext.Run(() => base.RunAsync(diagnosticMessageSink, messageBus, constructorArguments, aggregator, cancellationTokenSource));
}

/// <summary>A synchronization context that runs everything posted to it on one dedicated thread, like a UI thread.</summary>
public sealed class SingleThreadContext : SynchronizationContext
{
    private readonly BlockingCollection<(SendOrPostCallback Callback, object? State)> _queue = [];
    private Thread? _thread;

    /// <summary>Runs <paramref name="start"/> on a new thread with this context, until the task it returns has finished.</summary>
    public static Task<T> Run<T>(Func<Task<T>> start)
    {
        var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var context = new SingleThreadContext();
        context._thread = new Thread(() =>
        {
            SetSynchronizationContext(context);
            try
            {
                var task = start();
                task.ContinueWith(_ => context._queue.CompleteAdding(), TaskScheduler.Default);
                foreach (var (callback, state) in context._queue.GetConsumingEnumerable())
                {
                    callback(state);
                }

                if (task.IsCanceled)
                {
                    done.SetCanceled();
                }
                else if (task.Exception is { } ex)
                {
                    done.SetException(ex.InnerExceptions);
                }
                else
                {
                    done.SetResult(task.Result);
                }
            }
            catch (Exception ex)
            {
                done.TrySetException(ex);
            }
        })
        {
            IsBackground = true,
            Name = "Test UI thread",
        };
        context._thread.Start();
        return done.Task;
    }

    public override void Post(SendOrPostCallback d, object? state)
    {
        // Work still running when the test has finished continues on the thread pool.
        if (!_queue.IsAddingCompleted)
        {
            try
            {
                _queue.Add((d, state));
                return;
            }
            catch (InvalidOperationException)
            {
                // The test finished in between.
            }
        }

        ThreadPool.QueueUserWorkItem(_ => d(state));
    }

    public override void Send(SendOrPostCallback d, object? state)
    {
        if (Thread.CurrentThread == _thread)
        {
            d(state);
            return;
        }

        using var sent = new ManualResetEventSlim();
        Exception? error = null;
        Post(_ =>
        {
            try
            {
                d(state);
            }
            catch (Exception ex)
            {
                error = ex;
            }
            finally
            {
                sent.Set();
            }
        }, null);
        sent.Wait();
        if (error is not null)
        {
            throw error;
        }
    }

    public override SynchronizationContext CreateCopy() => this;
}
