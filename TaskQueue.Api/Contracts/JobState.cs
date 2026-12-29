namespace TaskQueue.Api.Contracts;

/// <summary>
/// Lifecycle of a report generation job.
///
/// Stalled is deliberately distinct from Failed. A job that failed told us why;
/// a job that stalled stopped reporting and was closed out by the monitor, which
/// is a different operational signal and worth being able to count separately.
/// </summary>
public enum JobState
{
    Queued,
    Processing,
    Completed,
    Failed,
    Stalled
}
