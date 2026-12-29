using Microsoft.Extensions.Logging.Abstractions;
using TaskQueue.Api.Queueing;

namespace TaskQueue.Api.Tests;

public sealed class QueuedHostedServiceTests
{
    [Fact]
    public async Task Executes_queued_work()
    {
        var queue = new BackgroundTaskQueue(capacity: 4);
        var done = new TaskCompletionSource();
        await queue.EnqueueAsync(_ => { done.SetResult(); return Task.CompletedTask; });

        var worker = new QueuedHostedService(queue, NullLogger<QueuedHostedService>.Instance);
        using var cts = new CancellationTokenSource();
        await worker.StartAsync(cts.Token);

        await done.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await cts.CancelAsync();
        await worker.StopAsync(CancellationToken.None);
    }

    /// <summary>
    /// A failing job must not take the worker with it. The original implementation
    /// caught broadly inside the loop for exactly this reason, and it is worth a
    /// test, because one unhandled exception would silently stop every subsequent
    /// job in the queue with no obvious cause.
    /// </summary>
    [Fact]
    public async Task One_failing_job_does_not_stop_the_worker()
    {
        var queue = new BackgroundTaskQueue(capacity: 4);
        var second = new TaskCompletionSource();

        await queue.EnqueueAsync(_ => throw new InvalidOperationException("boom"));
        await queue.EnqueueAsync(_ => { second.SetResult(); return Task.CompletedTask; });

        var worker = new QueuedHostedService(queue, NullLogger<QueuedHostedService>.Instance);
        using var cts = new CancellationTokenSource();
        await worker.StartAsync(cts.Token);

        // The second item still runs, which is the whole point.
        await second.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await cts.CancelAsync();
        await worker.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Stops_cleanly_on_cancellation()
    {
        var queue = new BackgroundTaskQueue(capacity: 4);
        var worker = new QueuedHostedService(queue, NullLogger<QueuedHostedService>.Instance);

        using var cts = new CancellationTokenSource();
        await worker.StartAsync(cts.Token);
        await cts.CancelAsync();

        // Must not throw. The original threw NotImplementedException after its loop,
        // which fired on graceful shutdown.
        await worker.StopAsync(CancellationToken.None);
    }
}
