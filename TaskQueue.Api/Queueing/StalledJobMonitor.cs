using Microsoft.Extensions.Options;
using TaskQueue.Api.Jobs;

namespace TaskQueue.Api.Queueing;

public sealed class StalledJobMonitorOptions
{
    /// <summary>How often to sweep.</summary>
    public TimeSpan SweepInterval { get; set; } = TimeSpan.FromMinutes(3);

    /// <summary>
    /// A job processing for longer than this is presumed dead.
    /// Must exceed the slowest legitimate report or healthy work gets killed.
    /// </summary>
    public TimeSpan StalledAfter { get; set; } = TimeSpan.FromMinutes(15);
}

/// <summary>
/// Closes out jobs that entered Processing and stopped reporting.
///
/// Without this, a worker killed mid-generation leaves a row in Processing for
/// ever: the dashboard shows work in flight that no longer exists and the user
/// waits on nothing.
///
/// WHY THE QUERY LIVES IN THE REPOSITORY
/// -------------------------------------
/// An earlier version of this ran raw SQL inline, which made it impossible to
/// test without a database, and it shipped with this bug:
///
///     WHERE State = 'Processing' OR State = 'Failed'
///       AND CompletedOn IS NULL
///       AND DATEDIFF(MINUTE, CreatedOn, GETUTCDATE()) >= 5
///
/// AND binds tighter than OR, so SQL read it as:
///
///     WHERE State = 'Processing'
///        OR (State = 'Failed' AND CompletedOn IS NULL AND DATEDIFF(...) >= 5)
///
/// Every row in Processing was failed regardless of age - a job that started ten
/// seconds ago was killed on the next sweep. The age guard never applied to the
/// state it was written for, and nobody noticed because nothing tested it.
///
/// Behind IStalledJobSweeper the rule is a unit test:
/// StalledJobMonitorTests.Does_not_fail_a_job_that_started_recently.
/// </summary>
public sealed class StalledJobMonitor : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IOptions<StalledJobMonitorOptions> _options;
    private readonly TimeProvider _clock;
    private readonly ILogger<StalledJobMonitor> _logger;

    public StalledJobMonitor(
        IServiceScopeFactory scopeFactory,
        IOptions<StalledJobMonitorOptions> options,
        TimeProvider clock,
        ILogger<StalledJobMonitor> logger)
    {
        _scopeFactory = scopeFactory;
        _options = options;
        _clock = clock;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var o = _options.Value;
        _logger.LogInformation(
            "Stalled-job monitor started: sweeping every {Interval}, threshold {Threshold}",
            o.SweepInterval, o.StalledAfter);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(o.SweepInterval, _clock, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;   // shutdown
            }

            try
            {
                // A new scope per sweep. The monitor is a singleton and the
                // repository is scoped, so resolving it once in the constructor
                // would hold a connection open for the process lifetime.
                using var scope = _scopeFactory.CreateScope();
                var repository = scope.ServiceProvider.GetRequiredService<IJobRepository>();

                var cutoff = _clock.GetUtcNow().UtcDateTime - o.StalledAfter;
                var closed = await repository.MarkStalledAsync(cutoff, stoppingToken).ConfigureAwait(false);

                if (closed > 0)
                {
                    _logger.LogWarning("Closed {Count} stalled job(s) older than {Cutoff:u}", closed, cutoff);
                }
            }
            catch (Exception ex)
            {
                // A failed sweep must not kill the monitor, or the first
                // transient database blip disables stall detection permanently.
                _logger.LogError(ex, "Stalled-job sweep failed; will retry next interval");
            }
        }

        _logger.LogInformation("Stalled-job monitor stopped");
    }
}
