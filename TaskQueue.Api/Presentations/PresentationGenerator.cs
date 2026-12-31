using System.Globalization;
using DocumentFormat.OpenXml.Packaging;
using Microsoft.Extensions.Options;
using TaskQueue.Api.Charts;
using TaskQueue.Api.Contracts;
using TaskQueue.Api.Data;
using TaskQueue.Api.Documents;
using TaskQueue.Api.Jobs;
using A = DocumentFormat.OpenXml.Drawing;
using C = DocumentFormat.OpenXml.Drawing.Charts;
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
    /// <summary>
    /// A deck is a summary medium. Beyond this many rows a slide is unreadable and
    /// the spreadsheet output is the right place for full detail, so the table is
    /// capped and a note records what was omitted.
    ///
    /// This is an upper bound on readability, not the only bound. The table must also
    /// fit the placeholder it is replacing - see <see cref="RowsThatFit"/>.
    /// </summary>
    private const int MaxTableRows = 12;

    // Row heights are fixed, which is what makes the table's height predictable
    // enough to check against the space available for it.
    private const long HeaderRowHeight = 370840L;
    private const long DataRowHeight = 320040L;

    /// <summary>
    /// Bars become unreadable before a table does, so the chart is capped tighter
    /// than <see cref="MaxTableRows"/>. The two caps are independent on purpose:
    /// they answer different questions about the same data.
    /// </summary>
    private const int MaxChartPoints = 8;

    private readonly ITemplateSource _templates;
    private readonly IReportDataSource _dataSource;
    private readonly IDeckMerger _merger;
    private readonly IChartBuilder _charts;
    private readonly DocumentOptions _options;
    private readonly ILogger<PresentationGenerator> _logger;

    public PresentationGenerator(
        ITemplateSource templates,
        IReportDataSource dataSource,
        IDeckMerger merger,
        IChartBuilder charts,
        IOptions<DocumentOptions> options,
        ILogger<PresentationGenerator> logger)
    {
        _templates = templates;
        _dataSource = dataSource;
        _merger = merger;
        _charts = charts;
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

        var sectionDecks = new List<string>();

        try
        {
            var index = 0;

            foreach (var section in request.Sections)
            {
                cancellationToken.ThrowIfCancellationRequested();

                index++;
                await PaceAsync(progress, section, index, request.Sections.Count, cancellationToken)
                    .ConfigureAwait(false);

                var deck = await BuildSectionDeckAsync(section, request, cancellationToken)
                    .ConfigureAwait(false);

                sectionDecks.Add(deck);
                _logger.LogDebug("Job {JobId}: built section deck for {Section}", jobId, section);
            }

            await progress.ReportAsync("Merging sections", cancellationToken).ConfigureAwait(false);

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

    /// <summary>
    /// Announce the section about to be built, then pause if a simulated duration
    /// is configured. Cancellable, so a stop signal is not held up by the delay.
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
        ReplaceWithTable(slidePart, GeneratedTemplateSource.TableShape, data);
        ReplaceWithChart(slidePart, GeneratedTemplateSource.ChartShape, data, section);

        slidePart.Slide.Save();
        return deckPath;
    }

    /// <summary>
    /// Swap the named placeholder for a chart, on the same terms as the table:
    /// extents come from the placeholder, so the template decides where it sits.
    ///
    /// When the data has no column to plot, the placeholder is replaced by a note
    /// saying so. The alternative - removing the shape and moving on - produces a
    /// slide that looks deliberately designed with no chart on it, and nobody can
    /// tell that from a chart that failed to render.
    /// </summary>
    private void ReplaceWithChart(SlidePart slidePart, string shapeName, ReportDataSet data, string section)
    {
        var placeholder = FindShape(slidePart, shapeName);

        if (placeholder is null)
        {
            _logger.LogWarning("Placeholder {ShapeName} not found in template", shapeName);
            return;
        }

        var transform = placeholder.ShapeProperties?.Transform2D;
        var x = transform?.Offset?.X?.Value ?? 6172200L;
        var y = transform?.Offset?.Y?.Value ?? 2286000L;
        var cx = transform?.Extents?.Cx?.Value ?? 5181600L;
        var cy = transform?.Extents?.Cy?.Value ?? 3657600L;

        var series = ChartSeries.FromDataSet(data, MaxChartPoints);

        if (series is null)
        {
            _logger.LogWarning(
                "Section {Section} has no numeric column; no chart rendered", section);

            SetText(slidePart, shapeName, "No numeric column in this section, so there is nothing to chart.");
            return;
        }

        var relationshipId = _charts.AddChart(slidePart, series, $"{series.ValueColumn} by {series.CategoryColumn}");

        placeholder.Parent!.ReplaceChild(
            BuildChartFrame(relationshipId, x, y, cx, cy),
            placeholder);
    }

    private static P.GraphicFrame BuildChartFrame(string relationshipId, long x, long y, long cx, long cy)
        => new(
            new P.NonVisualGraphicFrameProperties(
                new P.NonVisualDrawingProperties { Id = 12U, Name = "data-chart" },
                new P.NonVisualGraphicFrameDrawingProperties(new A.GraphicFrameLocks { NoGrouping = true }),
                new P.ApplicationNonVisualDrawingProperties()),
            new P.Transform(
                new A.Offset { X = x, Y = y },
                new A.Extents { Cx = cx, Cy = cy }),
            new A.Graphic(
                new A.GraphicData(new C.ChartReference { Id = relationshipId })
                {
                    Uri = "http://schemas.openxmlformats.org/drawingml/2006/chart"
                }));

    /// <summary>
    /// Swap the named placeholder for a real PowerPoint table at the same position.
    ///
    /// The earlier version wrote pipe-separated lines into a text box. It passed
    /// schema validation and opened without complaint, and it looked like nothing
    /// anyone would send to a colleague: columns cannot align in a text box because
    /// the font is proportional. A table is the right element, and PowerPoint then
    /// handles column widths, borders and row banding.
    ///
    /// Position and size come from the placeholder, so layout still belongs to the
    /// template rather than to these coordinates.
    /// </summary>
    private void ReplaceWithTable(SlidePart slidePart, string shapeName, ReportDataSet data)
    {
        var placeholder = FindShape(slidePart, shapeName);

        if (placeholder is null)
        {
            _logger.LogWarning("Placeholder {ShapeName} not found in template", shapeName);
            return;
        }

        var transform = placeholder.ShapeProperties?.Transform2D;
        var offset = transform?.Offset;
        var extents = transform?.Extents;

        var x = offset?.X?.Value ?? 838200L;
        var y = offset?.Y?.Value ?? 2286000L;
        var cx = extents?.Cx?.Value ?? 10515600L;
        var cy = extents?.Cy?.Value ?? 3657600L;

        // Two caps, and the smaller wins: what stays readable on a slide, and what
        // actually fits the space the template allotted. Taking only the first put a
        // 4.61-inch table in a 4-inch box, so the table overran its placeholder and
        // the note below it was drawn across the final rows - visible immediately in
        // the deck, invisible to assertions about row and column counts.
        var capacity = Math.Min(MaxTableRows, RowsThatFit(cy));
        var rows = data.Rows.Take(capacity).ToList();
        var frame = BuildTableFrame(data.Columns, rows, x, y, cx, cy);

        // Replace rather than hide: a leftover empty text box sits on top of the
        // table and intercepts clicks in PowerPoint.
        placeholder.Parent!.ReplaceChild(frame, placeholder);

        if (data.Rows.Count > rows.Count)
        {
            // Positioned from the table's real height, not the placeholder's, so it
            // clears the last row whatever the row count turns out to be.
            AppendNote(slidePart, x, y + TableHeight(rows.Count), cx,
                $"Showing {rows.Count:N0} of {data.Rows.Count:N0} rows. Full detail is in the spreadsheet output.");
        }
    }

    /// <summary>Height of a table with a header and <paramref name="dataRows"/> body rows.</summary>
    internal static long TableHeight(int dataRows)
        => HeaderRowHeight + (dataRows * DataRowHeight);

    /// <summary>
    /// How many body rows fit in <paramref name="available"/> EMU alongside the header.
    /// At least one, because a table with a header and no rows says nothing.
    /// </summary>
    internal static int RowsThatFit(long available)
        => (int)Math.Max(1, (available - HeaderRowHeight) / DataRowHeight);

    private static P.GraphicFrame BuildTableFrame(
        IReadOnlyList<string> columns,
        IReadOnlyList<IReadOnlyList<object?>> rows,
        long x, long y, long cx, long cy)
    {
        var columnWidth = cx / Math.Max(1, columns.Count);

        var grid = new A.TableGrid();
        for (var c = 0; c < columns.Count; c++)
        {
            grid.Append(new A.GridColumn { Width = columnWidth });
        }

        // FirstRow turns on header styling; BandRow alternates row shading. Both
        // are rendered by PowerPoint from the theme, so the generator sets intent
        // and the template's theme decides the appearance.
        var table = new A.Table(
            new A.TableProperties { FirstRow = true, BandRow = true },
            grid);

        table.Append(BuildRow(columns.Select(h => (object?)h).ToList(), header: true));

        foreach (var row in rows)
        {
            table.Append(BuildRow(row, header: false));
        }

        return new P.GraphicFrame(
            new P.NonVisualGraphicFrameProperties(
                new P.NonVisualDrawingProperties { Id = 10U, Name = "data-table" },
                new P.NonVisualGraphicFrameDrawingProperties(new A.GraphicFrameLocks { NoGrouping = true }),
                new P.ApplicationNonVisualDrawingProperties()),
            new P.Transform(
                new A.Offset { X = x, Y = y },
                new A.Extents { Cx = cx, Cy = cy }),
            new A.Graphic(new A.GraphicData(table)
            {
                Uri = "http://schemas.openxmlformats.org/drawingml/2006/table"
            }));
    }

    private static A.TableRow BuildRow(IReadOnlyList<object?> values, bool header)
    {
        var row = new A.TableRow { Height = header ? HeaderRowHeight : DataRowHeight };

        foreach (var value in values)
        {
            row.Append(new A.TableCell(
                new A.TextBody(
                    new A.BodyProperties(),
                    new A.ListStyle(),
                    new A.Paragraph(
                        new A.Run(
                            new A.RunProperties { Language = "en-US", FontSize = header ? 1200 : 1100, Bold = header },
                            new A.Text(Format(value))))),
                new A.TableCellProperties()));
        }

        return row;
    }

    private static void AppendNote(SlidePart slidePart, long x, long y, long cx, string text)
    {
        var tree = slidePart.Slide.CommonSlideData!.ShapeTree!;

        tree.Append(new P.Shape(
            new P.NonVisualShapeProperties(
                new P.NonVisualDrawingProperties { Id = 11U, Name = "table-note" },
                new P.NonVisualShapeDrawingProperties(),
                new P.ApplicationNonVisualDrawingProperties()),
            new P.ShapeProperties(
                new A.Transform2D(
                    new A.Offset { X = x, Y = y },
                    new A.Extents { Cx = cx, Cy = 274320L }),
                new A.PresetGeometry(new A.AdjustValueList()) { Preset = A.ShapeTypeValues.Rectangle }),
            new P.TextBody(
                new A.BodyProperties(),
                new A.ListStyle(),
                new A.Paragraph(
                    new A.Run(
                        new A.RunProperties { Language = "en-US", FontSize = 900, Italic = true },
                        new A.Text(text))))));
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
