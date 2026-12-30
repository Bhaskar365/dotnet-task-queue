using System.Globalization;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Spreadsheet;
using Microsoft.Extensions.Options;
using TaskQueue.Api.Contracts;
using TaskQueue.Api.Data;
using TaskQueue.Api.Jobs;

namespace TaskQueue.Api.Documents;

public sealed class DocumentOptions
{
    /// <summary>Where generated workbooks are written.</summary>
    public string OutputDirectory { get; set; } = Path.Combine(Path.GetTempPath(), "taskqueue-reports");

    /// <summary>
    /// Artificial pause per section, to make the queue observable.
    ///
    /// DEFAULTS TO ZERO, AND SHOULD STAY THERE OUTSIDE A DEMO.
    /// Generating a few synthetic sections takes well under a second, so every job
    /// goes Queued -> Completed between two dashboard polls and the queue appears to
    /// do nothing. The system this mirrors took minutes per report, which is the
    /// whole reason the work is queued rather than done in the request.
    ///
    /// This makes the demo representative of that, rather than making it slow: with
    /// a delay configured you can watch depth build, a job sit in Processing with
    /// its stage updating, and backpressure engage when the channel fills.
    /// Development configuration sets it; production configuration must not.
    /// </summary>
    public TimeSpan SimulatedWorkPerSection { get; set; } = TimeSpan.Zero;
}

/// <summary>
/// Writes an .xlsx with one worksheet per requested section, using the OpenXML SDK.
///
/// Knows nothing about what the data means. It asks <see cref="IReportDataSource"/>
/// for a section and writes whatever columns come back, which is why a new report
/// shape needs a new query rather than a new generation method.
///
/// The SDK is used rather than Office Interop deliberately. Interop drives a real
/// Office installation over COM: it needs Office licensed on the server, is not
/// supported by Microsoft for server-side automation, is not thread-safe, and
/// leaks processes when a caller dies mid-document. OpenXML writes the file format
/// directly, so there is no Office dependency and no COM lifetime to manage.
/// </summary>
public sealed class SpreadsheetGenerator : IDocumentGenerator
{
    private readonly IReportDataSource _dataSource;
    private readonly DocumentOptions _options;
    private readonly ILogger<SpreadsheetGenerator> _logger;

    public SpreadsheetGenerator(
        IReportDataSource dataSource,
        IOptions<DocumentOptions> options,
        ILogger<SpreadsheetGenerator> logger)
    {
        _dataSource = dataSource;
        _options = options.Value;
        _logger = logger;
    }

    public async Task<string> GenerateAsync(
        ReportRequest request,
        Guid jobId,
        IJobProgress? progress = null,
        CancellationToken cancellationToken = default)
    {
        progress ??= NullJobProgress.Instance;

        Directory.CreateDirectory(_options.OutputDirectory);

        var path = Path.Combine(
            _options.OutputDirectory,
            $"{Slug(request.ReportName)}-{jobId:N}.xlsx");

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

                await PaceAsync(progress, section, (int)sheetId, request.Sections.Count, cancellationToken)
                    .ConfigureAwait(false);

                var dataSet = await _dataSource
                    .GetSectionAsync(section, request.RowsPerSection, cancellationToken)
                    .ConfigureAwait(false);

                var worksheetPart = workbookPart.AddNewPart<WorksheetPart>();
                worksheetPart.Worksheet = new Worksheet(BuildSheetData(dataSet));

                sheets.Append(new Sheet
                {
                    Id = workbookPart.GetIdOfPart(worksheetPart),
                    SheetId = sheetId,
                    Name = UniqueSheetName(section, usedNames)
                });

                _logger.LogDebug("Job {JobId}: wrote section {Section} ({Rows} rows)",
                    jobId, section, dataSet.Rows.Count);

                sheetId++;
            }

            workbookPart.Workbook.Save();
        }

        _logger.LogInformation("Job {JobId}: generated {Path} ({Sections} section(s))",
            jobId, path, request.Sections.Count);

        return path;
    }

    /// <summary>
    /// Announce the section about to be written, then pause if a simulated duration
    /// is configured.
    ///
    /// The delay is cancellable, so shutdown is not held up by it - a Thread.Sleep
    /// here would block the worker thread and make the whole queue unresponsive to
    /// a stop signal.
    /// </summary>
    private async Task PaceAsync(
        IJobProgress progress, string section, int index, int total, CancellationToken cancellationToken)
    {
        await progress.ReportAsync($"Section {index} of {total}: {section}", cancellationToken)
            .ConfigureAwait(false);

        if (_options.SimulatedWorkPerSection > TimeSpan.Zero)
        {
            await Task.Delay(_options.SimulatedWorkPerSection, cancellationToken).ConfigureAwait(false);
        }
    }

    private static SheetData BuildSheetData(ReportDataSet dataSet)
    {
        var data = new SheetData();

        var header = new Row { RowIndex = 1 };
        for (var c = 0; c < dataSet.Columns.Count; c++)
        {
            header.Append(TextCell(Reference(c, 1), dataSet.Columns[c]));
        }
        data.Append(header);

        for (var r = 0; r < dataSet.Rows.Count; r++)
        {
            var rowIndex = (uint)(r + 2);
            var row = new Row { RowIndex = rowIndex };
            var values = dataSet.Rows[r];

            for (var c = 0; c < values.Count; c++)
            {
                row.Append(ValueCell(Reference(c, rowIndex), values[c]));
            }

            data.Append(row);
        }

        return data;
    }

    /// <summary>
    /// Numbers are written as numbers so Excel can total them; everything else
    /// becomes an inline string. A number written as text is the commonest
    /// complaint about generated spreadsheets.
    /// </summary>
    private static Cell ValueCell(string reference, object? value) => value switch
    {
        null => TextCell(reference, string.Empty),
        int or long or short or byte or decimal or double or float
            => NumberCell(reference, Convert.ToDouble(value, CultureInfo.InvariantCulture)),
        DateTime dt => TextCell(reference, dt.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
        bool b => TextCell(reference, b ? "TRUE" : "FALSE"),
        _ => TextCell(reference, value.ToString() ?? string.Empty)
    };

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
