using System.Data;
using Microsoft.Data.SqlClient;

namespace TaskQueue.Api.Data;

/// <summary>
/// Reads section data from SQL Server. Used when a Reporting connection string is
/// configured; otherwise the synthetic source runs.
///
/// Columns are read from the result set rather than hard-coded, so changing the
/// query does not require changing the document writer. That indirection is the
/// whole point: the writer handles any shape of tabular data.
/// </summary>
public sealed class SqlReportDataSource : IReportDataSource
{
    // Section is a parameter, never interpolated. It arrives from an HTTP request
    // body, so it is untrusted by definition.
    private const string Sql = """
        SELECT TOP (@Rows) Period, Region, Units, Revenue, Margin
          FROM dbo.SalesFact
         WHERE Section = @Section
         ORDER BY Period;
        """;

    private readonly string _connectionString;

    public SqlReportDataSource(string connectionString)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new ArgumentException("A connection string is required.", nameof(connectionString));
        }

        _connectionString = connectionString;
    }

    public async Task<ReportDataSet> GetSectionAsync(
        string section,
        int rows,
        CancellationToken cancellationToken = default)
    {
        await using var connection = new SqlConnection(_connectionString);
        await using var command = new SqlCommand(Sql, connection);

        command.Parameters.Add("@Section", SqlDbType.NVarChar, 80).Value = section;
        command.Parameters.Add("@Rows", SqlDbType.Int).Value = rows;

        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

        var columns = Enumerable.Range(0, reader.FieldCount)
            .Select(reader.GetName)
            .ToList();

        var data = new List<IReadOnlyList<object?>>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var row = new object?[reader.FieldCount];
            for (var i = 0; i < reader.FieldCount; i++)
            {
                row[i] = reader.IsDBNull(i) ? null : reader.GetValue(i);
            }

            data.Add(row);
        }

        return new ReportDataSet(columns, data);
    }
}
