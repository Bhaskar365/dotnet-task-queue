using System.Data;
using Microsoft.Data.SqlClient;
using TaskQueue.Api.Contracts;

namespace TaskQueue.Api.Jobs;

/// <summary>
/// SQL Server implementation. Enabled by setting a connection string; see README.
///
/// Parameterised throughout. Job ids are generated server-side so interpolation
/// would be safe here in practice, but a repository that interpolates anywhere
/// teaches the next person reading it the wrong habit.
/// </summary>
public sealed class SqlJobRepository : IJobRepository
{
    private readonly string _connectionString;

    public SqlJobRepository(string connectionString)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new ArgumentException("A connection string is required.", nameof(connectionString));
        }

        _connectionString = connectionString;
    }

    public async Task CreateAsync(JobRecord job, CancellationToken cancellationToken = default)
    {
        const string sql = """
            INSERT INTO dbo.JobLog (JobId, ReportName, RequestedBy, State, CreatedOnUtc)
            VALUES (@JobId, @ReportName, @RequestedBy, @State, @CreatedOnUtc);
            """;

        await using var connection = new SqlConnection(_connectionString);
        await using var command = new SqlCommand(sql, connection);

        command.Parameters.Add("@JobId", SqlDbType.UniqueIdentifier).Value = job.JobId;
        command.Parameters.Add("@ReportName", SqlDbType.NVarChar, 80).Value = job.ReportName;
        command.Parameters.Add("@RequestedBy", SqlDbType.NVarChar, 60).Value = job.RequestedBy;
        command.Parameters.Add("@State", SqlDbType.NVarChar, 20).Value = job.State.ToString();
        command.Parameters.Add("@CreatedOnUtc", SqlDbType.DateTime2).Value = job.CreatedOnUtc;

        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public Task MarkProcessingAsync(Guid jobId, DateTime startedOnUtc, CancellationToken cancellationToken = default)
        => ExecuteAsync(
            """
            UPDATE dbo.JobLog
               SET State = 'Processing', StartedOnUtc = @StartedOnUtc
             WHERE JobId = @JobId;
            """,
            cancellationToken,
            ("@JobId", SqlDbType.UniqueIdentifier, (object)jobId),
            ("@StartedOnUtc", SqlDbType.DateTime2, startedOnUtc));

    /// <summary>
    /// Record the current stage. Scoped to Processing rows deliberately: without
    /// that clause a progress write arriving just after completion would resurrect
    /// a stale stage onto a finished job.
    /// </summary>
    public Task ReportProgressAsync(Guid jobId, string stage, CancellationToken cancellationToken = default)
        => ExecuteAsync(
            """
            UPDATE dbo.JobLog
               SET Progress = @Progress
             WHERE JobId = @JobId
               AND State = 'Processing';
            """,
            cancellationToken,
            ("@JobId", SqlDbType.UniqueIdentifier, (object)jobId),
            ("@Progress", SqlDbType.NVarChar, Truncate(stage, 200)));

    public Task MarkCompletedAsync(Guid jobId, DateTime completedOnUtc, string outputPath, CancellationToken cancellationToken = default)
        => ExecuteAsync(
            """
            UPDATE dbo.JobLog
               SET State = 'Completed', CompletedOnUtc = @CompletedOnUtc, OutputPath = @OutputPath,
                   Progress = NULL
             WHERE JobId = @JobId;
            """,
            cancellationToken,
            ("@JobId", SqlDbType.UniqueIdentifier, (object)jobId),
            ("@CompletedOnUtc", SqlDbType.DateTime2, completedOnUtc),
            ("@OutputPath", SqlDbType.NVarChar, outputPath));

    public Task MarkFailedAsync(Guid jobId, DateTime completedOnUtc, string error, CancellationToken cancellationToken = default)
        => ExecuteAsync(
            """
            UPDATE dbo.JobLog
               SET State = 'Failed', CompletedOnUtc = @CompletedOnUtc, Error = @Error
             WHERE JobId = @JobId;
            """,
            cancellationToken,
            ("@JobId", SqlDbType.UniqueIdentifier, (object)jobId),
            ("@CompletedOnUtc", SqlDbType.DateTime2, completedOnUtc),
            ("@Error", SqlDbType.NVarChar, Truncate(error, 1000)));

    /// <summary>
    /// Note the parentheses around the state check, and that the age is measured
    /// from StartedOnUtc rather than CreatedOnUtc.
    ///
    /// Written flat, this clause reads as "every Processing row, plus old Failed
    /// rows", because AND binds tighter than OR. That bug shipped once and failed
    /// jobs that had started seconds earlier. See StalledJobMonitor for the
    /// details and StalledJobMonitorTests for the test that pins it.
    /// </summary>
    public async Task<int> MarkStalledAsync(DateTime startedBeforeUtc, CancellationToken cancellationToken = default)
    {
        const string sql = """
            UPDATE dbo.JobLog
               SET State          = 'Stalled',
                   CompletedOnUtc = @Now,
                   Error          = 'Still Processing past the stall threshold; closed out by the stalled-job monitor.'
             WHERE State = 'Processing'
               AND StartedOnUtc IS NOT NULL
               AND StartedOnUtc < @StartedBeforeUtc;
            """;

        await using var connection = new SqlConnection(_connectionString);
        await using var command = new SqlCommand(sql, connection);

        command.Parameters.Add("@StartedBeforeUtc", SqlDbType.DateTime2).Value = startedBeforeUtc;
        command.Parameters.Add("@Now", SqlDbType.DateTime2).Value = DateTime.UtcNow;

        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<JobRecord?> GetAsync(Guid jobId, CancellationToken cancellationToken = default)
    {
        const string sql = """
            SELECT JobId, ReportName, RequestedBy, State, CreatedOnUtc,
                   StartedOnUtc, CompletedOnUtc, OutputPath, Error, Progress
              FROM dbo.JobLog
             WHERE JobId = @JobId;
            """;

        await using var connection = new SqlConnection(_connectionString);
        await using var command = new SqlCommand(sql, connection);
        command.Parameters.Add("@JobId", SqlDbType.UniqueIdentifier).Value = jobId;

        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? Map(reader) : null;
    }

    public async Task<IReadOnlyList<JobRecord>> ListAsync(int limit = 100, CancellationToken cancellationToken = default)
    {
        const string sql = """
            SELECT TOP (@Limit)
                   JobId, ReportName, RequestedBy, State, CreatedOnUtc,
                   StartedOnUtc, CompletedOnUtc, OutputPath, Error, Progress
              FROM dbo.JobLog
             ORDER BY CreatedOnUtc DESC;
            """;

        await using var connection = new SqlConnection(_connectionString);
        await using var command = new SqlCommand(sql, connection);
        command.Parameters.Add("@Limit", SqlDbType.Int).Value = limit;

        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

        var results = new List<JobRecord>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            results.Add(Map(reader));
        }

        return results;
    }

    private async Task ExecuteAsync(
        string sql,
        CancellationToken cancellationToken,
        params (string Name, SqlDbType Type, object Value)[] parameters)
    {
        await using var connection = new SqlConnection(_connectionString);
        await using var command = new SqlCommand(sql, connection);

        foreach (var (name, type, value) in parameters)
        {
            command.Parameters.Add(name, type).Value = value;
        }

        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static JobRecord Map(SqlDataReader r) => new()
    {
        JobId = r.GetGuid(0),
        ReportName = r.GetString(1),
        RequestedBy = r.GetString(2),
        State = Enum.Parse<JobState>(r.GetString(3)),
        CreatedOnUtc = r.GetDateTime(4),
        StartedOnUtc = r.IsDBNull(5) ? null : r.GetDateTime(5),
        CompletedOnUtc = r.IsDBNull(6) ? null : r.GetDateTime(6),
        OutputPath = r.IsDBNull(7) ? null : r.GetString(7),
        Error = r.IsDBNull(8) ? null : r.GetString(8),
        Progress = r.IsDBNull(9) ? null : r.GetString(9)
    };

    private static string Truncate(string value, int max)
        => value.Length <= max ? value : value[..max];
}
