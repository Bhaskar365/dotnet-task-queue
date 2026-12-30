using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using TaskQueue.Api.Contracts;
using TaskQueue.Api.Documents;
using TaskQueue.Api.Jobs;

namespace TaskQueue.Api.Tests;

/// <summary>
/// The work item's lifecycle, which used to be written out twice - once in the API
/// controller and once in the Blazor form. Both copies were identical, so nothing
/// looked wrong, right up until one of them gained a step the other did not.
///
/// One implementation, one set of tests.
/// </summary>
public sealed class ReportJobRunnerTests
{
    private readonly InMemoryJobRepository _jobs = new();
    private readonly Mock<IDocumentGenerator> _generator = new();

    private sealed class StubSelector : IDocumentGeneratorSelector
    {
        private readonly IDocumentGenerator _generator;
        public StubSelector(IDocumentGenerator generator) => _generator = generator;
        public IDocumentGenerator For(OutputFormat format) => _generator;
    }

    private ReportJobRunner CreateRunner()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IJobRepository>(_jobs);
        services.AddSingleton<IDocumentGeneratorSelector>(new StubSelector(_generator.Object));

        return new ReportJobRunner(
            services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
            TimeProvider.System,
            NullLogger<ReportJobRunner>.Instance);
    }

    private static ReportRequest Request() => new()
    {
        ReportName = "Quarterly Sales",
        RequestedBy = "tester",
        RowsPerSection = 5,
        Sections = ["North", "South"]
    };

    private async Task<Guid> QueuedJobAsync()
    {
        var id = Guid.NewGuid();

        await _jobs.CreateAsync(new JobRecord
        {
            JobId = id,
            ReportName = "Quarterly Sales",
            RequestedBy = "tester",
            State = JobState.Queued,
            CreatedOnUtc = DateTime.UtcNow
        });

        return id;
    }

    [Fact]
    public async Task A_successful_run_records_processing_then_completed()
    {
        var id = await QueuedJobAsync();

        _generator
            .Setup(g => g.GenerateAsync(It.IsAny<ReportRequest>(), It.IsAny<Guid>(), It.IsAny<IJobProgress?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("C:\\out\\report.xlsx");

        await CreateRunner().RunAsync(id, Request(), CancellationToken.None);

        var job = await _jobs.GetAsync(id);

        Assert.Equal(JobState.Completed, job!.State);
        Assert.Equal("C:\\out\\report.xlsx", job.OutputPath);
        Assert.NotNull(job.StartedOnUtc);
        Assert.NotNull(job.CompletedOnUtc);
    }

    [Fact]
    public async Task A_failure_is_recorded_and_rethrown()
    {
        var id = await QueuedJobAsync();

        _generator
            .Setup(g => g.GenerateAsync(It.IsAny<ReportRequest>(), It.IsAny<Guid>(), It.IsAny<IJobProgress?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("data source timed out"));

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => CreateRunner().RunAsync(id, Request(), CancellationToken.None));

        var job = await _jobs.GetAsync(id);

        Assert.Equal(JobState.Failed, job!.State);
        Assert.Equal("data source timed out", job.Error);
    }

    /// <summary>
    /// The generator must be handed something it can report through. Passing null
    /// would make every generator fall back to discarding progress, and the
    /// dashboard would show a stage-less Processing row forever.
    /// </summary>
    [Fact]
    public async Task The_generator_is_given_a_progress_sink()
    {
        var id = await QueuedJobAsync();
        IJobProgress? captured = null;

        _generator
            .Setup(g => g.GenerateAsync(It.IsAny<ReportRequest>(), It.IsAny<Guid>(), It.IsAny<IJobProgress?>(), It.IsAny<CancellationToken>()))
            .Callback<ReportRequest, Guid, IJobProgress?, CancellationToken>((_, _, p, _) => captured = p)
            .ReturnsAsync("C:\\out\\report.xlsx");

        await CreateRunner().RunAsync(id, Request(), CancellationToken.None);

        Assert.NotNull(captured);
        Assert.IsType<RepositoryJobProgress>(captured);
    }

    /// <summary>
    /// Progress written by the generator must reach the store the dashboard reads,
    /// not a sink that quietly drops it.
    /// </summary>
    [Fact]
    public async Task Reported_progress_reaches_the_job_store()
    {
        var id = await QueuedJobAsync();

        _generator
            .Setup(g => g.GenerateAsync(It.IsAny<ReportRequest>(), It.IsAny<Guid>(), It.IsAny<IJobProgress?>(), It.IsAny<CancellationToken>()))
            .Returns(async (ReportRequest _, Guid _, IJobProgress? progress, CancellationToken token) =>
            {
                await progress!.ReportAsync("Section 1 of 2: North", token);

                var midway = await _jobs.GetAsync(id, token);
                Assert.Equal("Section 1 of 2: North", midway!.Progress);

                return "C:\\out\\report.xlsx";
            });

        await CreateRunner().RunAsync(id, Request(), CancellationToken.None);
    }

    /// <summary>
    /// Cancellation is shutdown, not a fault. The job is left Processing for the
    /// stalled-job monitor to close out, rather than recorded as a failure the
    /// requester did not cause.
    /// </summary>
    [Fact]
    public async Task Cancellation_is_not_recorded_as_a_failure()
    {
        var id = await QueuedJobAsync();

        _generator
            .Setup(g => g.GenerateAsync(It.IsAny<ReportRequest>(), It.IsAny<Guid>(), It.IsAny<IJobProgress?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new OperationCanceledException());

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => CreateRunner().RunAsync(id, Request(), CancellationToken.None));

        var job = await _jobs.GetAsync(id);

        Assert.Equal(JobState.Processing, job!.State);
        Assert.Null(job.Error);
    }
}
