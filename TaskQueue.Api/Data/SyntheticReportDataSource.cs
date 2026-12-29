using System.Globalization;

namespace TaskQueue.Api.Data;

/// <summary>
/// Default data source, so the service runs with no database.
///
/// Deterministic: the same section name always produces the same rows, so a test
/// can assert on content without tolerating randomness, and two runs of the same
/// request produce identical files.
/// </summary>
public sealed class SyntheticReportDataSource : IReportDataSource
{
    private static readonly string[] ColumnNames = ["Period", "Region", "Units", "Revenue", "Margin"];
    private static readonly string[] Regions = ["North", "South", "East", "West", "Central"];

    public Task<ReportDataSet> GetSectionAsync(
        string section,
        int rows,
        CancellationToken cancellationToken = default)
    {
        var random = new Random(section.GetHashCode(StringComparison.Ordinal));
        var data = new List<IReadOnlyList<object?>>(rows);

        for (var r = 0; r < rows; r++)
        {
            var units = random.Next(50, 5_000);
            var revenue = Math.Round(units * (random.NextDouble() * 40 + 10), 2);
            var margin = Math.Round(random.NextDouble() * 0.4 + 0.05, 4);

            data.Add([
                string.Create(CultureInfo.InvariantCulture, $"2026-{(r % 12) + 1:D2}"),
                Regions[r % Regions.Length],
                units,
                revenue,
                margin
            ]);
        }

        return Task.FromResult(new ReportDataSet(ColumnNames, data));
    }
}
