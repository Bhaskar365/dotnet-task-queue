namespace TaskQueue.Api.Contracts;

/// <summary>
/// The persisted state of one job. Returned by the status endpoint and the
/// dashboard listing.
/// </summary>
public sealed record JobRecord
{
    public required Guid JobId { get; init; }
    public required string ReportName { get; init; }
    public required string RequestedBy { get; init; }
    public required JobState State { get; init; }
    public required DateTime CreatedOnUtc { get; init; }
    public DateTime? StartedOnUtc { get; init; }
    public DateTime? CompletedOnUtc { get; init; }
    public string? OutputPath { get; init; }
    public string? Error { get; init; }

    /// <summary>
    /// How long the job has existed. The stalled-job monitor uses elapsed time
    /// since <see cref="StartedOnUtc"/>, not since creation, because queue wait
    /// is not evidence of anything being wrong.
    /// </summary>
    public TimeSpan Age(DateTime utcNow) => utcNow - CreatedOnUtc;
}
