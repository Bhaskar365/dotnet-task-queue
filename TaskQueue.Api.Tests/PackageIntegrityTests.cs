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
/// Relationship integrity, which schema validation does not cover.
///
/// These exist because of a defect that shipped. The generated template created a
/// master -> layout relationship but not the reverse, so every slide layout was an
/// orphan with no path back to a master. OpenXmlValidator passed, because it checks
/// XML against the schema and says nothing about whether the package's parts are
/// correctly related. PowerPoint opened the file and offered to repair it.
///
/// A schema-valid package is not a usable document. These assert the relationships
/// a real consumer actually needs.
/// </summary>
public sealed class PackageIntegrityTests : IDisposable
{
    private readonly string _output = Path.Combine(
        Path.GetTempPath(), "taskqueue-integrity", Guid.NewGuid().ToString("N"));

    private PresentationGenerator CreateGenerator() => new(
        new GeneratedTemplateSource(
            Options.Create(new TemplateOptions
            {
                WorkingDirectory = Path.Combine(_output, "templates")
            }),
            NullLogger<GeneratedTemplateSource>.Instance),
        new SyntheticReportDataSource(),
        new DeckMerger(NullLogger<DeckMerger>.Instance),
        new BarChartBuilder(NullLogger<BarChartBuilder>.Instance),
        Options.Create(new DocumentOptions { OutputDirectory = _output }),
        NullLogger<PresentationGenerator>.Instance);

    private static ReportRequest Request(params string[] sections) => new()
    {
        ReportName = "Integrity",
        RequestedBy = "tester",
        RowsPerSection = 20,
        Format = OutputFormat.Presentation,
        Sections = sections
    };

    /// <summary>The regression test. This is what shipped broken.</summary>
    [Fact]
    public async Task Every_slide_layout_relates_back_to_a_slide_master()
    {
        var path = await CreateGenerator().GenerateAsync(Request("North", "South", "East"), Guid.NewGuid());

        using var document = PresentationDocument.Open(path, isEditable: false);

        var layouts = document.PresentationPart!.SlideParts
            .Select(s => s.SlideLayoutPart)
            .Where(l => l is not null)
            .Distinct()
            .ToList();

        Assert.NotEmpty(layouts);

        foreach (var layout in layouts)
        {
            Assert.True(
                layout!.SlideMasterPart is not null,
                "A slide layout has no relationship to a slide master. PowerPoint will offer to repair this file.");
        }
    }

    [Fact]
    public async Task Every_slide_relates_to_a_layout()
    {
        var path = await CreateGenerator().GenerateAsync(Request("North", "South"), Guid.NewGuid());

        using var document = PresentationDocument.Open(path, isEditable: false);

        foreach (var slide in document.PresentationPart!.SlideParts)
        {
            Assert.NotNull(slide.SlideLayoutPart);
        }
    }

    [Fact]
    public async Task Every_slide_master_has_a_theme()
    {
        var path = await CreateGenerator().GenerateAsync(Request("North", "South"), Guid.NewGuid());

        using var document = PresentationDocument.Open(path, isEditable: false);

        foreach (var master in document.PresentationPart!.SlideMasterParts)
        {
            Assert.NotNull(master.ThemePart);
        }
    }

    /// <summary>
    /// AddPart deep-copies a slide's whole subtree, so without intervention a
    /// five-section merge produces five masters and five themes - visible in
    /// PowerPoint as five near-identical slide masters.
    /// </summary>
    [Theory]
    [InlineData(2)]
    [InlineData(5)]
    public async Task Merging_does_not_multiply_masters_or_layouts(int sectionCount)
    {
        var sections = Enumerable.Range(1, sectionCount).Select(i => $"Region{i}").ToArray();
        var path = await CreateGenerator().GenerateAsync(Request(sections), Guid.NewGuid());

        using var document = PresentationDocument.Open(path, isEditable: false);

        Assert.Single(document.PresentationPart!.SlideMasterParts);

        var layouts = document.PresentationPart.SlideParts
            .Select(s => s.SlideLayoutPart)
            .Distinct()
            .Count();

        Assert.Equal(1, layouts);
    }

    /// <summary>
    /// Every slide id in the presentation must resolve to a slide part that exists.
    /// A dangling id is another thing the schema cannot see.
    /// </summary>
    [Fact]
    public async Task Every_slide_id_resolves_to_a_part()
    {
        var path = await CreateGenerator().GenerateAsync(Request("North", "South", "East"), Guid.NewGuid());

        using var document = PresentationDocument.Open(path, isEditable: false);
        var presentationPart = document.PresentationPart!;

        foreach (var id in presentationPart.Presentation.SlideIdList!.ChildElements.OfType<P.SlideId>())
        {
            var relationshipId = id.RelationshipId?.Value;
            Assert.False(string.IsNullOrEmpty(relationshipId));
            Assert.IsType<SlidePart>(presentationPart.GetPartById(relationshipId!));
        }
    }

    /// <summary>
    /// The table must be a real PowerPoint table, not text with separators in it.
    /// Pipe-delimited lines in a text box pass every structural check and cannot
    /// align, because the font is proportional.
    /// </summary>
    [Fact]
    public async Task Data_is_rendered_as_a_real_table()
    {
        var path = await CreateGenerator().GenerateAsync(Request("North"), Guid.NewGuid());

        using var document = PresentationDocument.Open(path, isEditable: false);
        var slide = document.PresentationPart!.SlideParts.Single().Slide;

        var tables = slide.Descendants<A.Table>().ToList();
        Assert.Single(tables);

        // Header plus however many body rows fit the placeholder. Hardcoding 13 here
        // is what let the overflow bug through: the assertion agreed with the code
        // and both disagreed with the slide.
        var expectedBodyRows = Math.Min(12, PresentationGenerator.RowsThatFit(3657600L));
        var rows = tables[0].Descendants<A.TableRow>().ToList();
        Assert.Equal(expectedBodyRows + 1, rows.Count);

        // Column count must match the grid, or PowerPoint renders a ragged table.
        var gridColumns = tables[0].Descendants<A.GridColumn>().Count();
        Assert.All(rows, r => Assert.Equal(gridColumns, r.Descendants<A.TableCell>().Count()));
    }

    [Fact]
    public async Task No_separator_delimited_text_survives()
    {
        var path = await CreateGenerator().GenerateAsync(Request("North"), Guid.NewGuid());

        using var document = PresentationDocument.Open(path, isEditable: false);
        var text = document.PresentationPart!.SlideParts
            .SelectMany(s => s.Slide.Descendants<A.Text>())
            .Select(t => t.Text)
            .ToList();

        Assert.DoesNotContain(text, t => t.Contains("   |   ", StringComparison.Ordinal));
    }

    public void Dispose()
    {
        if (Directory.Exists(_output))
        {
            Directory.Delete(_output, recursive: true);
        }
    }
}
