using DocumentFormat.OpenXml.Packaging;
using P = DocumentFormat.OpenXml.Presentation;

namespace TaskQueue.Api.Presentations;

/// <summary>
/// Combines per-section decks into one deliverable, the final stage of the
/// pipeline.
/// </summary>
public interface IDeckMerger
{
    /// <summary>
    /// Merge <paramref name="sourceDecks"/> in order into a new file at
    /// <paramref name="destinationPath"/>. Sources are left untouched.
    /// </summary>
    Task MergeAsync(
        IReadOnlyList<string> sourceDecks,
        string destinationPath,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Merges by cloning slide parts between packages.
///
/// A slide is not self-contained: it references a layout, which references a
/// master, which references a theme, plus any images or charts it uses. Copying
/// the slide XML alone produces a file that opens to a blank or broken slide.
///
/// PresentationPart.AddPart(sourceSlidePart) deep-copies the part and everything
/// it relates to, returning a new part with a fresh relationship id. That is why
/// this is short: the SDK handles the subtree, and the remaining work is giving
/// each slide a unique SlideId and appending it to the list in order.
/// </summary>
public sealed class DeckMerger : IDeckMerger
{
    private readonly ILogger<DeckMerger> _logger;

    public DeckMerger(ILogger<DeckMerger> logger) => _logger = logger;

    public Task MergeAsync(
        IReadOnlyList<string> sourceDecks,
        string destinationPath,
        CancellationToken cancellationToken = default)
    {
        if (sourceDecks.Count == 0)
        {
            throw new ArgumentException("At least one source deck is required.", nameof(sourceDecks));
        }

        // The first deck becomes the base, so the result inherits a real master,
        // layout and theme rather than needing them rebuilt.
        File.Copy(sourceDecks[0], destinationPath, overwrite: true);

        if (sourceDecks.Count == 1)
        {
            return Task.CompletedTask;
        }

        using var destination = PresentationDocument.Open(destinationPath, isEditable: true);
        var presentationPart = destination.PresentationPart
            ?? throw new InvalidOperationException("Destination has no presentation part.");

        var slideIdList = presentationPart.Presentation.SlideIdList
            ?? throw new InvalidOperationException("Destination has no slide id list.");

        // Slide ids must be unique and are conventionally >= 256. Continuing from
        // the highest existing id avoids colliding with the base deck's slides.
        var nextId = slideIdList.ChildElements
            .OfType<P.SlideId>()
            .Select(s => s.Id?.Value ?? 255U)
            .DefaultIfEmpty(255U)
            .Max() + 1;

        foreach (var sourcePath in sourceDecks.Skip(1))
        {
            cancellationToken.ThrowIfCancellationRequested();

            using var source = PresentationDocument.Open(sourcePath, isEditable: false);
            var sourcePresentation = source.PresentationPart;

            if (sourcePresentation is null)
            {
                _logger.LogWarning("Skipping {Path}: no presentation part", sourcePath);
                continue;
            }

            foreach (var sourceSlide in SlidesInOrder(sourcePresentation))
            {
                var copied = presentationPart.AddPart(sourceSlide);

                slideIdList.Append(new P.SlideId
                {
                    Id = nextId++,
                    RelationshipId = presentationPart.GetIdOfPart(copied)
                });
            }
        }

        presentationPart.Presentation.Save();

        _logger.LogDebug("Merged {Count} deck(s) into {Path}", sourceDecks.Count, destinationPath);
        return Task.CompletedTask;
    }

    /// <summary>
    /// Slides in presentation order, which is the SlideIdList order - not the order
    /// SlideParts happen to enumerate in. Relying on part enumeration gives a deck
    /// whose slides are shuffled, and it is not reliably reproducible.
    /// </summary>
    private static IEnumerable<SlidePart> SlidesInOrder(PresentationPart presentationPart)
    {
        var ids = presentationPart.Presentation.SlideIdList?.ChildElements.OfType<P.SlideId>()
                  ?? Enumerable.Empty<P.SlideId>();

        foreach (var id in ids)
        {
            if (id.RelationshipId?.Value is { } relationshipId)
            {
                yield return (SlidePart)presentationPart.GetPartById(relationshipId);
            }
        }
    }
}
