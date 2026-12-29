using System.Globalization;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Spreadsheet;
using Microsoft.Extensions.Options;
using TaskQueue.Api.Contracts;

namespace TaskQueue.Api.Documents;

public sealed class DocumentOptions
{
    /// <summary>Where generated workbooks are written.</summary>
    public string OutputDirectory { get; set; } = Path.Combine(Path.GetTempPath(), "taskqueue-reports");
}

/// <summary>
/// Writes an .xlsx with one worksheet per requested section, using the OpenXML SDK.
///
/// The SDK is used rather than Office Interop deliberately. Interop drives a real
/// Office installation over COM: it needs Office licensed on the server, is not
/// supported by Microsoft for server-side automation, is not thread-safe, and
/// leaks processes when a caller dies mid-document. OpenXML writes the file format
/// directly, so it has no Office dependency and no COM lifetime to manage.
/// </summary>
public sealed class SpreadsheetGenerator : IDocumentGenerator
{
    private static readonly string[] Columns = ["Period", "Region", "Units", "Revenue", "Margin"];
    private static readonly string[] Regions = ["North", "South", "East", "West", "Central"];

    private readonly DocumentOptions _options;
    private readonly ILogger<SpreadsheetGenerator> _logger;

    public SpreadsheetGenerator(IOptions<DocumentOptions> options, ILogger<SpreadsheetGenerator> logger)
    {
        _options = options.Value;
        _logger = logger;
    }

    public async Task<string> GenerateAsync(
        ReportRequest request,
        Guid jobId,
        CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(_options.OutputDirectory);

        var fileName = $"{Slug(request.ReportName)}-{jobId:N}.xlsx";
        var path = Path.Combine(_options.OutputDirectory, fileName);

        using (var document = SpreadsheetDocument.Create(path, SpreadsheetDocumentType.Workbook))
        {
            var workbookPart = document.AddWorkbookPart();
            workbookPart.Workbook = new Workbook();
            var sheets = workbookPart.Workbook.AppendChild(new Sheets());

            uint sheetId = 1;
            var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var section in request.Sections)
            {
                // Checked between sections rather than mid-write, so the file on
                // disk is never a half-written workbook.
                cancellationToken.ThrowIfCancellationRequested();

                var worksheetPart = workbookPart.AddNewPart<WorksheetPart>();
                worksheetPart.Worksheet = new Worksheet(BuildSheetData(section, request.RowsPerSection));

                sheets.Append(new Sheet
                {
                    Id = workbookPart.GetIdOfPart(worksheetPart),
                    SheetId = sheetId,
                    Name = UniqueSheetName(section, usedNames)
                });

                _logger.LogDebug("Job {JobId}: wrote section {Section} ({Rows} rows)",
                    jobId, section, request.RowsPerSection);

                sheetId++;

                // Stands in for the per-section cost of a real template pipeline -
                // opening a template, writing chart series, recalculating. Without
                // it the queue would look like theatre: nothing worth deferring.
                await Task.Delay(TimeSpan.FromMilliseconds(120), cancellationToken).ConfigureAwait(false);
            }

            workbookPart.Workbook.Save();
        }

        _logger.LogInformation("Job {JobId}: generated {Path} ({Sections} sections)",
            jobId, path, request.Sections.Count);

        return path;
    }

    private static SheetData BuildSheetData(string section, int rows)
    {
        var data = new SheetData();

        var header = new Row { RowIndex = 1 };
        for (var c = 0; c < Columns.Length; c++)
        {
            header.Append(TextCell(Reference(c, 1), Columns[c]));
        }
        data.Append(header);

        // Deterministic per section, so the same request produces the same file and
        // a test can assert on content without tolerating randomness.
        var random = new Random(section.GetHashCode(StringComparison.Ordinal));

        for (var r = 0; r < rows; r++)
        {
            var rowIndex = (uint)(r + 2);
            var row = new Row { RowIndex = rowIndex };

            var units = random.Next(50, 5_000);
            var revenue = Math.Round(units * (random.NextDouble() * 40 + 10), 2);
            var margin = Math.Round(random.NextDouble() * 0.4 + 0.05, 4);

            row.Append(TextCell(Reference(0, rowIndex), $"2026-{(r % 12) + 1:D2}"));
            row.Append(TextCell(Reference(1, rowIndex), Regions[r % Regions.Length]));
            row.Append(NumberCell(Reference(2, rowIndex), units));
            row.Append(NumberCell(Reference(3, rowIndex), revenue));
            row.Append(NumberCell(Reference(4, rowIndex), margin));

            data.Append(row);
        }

        return data;
    }

    private static Cell TextCell(string reference, string value) => new()
    {
        CellReference = reference,
        DataType = CellValues.InlineString,
        InlineString = new InlineString(new Text(value))
    };

    private static Cell NumberCell(string reference, double value) => new()
    {
        CellReference = reference,
        DataType = CellValues.Number,
        CellValue = new CellValue(value.ToString(CultureInfo.InvariantCulture))
    };

    /// <summary>Column index to A1 notation. Handles past column Z.</summary>
    private static string Reference(int columnIndex, uint rowIndex)
    {
        var name = string.Empty;
        var i = columnIndex;

        do
        {
            name = (char)('A' + (i % 26)) + name;
            i = (i / 26) - 1;
        }
        while (i >= 0);

        return name + rowIndex.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Excel rejects sheet names over 31 characters, containing : \ / ? * [ ],
    /// or duplicated within a workbook. A request can legitimately repeat a
    /// section name, so duplicates are suffixed rather than rejected.
    /// </summary>
    private static string UniqueSheetName(string requested, HashSet<string> used)
    {
        var cleaned = new string(requested
            .Select(ch => ":\\/?*[]".Contains(ch) ? '-' : ch)
            .ToArray())
            .Trim();

        if (cleaned.Length == 0)
        {
            cleaned = "Sheet";
        }

        if (cleaned.Length > 31)
        {
            cleaned = cleaned[..31];
        }

        var candidate = cleaned;
        var suffix = 2;

        while (!used.Add(candidate))
        {
            var tag = $"-{suffix++}";
            candidate = cleaned.Length + tag.Length > 31
                ? cleaned[..(31 - tag.Length)] + tag
                : cleaned + tag;
        }

        return candidate;
    }

    private static string Slug(string value)
    {
        var chars = value
            .Select(ch => char.IsLetterOrDigit(ch) ? char.ToLowerInvariant(ch) : '-')
            .ToArray();

        return new string(chars).Trim('-');
    }
}
