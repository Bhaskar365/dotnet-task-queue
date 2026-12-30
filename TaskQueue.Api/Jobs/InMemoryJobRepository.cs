using System.Collections.Concurrent;
using TaskQueue.Api.Contracts;

namespace TaskQueue.Api.Jobs;

/// <summary>
/// Default repository, so the API runs with no database configured.
///
/// State is lost on restart, which is exactly the limitation that justifies the
/// SQL implementation. Registered as a singleton because the dictionary IS the
/// store; a scoped instance would lose everything between requests.
/// </summary>
public sealed class InMemoryJobRepository : IJobRepository
{
    private readonly ConcurrentDictionary<Guid, JobRecord> _jobs = new();

    public Task CreateAsync(JobRecord job, CancellationToken cancellationToken = default)
    {
        _jobs[job.JobId] = job;
        return Task.CompletedTask;
    }

    public Task MarkProcessingAsync(Guid jobId, DateTime startedOnUtc, CancellationToken cancellationToken = default)
        => Update(jobId, j => j with { State = JobState.Processing, StartedOnUtc = startedOnUtc });

    public Task ReportProgressAsync(Guid jobId, string stage, CancellationToken cancellationToken = default)
        => Update(jobId, j => j with { Progress = stage });

    public Task MarkCompletedAsync(Guid jobId, DateTime completedOnUtc, string outputPath, CancellationToken cancellationToken = default)
        => Update(jobId, j => j with
        {
            State = JobState.Completed,
            CompletedOnUtc = completedOnUtc,
            OutputPath = outputPath,
            // Cleared on purpose: a finished job showing "section 2 of 5" reads as
            // though it stopped there.
            Progress = null
        });

    public Task MarkFailedAsync(Guid jobId, DateTime completedOnUtc, string error, CancellationToken cancellationToken = default)
        => Update(jobId, j => j with
        {
            State = JobState.Failed,
            CompletedOnUtc = completedOnUtc,
            Error = error,
            // Kept: on a failure, the last stage reached is the most useful thing
            // on the record.
            Progress = j.Progress
        });

    public Task<int> MarkStalledAsync(DateTime startedBeforeUtc, CancellationToken cancellationToken = default)
    {
        var closed = 0;

        foreach (var job in _jobs.Values)
        {
            // Both conditions, explicitly grouped. Processing only, and only once
            // it has actually been running longer than the threshold. Queued jobs
            // are untouched however long they have waited.
            var eligible = job.State == JobState.Processing
                           && job.StartedOnUtc is not null
                           && job.StartedOnUtc < startedBeforeUtc;

            if (!eligible)
            {
                continue;
            }

            _jobs[job.JobId] = job with
            {
                State = JobState.Stalled,
                CompletedOnUtc = startedBeforeUtc,
                Error = "Still Processing past the stall threshold; closed out by the stalled-job monitor."
            };
            closed++;
        }

        return Task.FromResult(closed);
    }

    public Task<JobRecord?> GetAsync(Guid jobId, CancellationToken cancellationToken = default)
        => Task.FromResult(_jobs.TryGetValue(jobId, out var job) ? job : null);

    public Task<IReadOnlyList<JobRecord>> ListAsync(int limit = 100, CancellationToken cancellationToken = default)
    {
        IReadOnlyList<JobRecord> page = _jobs.Values
            .OrderByDescending(j => j.CreatedOnUtc)
            .Take(limit)
            .ToList();

        return Task.FromResult(page);
    }

    private Task Update(Guid jobId, Func<JobRecord, JobRecord> change)
    {
        if (_jobs.TryGetValue(jobId, out var existing))
        {
            _jobs[jobId] = change(existing);
        }

        return Task.CompletedTask;
    }
}
