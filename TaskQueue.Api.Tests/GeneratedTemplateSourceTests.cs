using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TaskQueue.Api.Presentations;
using P = DocumentFormat.OpenXml.Presentation;

namespace TaskQueue.Api.Tests;

/// <summary>
/// The template is authored in code rather than committed as a .pptx, so it needs
/// validating like any other output. A binary template in source control cannot be
/// reviewed in a diff; a generated one can be tested.
/// </summary>
public sealed class GeneratedTemplateSourceTests
{
    private static GeneratedTemplateSource CreateSource()
        => new(Options.Create(new TemplateOptions
        {
            WorkingDirectory = Path.Combine(Path.GetTempPath(), "taskqueue-tpl-tests", Guid.NewGuid().ToString("N"))
        }), NullLogger<GeneratedTemplateSource>.Instance);

    [Fact]
    public async Task Produces_a_file_that_opens_as_a_presentation()
    {
        var path = await CreateSource().CreateWorkingCopyAsync();

        try
        {
            Assert.True(File.Exists(path));
            using var document = PresentationDocument.Open(path, isEditable: false);
            Assert.NotNull(document.PresentationPart);
            Assert.Single(document.PresentationPart!.SlideParts);
        }
        finally
        {
            File.Delete(path);
        }
    }

    /// <summary>
    /// The strict check. OpenXML will happily write a package that PowerPoint then
    /// refuses to open - a slide master without a theme is the classic example -
    /// so the SDK validator is the only way to know the file is actually sound.
    /// </summary>
    [Fact]
    public async Task Passes_openxml_schema_validation()
    {
        var path = await CreateSource().CreateWorkingCopyAsync();

        try
        {
            using var document = PresentationDocument.Open(path, isEditable: false);
            var errors = new OpenXmlValidator().Validate(document).ToList();

            Assert.True(
                errors.Count == 0,
                "Validation errors:\n" + string.Join("\n", errors.Select(e => $"  {e.Path?.XPath}: {e.Description}")));
        }
        finally
        {
            File.Delete(path);
        }
    }

    /// <summary>
    /// The named placeholders are the contract between template and generator.
    /// If a name changes here, generation silently fills nothing, so the names are
    /// asserted rather than assumed.
    /// </summary>
    [Theory]
    [InlineData(GeneratedTemplateSource.TitleShape)]
    [InlineData(GeneratedTemplateSource.SubtitleShape)]
    [InlineData(GeneratedTemplateSource.TableShape)]
    public async Task Contains_the_named_placeholder(string shapeName)
    {
        var path = await CreateSource().CreateWorkingCopyAsync();

        try
        {
            using var document = PresentationDocument.Open(path, isEditable: false);
            var names = document.PresentationPart!.SlideParts
                .SelectMany(s => s.Slide.Descendants<P.NonVisualDrawingProperties>())
                .Select(p => p.Name?.Value)
                .ToList();

            Assert.Contains(shapeName, names);
        }
        finally
        {
            File.Delete(path);
        }
    }

    /// <summary>
    /// A copy per job, never a shared original. Two concurrent jobs mutating one
    /// template corrupt each other, which is the race in calling a shared
    /// CopyTemplates() on every request.
    /// </summary>
    [Fact]
    public async Task Each_call_returns_a_separate_file()
    {
        var source = CreateSource();
        var first = await source.CreateWorkingCopyAsync();
        var second = await source.CreateWorkingCopyAsync();

        try
        {
            Assert.NotEqual(first, second);
            Assert.True(File.Exists(first));
            Assert.True(File.Exists(second));
        }
        finally
        {
            File.Delete(first);
            File.Delete(second);
        }
    }
}
