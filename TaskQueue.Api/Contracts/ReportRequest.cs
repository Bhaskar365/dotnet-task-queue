using System.ComponentModel.DataAnnotations;

namespace TaskQueue.Api.Contracts;

/// <summary>
/// A request to generate one spreadsheet containing one worksheet per section.
///
/// Generation is slow in proportion to the number of sections, which is the whole
/// reason this does not happen inside the HTTP request.
/// </summary>
public sealed record ReportRequest
{
    /// <summary>Free-text label used in the file name and the job log.</summary>
    [Required, StringLength(80, MinimumLength = 3)]
    public string ReportName { get; init; } = string.Empty;

    /// <summary>One worksheet is produced per section, in the order given.</summary>
    [Required, MinLength(1)]
    public IReadOnlyList<string> Sections { get; init; } = Array.Empty<string>();

    /// <summary>Rows of synthetic data to write into every section.</summary>
    [Range(1, 50_000)]
    public int RowsPerSection { get; init; } = 500;

    /// <summary>Which document to produce. Defaults to a spreadsheet.</summary>
    public OutputFormat Format { get; init; } = OutputFormat.Spreadsheet;

    /// <summary>Who asked for it. Attributed in the job log.</summary>
    [Required, StringLength(60)]
    public string RequestedBy { get; init; } = string.Empty;
}
