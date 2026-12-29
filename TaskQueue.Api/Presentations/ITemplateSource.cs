namespace TaskQueue.Api.Presentations;

/// <summary>
/// Supplies the deck that generation starts from.
///
/// Generation is template-driven: a deck is opened, placeholders are located and
/// filled, and the result is saved. It is not built from nothing. That matters
/// because layout then belongs to the template - a designer can move a placeholder
/// without anyone editing code.
///
/// An implementation may ship a .pptx on disk or author one at runtime. The
/// generator does not care which, which is what keeps branded templates out of
/// source control.
/// </summary>
public interface ITemplateSource
{
    /// <summary>
    /// Produce a working copy of the template and return its path. The caller owns
    /// the file and deletes it.
    ///
    /// A copy per job, never the original: generation mutates the file, and two
    /// concurrent jobs sharing one template corrupt each other. The original code
    /// this models called a shared CopyTemplates() on every request, which is a
    /// race whenever two requests overlap.
    /// </summary>
    Task<string> CreateWorkingCopyAsync(CancellationToken cancellationToken = default);
}
