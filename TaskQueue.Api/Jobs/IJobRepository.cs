using TaskQueue.Api.Contracts;

namespace TaskQueue.Api.Jobs;

/// <summary>
/// Persistence for job state.
///
/// This interface exists so that the stalled-job rule and the controller can be
/// tested without a database. Everything that would otherwise be inline ADO.NET
/// sits behind it.
/// </summary>
public interface IJobRepository
{
    Task CreateAsync(JobRecord job, CancellationToken cancellationToken = default);

    Task MarkProcessingAsync(Guid jobId, DateTime startedOnUtc, CancellationToken cancellationToken = default);

    /// <summary>
    /// Record where a running job has got to. Best-effort by nature: a progress
    /// write that fails must not fail the job it is describing.
    /// </summary>
    Task ReportProgressAsync(Guid jobId, string stage, CancellationToken cancellationToken = default);

    Task MarkCompletedAsync(Guid jobId, DateTime completedOnUtc, string outputPath, CancellationToken cancellationToken = default);

    Task MarkFailedAsync(Guid jobId, DateTime completedOnUtc, string error, CancellationToken cancellationToken = default);

    /// <summary>
    /// Close out every job that has been Processing since before
    /// <paramref name="startedBeforeUtc"/>. Returns how many were closed.
    ///
    /// Only Processing jobs are eligible. Queued jobs have not started, and a job
    /// sitting in a long queue is not evidence of a fault.
    /// </summary>
    Task<int> MarkStalledAsync(DateTime startedBeforeUtc, CancellationToken cancellationToken = default);

    Task<JobRecord?> GetAsync(Guid jobId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<JobRecord>> ListAsync(int limit = 100, CancellationToken cancellationToken = default);
}
