using System.Globalization;
using DocumentFormat.OpenXml.Packaging;
using Microsoft.Extensions.Options;
using TaskQueue.Api.Contracts;
using TaskQueue.Api.Data;
using TaskQueue.Api.Documents;
using A = DocumentFormat.OpenXml.Drawing;
using P = DocumentFormat.OpenXml.Presentation;

namespace TaskQueue.Api.Presentations;

/// <summary>
/// Template-driven deck generation, mirroring a three-stage pipeline:
///
///   1. take a working copy of the template, per section
///   2. locate named placeholders and fill them from the data source
///   3. merge the per-section decks into one deliverable
///
/// SHAPES ARE FOUND BY NAME, AND THAT IS THE POINT
/// -----------------------------------------------
/// Every shape in a .pptx carries a name in NonVisualDrawingProperties.Name. This
/// looks shapes up by that name and writes into them.
///
/// The alternative - which is what systems like this usually grow into - is
/// computing positions in code: walking to a slide by index, reaching a shape by
/// position, and setting Offset and Extents by hand. That works, and it means
/// layout lives in C#. Every new template variant then needs a new generation
/// method, because the coordinates differ, and a system with fifty variants ends
/// up with fifty near-identical methods and thousands of hardcoded coordinates.
///
/// Name-based lookup inverts it. Layout belongs to the template, where a designer
/// can change it without a deployment, and one generator serves every template
/// that honours the naming contract.
/// </summary>
public sealed class PresentationGenerator : IDocumentGenerator
{
    private readonly ITemplateSource _templates;
    private readonly IReportDataSource _dataSource;
    private readonly IDeckMerger _merger;
    private readonly DocumentOptions _options;
    private readonly ILogger<PresentationGenerator> _logger;

    public PresentationGenerator(
        ITemplateSource templates,
        IReportDataSource dataSource,
        IDeckMerger merger,
        IOptions<DocumentOptions> options,
        ILogger<PresentationGenerator> logger)
    {
        _templates = templates;
        _dataSource = dataSource;
        _merger = merger;
        _options = options.Value;
        _logger = logger;
    }

    public async Task<string> GenerateAsync(
        ReportRequest request,
        Guid jobId,
        CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(_options.OutputDirectory);

        var sectionDecks = new List<string>();

        try
        {
            foreach (var section in request.Sections)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var deck = await BuildSectionDeckAsync(section, request, cancellationToken)
                    .ConfigureAwait(false);

                sectionDecks.Add(deck);
                _logger.LogDebug("Job {JobId}: built section deck for {Section}", jobId, section);
            }

            var finalPath = Path.Combine(
                _options.OutputDirectory,
                $"{Slug(request.ReportName)}-{jobId:N}.pptx");

            await _merger.MergeAsync(sectionDecks, finalPath, cancellationToken).ConfigureAwait(false);

            _logger.LogInformation("Job {JobId}: merged {Count} section deck(s) into {Path}",
                jobId, sectionDecks.Count, finalPath);

            return finalPath;
        }
        finally
        {
            // Intermediates are scratch. Leaving them behind fills the disk one
            // job at a time, which is the kind of fault that only appears months in.
            foreach (var deck in sectionDecks)
            {
                TryDelete(deck);
            }
        }
    }

    private async Task<string> BuildSectionDeckAsync(
        string section,
        ReportRequest request,
        CancellationToken cancellationToken)
    {
        var data = await _dataSource
            .GetSectionAsync(section, request.RowsPerSection, cancellationToken)
            .ConfigureAwait(false);

        // A copy per section. Mutating a shared template is a race as soon as two
        // jobs overlap, and the corruption is intermittent and hard to attribute.
        var deckPath = await _templates.CreateWorkingCopyAsync(cancellationToken).ConfigureAwait(false);

        using var document = PresentationDocument.Open(deckPath, isEditable: true);
        var slidePart = document.PresentationPart!.SlideParts.First();

        SetText(slidePart, GeneratedTemplateSource.TitleShape, request.ReportName);
        SetText(slidePart, GeneratedTemplateSource.SubtitleShape,
            $"{section} - {data.Rows.Count:N0} rows - generated {DateTime.UtcNow:yyyy-MM-dd HH:mm} UTC");
        SetLines(slidePart, GeneratedTemplateSource.BodyShape, Summarise(data));

        slidePart.Slide.Save();
        return deckPath;
    }

    /// <summary>
    /// A compact summary rather than every row. A deck is a summary medium; the
    /// spreadsheet generator is the one that emits full detail.
    /// </summary>
    private static IReadOnlyList<string> Summarise(ReportDataSet data)
    {
        var lines = new List<string> { string.Join("   |   ", data.Columns) };

        foreach (var row in data.Rows.Take(12))
        {
            lines.Add(string.Join("   |   ", row.Select(Format)));
        }

        if (data.Rows.Count > 12)
        {
            lines.Add($"... and {data.Rows.Count - 12:N0} further rows");
        }

        return lines;
    }

    private static string Format(object? value) => value switch
    {
        null => string.Empty,
        double d => d.ToString("N2", CultureInfo.InvariantCulture),
        decimal m => m.ToString("N2", CultureInfo.InvariantCulture),
        DateTime dt => dt.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        _ => value.ToString() ?? string.Empty
    };

    private void SetText(SlidePart slidePart, string shapeName, string value)
        => SetLines(slidePart, shapeName, [value]);

    /// <summary>
    /// Replace a named shape's paragraphs. Run properties are copied from the
    /// template's first run so the template keeps control of formatting - the
    /// generator supplies content, never styling.
    /// </summary>
    private void SetLines(SlidePart slidePart, string shapeName, IReadOnlyList<string> lines)
    {
        var shape = FindShape(slidePart, shapeName);

        if (shape?.TextBody is null)
        {
            // Worth a warning rather than a throw: a template may legitimately omit
            // an optional placeholder, but silence would hide a renamed shape, which
            // is the failure mode that produces an empty deck with no error.
            _logger.LogWarning("Placeholder {ShapeName} not found in template", shapeName);
            return;
        }

        var template = shape.TextBody.Descendants<A.Run>().FirstOrDefault()?.RunProperties;

        shape.TextBody.RemoveAllChildren<A.Paragraph>();

        foreach (var line in lines)
        {
            shape.TextBody.Append(new A.Paragraph(
                new A.Run(
                    template?.CloneNode(true) as A.RunProperties ?? new A.RunProperties { Language = "en-US" },
                    new A.Text(line))));
        }
    }

    private static P.Shape? FindShape(SlidePart slidePart, string shapeName)
        => slidePart.Slide.Descendants<P.Shape>().FirstOrDefault(s =>
            string.Equals(
                s.NonVisualShapeProperties?.NonVisualDrawingProperties?.Name?.Value,
                shapeName,
                StringComparison.Ordinal));

    private void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException ex)
        {
            // Cleanup failure must not fail a job that already produced its output.
            _logger.LogWarning(ex, "Could not delete intermediate deck {Path}", path);
        }
    }

    private static string Slug(string value)
        => new string(value.Select(ch => char.IsLetterOrDigit(ch) ? char.ToLowerInvariant(ch) : '-').ToArray())
            .Trim('-');
}
