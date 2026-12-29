namespace TaskQueue.Api.Queueing;

/// <summary>
/// Drains <see cref="IBackgroundTaskQueue"/> one work item at a time.
///
/// Sequential by design. Report generation is CPU and file-IO bound, so running
/// several at once on a small host trades throughput for contention and makes
/// durations unpredictable. Concurrency belongs behind a configured worker count,
/// not behind an unawaited Task.Run, which is how work gets silently dropped on
/// shutdown.
/// </summary>
public sealed class QueuedHostedService : BackgroundService
{
    private readonly IBackgroundTaskQueue _queue;
    private readonly ILogger<QueuedHostedService> _logger;

    public QueuedHostedService(IBackgroundTaskQueue queue, ILogger<QueuedHostedService> logger)
    {
        _queue = queue;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("Queue worker started");

        while (!stoppingToken.IsCancellationRequested)
        {
            Func<CancellationToken, Task> workItem;

            try
            {
                workItem = await _queue.DequeueAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;   // shutdown, not an error
            }

            try
            {
                await workItem(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                _logger.LogWarning("Work item cancelled during shutdown");
                break;
            }
            catch (Exception ex)
            {
                // One failing job must not take the worker down with it, or a
                // single bad request stops every subsequent job in the queue.
                _logger.LogError(ex, "Work item failed");
            }
        }

        _logger.LogInformation("Queue worker stopped");
    }
}
