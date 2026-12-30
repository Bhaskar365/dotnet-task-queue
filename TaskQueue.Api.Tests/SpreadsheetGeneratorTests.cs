using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Spreadsheet;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TaskQueue.Api.Contracts;
using TaskQueue.Api.Data;
using TaskQueue.Api.Documents;

namespace TaskQueue.Api.Tests;

/// <summary>
/// Integration tests: these write real files.
///
/// They assert that the workbook opens and has the expected shape, and nothing
/// about formatting or layout. Asserting on cell styling is brittle and tells you
/// nothing a reader of the file would not see immediately.
/// </summary>
public sealed class SpreadsheetGeneratorTests : IDisposable
{
    private readonly string _output = Path.Combine(
        Path.GetTempPath(), "taskqueue-tests", Guid.NewGuid().ToString("N"));

    private SpreadsheetGenerator CreateGenerator() => new(
        new SyntheticReportDataSource(),
        Options.Create(new DocumentOptions { OutputDirectory = _output }),
        NullLogger<SpreadsheetGenerator>.Instance);

    private static ReportRequest Request(params string[] sections) => new()
    {
        ReportName = "Quarterly Sales",
        RequestedBy = "tester",
        RowsPerSection = 10,
        Sections = sections
    };

    [Fact]
    public async Task Produces_a_file_that_opens_as_a_workbook()
    {
        var path = await CreateGenerator().GenerateAsync(Request("North"), Guid.NewGuid());

        Assert.True(File.Exists(path));

        using var document = SpreadsheetDocument.Open(path, isEditable: false);
        Assert.NotNull(document.WorkbookPart);
    }

    [Fact]
    public async Task Writes_one_worksheet_per_section()
    {
        var path = await CreateGenerator().GenerateAsync(
            Request("North", "South", "East"), Guid.NewGuid());

        using var document = SpreadsheetDocument.Open(path, isEditable: false);
        var sheets = document.WorkbookPart!.Workbook.Descendants<Sheet>().ToList();

        Assert.Equal(3, sheets.Count);
        Assert.Equal(["North", "South", "East"], sheets.Select(s => s.Name!.Value));
    }

    [Fact]
    public async Task Writes_a_header_row_plus_one_row_per_record()
    {
        var request = Request("North") with { RowsPerSection = 25 };
        var path = await CreateGenerator().GenerateAsync(request, Guid.NewGuid());

        using var document = SpreadsheetDocument.Open(path, isEditable: false);
        var worksheet = document.WorkbookPart!.WorksheetParts.Single().Worksheet;
        var rows = worksheet.Descendants<Row>().ToList();

        Assert.Equal(26, rows.Count);
    }

    /// <summary>
    /// Excel rejects duplicate sheet names outright, and a request can legitimately
    /// repeat a section, so the generator suffixes rather than failing.
    /// </summary>
    [Fact]
    public async Task Disambiguates_repeated_section_names()
    {
        var path = await CreateGenerator().GenerateAsync(
            Request("North", "North", "North"), Guid.NewGuid());

        using var document = SpreadsheetDocument.Open(path, isEditable: false);
        var names = document.WorkbookPart!.Workbook.Descendants<Sheet>()
            .Select(s => s.Name!.Value!)
            .ToList();

        Assert.Equal(3, names.Count);
        Assert.Equal(3, names.Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }

    [Fact]
    public async Task Truncates_names_longer_than_excel_allows()
    {
        var longName = new string('A', 60);
        var path = await CreateGenerator().GenerateAsync(Request(longName), Guid.NewGuid());

        using var document = SpreadsheetDocument.Open(path, isEditable: false);
        var name = document.WorkbookPart!.Workbook.Descendants<Sheet>().Single().Name!.Value!;

        Assert.True(name.Length <= 31, $"Sheet name was {name.Length} characters.");
    }

    [Theory]
    [InlineData("Sales/North")]
    [InlineData("Q1:Q2")]
    [InlineData("What? [draft]")]
    public async Task Strips_characters_excel_forbids_in_sheet_names(string section)
    {
        var path = await CreateGenerator().GenerateAsync(Request(section), Guid.NewGuid());

        using var document = SpreadsheetDocument.Open(path, isEditable: false);
        var name = document.WorkbookPart!.Workbook.Descendants<Sheet>().Single().Name!.Value!;

        Assert.DoesNotContain(name, c => ":\\/?*[]".Contains(c));
    }

    [Fact]
    public async Task Cancellation_stops_generation()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            async () => await CreateGenerator().GenerateAsync(
                Request("North", "South"), Guid.NewGuid(), cancellationToken: cts.Token));
    }

    public void Dispose()
    {
        if (Directory.Exists(_output))
        {
            Directory.Delete(_output, recursive: true);
        }
    }
}
