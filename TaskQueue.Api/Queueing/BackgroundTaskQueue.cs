using System.Threading.Channels;

namespace TaskQueue.Api.Queueing;

/// <summary>
/// Channel-backed implementation of <see cref="IBackgroundTaskQueue"/>.
///
/// Bounded on purpose. An unbounded channel turns a traffic spike into unbounded
/// memory growth and the failure surfaces later, somewhere unrelated. Bounded, a
/// saturated queue makes producers wait, which is visible immediately and is the
/// behaviour you want to alert on.
///
/// Job state is NOT held here. An earlier version of this design kept a
/// ConcurrentDictionary of statuses alongside the channel, which meant every
/// in-flight job vanished on restart and the dashboard could not answer "what ran
/// last week". State belongs in the repository; this type only moves work.
/// </summary>
public sealed class BackgroundTaskQueue : IBackgroundTaskQueue
{
    private readonly Channel<Func<CancellationToken, Task>> _queue;

    public BackgroundTaskQueue(int capacity = 100)
    {
        if (capacity < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(capacity), capacity, "Capacity must be at least 1.");
        }

        // Wait, rather than drop or throw, when full: losing an accepted job
        // silently is worse than making the caller wait for room.
        _queue = Channel.CreateBounded<Func<CancellationToken, Task>>(
            new BoundedChannelOptions(capacity)
            {
                FullMode = BoundedChannelFullMode.Wait
            });
    }

    public int Depth => _queue.Reader.Count;

    public async ValueTask EnqueueAsync(
        Func<CancellationToken, Task> workItem,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(workItem);
        await _queue.Writer.WriteAsync(workItem, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<Func<CancellationToken, Task>> DequeueAsync(CancellationToken cancellationToken)
        => await _queue.Reader.ReadAsync(cancellationToken).ConfigureAwait(false);
}
