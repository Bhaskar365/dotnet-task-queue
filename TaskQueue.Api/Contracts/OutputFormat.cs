namespace TaskQueue.Api.Contracts;

/// <summary>
/// Which document the job produces.
///
/// A property of the request, not of the deployment. Two users wanting different
/// formats at the same time is ordinary, and a global setting cannot serve both.
/// </summary>
public enum OutputFormat
{
    /// <summary>An .xlsx built from scratch, one worksheet per section, full detail.</summary>
    Spreadsheet,

    /// <summary>A .pptx built from a template, one slide per section, then merged.</summary>
    Presentation
}
