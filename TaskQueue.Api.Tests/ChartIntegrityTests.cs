using System.Globalization;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Spreadsheet;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TaskQueue.Api.Charts;
using TaskQueue.Api.Contracts;
using TaskQueue.Api.Data;
using TaskQueue.Api.Documents;
using TaskQueue.Api.Presentations;
using A = DocumentFormat.OpenXml.Drawing;
using C = DocumentFormat.OpenXml.Drawing.Charts;
using P = DocumentFormat.OpenXml.Presentation;

namespace TaskQueue.Api.Tests;

/// <summary>
/// A chart stores its numbers twice - cached in the chart XML, and again in an
/// embedded workbook - and the file format does nothing to keep them in step.
///
/// PowerPoint draws from the cache and only opens the workbook when a reader clicks
/// "Edit Data". So a chart whose cache is stale renders confident, well-formatted,
/// wrong numbers: it opens cleanly, passes schema validation, and the figures
/// disagree with the spreadsheet sitting inside the same file.
///
/// No structural assertion catches that. These compare the two representations
/// against each other, which is the only check that can.
/// </summary>
public sealed class ChartIntegrityTests : IDisposable
{
    private readonly string _output = Path.Combine(
        Path.GetTempPath(), "taskqueue-charts", Guid.NewGuid().ToString("N"));

    private PresentationGenerator CreateGenerator(IReportDataSource? dataSource = null) => new(
        new GeneratedTemplateSource(
            Options.Create(new TemplateOptions { WorkingDirectory = Path.Combine(_output, "templates") }),
            NullLogger<GeneratedTemplateSource>.Instance),
        dataSource ?? new SyntheticReportDataSource(),
        new DeckMerger(NullLogger<DeckMerger>.Instance),
        new BarChartBuilder(NullLogger<BarChartBuilder>.Instance),
        Options.Create(new DocumentOptions { OutputDirectory = _output }),
        NullLogger<PresentationGenerator>.Instance);

    private static ReportRequest Request(params string[] sections) => new()
    {
        ReportName = "Charts",
        RequestedBy = "tester",
        RowsPerSection = 20,
        Format = OutputFormat.Presentation,
        Sections = sections
    };

    [Fact]
    public async Task The_slide_references_a_chart_part_that_exists()
    {
        var path = await CreateGenerator().GenerateAsync(Request("North"), Guid.NewGuid());

        using var document = PresentationDocument.Open(path, isEditable: false);
        var slide = document.PresentationPart!.SlideParts.First();

        var reference = slide.Slide.Descendants<C.ChartReference>().SingleOrDefault();
        Assert.NotNull(reference);

        // A dangling relationship id is the chart equivalent of the orphaned layout:
        // the XML is well formed and the part it names is not there.
        var part = slide.GetPartById(reference!.Id!);
        Assert.IsType<ChartPart>(part);
    }

    [Fact]
    public async Task Every_chart_carries_an_embedded_workbook()
    {
        var path = await CreateGenerator().GenerateAsync(Request("North", "South"), Guid.NewGuid());

        using var document = PresentationDocument.Open(path, isEditable: false);

        var charts = document.PresentationPart!.SlideParts.SelectMany(s => s.ChartParts).ToList();
        Assert.Equal(2, charts.Count);

        foreach (var chart in charts)
        {
            Assert.NotNull(chart.EmbeddedPackagePart);

            // The chart must also point at it. An embedded part nothing references
            // is dead weight, and "Edit Data" opens nothing.
            var external = chart.ChartSpace.Descendants<C.ExternalData>().SingleOrDefault();
            Assert.NotNull(external);
            Assert.Equal(chart.GetIdOfPart(chart.EmbeddedPackagePart!), external!.Id!.Value);
        }
    }

    /// <summary>
    /// The test this whole class exists for: the rendered numbers and the numbers a
    /// reader can open must be the same numbers.
    /// </summary>
    [Fact]
    public async Task Cached_values_match_the_embedded_workbook()
    {
        var path = await CreateGenerator().GenerateAsync(Request("North"), Guid.NewGuid());

        using var document = PresentationDocument.Open(path, isEditable: false);
        var chart = document.PresentationPart!.SlideParts.First().ChartParts.Single();

        var cachedValues = CachedValues(chart);
        var cachedCategories = CachedCategories(chart);
        var (workbookCategories, workbookValues) = ReadEmbeddedWorkbook(chart);

        Assert.NotEmpty(cachedValues);
        Assert.Equal(workbookValues, cachedValues);
        Assert.Equal(workbookCategories, cachedCategories);
    }

    [Fact]
    public async Task Cached_point_counts_match_the_points_present()
    {
        var path = await CreateGenerator().GenerateAsync(Request("North"), Guid.NewGuid());

        using var document = PresentationDocument.Open(path, isEditable: false);
        var chart = document.PresentationPart!.SlideParts.First().ChartParts.Single();

        var values = chart.ChartSpace.Descendants<C.Values>().Single();
        var declared = values.Descendants<C.PointCount>().Single().Val!.Value;
        var actual = values.Descendants<C.NumericPoint>().Count();

        // PowerPoint trusts ptCount. If it overstates the points, the axis stretches
        // to accommodate bars that are not there.
        Assert.Equal((uint)actual, declared);
    }

    /// <summary>
    /// The cache formulas name cell ranges in the embedded workbook. If they name
    /// the wrong rows, "Edit Data" opens on a selection that does not correspond to
    /// the chart, and editing a value changes a different bar.
    /// </summary>
    [Fact]
    public async Task Cache_formulas_address_the_rows_the_workbook_actually_has()
    {
        var path = await CreateGenerator().GenerateAsync(Request("North"), Guid.NewGuid());

        using var document = PresentationDocument.Open(path, isEditable: false);
        var chart = document.PresentationPart!.SlideParts.First().ChartParts.Single();

        var (_, workbookValues) = ReadEmbeddedWorkbook(chart);
        var lastRow = workbookValues.Count + 1;

        var valueFormula = chart.ChartSpace.Descendants<C.Values>()
            .Single().Descendants<C.Formula>().Single().Text;
        var categoryFormula = chart.ChartSpace.Descendants<C.CategoryAxisData>()
            .Single().Descendants<C.Formula>().Single().Text;

        Assert.Equal($"Sheet1!$B$2:$B${lastRow}", valueFormula);
        Assert.Equal($"Sheet1!$A$2:$A${lastRow}", categoryFormula);
    }

    /// <summary>
    /// Numbers in the file format are invariant regardless of the machine's locale.
    /// Under a comma-decimal culture a careless ToString() writes "1234,56" into
    /// c:v, which the package happily stores and the chart reads as 123456 or drops.
    /// The deck is then wrong on one developer's machine and right on another's.
    /// </summary>
    [Fact]
    public async Task Numbers_are_invariant_under_a_comma_decimal_culture()
    {
        var original = CultureInfo.CurrentCulture;

        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("de-DE");

            var path = await CreateGenerator(new FixedDataSource()).GenerateAsync(
                Request("North"), Guid.NewGuid());

            using var document = PresentationDocument.Open(path, isEditable: false);
            var chart = document.PresentationPart!.SlideParts.First().ChartParts.Single();

            var raw = chart.ChartSpace.Descendants<C.Values>()
                .Single().Descendants<C.NumericValue>()
                .Select(v => v.Text)
                .ToList();

            Assert.All(raw, text => Assert.DoesNotContain(",", text));
            Assert.Equal(new[] { 1234.56, 7.5 }, CachedValues(chart));
        }
        finally
        {
            CultureInfo.CurrentCulture = original;
        }
    }

    [Fact]
    public async Task A_section_with_no_numeric_column_says_so_instead_of_rendering_nothing()
    {
        var path = await CreateGenerator(new TextOnlyDataSource()).GenerateAsync(
            Request("North"), Guid.NewGuid());

        using var document = PresentationDocument.Open(path, isEditable: false);
        var slide = document.PresentationPart!.SlideParts.First();

        Assert.Empty(slide.ChartParts);

        // The placeholder must not survive as "{{chart}}", and the slide must not
        // simply be missing a chart with no explanation.
        var text = string.Concat(slide.Slide.Descendants<A.Text>().Select(t => t.Text));
        Assert.DoesNotContain("{{chart}}", text);
        Assert.Contains("nothing to chart", text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task The_chart_placeholder_does_not_survive_generation()
    {
        var path = await CreateGenerator().GenerateAsync(Request("North", "South"), Guid.NewGuid());

        using var document = PresentationDocument.Open(path, isEditable: false);

        foreach (var slide in document.PresentationPart!.SlideParts)
        {
            var names = slide.Slide.Descendants<P.Shape>()
                .Select(s => s.NonVisualShapeProperties?.NonVisualDrawingProperties?.Name?.Value);

            Assert.DoesNotContain(GeneratedTemplateSource.ChartShape, names);
        }
    }

    private static List<double> CachedValues(ChartPart chart)
        => chart.ChartSpace.Descendants<C.Values>()
            .Single()
            .Descendants<C.NumericPoint>()
            .OrderBy(p => p.Index!.Value)
            .Select(p => double.Parse(p.NumericValue!.Text, CultureInfo.InvariantCulture))
            .ToList();

    private static List<string> CachedCategories(ChartPart chart)
        => chart.ChartSpace.Descendants<C.CategoryAxisData>()
            .Single()
            .Descendants<C.StringPoint>()
            .OrderBy(p => p.Index!.Value)
            .Select(p => p.NumericValue!.Text)
            .ToList();

    private static (List<string> Categories, List<double> Values) ReadEmbeddedWorkbook(ChartPart chart)
    {
        using var stream = chart.EmbeddedPackagePart!.GetStream();
        using var workbook = SpreadsheetDocument.Open(stream, isEditable: false);

        var sheet = workbook.WorkbookPart!.WorksheetParts.Single();
        var rows = sheet.Worksheet.Descendants<Row>()
            .Where(r => r.RowIndex!.Value > 1)
            .OrderBy(r => r.RowIndex!.Value)
            .ToList();

        var categories = new List<string>();
        var values = new List<double>();

        foreach (var row in rows)
        {
            var cells = row.Elements<Cell>().ToList();
            categories.Add(CellText(cells[0]));
            values.Add(double.Parse(CellText(cells[1]), CultureInfo.InvariantCulture));
        }

        return (categories, values);
    }

    private static string CellText(Cell cell)
        => cell.DataType?.Value == CellValues.InlineString
            ? cell.InlineString?.Text?.Text ?? string.Empty
            : cell.CellValue?.Text ?? string.Empty;

    public void Dispose()
    {
        if (Directory.Exists(_output))
        {
            Directory.Delete(_output, recursive: true);
        }
    }

    private sealed class FixedDataSource : IReportDataSource
    {
        public Task<ReportDataSet> GetSectionAsync(string section, int rows, CancellationToken cancellationToken = default)
            => Task.FromResult(new ReportDataSet(
                ["Region", "Revenue"],
                [["North", 1234.56d], ["South", 7.5d]]));
    }

    private sealed class TextOnlyDataSource : IReportDataSource
    {
        public Task<ReportDataSet> GetSectionAsync(string section, int rows, CancellationToken cancellationToken = default)
            => Task.FromResult(new ReportDataSet(
                ["Region", "Owner"],
                [["North", "Ana"], ["South", "Ravi"]]));
    }
}
