using TaskQueue.Api.Contracts;
using TaskQueue.Api.Jobs;

namespace TaskQueue.Api.Tests;

/// <summary>
/// These tests exist because of a specific defect.
///
/// The original stalled-job sweep ran this inline:
///
///     WHERE State = 'Processing' OR State = 'Failed'
///       AND CompletedOn IS NULL
///       AND DATEDIFF(MINUTE, CreatedOn, GETUTCDATE()) >= 5
///
/// AND binds tighter than OR, so it meant:
///
///     WHERE State = 'Processing'
///        OR (State = 'Failed' AND CompletedOn IS NULL AND DATEDIFF(...) >= 5)
///
/// Every Processing row was failed regardless of age. A job that started ten
/// seconds earlier was killed on the next sweep, and the five-minute guard never
/// applied to the state it was written for.
///
/// It survived because the query was inline in a BackgroundService with a
/// hand-built SqlConnection, so testing it required a live database and therefore
/// never happened. Behind IJobRepository the rule is four assertions.
/// </summary>
public sealed class StalledJobMonitorTests
{
    private static readonly DateTime Now = new(2026, 12, 29, 12, 00, 00, DateTimeKind.Utc);

    private static JobRecord Job(JobState state, DateTime? startedOnUtc, Guid? id = null) => new()
    {
        JobId = id ?? Guid.NewGuid(),
        ReportName = "Quarterly Sales",
        RequestedBy = "tester",
        State = state,
        CreatedOnUtc = Now.AddHours(-1),
        StartedOnUtc = startedOnUtc
    };

    /// <summary>The regression test. This is what the shipped bug got wrong.</summary>
    [Fact]
    public async Task Does_not_fail_a_job_that_started_recently()
    {
        var repository = new InMemoryJobRepository();
        var id = Guid.NewGuid();
        await repository.CreateAsync(Job(JobState.Processing, Now.AddSeconds(-10), id));

        var closed = await repository.MarkStalledAsync(Now.AddMinutes(-15));

        Assert.Equal(0, closed);
        var job = await repository.GetAsync(id);
        Assert.Equal(JobState.Processing, job!.State);
    }

    [Fact]
    public async Task Closes_a_job_that_has_been_processing_too_long()
    {
        var repository = new InMemoryJobRepository();
        var id = Guid.NewGuid();
        await repository.CreateAsync(Job(JobState.Processing, Now.AddMinutes(-40), id));

        var closed = await repository.MarkStalledAsync(Now.AddMinutes(-15));

        Assert.Equal(1, closed);
        var job = await repository.GetAsync(id);
        Assert.Equal(JobState.Stalled, job!.State);
        Assert.NotNull(job.CompletedOnUtc);
        Assert.NotNull(job.Error);
    }

    /// <summary>
    /// Queue wait is not a fault. A job can sit Queued for an hour behind a long
    /// report and still be perfectly healthy, which is also why the age is measured
    /// from StartedOnUtc and not CreatedOnUtc.
    /// </summary>
    [Fact]
    public async Task Never_touches_a_queued_job_however_old()
    {
        var repository = new InMemoryJobRepository();
        var id = Guid.NewGuid();
        await repository.CreateAsync(Job(JobState.Queued, startedOnUtc: null, id));

        var closed = await repository.MarkStalledAsync(Now.AddMinutes(-15));

        Assert.Equal(0, closed);
        Assert.Equal(JobState.Queued, (await repository.GetAsync(id))!.State);
    }

    [Theory]
    [InlineData(JobState.Completed)]
    [InlineData(JobState.Failed)]
    [InlineData(JobState.Stalled)]
    public async Task Never_reopens_a_finished_job(JobState state)
    {
        var repository = new InMemoryJobRepository();
        var id = Guid.NewGuid();
        await repository.CreateAsync(Job(state, Now.AddHours(-5), id));

        var closed = await repository.MarkStalledAsync(Now.AddMinutes(-15));

        Assert.Equal(0, closed);
        Assert.Equal(state, (await repository.GetAsync(id))!.State);
    }

    [Fact]
    public async Task Closes_only_the_eligible_jobs_in_a_mixed_set()
    {
        var repository = new InMemoryJobRepository();
        await repository.CreateAsync(Job(JobState.Processing, Now.AddMinutes(-40)));  // eligible
        await repository.CreateAsync(Job(JobState.Processing, Now.AddMinutes(-30)));  // eligible
        await repository.CreateAsync(Job(JobState.Processing, Now.AddSeconds(-5)));   // too new
        await repository.CreateAsync(Job(JobState.Queued, null));                     // not started
        await repository.CreateAsync(Job(JobState.Completed, Now.AddHours(-3)));      // finished

        var closed = await repository.MarkStalledAsync(Now.AddMinutes(-15));

        Assert.Equal(2, closed);
    }
}
