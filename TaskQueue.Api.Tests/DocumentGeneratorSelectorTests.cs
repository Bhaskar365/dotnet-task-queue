using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using TaskQueue.Api.Charts;
using TaskQueue.Api.Contracts;
using TaskQueue.Api.Data;
using TaskQueue.Api.Documents;
using TaskQueue.Api.Presentations;

namespace TaskQueue.Api.Tests;

/// <summary>
/// Format is a property of the request, so the wrong generator for a format is a
/// silent fault: the job completes and produces a file, just not the one asked for.
/// </summary>
public sealed class DocumentGeneratorSelectorTests
{
    private static IDocumentGeneratorSelector CreateSelector()
    {
        var services = new ServiceCollection();

        services.AddLogging(b => b.AddProvider(NullLoggerProvider.Instance));
        services.AddOptions();
        services.AddScoped<IReportDataSource, SyntheticReportDataSource>();
        services.AddScoped<ITemplateSource, GeneratedTemplateSource>();
        services.AddScoped<IDeckMerger, DeckMerger>();
        services.AddScoped<IChartBuilder, BarChartBuilder>();
        services.AddScoped<SpreadsheetGenerator>();
        services.AddScoped<PresentationGenerator>();
        services.AddScoped<IDocumentGeneratorSelector, DocumentGeneratorSelector>();

        return services.BuildServiceProvider().GetRequiredService<IDocumentGeneratorSelector>();
    }

    [Fact]
    public void Spreadsheet_resolves_the_spreadsheet_generator()
        => Assert.IsType<SpreadsheetGenerator>(CreateSelector().For(OutputFormat.Spreadsheet));

    [Fact]
    public void Presentation_resolves_the_presentation_generator()
        => Assert.IsType<PresentationGenerator>(CreateSelector().For(OutputFormat.Presentation));

    /// <summary>
    /// Adding an enum member without a generator must fail loudly. Falling back to
    /// a spreadsheet would hand the caller a format they did not request.
    /// </summary>
    [Fact]
    public void An_unmapped_format_throws()
        => Assert.Throws<ArgumentOutOfRangeException>(
            () => CreateSelector().For((OutputFormat)999));

    /// <summary>Every enum member must map to something.</summary>
    [Theory]
    [InlineData(OutputFormat.Spreadsheet)]
    [InlineData(OutputFormat.Presentation)]
    public void Every_declared_format_resolves(OutputFormat format)
        => Assert.NotNull(CreateSelector().For(format));

    [Fact]
    public void Request_defaults_to_spreadsheet()
        => Assert.Equal(OutputFormat.Spreadsheet, new ReportRequest().Format);
}
