using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using Microsoft.Extensions.Options;
using A = DocumentFormat.OpenXml.Drawing;
using P = DocumentFormat.OpenXml.Presentation;

namespace TaskQueue.Api.Presentations;

public sealed class TemplateOptions
{
    /// <summary>
    /// Where working copies are written. Configurable rather than hardcoded to the
    /// system temp folder so that concurrent consumers - including parallel tests -
    /// do not share a directory and interfere with each other's cleanup.
    /// </summary>
    public string WorkingDirectory { get; set; } = Path.Combine(Path.GetTempPath(), "taskqueue-templates");
}

/// <summary>
/// Authors a neutral template at runtime instead of shipping a .pptx.
///
/// Two reasons. A binary template in source control cannot be reviewed in a diff,
/// so nobody notices when branding or client content creeps into it. And a
/// generated one is guaranteed to carry no logo, no theme and no trademark, which
/// is the difference between a repository that can be published and one that
/// cannot.
///
/// The placeholders it creates are NAMED. Everything downstream finds shapes by
/// name rather than by index or position, which is the point: layout lives in the
/// template, and moving a placeholder does not require touching code.
/// </summary>
public sealed class GeneratedTemplateSource : ITemplateSource
{
    /// <summary>Shape names the generator looks for. The contract between template and code.</summary>
    public const string TitleShape = "ph-title";
    public const string SubtitleShape = "ph-subtitle";

    /// <summary>
    /// Marks where the data table goes. The generator reads this shape's position
    /// and size, removes it, and puts a real PowerPoint table in its place, so the
    /// template still owns the layout.
    /// </summary>
    public const string TableShape = "ph-table";

    /// <summary>
    /// Marks where the chart goes, on the same terms as <see cref="TableShape"/>:
    /// the generator takes its extents and swaps in a GraphicFrame holding a chart.
    /// </summary>
    public const string ChartShape = "ph-chart";

    // 16:9 at 914400 EMU per inch.
    private const long SlideWidth = 12192000;
    private const long SlideHeight = 6858000;

    // Content band below the title and subtitle, split into two columns with a
    // gutter. These are the template's coordinates and the only place they appear:
    // the generator reads them off the placeholders rather than restating them,
    // which is what lets this layout change without touching generation code.
    private const long ContentLeft = 838200;
    private const long ContentTop = 2286000;
    private const long ContentHeight = 3657600;
    private const long Gutter = 152400;
    private const long HalfWidth = (SlideWidth - (2 * ContentLeft) - Gutter) / 2;

    private readonly TemplateOptions _options;
    private readonly ILogger<GeneratedTemplateSource> _logger;

    public GeneratedTemplateSource(
        IOptions<TemplateOptions> options,
        ILogger<GeneratedTemplateSource> logger)
    {
        _options = options.Value;
        _logger = logger;
    }

    public Task<string> CreateWorkingCopyAsync(CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(_options.WorkingDirectory);
        var path = Path.Combine(_options.WorkingDirectory, $"template-{Guid.NewGuid():N}.pptx");

        using (var document = PresentationDocument.Create(path, PresentationDocumentType.Presentation))
        {
            var presentationPart = document.AddPresentationPart();
            presentationPart.Presentation = new P.Presentation();

            var slideMasterPart = CreateSlideMaster(presentationPart);
            var slideLayoutPart = slideMasterPart.GetPartsOfType<SlideLayoutPart>().Single();
            var slidePart = CreateSlide(presentationPart, slideLayoutPart);

            presentationPart.Presentation.Append(
                new P.SlideMasterIdList(new P.SlideMasterId
                {
                    Id = 2147483648U,
                    RelationshipId = presentationPart.GetIdOfPart(slideMasterPart)
                }),
                new P.SlideIdList(new P.SlideId
                {
                    Id = 256U,
                    RelationshipId = presentationPart.GetIdOfPart(slidePart)
                }),
                new P.SlideSize { Cx = (Int32Value)SlideWidth, Cy = (Int32Value)SlideHeight },
                new P.NotesSize { Cx = SlideHeight, Cy = SlideWidth });

            presentationPart.Presentation.Save();
        }

        _logger.LogDebug("Authored working template at {Path}", path);
        return Task.FromResult(path);
    }

    private static SlideMasterPart CreateSlideMaster(PresentationPart presentationPart)
    {
        var masterPart = presentationPart.AddNewPart<SlideMasterPart>();

        var layoutPart = masterPart.AddNewPart<SlideLayoutPart>();
        layoutPart.SlideLayout = new P.SlideLayout(
            new P.CommonSlideData(new P.ShapeTree(
                NonVisualGroupProperties(),
                new P.GroupShapeProperties(new A.TransformGroup()))),
            new P.ColorMapOverride(new A.MasterColorMapping()));

        masterPart.SlideMaster = new P.SlideMaster(
            new P.CommonSlideData(new P.ShapeTree(
                NonVisualGroupProperties(),
                new P.GroupShapeProperties(new A.TransformGroup()))),
            new P.ColorMap
            {
                Background1 = A.ColorSchemeIndexValues.Light1,
                Text1 = A.ColorSchemeIndexValues.Dark1,
                Background2 = A.ColorSchemeIndexValues.Light2,
                Text2 = A.ColorSchemeIndexValues.Dark2,
                Hyperlink = A.ColorSchemeIndexValues.Hyperlink,
                FollowedHyperlink = A.ColorSchemeIndexValues.FollowedHyperlink,
                Accent1 = A.ColorSchemeIndexValues.Accent1,
                Accent2 = A.ColorSchemeIndexValues.Accent2,
                Accent3 = A.ColorSchemeIndexValues.Accent3,
                Accent4 = A.ColorSchemeIndexValues.Accent4,
                Accent5 = A.ColorSchemeIndexValues.Accent5,
                Accent6 = A.ColorSchemeIndexValues.Accent6
            },
            new P.SlideLayoutIdList(new P.SlideLayoutId
            {
                Id = 2147483649U,
                RelationshipId = masterPart.GetIdOfPart(layoutPart)
            }));

        // The reverse relationship, layout -> master. AddNewPart above creates only
        // master -> layout. Without this the layout is an orphan: the package still
        // passes schema validation, because the schema describes XML rather than
        // relationship completeness, and PowerPoint shows a repair prompt on open.
        layoutPart.AddPart(masterPart);

        // A master without a theme produces a file PowerPoint refuses to open.
        var themePart = masterPart.AddNewPart<ThemePart>();
        themePart.Theme = MinimalTheme();

        return masterPart;
    }

    private static SlidePart CreateSlide(PresentationPart presentationPart, SlideLayoutPart layoutPart)
    {
        var slidePart = presentationPart.AddNewPart<SlidePart>();

        var tree = new P.ShapeTree(
            NonVisualGroupProperties(),
            new P.GroupShapeProperties(new A.TransformGroup()));

        tree.Append(TextPlaceholder(2U, TitleShape, "{{title}}",
            x: 838200, y: 457200, cx: 10515600, cy: 1143000, fontSize: 3200, bold: true));

        tree.Append(TextPlaceholder(3U, SubtitleShape, "{{subtitle}}",
            x: 838200, y: 1600200, cx: 10515600, cy: 609600, fontSize: 1600, bold: false));

        tree.Append(TextPlaceholder(4U, TableShape, "{{table}}",
            x: ContentLeft, y: ContentTop, cx: HalfWidth, cy: ContentHeight,
            fontSize: 1200, bold: false));

        tree.Append(TextPlaceholder(5U, ChartShape, "{{chart}}",
            x: ContentLeft + HalfWidth + Gutter, y: ContentTop, cx: HalfWidth, cy: ContentHeight,
            fontSize: 1200, bold: false));

        slidePart.Slide = new P.Slide(new P.CommonSlideData(tree), new P.ColorMapOverride(new A.MasterColorMapping()));
        slidePart.AddPart(layoutPart);

        return slidePart;
    }

    /// <summary>
    /// A text box carrying a name in NonVisualDrawingProperties.Name.
    ///
    /// That name is the whole contract. The generator finds this shape by it, so
    /// the coordinates below are the template's business and nothing downstream
    /// recomputes them.
    /// </summary>
    private static P.Shape TextPlaceholder(
        uint id, string name, string placeholderText,
        long x, long y, long cx, long cy, int fontSize, bool bold)
        => new(
            new P.NonVisualShapeProperties(
                new P.NonVisualDrawingProperties { Id = id, Name = name },
                new P.NonVisualShapeDrawingProperties(new A.ShapeLocks { NoGrouping = true }),
                new P.ApplicationNonVisualDrawingProperties()),
            new P.ShapeProperties(
                new A.Transform2D(
                    new A.Offset { X = x, Y = y },
                    new A.Extents { Cx = cx, Cy = cy }),
                new A.PresetGeometry(new A.AdjustValueList()) { Preset = A.ShapeTypeValues.Rectangle }),
            new P.TextBody(
                new A.BodyProperties { Wrap = A.TextWrappingValues.Square },
                new A.ListStyle(),
                new A.Paragraph(
                    new A.Run(
                        new A.RunProperties { Language = "en-US", FontSize = fontSize, Bold = bold, Dirty = false },
                        new A.Text(placeholderText)))));

    private static P.NonVisualGroupShapeProperties NonVisualGroupProperties()
        => new(
            new P.NonVisualDrawingProperties { Id = 1U, Name = string.Empty },
            new P.NonVisualGroupShapeDrawingProperties(),
            new P.ApplicationNonVisualDrawingProperties());

    /// <summary>
    /// The smallest theme PowerPoint accepts. Intentionally plain: no brand
    /// colours, no fonts beyond the defaults, nothing anyone owns.
    /// </summary>
    private static A.Theme MinimalTheme()
    {
        var scheme = new A.ColorScheme(
            new A.Dark1Color(new A.SystemColor { Val = A.SystemColorValues.WindowText }),
            new A.Light1Color(new A.SystemColor { Val = A.SystemColorValues.Window }),
            new A.Dark2Color(new A.RgbColorModelHex { Val = "44546A" }),
            new A.Light2Color(new A.RgbColorModelHex { Val = "E7E6E6" }),
            new A.Accent1Color(new A.RgbColorModelHex { Val = "4472C4" }),
            new A.Accent2Color(new A.RgbColorModelHex { Val = "ED7D31" }),
            new A.Accent3Color(new A.RgbColorModelHex { Val = "A5A5A5" }),
            new A.Accent4Color(new A.RgbColorModelHex { Val = "FFC000" }),
            new A.Accent5Color(new A.RgbColorModelHex { Val = "5B9BD5" }),
            new A.Accent6Color(new A.RgbColorModelHex { Val = "70AD47" }),
            new A.Hyperlink(new A.RgbColorModelHex { Val = "0563C1" }),
            new A.FollowedHyperlinkColor(new A.RgbColorModelHex { Val = "954F72" }))
        { Name = "Office" };

        var fontScheme = new A.FontScheme(
            new A.MajorFont(new A.LatinFont { Typeface = "Calibri Light" }, new A.EastAsianFont { Typeface = "" }, new A.ComplexScriptFont { Typeface = "" }),
            new A.MinorFont(new A.LatinFont { Typeface = "Calibri" }, new A.EastAsianFont { Typeface = "" }, new A.ComplexScriptFont { Typeface = "" }))
        { Name = "Office" };

        var formatScheme = new A.FormatScheme(
            new A.FillStyleList(
                new A.SolidFill(new A.SchemeColor { Val = A.SchemeColorValues.PhColor }),
                new A.SolidFill(new A.SchemeColor { Val = A.SchemeColorValues.PhColor }),
                new A.SolidFill(new A.SchemeColor { Val = A.SchemeColorValues.PhColor })),
            new A.LineStyleList(
                new A.Outline(new A.SolidFill(new A.SchemeColor { Val = A.SchemeColorValues.PhColor })) { Width = 6350 },
                new A.Outline(new A.SolidFill(new A.SchemeColor { Val = A.SchemeColorValues.PhColor })) { Width = 12700 },
                new A.Outline(new A.SolidFill(new A.SchemeColor { Val = A.SchemeColorValues.PhColor })) { Width = 19050 }),
            new A.EffectStyleList(
                new A.EffectStyle(new A.EffectList()),
                new A.EffectStyle(new A.EffectList()),
                new A.EffectStyle(new A.EffectList())),
            new A.BackgroundFillStyleList(
                new A.SolidFill(new A.SchemeColor { Val = A.SchemeColorValues.PhColor }),
                new A.SolidFill(new A.SchemeColor { Val = A.SchemeColorValues.PhColor }),
                new A.SolidFill(new A.SchemeColor { Val = A.SchemeColorValues.PhColor })))
        { Name = "Office" };

        return new A.Theme(
            new A.ThemeElements(scheme, fontScheme, formatScheme),
            new A.ObjectDefaults(),
            new A.ExtraColorSchemeList())
        { Name = "Office Theme" };
    }
}
