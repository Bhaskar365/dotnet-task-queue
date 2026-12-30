using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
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
/// End-to-end over the presentation pipeline: template copy, name-based
/// placeholder fill, per-section decks, then merge.
/// </summary>
public sealed class PresentationGeneratorTests : IDisposable
{
    private readonly string _output = Path.Combine(
        Path.GetTempPath(), "taskqueue-ppt-tests", Guid.NewGuid().ToString("N"));

    private readonly string _templates = Path.Combine(
        Path.GetTempPath(), "taskqueue-ppt-tests-tpl", Guid.NewGuid().ToString("N"));

    private PresentationGenerator CreateGenerator() => new(
        new GeneratedTemplateSource(
            Options.Create(new TemplateOptions { WorkingDirectory = _templates }),
            NullLogger<GeneratedTemplateSource>.Instance),
        new SyntheticReportDataSource(),
        new DeckMerger(NullLogger<DeckMerger>.Instance),
        new BarChartBuilder(NullLogger<BarChartBuilder>.Instance),
        Options.Create(new DocumentOptions { OutputDirectory = _output }),
        NullLogger<PresentationGenerator>.Instance);

    private static ReportRequest Request(params string[] sections) => new()
    {
        ReportName = "Quarterly Sales",
        RequestedBy = "tester",
        RowsPerSection = 20,
        Sections = sections
    };

    private static IEnumerable<string> TextOf(PresentationDocument document)
        => document.PresentationPart!.SlideParts
            .SelectMany(s => s.Slide.Descendants<A.Text>())
            .Select(t => t.Text);

    [Fact]
    public async Task Produces_a_file_that_opens_as_a_presentation()
    {
        var path = await CreateGenerator().GenerateAsync(Request("North"), Guid.NewGuid());

        Assert.True(File.Exists(path));
        Assert.EndsWith(".pptx", path);

        using var document = PresentationDocument.Open(path, isEditable: false);
        Assert.NotNull(document.PresentationPart);
    }

    [Fact]
    public async Task Output_passes_openxml_schema_validation()
    {
        var path = await CreateGenerator().GenerateAsync(
            Request("North", "South"), Guid.NewGuid());

        using var document = PresentationDocument.Open(path, isEditable: false);
        var errors = new OpenXmlValidator().Validate(document).ToList();

        Assert.True(
            errors.Count == 0,
            "Validation errors:\n" + string.Join("\n", errors.Select(e => $"  {e.Path?.XPath}: {e.Description}")));
    }

    /// <summary>One slide per section, which is what the merge is for.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(5)]
    public async Task Merges_one_slide_per_section(int sectionCount)
    {
        var sections = Enumerable.Range(1, sectionCount).Select(i => $"Region{i}").ToArray();

        var path = await CreateGenerator().GenerateAsync(Request(sections), Guid.NewGuid());

        using var document = PresentationDocument.Open(path, isEditable: false);
        var slideIds = document.PresentationPart!.Presentation.SlideIdList!
            .ChildElements.OfType<P.SlideId>().ToList();

        Assert.Equal(sectionCount, slideIds.Count);
        Assert.Equal(sectionCount, document.PresentationPart.SlideParts.Count());
    }

    /// <summary>Slide ids must be unique or PowerPoint rejects the file.</summary>
    [Fact]
    public async Task Merged_slides_have_unique_ids()
    {
        var path = await CreateGenerator().GenerateAsync(
            Request("North", "South", "East", "West"), Guid.NewGuid());

        using var document = PresentationDocument.Open(path, isEditable: false);
        var ids = document.PresentationPart!.Presentation.SlideIdList!
            .ChildElements.OfType<P.SlideId>()
            .Select(s => s.Id!.Value)
            .ToList();

        Assert.Equal(ids.Count, ids.Distinct().Count());
    }

    /// <summary>
    /// The placeholder text must be gone. If the shape lookup silently misses, the
    /// deck still opens and still looks plausible - it just says "{{title}}".
    /// </summary>
    [Fact]
    public async Task Fills_the_named_placeholders()
    {
        var path = await CreateGenerator().GenerateAsync(Request("North"), Guid.NewGuid());

        using var document = PresentationDocument.Open(path, isEditable: false);
        var text = TextOf(document).ToList();

        Assert.Contains(text, t => t.Contains("Quarterly Sales", StringComparison.Ordinal));
        Assert.Contains(text, t => t.Contains("North", StringComparison.Ordinal));
        Assert.DoesNotContain(text, t => t.Contains("{{title}}", StringComparison.Ordinal));
        Assert.DoesNotContain(text, t => t.Contains("{{subtitle}}", StringComparison.Ordinal));
        Assert.DoesNotContain(text, t => t.Contains("{{body}}", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Each_section_appears_in_the_merged_deck()
    {
        var path = await CreateGenerator().GenerateAsync(
            Request("North", "South", "East"), Guid.NewGuid());

        using var document = PresentationDocument.Open(path, isEditable: false);
        var text = string.Join(" ", TextOf(document));

        Assert.Contains("North", text, StringComparison.Ordinal);
        Assert.Contains("South", text, StringComparison.Ordinal);
        Assert.Contains("East", text, StringComparison.Ordinal);
    }

    /// <summary>
    /// Intermediates are scratch. Leaving them behind fills the disk one job at a
    /// time, which only shows up months later.
    ///
    /// Counts only this instance's template directory. An earlier version counted
    /// the shared system temp folder, which made it fail as soon as another test
    /// class generated templates in parallel.
    /// </summary>
    [Fact]
    public async Task Cleans_up_the_intermediate_decks()
    {
        await CreateGenerator().GenerateAsync(
            Request("North", "South", "East"), Guid.NewGuid());

        var leftovers = Directory.Exists(_templates)
            ? Directory.GetFiles(_templates, "template-*.pptx")
            : [];

        Assert.Empty(leftovers);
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
