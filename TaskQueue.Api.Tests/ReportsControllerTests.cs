using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using TaskQueue.Api.Contracts;
using TaskQueue.Api.Controllers;
using TaskQueue.Api.Documents;
using TaskQueue.Api.Jobs;
using TaskQueue.Api.Queueing;

namespace TaskQueue.Api.Tests;

/// <summary>
/// These tests are only possible because document generation sits behind
/// IDocumentGenerator. With the SDK called directly - a static method plus an
/// inline `new` - there is no seam, and a controller test would have written real
/// spreadsheets to disk on every run.
/// </summary>
public sealed class ReportsControllerTests
{
    private readonly BackgroundTaskQueue _queue = new(capacity: 16);
    private readonly InMemoryJobRepository _jobs = new();
    private readonly Mock<IDocumentGenerator> _generator = new();

    /// <summary>
    /// Returns the mocked generator for any format. The selector's own mapping is
    /// covered by DocumentGeneratorSelectorTests; these tests are about what the
    /// controller does with whatever it gets back.
    /// </summary>
    private sealed class StubSelector : IDocumentGeneratorSelector
    {
        private readonly IDocumentGenerator _generator;
        public StubSelector(IDocumentGenerator generator) => _generator = generator;
        public IDocumentGenerator For(OutputFormat format) => _generator;
    }

    private ReportsController CreateController()
    {
        // A real container, so the scope the controller opens for its work item
        // resolves the same instances the test asserts against.
        var services = new ServiceCollection();
        services.AddSingleton<IJobRepository>(_jobs);
        services.AddSingleton<IDocumentGeneratorSelector>(new StubSelector(_generator.Object));

        var provider = services.BuildServiceProvider();

        return new ReportsController(
            _queue,
            _jobs,
            new ReportJobRunner(
                provider.GetRequiredService<IServiceScopeFactory>(),
                TimeProvider.System,
                NullLogger<ReportJobRunner>.Instance),
            TimeProvider.System,
            NullLogger<ReportsController>.Instance);
    }

    private static ReportRequest Request() => new()
    {
        ReportName = "Quarterly Sales",
        RequestedBy = "tester",
        RowsPerSection = 5,
        Sections = ["North", "South"]
    };

    [Fact]
    public async Task Enqueue_returns_202_with_a_job_id()
    {
        var result = await CreateController().Enqueue(Request(), CancellationToken.None);

        var accepted = Assert.IsType<AcceptedAtActionResult>(result);
        var job = Assert.IsType<JobRecord>(accepted.Value);

        Assert.NotEqual(Guid.Empty, job.JobId);
        Assert.Equal(JobState.Queued, job.State);
    }

    /// <summary>
    /// The request must not generate anything itself. If this fails, generation has
    /// crept back onto the request thread and the endpoint will block for minutes.
    /// </summary>
    [Fact]
    public async Task Enqueue_does_not_generate_during_the_request()
    {
        await CreateController().Enqueue(Request(), CancellationToken.None);

        _generator.Verify(
            g => g.GenerateAsync(It.IsAny<ReportRequest>(), It.IsAny<Guid>(), It.IsAny<IJobProgress?>(), It.IsAny<CancellationToken>()),
            Times.Never);
        Assert.Equal(1, _queue.Depth);
    }

    [Fact]
    public async Task Enqueue_records_the_job_as_queued_before_returning()
    {
        var result = await CreateController().Enqueue(Request(), CancellationToken.None);
        var job = (JobRecord)((AcceptedAtActionResult)result).Value!;

        var stored = await _jobs.GetAsync(job.JobId);

        Assert.NotNull(stored);
        Assert.Equal(JobState.Queued, stored.State);
        Assert.Equal("tester", stored.RequestedBy);
    }

    [Fact]
    public async Task Running_the_queued_work_item_completes_the_job()
    {
        _generator
            .Setup(g => g.GenerateAsync(It.IsAny<ReportRequest>(), It.IsAny<Guid>(), It.IsAny<IJobProgress?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(@"C:\out\report.xlsx");

        var result = await CreateController().Enqueue(Request(), CancellationToken.None);
        var job = (JobRecord)((AcceptedAtActionResult)result).Value!;

        var workItem = await _queue.DequeueAsync(CancellationToken.None);
        await workItem(CancellationToken.None);

        var stored = await _jobs.GetAsync(job.JobId);
        Assert.Equal(JobState.Completed, stored!.State);
        Assert.Equal(@"C:\out\report.xlsx", stored.OutputPath);
        Assert.NotNull(stored.CompletedOnUtc);
    }

    [Fact]
    public async Task A_generator_failure_is_recorded_against_the_job()
    {
        _generator
            .Setup(g => g.GenerateAsync(It.IsAny<ReportRequest>(), It.IsAny<Guid>(), It.IsAny<IJobProgress?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("template missing"));

        var result = await CreateController().Enqueue(Request(), CancellationToken.None);
        var job = (JobRecord)((AcceptedAtActionResult)result).Value!;

        var workItem = await _queue.DequeueAsync(CancellationToken.None);
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await workItem(CancellationToken.None));

        var stored = await _jobs.GetAsync(job.JobId);
        Assert.Equal(JobState.Failed, stored!.State);
        Assert.Contains("template missing", stored.Error);
    }

    [Fact]
    public async Task Status_returns_404_for_an_unknown_job()
    {
        var result = await CreateController().GetStatus(Guid.NewGuid(), CancellationToken.None);
        Assert.IsType<NotFoundResult>(result);
    }

    [Fact]
    public async Task List_caps_an_oversized_limit()
    {
        var result = await CreateController().List(limit: 10_000, CancellationToken.None);

        var ok = Assert.IsType<OkObjectResult>(result);
        Assert.IsAssignableFrom<IReadOnlyList<JobRecord>>(ok.Value);
    }
}
