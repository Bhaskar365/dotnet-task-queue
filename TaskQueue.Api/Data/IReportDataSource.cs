namespace TaskQueue.Api.Data;

/// <summary>
/// One section's worth of tabular data, column names included.
///
/// Deliberately untyped. The document writer does not need to know what the
/// columns mean, and a strongly typed row per report variant is exactly what
/// produced a class per study type in the system this is modelled on.
/// </summary>
public sealed record ReportDataSet(
    IReadOnlyList<string> Columns,
    IReadOnlyList<IReadOnlyList<object?>> Rows);

/// <summary>
/// Where report rows come from.
///
/// Separate from <c>IDocumentGenerator</c> on purpose: one answers "what data",
/// the other "what file". Collapsing them is what makes a generator impossible to
/// reuse, because every new data shape then needs a new generation method.
/// </summary>
public interface IReportDataSource
{
    Task<ReportDataSet> GetSectionAsync(string section, int rows, CancellationToken cancellationToken = default);
}
