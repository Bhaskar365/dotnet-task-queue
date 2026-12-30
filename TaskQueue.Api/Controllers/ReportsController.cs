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
    private readonly IReportJobRunner _runner;
    private readonly TimeProvider _clock;
    private readonly ILogger<ReportsController> _logger;

    public ReportsController(
        IBackgroundTaskQueue queue,
        IJobRepository jobs,
        IReportJobRunner runner,
        TimeProvider clock,
        ILogger<ReportsController> logger)
    {
        _queue = queue;
        _jobs = jobs;
        _runner = runner;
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

        // The closure captures the runner, which is a singleton, and the request
        // data. It deliberately captures no scoped service: those belong to this
        // HTTP request and are disposed when the response is sent, while the work
        // item runs later on the queue worker. ReportJobRunner opens its own scope.
        await _queue.EnqueueAsync(token => _runner.RunAsync(jobId, request, token), cancellationToken).ConfigureAwait(false);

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
}
