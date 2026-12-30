using TaskQueue.Api.Contracts;
using TaskQueue.Api.Documents;

namespace TaskQueue.Api.Jobs;

/// <summary>Runs one queued report to completion and records what happened.</summary>
public interface IReportJobRunner
{
    Task RunAsync(Guid jobId, ReportRequest request, CancellationToken cancellationToken);
}

/// <summary>
/// The work item's body, in one place.
///
/// WHY THIS IS NOT INLINE IN THE CONTROLLER
/// ----------------------------------------
/// Two callers enqueue reports - the API controller and the Blazor form - and this
/// lifecycle was originally written out in both. They were identical, so nothing
/// looked wrong, and that is the problem with duplicated lifecycles: the moment one
/// gains a step, the other silently lacks it. Adding progress reporting to the
/// controller's copy would have left every report submitted from the UI reporting
/// no progress at all, with nothing failing to say so.
///
/// WHY IT OPENS ITS OWN SCOPE
/// --------------------------
/// This runs on the queue worker, long after the request or the Blazor circuit that
/// queued it has gone. The caller's scoped services - the repository, its database
/// connection - are disposed by then. Resolving them here, from a scope this method
/// owns, is the difference between a job that works and one that throws
/// ObjectDisposedException only under load, when a fast request finishes before the
/// worker starts.
///
/// The runner itself is a singleton, which is what makes it safe for a caller to
/// capture in the closure it hands to the queue.
/// </summary>
public sealed class ReportJobRunner : IReportJobRunner
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly TimeProvider _clock;
    private readonly ILogger<ReportJobRunner> _logger;

    public ReportJobRunner(
        IServiceScopeFactory scopeFactory,
        TimeProvider clock,
        ILogger<ReportJobRunner> logger)
    {
        _scopeFactory = scopeFactory;
        _clock = clock;
        _logger = logger;
    }

    public async Task RunAsync(Guid jobId, ReportRequest request, CancellationToken cancellationToken)
    {
        using var scope = _scopeFactory.CreateScope();
        var jobs = scope.ServiceProvider.GetRequiredService<IJobRepository>();
        var generator = scope.ServiceProvider
            .GetRequiredService<IDocumentGeneratorSelector>()
            .For(request.Format);

        try
        {
            await jobs.MarkProcessingAsync(jobId, _clock.GetUtcNow().UtcDateTime, cancellationToken)
                .ConfigureAwait(false);

            // Progress is written to the same store the dashboard reads, rather than
            // pushed to a connected browser. A push shows nothing when another
            // instance ran the job, and nothing at all to someone who opens the page
            // halfway through.
            var progress = new RepositoryJobProgress(jobs, jobId);

            var path = await generator.GenerateAsync(request, jobId, progress, cancellationToken)
                .ConfigureAwait(false);

            await jobs.MarkCompletedAsync(jobId, _clock.GetUtcNow().UtcDateTime, path, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Shutdown, not a fault. Left in Processing so the stalled-job monitor
            // closes it out, rather than recording a failure the user did not cause.
            _logger.LogWarning("Job {JobId} cancelled", jobId);
            throw;
        }
        catch (Exception ex)
        {
            // Recorded, then rethrown so the worker logs it too. Note CancellationToken.None
            // on the write: if the job failed *because* of shutdown, the token is
            // already cancelled and passing it would lose the failure record.
            _logger.LogError(ex, "Job {JobId} failed", jobId);

            await jobs.MarkFailedAsync(jobId, _clock.GetUtcNow().UtcDateTime, ex.Message, CancellationToken.None)
                .ConfigureAwait(false);

            throw;
        }
    }
}
