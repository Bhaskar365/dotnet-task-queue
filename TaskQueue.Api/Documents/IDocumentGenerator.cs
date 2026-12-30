using TaskQueue.Api.Contracts;
using TaskQueue.Api.Jobs;

namespace TaskQueue.Api.Documents;

/// <summary>
/// Produces the spreadsheet for one request.
///
/// WHY THIS INTERFACE EXISTS
/// -------------------------
/// A document library is typically reached like this:
///
///     DocumentLibrary.CopyTemplates();          // static
///     var writer = new DocumentLibrary();       // constructed inline
///     await writer.GenerateParallel(...);       // concrete type, no interface
///
/// None of that can be substituted in a test, so nothing above it can be tested
/// either - a controller test would generate real files on disk.
///
/// One interface fixes it. Exactly one class is allowed to touch the document SDK,
/// and everything else depends on this. The controller and the worker become
/// unit-testable with a mock, and document generation becomes a small number of
/// integration tests that assert a real file opens.
/// </summary>
public interface IDocumentGenerator
{
    /// <summary>
    /// Generate the document and return the path written.
    ///
    /// Must honour <paramref name="cancellationToken"/> between sections so that
    /// shutdown does not have to wait for a long report to finish, and should
    /// report each section through <paramref name="progress"/> so a job that takes
    /// minutes is distinguishable from one that has hung.
    /// </summary>
    Task<string> GenerateAsync(
        ReportRequest request,
        Guid jobId,
        IJobProgress? progress = null,
        CancellationToken cancellationToken = default);
}
