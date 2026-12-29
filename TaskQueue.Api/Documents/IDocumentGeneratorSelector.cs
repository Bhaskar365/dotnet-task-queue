using TaskQueue.Api.Contracts;
using TaskQueue.Api.Presentations;

namespace TaskQueue.Api.Documents;

/// <summary>
/// Picks the generator for a requested format.
///
/// This exists because format belongs to the request. Registering one
/// <see cref="IDocumentGenerator"/> and choosing it from configuration means the
/// whole deployment produces one format, so two users wanting different outputs at
/// the same time cannot both be served.
///
/// Resolving through the scope's provider rather than holding instances keeps both
/// generators scoped: each still gets its own data source and template source per
/// unit of work.
/// </summary>
public interface IDocumentGeneratorSelector
{
    IDocumentGenerator For(OutputFormat format);
}

public sealed class DocumentGeneratorSelector : IDocumentGeneratorSelector
{
    private readonly IServiceProvider _provider;

    public DocumentGeneratorSelector(IServiceProvider provider) => _provider = provider;

    public IDocumentGenerator For(OutputFormat format) => format switch
    {
        OutputFormat.Spreadsheet => _provider.GetRequiredService<SpreadsheetGenerator>(),
        OutputFormat.Presentation => _provider.GetRequiredService<PresentationGenerator>(),

        // Reachable only if the enum gains a member without a generator. Throwing
        // beats silently falling back to a spreadsheet the caller did not ask for.
        _ => throw new ArgumentOutOfRangeException(nameof(format), format, "No generator for this format.")
    };
}
