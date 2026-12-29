namespace TaskQueue.Api.Queueing;

/// <summary>
/// A bounded producer/consumer queue of work items.
///
/// The work item is a delegate rather than a message object because the producer
/// already knows what needs doing; the queue only decides when. Keeping it a
/// delegate avoids a dispatch table that would have to be kept in step with it.
/// </summary>
public interface IBackgroundTaskQueue
{
    /// <summary>
    /// Enqueue work. Waits if the queue is at capacity, which is the backpressure
    /// signal: callers find out that the system is saturated instead of the queue
    /// growing until the process runs out of memory.
    /// </summary>
    ValueTask EnqueueAsync(Func<CancellationToken, Task> workItem, CancellationToken cancellationToken = default);

    /// <summary>Take the next work item, waiting until one is available.</summary>
    ValueTask<Func<CancellationToken, Task>> DequeueAsync(CancellationToken cancellationToken);

    /// <summary>Items currently waiting. Exposed for the status endpoint.</summary>
    int Depth { get; }
}
