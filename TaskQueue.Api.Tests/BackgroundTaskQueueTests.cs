using TaskQueue.Api.Queueing;

namespace TaskQueue.Api.Tests;

public sealed class BackgroundTaskQueueTests
{
    [Fact]
    public async Task Dequeue_returns_the_item_that_was_enqueued()
    {
        var queue = new BackgroundTaskQueue(capacity: 4);
        var ran = false;

        await queue.EnqueueAsync(_ =>
        {
            ran = true;
            return Task.CompletedTask;
        });

        var workItem = await queue.DequeueAsync(CancellationToken.None);
        await workItem(CancellationToken.None);

        Assert.True(ran);
    }

    [Fact]
    public async Task Items_come_back_in_the_order_they_went_in()
    {
        var queue = new BackgroundTaskQueue(capacity: 8);
        var order = new List<int>();

        for (var i = 0; i < 5; i++)
        {
            var captured = i;
            await queue.EnqueueAsync(_ =>
            {
                order.Add(captured);
                return Task.CompletedTask;
            });
        }

        for (var i = 0; i < 5; i++)
        {
            var workItem = await queue.DequeueAsync(CancellationToken.None);
            await workItem(CancellationToken.None);
        }

        Assert.Equal([0, 1, 2, 3, 4], order);
    }

    [Fact]
    public async Task Depth_reflects_items_waiting()
    {
        var queue = new BackgroundTaskQueue(capacity: 4);
        Assert.Equal(0, queue.Depth);

        await queue.EnqueueAsync(_ => Task.CompletedTask);
        await queue.EnqueueAsync(_ => Task.CompletedTask);
        Assert.Equal(2, queue.Depth);

        _ = await queue.DequeueAsync(CancellationToken.None);
        Assert.Equal(1, queue.Depth);
    }

    /// <summary>
    /// The reason the channel is bounded. At capacity the producer waits instead of
    /// the queue growing without limit, which is what turns a traffic spike into an
    /// out-of-memory failure somewhere unrelated.
    /// </summary>
    [Fact]
    public async Task Enqueue_waits_when_the_queue_is_full()
    {
        var queue = new BackgroundTaskQueue(capacity: 1);
        await queue.EnqueueAsync(_ => Task.CompletedTask);

        var second = queue.EnqueueAsync(_ => Task.CompletedTask).AsTask();

        // Still blocked, because nothing has been consumed yet.
        var finishedEarly = await Task.WhenAny(second, Task.Delay(150)) == second;
        Assert.False(finishedEarly);

        _ = await queue.DequeueAsync(CancellationToken.None);

        await second.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(second.IsCompletedSuccessfully);
    }

    [Fact]
    public async Task Dequeue_honours_cancellation()
    {
        var queue = new BackgroundTaskQueue(capacity: 2);
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            async () => await queue.DequeueAsync(cts.Token));
    }

    [Fact]
    public async Task Null_work_items_are_rejected()
        => await Assert.ThrowsAsync<ArgumentNullException>(
            async () => await new BackgroundTaskQueue().EnqueueAsync(null!));

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Capacity_below_one_is_rejected(int capacity)
        => Assert.Throws<ArgumentOutOfRangeException>(() => new BackgroundTaskQueue(capacity));
}
