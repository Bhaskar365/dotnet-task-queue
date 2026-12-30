using TaskQueue.Api.Contracts;

namespace TaskQueue.Api.Jobs;

/// <summary>
/// How a long-running generator reports where it has got to.
///
/// WHY NOT IProgress&lt;string&gt;
/// ---------------------------
/// <see cref="IProgress{T}"/> is the obvious choice and the wrong one here. Its
/// Report method returns void, and the only useful thing to do with a progress
/// update in this system is write it to the job store - which is I/O. A void method
/// doing I/O means an unawaited task per update: exceptions surface nowhere, writes
/// land out of order, and a job can complete before its last progress write does,
/// leaving "section 2 of 5" next to a finished job forever.
///
/// An awaitable report costs one keyword and removes that whole class of problem.
/// </summary>
public interface IJobProgress
{
    Task ReportAsync(string stage, CancellationToken cancellationToken = default);
}

/// <summary>Writes progress to the job store, so any instance's dashboard can read it.</summary>
public sealed class RepositoryJobProgress : IJobProgress
{
    private readonly IJobRepository _jobs;
    private readonly Guid _jobId;

    public RepositoryJobProgress(IJobRepository jobs, Guid jobId)
    {
        _jobs = jobs;
        _jobId = jobId;
    }

    public Task ReportAsync(string stage, CancellationToken cancellationToken = default)
        => _jobs.ReportProgressAsync(_jobId, stage, cancellationToken);
}

/// <summary>
/// Discards progress. The default, so a generator can be called without a job
/// behind it - which is how every document test calls them.
/// </summary>
public sealed class NullJobProgress : IJobProgress
{
    public static readonly NullJobProgress Instance = new();

    public Task ReportAsync(string stage, CancellationToken cancellationToken = default)
        => Task.CompletedTask;
}
