using Microsoft.AspNetCore.Mvc;
using TaskQueue.Api.Contracts;
using TaskQueue.Api.Documents;
using TaskQueue.Api.Jobs;
using TaskQueue.Api.Queueing;

namespace TaskQueue.Api.Controllers;

[ApiController]
[Route("api/reports")]
public sealed class ReportsController : ControllerBase
{
    private readonly IBackgroundTaskQueue _queue;
    private readonly IJobRepository _jobs;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly TimeProvider _clock;
    private readonly ILogger<ReportsController> _logger;

    public ReportsController(
        IBackgroundTaskQueue queue,
        IJobRepository jobs,
        IServiceScopeFactory scopeFactory,
        TimeProvider clock,
        ILogger<ReportsController> logger)
    {
        _queue = queue;
        _jobs = jobs;
        _scopeFactory = scopeFactory;
        _clock = clock;
        _logger = logger;
    }

    /// <summary>
    /// Accept a report request, queue it, and return immediately with a job id.
    ///
    /// 202 rather than 200: the work has been accepted, not completed. The Location
    /// header points at the status endpoint so a client does not have to construct
    /// the polling URL itself.
    /// </summary>
    [HttpPost]
    [ProducesResponseType(typeof(JobRecord), StatusCodes.Status202Accepted)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> Enqueue([FromBody] ReportRequest request, CancellationToken cancellationToken)
    {
        var jobId = Guid.NewGuid();
        var now = _clock.GetUtcNow().UtcDateTime;

        var job = new JobRecord
        {
            JobId = jobId,
            ReportName = request.ReportName,
            RequestedBy = request.RequestedBy,
            State = JobState.Queued,
            CreatedOnUtc = now
        };

        // Recorded as Queued before enqueueing. If the process dies between the
        // two, a job that never runs is visible as stuck in Queued; the reverse
        // ordering would lose it entirely.
        await _jobs.CreateAsync(job, cancellationToken).ConfigureAwait(false);

        await _queue.EnqueueAsync(token => RunAsync(jobId, request, token), cancellationToken).ConfigureAwait(false);

        _logger.LogInformation(
            "Job {JobId} queued: {ReportName}, {Sections} section(s), requested by {RequestedBy}",
            jobId, request.ReportName, request.Sections.Count, request.RequestedBy);

        return AcceptedAtAction(nameof(GetStatus), new { jobId }, job);
    }

    [HttpGet("{jobId:guid}")]
    [ProducesResponseType(typeof(JobRecord), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetStatus(Guid jobId, CancellationToken cancellationToken)
    {
        var job = await _jobs.GetAsync(jobId, cancellationToken).ConfigureAwait(false);
        return job is null ? NotFound() : Ok(job);
    }

    [HttpGet]
    [ProducesResponseType(typeof(IReadOnlyList<JobRecord>), StatusCodes.Status200OK)]
    public async Task<IActionResult> List([FromQuery] int limit = 50, CancellationToken cancellationToken = default)
    {
        limit = Math.Clamp(limit, 1, 500);
        var jobs = await _jobs.ListAsync(limit, cancellationToken).ConfigureAwait(false);
        return Ok(jobs);
    }

    [HttpGet("queue")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public IActionResult QueueDepth() => Ok(new { depth = _queue.Depth });

    /// <summary>
    /// The work item. Runs on the queue worker, long after this request has ended.
    ///
    /// A NEW DI SCOPE IS OPENED HERE, AND THAT IS THE POINT.
    /// The controller's own scoped services are disposed when the response is sent.
    /// Capturing _jobs in this closure would hand the worker a repository whose
    /// connection is already gone - the single most common bug in .NET background
    /// processing, and one that only shows up under load, because a fast request
    /// can finish before the worker starts.
    /// </summary>
    private async Task RunAsync(Guid jobId, ReportRequest request, CancellationToken cancellationToken)
    {
        using var scope = _scopeFactory.CreateScope();
        var jobs = scope.ServiceProvider.GetRequiredService<IJobRepository>();
        var selector = scope.ServiceProvider.GetRequiredService<IDocumentGeneratorSelector>();
        var generator = selector.For(request.Format);

        try
        {
            await jobs.MarkProcessingAsync(jobId, _clock.GetUtcNow().UtcDateTime, cancellationToken).ConfigureAwait(false);

            var path = await generator.GenerateAsync(request, jobId, cancellationToken).ConfigureAwait(false);

            await jobs.MarkCompletedAsync(jobId, _clock.GetUtcNow().UtcDateTime, path, cancellationToken).ConfigureAwait(false);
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
            // Caught and recorded, then rethrown so the worker logs it too. The
            // original code did `throw new Exception(ex.Message)` here, which
            // discards the stack trace and leaves nothing to diagnose from.
            _logger.LogError(ex, "Job {JobId} failed", jobId);
            await jobs.MarkFailedAsync(jobId, _clock.GetUtcNow().UtcDateTime, ex.Message, CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }
}
