using DocumentFormat.OpenXml.Packaging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TaskQueue.Api.Charts;
using TaskQueue.Api.Contracts;
using TaskQueue.Api.Data;
using TaskQueue.Api.Documents;
using TaskQueue.Api.Presentations;
using A = DocumentFormat.OpenXml.Drawing;
using P = DocumentFormat.OpenXml.Presentation;

namespace TaskQueue.Api.Tests;

/// <summary>
/// Geometry, which the other document tests deliberately ignored and should not have.
///
/// The reasoning was that asserting on appearance is brittle and tells you nothing a
/// reader of the file would not see immediately. That holds for styling. It does not
/// hold for overlap, which is arithmetic.
///
/// What shipped: the table is sized by its row heights, and 12 body rows plus a header
/// comes to 4.61 inches. The placeholder it replaces is 4.00 inches. So the table
/// overran its box by 0.61 inches, and the "showing N of M rows" note - positioned at
/// the bottom of the placeholder rather than the bottom of the table - was drawn across
/// the last two rows of data. Every structural assertion passed. It was obvious in
/// PowerPoint the moment anyone looked.
/// </summary>
public sealed class SlideGeometryTests : IDisposable
{
    private readonly string _output = Path.Combine(
        Path.GetTempPath(), "taskqueue-geometry", Guid.NewGuid().ToString("N"));

    private PresentationGenerator CreateGenerator() => new(
        new GeneratedTemplateSource(
            Options.Create(new TemplateOptions { WorkingDirectory = Path.Combine(_output, "templates") }),
            NullLogger<GeneratedTemplateSource>.Instance),
        new SyntheticReportDataSource(),
        new DeckMerger(NullLogger<DeckMerger>.Instance),
        new BarChartBuilder(NullLogger<BarChartBuilder>.Instance),
        Options.Create(new DocumentOptions { OutputDirectory = _output }),
        NullLogger<PresentationGenerator>.Instance);

    /// <summary>500 rows, so the overflow note is always present.</summary>
    private static ReportRequest Request(params string[] sections) => new()
    {
        ReportName = "Geometry",
        RequestedBy = "tester",
        RowsPerSection = 500,
        Format = OutputFormat.Presentation,
        Sections = sections
    };

    [Theory]
    [InlineData(0, 370840L)]
    [InlineData(1, 690880L)]
    [InlineData(10, 3571240L)]
    [InlineData(12, 4211320L)]
    public void Table_height_is_the_header_plus_its_rows(int bodyRows, long expected)
        => Assert.Equal(expected, PresentationGenerator.TableHeight(bodyRows));

    [Fact]
    public void Row_capacity_is_derived_from_the_space_available()
    {
        // The content band in the generated template.
        Assert.Equal(10, PresentationGenerator.RowsThatFit(3657600L));

        // Twelve rows need more room than the current template gives them, which is
        // the arithmetic the shipped bug came down to.
        Assert.True(PresentationGenerator.TableHeight(12) > 3657600L);
        Assert.True(PresentationGenerator.TableHeight(10) <= 3657600L);
    }

    /// <summary>A table with a header and no rows communicates nothing.</summary>
    [Theory]
    [InlineData(0L)]
    [InlineData(1L)]
    [InlineData(370840L)]
    public void At_least_one_row_always_fits(long available)
        => Assert.True(PresentationGenerator.RowsThatFit(available) >= 1);

    /// <summary>The regression test. This is what shipped broken.</summary>
    [Fact]
    public async Task The_overflow_note_clears_the_bottom_of_the_table()
    {
        var path = await CreateGenerator().GenerateAsync(Request("North"), Guid.NewGuid());

        using var document = PresentationDocument.Open(path, isEditable: false);
        var slide = document.PresentationPart!.SlideParts.Single().Slide;

        var frame = slide.Descendants<P.GraphicFrame>()
            .Single(f => f.Descendants<A.Table>().Any());

        var tableTop = frame.Transform!.Offset!.Y!.Value;
        var bodyRows = frame.Descendants<A.TableRow>().Count() - 1;
        var tableBottom = tableTop + PresentationGenerator.TableHeight(bodyRows);

        var note = slide.Descendants<P.Shape>().Single(s =>
            s.NonVisualShapeProperties?.NonVisualDrawingProperties?.Name?.Value == "table-note");

        var noteTop = note.ShapeProperties!.Transform2D!.Offset!.Y!.Value;

        Assert.True(
            noteTop >= tableBottom,
            $"Note starts at {noteTop} EMU but the table ends at {tableBottom} EMU - " +
            $"it overlaps the last {(double)(tableBottom - noteTop) / 320040:N1} row(s).");
    }

    /// <summary>
    /// The note must also report the rows actually shown. It previously printed the
    /// readability cap, which stops being the shown count the moment the placeholder
    /// is the tighter of the two limits.
    /// </summary>
    [Fact]
    public async Task The_overflow_note_states_the_row_count_actually_rendered()
    {
        var path = await CreateGenerator().GenerateAsync(Request("North"), Guid.NewGuid());

        using var document = PresentationDocument.Open(path, isEditable: false);
        var slide = document.PresentationPart!.SlideParts.Single().Slide;

        var bodyRows = slide.Descendants<A.TableRow>().Count() - 1;

        var noteText = string.Concat(
            slide.Descendants<P.Shape>()
                .Single(s => s.NonVisualShapeProperties?.NonVisualDrawingProperties?.Name?.Value == "table-note")
                .Descendants<A.Text>()
                .Select(t => t.Text));

        Assert.Contains($"Showing {bodyRows:N0} of 500 rows", noteText, StringComparison.Ordinal);
    }

    /// <summary>
    /// The table and the chart sit side by side. If their boxes intersect, PowerPoint
    /// draws one over the other and the slide is unusable - and nothing about the
    /// package would be invalid.
    /// </summary>
    [Fact]
    public async Task The_table_and_the_chart_do_not_overlap()
    {
        var path = await CreateGenerator().GenerateAsync(Request("North"), Guid.NewGuid());

        using var document = PresentationDocument.Open(path, isEditable: false);
        var slide = document.PresentationPart!.SlideParts.Single();

        var frames = slide.Slide.Descendants<P.GraphicFrame>().ToList();
        Assert.Equal(2, frames.Count);

        var boxes = frames.Select(f => new
        {
            Left = f.Transform!.Offset!.X!.Value,
            Right = f.Transform.Offset.X!.Value + f.Transform.Extents!.Cx!.Value
        }).OrderBy(b => b.Left).ToList();

        Assert.True(
            boxes[0].Right <= boxes[1].Left,
            $"Left box ends at {boxes[0].Right} EMU, right box starts at {boxes[1].Left} EMU");
    }

    public void Dispose()
    {
        if (Directory.Exists(_output))
        {
            Directory.Delete(_output, recursive: true);
        }
    }
}
