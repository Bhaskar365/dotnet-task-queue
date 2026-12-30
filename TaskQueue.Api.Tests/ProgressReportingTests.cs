using System.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TaskQueue.Api.Charts;
using TaskQueue.Api.Contracts;
using TaskQueue.Api.Data;
using TaskQueue.Api.Documents;
using TaskQueue.Api.Jobs;
using TaskQueue.Api.Presentations;

namespace TaskQueue.Api.Tests;

/// <summary>
/// Progress reporting and the configurable pause that makes it observable.
///
/// A job that takes minutes and reports nothing is indistinguishable from one that
/// has hung, which is the whole reason the stalled-job monitor has to guess from
/// elapsed time. Reporting the stage turns that guess into information.
/// </summary>
public sealed class ProgressReportingTests : IDisposable
{
    private readonly string _output = Path.Combine(
        Path.GetTempPath(), "taskqueue-progress", Guid.NewGuid().ToString("N"));

    private sealed class RecordingProgress : IJobProgress
    {
        public List<string> Stages { get; } = [];

        public Task ReportAsync(string stage, CancellationToken cancellationToken = default)
        {
            Stages.Add(stage);
            return Task.CompletedTask;
        }
    }

    private SpreadsheetGenerator CreateSpreadsheetGenerator(TimeSpan pace = default) => new(
        new SyntheticReportDataSource(),
        Options.Create(new DocumentOptions { OutputDirectory = _output, SimulatedWorkPerSection = pace }),
        NullLogger<SpreadsheetGenerator>.Instance);

    private PresentationGenerator CreatePresentationGenerator(TimeSpan pace = default) => new(
        new GeneratedTemplateSource(
            Options.Create(new TemplateOptions { WorkingDirectory = Path.Combine(_output, "templates") }),
            NullLogger<GeneratedTemplateSource>.Instance),
        new SyntheticReportDataSource(),
        new DeckMerger(NullLogger<DeckMerger>.Instance),
        new BarChartBuilder(NullLogger<BarChartBuilder>.Instance),
        Options.Create(new DocumentOptions { OutputDirectory = _output, SimulatedWorkPerSection = pace }),
        NullLogger<PresentationGenerator>.Instance);

    private static ReportRequest Request(OutputFormat format, params string[] sections) => new()
    {
        ReportName = "Progress",
        RequestedBy = "tester",
        RowsPerSection = 5,
        Format = format,
        Sections = sections
    };

    [Fact]
    public async Task The_spreadsheet_generator_reports_every_section()
    {
        var progress = new RecordingProgress();

        await CreateSpreadsheetGenerator().GenerateAsync(
            Request(OutputFormat.Spreadsheet, "North", "South", "East"), Guid.NewGuid(), progress);

        Assert.Equal(
            ["Section 1 of 3: North", "Section 2 of 3: South", "Section 3 of 3: East"],
            progress.Stages);
    }

    [Fact]
    public async Task The_presentation_generator_reports_every_section_and_the_merge()
    {
        var progress = new RecordingProgress();

        await CreatePresentationGenerator().GenerateAsync(
            Request(OutputFormat.Presentation, "North", "South"), Guid.NewGuid(), progress);

        // The merge is a distinct phase and can be the slow one on a large deck, so
        // it gets its own report rather than leaving the last section on screen.
        Assert.Equal(
            ["Section 1 of 2: North", "Section 2 of 2: South", "Merging sections"],
            progress.Stages);
    }

    /// <summary>
    /// Generators are called without progress in most tests and by anything that
    /// has no job behind it, so the parameter has to be genuinely optional.
    /// </summary>
    [Fact]
    public async Task Generating_without_progress_is_allowed()
    {
        var path = await CreateSpreadsheetGenerator().GenerateAsync(
            Request(OutputFormat.Spreadsheet, "North"), Guid.NewGuid());

        Assert.True(File.Exists(path));
    }

    [Fact]
    public void No_pause_is_configured_by_default()
    {
        Assert.Equal(TimeSpan.Zero, new DocumentOptions().SimulatedWorkPerSection);
    }

    [Fact]
    public async Task A_configured_pause_is_applied_per_section()
    {
        var pace = TimeSpan.FromMilliseconds(120);
        var stopwatch = Stopwatch.StartNew();

        await CreateSpreadsheetGenerator(pace).GenerateAsync(
            Request(OutputFormat.Spreadsheet, "North", "South"), Guid.NewGuid());

        stopwatch.Stop();

        // Two sections, so two pauses. Asserted below the nominal total because
        // timer resolution can fire a wait marginally early.
        Assert.True(
            stopwatch.ElapsedMilliseconds >= 180,
            $"Expected at least ~240ms of pausing, took {stopwatch.ElapsedMilliseconds}ms");
    }

    /// <summary>
    /// The pause must be a cancellable wait, not a blocking sleep. A Thread.Sleep
    /// here would hold the worker thread and make the queue ignore shutdown for as
    /// long as the configured delay.
    /// </summary>
    [Fact]
    public async Task A_configured_pause_does_not_delay_shutdown()
    {
        using var cts = new CancellationTokenSource();
        var generator = CreateSpreadsheetGenerator(TimeSpan.FromSeconds(30));

        cts.CancelAfter(TimeSpan.FromMilliseconds(100));

        var stopwatch = Stopwatch.StartNew();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            async () => await generator.GenerateAsync(
                Request(OutputFormat.Spreadsheet, "North", "South"),
                Guid.NewGuid(),
                cancellationToken: cts.Token));

        stopwatch.Stop();

        Assert.True(
            stopwatch.Elapsed < TimeSpan.FromSeconds(5),
            $"Cancellation waited {stopwatch.Elapsed} for a 30s pause");
    }

    public void Dispose()
    {
        if (Directory.Exists(_output))
        {
            Directory.Delete(_output, recursive: true);
        }
    }
}

/// <summary>
/// How progress is persisted, which decides what the dashboard can show.
/// </summary>
public sealed class JobProgressPersistenceTests
{
    private static JobRecord Queued(Guid id) => new()
    {
        JobId = id,
        ReportName = "Progress",
        RequestedBy = "tester",
        State = JobState.Queued,
        CreatedOnUtc = DateTime.UtcNow
    };

    [Fact]
    public async Task Progress_is_readable_after_it_is_reported()
    {
        var repository = new InMemoryJobRepository();
        var id = Guid.NewGuid();

        await repository.CreateAsync(Queued(id));
        await repository.MarkProcessingAsync(id, DateTime.UtcNow);
        await repository.ReportProgressAsync(id, "Section 2 of 5: South");

        var job = await repository.GetAsync(id);

        Assert.Equal("Section 2 of 5: South", job!.Progress);
    }

    /// <summary>
    /// A completed job showing "Section 2 of 5" reads as though it stopped there.
    /// </summary>
    [Fact]
    public async Task Completion_clears_the_stage()
    {
        var repository = new InMemoryJobRepository();
        var id = Guid.NewGuid();

        await repository.CreateAsync(Queued(id));
        await repository.MarkProcessingAsync(id, DateTime.UtcNow);
        await repository.ReportProgressAsync(id, "Section 2 of 5: South");
        await repository.MarkCompletedAsync(id, DateTime.UtcNow, "out.xlsx");

        var job = await repository.GetAsync(id);

        Assert.Null(job!.Progress);
        Assert.Equal(JobState.Completed, job.State);
    }

    /// <summary>
    /// On a failure the opposite applies: the stage reached is the most useful
    /// thing on the record, because it says which section broke.
    /// </summary>
    [Fact]
    public async Task Failure_keeps_the_stage_it_reached()
    {
        var repository = new InMemoryJobRepository();
        var id = Guid.NewGuid();

        await repository.CreateAsync(Queued(id));
        await repository.MarkProcessingAsync(id, DateTime.UtcNow);
        await repository.ReportProgressAsync(id, "Section 3 of 5: East");
        await repository.MarkFailedAsync(id, DateTime.UtcNow, "data source timed out");

        var job = await repository.GetAsync(id);

        Assert.Equal("Section 3 of 5: East", job!.Progress);
        Assert.Equal(JobState.Failed, job.State);
    }
}
