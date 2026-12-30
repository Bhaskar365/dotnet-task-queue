using System.Text.Json.Serialization;
using TaskQueue.Api.Components;
using TaskQueue.Api.Data;
using TaskQueue.Api.Documents;
using TaskQueue.Api.Jobs;
using TaskQueue.Api.Charts;
using TaskQueue.Api.Presentations;
using TaskQueue.Api.Queueing;

var builder = WebApplication.CreateBuilder(args);

builder.Services
    .AddControllers()
    // States serialize as "Queued" / "Completed" rather than 0 / 2. A numeric
    // enum in a public payload forces every client to keep a copy of the
    // ordering, and reordering the enum then breaks them silently.
    .AddJsonOptions(o => o.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter()));

builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();

// Blazor Server for the dashboard. It reads the same repository the API writes to,
// rather than calling the API over HTTP, so there is no second source of truth.
builder.Services.AddRazorComponents().AddInteractiveServerComponents();

builder.Services.Configure<DocumentOptions>(builder.Configuration.GetSection("Documents"));
builder.Services.Configure<TemplateOptions>(builder.Configuration.GetSection("Templates"));
builder.Services.Configure<StalledJobMonitorOptions>(builder.Configuration.GetSection("StalledJobMonitor"));

// Injected rather than calling DateTime.UtcNow directly, so the stalled-job rule
// can be tested without waiting in real time.
builder.Services.AddSingleton(TimeProvider.System);

var queueCapacity = builder.Configuration.GetValue("Queue:Capacity", 100);
builder.Services.AddSingleton<IBackgroundTaskQueue>(_ => new BackgroundTaskQueue(queueCapacity));

// No connection string configured means the in-memory store, so `dotnet run` works
// on a clean machine. State is lost on restart, which is the honest trade and the
// reason the SQL implementation exists.
var jobLogConnection = builder.Configuration.GetConnectionString("JobLog");
if (string.IsNullOrWhiteSpace(jobLogConnection))
{
    // Singleton: the dictionary IS the store. Scoped would discard it per request.
    builder.Services.AddSingleton<IJobRepository, InMemoryJobRepository>();
}
else
{
    // Scoped: one connection per unit of work, which is why the worker and the
    // monitor each open their own scope rather than sharing one.
    builder.Services.AddScoped<IJobRepository>(_ => new SqlJobRepository(jobLogConnection));
}

// Where report rows come from, independent of how the workbook is written.
var reportingConnection = builder.Configuration.GetConnectionString("Reporting");
if (string.IsNullOrWhiteSpace(reportingConnection))
{
    builder.Services.AddScoped<IReportDataSource, SyntheticReportDataSource>();
}
else
{
    builder.Services.AddScoped<IReportDataSource>(_ => new SqlReportDataSource(reportingConnection));
}

// Both generators are registered concretely; the selector picks one per request,
// because format belongs to the request rather than to the deployment.
builder.Services.AddScoped<SpreadsheetGenerator>();
builder.Services.AddScoped<PresentationGenerator>();
builder.Services.AddScoped<IDocumentGeneratorSelector, DocumentGeneratorSelector>();

// Presentation pipeline: template -> per-section decks -> merged deliverable.
builder.Services.AddScoped<ITemplateSource, GeneratedTemplateSource>();
builder.Services.AddScoped<IDeckMerger, DeckMerger>();
builder.Services.AddScoped<IChartBuilder, BarChartBuilder>();

// Singleton: the queue hands this to the worker after the request that queued the
// work has ended, so it must not belong to a scope. It opens its own.
builder.Services.AddSingleton<IReportJobRunner, ReportJobRunner>();

builder.Services.AddHostedService<QueuedHostedService>();
builder.Services.AddHostedService<StalledJobMonitor>();

var app = builder.Build();

if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

app.UseStaticFiles();
app.UseAntiforgery();

app.MapControllers();
app.MapRazorComponents<App>().AddInteractiveServerRenderMode();

app.MapGet("/health", (IBackgroundTaskQueue queue, IConfiguration config) => Results.Ok(new
{
    status = "ok",
    queueDepth = queue.Depth,
    jobStore = string.IsNullOrWhiteSpace(config.GetConnectionString("JobLog")) ? "in-memory" : "sql-server",
    dataSource = string.IsNullOrWhiteSpace(config.GetConnectionString("Reporting")) ? "synthetic" : "sql-server"
}));

app.Run();

/// <summary>Exposed so the test project can reference the entry point assembly.</summary>
public partial class Program;
