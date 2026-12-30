using System.Globalization;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Spreadsheet;
using A = DocumentFormat.OpenXml.Drawing;
using C = DocumentFormat.OpenXml.Drawing.Charts;

namespace TaskQueue.Api.Charts;

/// <summary>Adds a chart part to a slide and reports the relationship id to reference it by.</summary>
public interface IChartBuilder
{
    string AddChart(SlidePart slidePart, ChartSeries series, string title);
}

/// <summary>
/// Writes a clustered bar chart into a slide's own chart part.
///
/// THE THING THAT MAKES CHARTS HARDER THAN TABLES
/// ----------------------------------------------
/// A chart in a .pptx stores its numbers twice:
///
///   1. a cache inside the chart XML - c:numCache and c:strCache
///   2. a complete .xlsx workbook, embedded in the package as a binary part
///
/// PowerPoint renders from the cache. It never opens the workbook to draw the
/// chart; the workbook is what appears when a reader chooses "Edit Data".
///
/// Nothing in the file format keeps the two in step, so each way of getting it
/// wrong fails differently and neither fails loudly:
///
///   - cache written, workbook missing or stale: the chart looks right, and "Edit
///     Data" opens a blank or contradictory sheet.
///   - workbook written, cache missing or stale: the workbook is correct and the
///     chart on the slide shows old numbers, or no bars at all. This is the
///     dangerous one. The file opens, validates, and quietly shows the wrong
///     figures to whoever is reading the deck.
///
/// Both are written here from one <see cref="ChartSeries"/>, and the cell ranges in
/// the cache formulas are computed from the same row count that lays out the
/// worksheet, so the two cannot drift apart without the formulas also being wrong.
/// <c>PackageIntegrityTests</c> reads the saved package and compares them.
/// </summary>
public sealed class BarChartBuilder : IChartBuilder
{
    private const string SheetName = "Sheet1";
    private const string XlsxContentType =
        "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";

    // Axis ids only need to be stable and distinct within a chart; the values
    // themselves carry no meaning, and the axes reference each other by them.
    private const uint CategoryAxisId = 111111111U;
    private const uint ValueAxisId = 222222222U;

    private readonly ILogger<BarChartBuilder> _logger;

    public BarChartBuilder(ILogger<BarChartBuilder> logger) => _logger = logger;

    public string AddChart(SlidePart slidePart, ChartSeries series, string title)
    {
        ArgumentNullException.ThrowIfNull(slidePart);
        ArgumentNullException.ThrowIfNull(series);

        if (series.Categories.Count != series.Values.Count)
        {
            // A mismatch here produces a chart whose bars do not line up with their
            // labels, which no validator objects to and no reader can detect.
            throw new ArgumentException(
                $"Series has {series.Categories.Count} categories and {series.Values.Count} values; they must match.",
                nameof(series));
        }

        var chartPart = slidePart.AddNewPart<ChartPart>();

        // The workbook goes in first, because the chart's ExternalData element has
        // to carry its relationship id.
        var embeddedId = AddEmbeddedWorkbook(chartPart, series);

        chartPart.ChartSpace = BuildChartSpace(series, title, embeddedId);
        chartPart.ChartSpace.Save();

        _logger.LogDebug(
            "Chart added: {Points} point(s) of {ValueColumn} by {CategoryColumn}",
            series.Values.Count, series.ValueColumn, series.CategoryColumn);

        return slidePart.GetIdOfPart(chartPart);
    }

    private static C.ChartSpace BuildChartSpace(ChartSeries series, string title, string embeddedId)
    {
        var lastRow = series.Values.Count + 1;

        return new C.ChartSpace(
            new C.EditingLanguage { Val = "en-US" },
            new C.RoundedCorners { Val = false },
            new C.Chart(
                ChartTitle(title),
                new C.AutoTitleDeleted { Val = false },
                new C.PlotArea(
                    new C.Layout(),
                    new C.BarChart(
                        new C.BarDirection { Val = C.BarDirectionValues.Column },
                        new C.BarGrouping { Val = C.BarGroupingValues.Clustered },
                        new C.VaryColors { Val = false },
                        BuildSeries(series, lastRow),
                        new C.GapWidth { Val = 150 },
                        new C.AxisId { Val = CategoryAxisId },
                        new C.AxisId { Val = ValueAxisId }),
                    new C.CategoryAxis(
                        new C.AxisId { Val = CategoryAxisId },
                        new C.Scaling(new C.Orientation { Val = C.OrientationValues.MinMax }),
                        new C.Delete { Val = false },
                        new C.AxisPosition { Val = C.AxisPositionValues.Bottom },
                        new C.TickLabelPosition { Val = C.TickLabelPositionValues.NextTo },
                        new C.CrossingAxis { Val = ValueAxisId }),
                    new C.ValueAxis(
                        new C.AxisId { Val = ValueAxisId },
                        new C.Scaling(new C.Orientation { Val = C.OrientationValues.MinMax }),
                        new C.Delete { Val = false },
                        new C.AxisPosition { Val = C.AxisPositionValues.Left },
                        new C.MajorGridlines(),
                        new C.TickLabelPosition { Val = C.TickLabelPositionValues.NextTo },
                        new C.CrossingAxis { Val = CategoryAxisId })),
                new C.PlotVisibleOnly { Val = true },
                // Gap rather than zero: a missing figure drawn as a zero-height bar
                // reads as "we measured nothing", not "we have no measurement".
                new C.DisplayBlanksAs { Val = C.DisplayBlanksAsValues.Gap }),
            new C.ExternalData(new C.AutoUpdate { Val = false }) { Id = embeddedId });
    }

    private static C.Title ChartTitle(string title) => new(
        new C.ChartText(
            new C.RichText(
                new A.BodyProperties(),
                new A.ListStyle(),
                new A.Paragraph(
                    new A.Run(
                        new A.RunProperties { Language = "en-US", FontSize = 1200, Bold = false },
                        new A.Text(title))))),
        new C.Overlay { Val = false });

    private static C.BarChartSeries BuildSeries(ChartSeries series, int lastRow) => new(
        new C.Index { Val = 0U },
        new C.Order { Val = 0U },
        new C.SeriesText(
            new C.StringReference(
                new C.Formula($"{SheetName}!$B$1"),
                new C.StringCache(
                    new C.PointCount { Val = 1U },
                    new C.StringPoint(new C.NumericValue(series.ValueColumn)) { Index = 0U }))),
        new C.CategoryAxisData(
            new C.StringReference(
                new C.Formula($"{SheetName}!$A$2:$A${lastRow}"),
                BuildCategoryCache(series.Categories))),
        new C.Values(
            new C.NumberReference(
                new C.Formula($"{SheetName}!$B$2:$B${lastRow}"),
                BuildValueCache(series.Values))));

    private static C.StringCache BuildCategoryCache(IReadOnlyList<string> categories)
    {
        var cache = new C.StringCache(new C.PointCount { Val = (uint)categories.Count });

        for (var i = 0; i < categories.Count; i++)
        {
            cache.Append(new C.StringPoint(new C.NumericValue(categories[i])) { Index = (uint)i });
        }

        return cache;
    }

    private static C.NumberingCache BuildValueCache(IReadOnlyList<double> values)
    {
        var cache = new C.NumberingCache(
            new C.FormatCode("General"),
            new C.PointCount { Val = (uint)values.Count });

        for (var i = 0; i < values.Count; i++)
        {
            cache.Append(new C.NumericPoint(new C.NumericValue(Number(values[i]))) { Index = (uint)i });
        }

        return cache;
    }

    /// <summary>
    /// Build the workbook that sits behind the chart: a header row and one row per
    /// point, in the columns the cache formulas above refer to.
    /// </summary>
    private static string AddEmbeddedWorkbook(ChartPart chartPart, ChartSeries series)
    {
        var embedded = chartPart.AddNewPart<EmbeddedPackagePart>(XlsxContentType);

        using var buffer = new MemoryStream();

        using (var workbook = SpreadsheetDocument.Create(buffer, SpreadsheetDocumentType.Workbook))
        {
            var workbookPart = workbook.AddWorkbookPart();
            workbookPart.Workbook = new Workbook();

            var worksheetPart = workbookPart.AddNewPart<WorksheetPart>();
            worksheetPart.Worksheet = new Worksheet(BuildSheetData(series));

            workbookPart.Workbook.AppendChild(new Sheets()).Append(new Sheet
            {
                Id = workbookPart.GetIdOfPart(worksheetPart),
                SheetId = 1U,
                Name = SheetName
            });

            workbookPart.Workbook.Save();
        }

        buffer.Position = 0;
        embedded.FeedData(buffer);

        return chartPart.GetIdOfPart(embedded);
    }

    private static SheetData BuildSheetData(ChartSeries series)
    {
        var data = new SheetData();

        data.Append(new Row { RowIndex = 1U }
            .AppendCells(
                TextCell("A1", series.CategoryColumn),
                TextCell("B1", series.ValueColumn)));

        for (var i = 0; i < series.Values.Count; i++)
        {
            var rowIndex = (uint)(i + 2);

            data.Append(new Row { RowIndex = rowIndex }
                .AppendCells(
                    TextCell($"A{rowIndex}", series.Categories[i]),
                    NumberCell($"B{rowIndex}", series.Values[i])));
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
        CellValue = new CellValue(Number(value))
    };

    /// <summary>
    /// Format a number for the file format, which is always invariant.
    ///
    /// Worth being explicit about: on a machine whose culture uses a comma decimal
    /// separator, the default ToString() writes 1234,56 into c:v and into the
    /// worksheet. The package still opens. The chart then reads it as 123456, or
    /// drops the point, and the deck is wrong by two orders of magnitude on a
    /// developer machine in one region and correct in another.
    /// </summary>
    private static string Number(double value)
        => value.ToString("R", CultureInfo.InvariantCulture);
}

internal static class RowExtensions
{
    public static Row AppendCells(this Row row, params Cell[] cells)
    {
        foreach (var cell in cells)
        {
            row.Append(cell);
        }

        return row;
    }
}
