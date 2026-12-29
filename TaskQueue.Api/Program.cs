using TaskQueue.Api.Documents;
using TaskQueue.Api.Jobs;
using TaskQueue.Api.Queueing;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddControllers();
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();

builder.Services.Configure<DocumentOptions>(builder.Configuration.GetSection("Documents"));
builder.Services.Configure<StalledJobMonitorOptions>(builder.Configuration.GetSection("StalledJobMonitor"));

// Injected rather than calling DateTime.UtcNow directly, so the stalled-job rule
// can be tested without waiting in real time.
builder.Services.AddSingleton(TimeProvider.System);

var queueCapacity = builder.Configuration.GetValue("Queue:Capacity", 100);
builder.Services.AddSingleton<IBackgroundTaskQueue>(_ => new BackgroundTaskQueue(queueCapacity));

// No connection string configured means the in-memory store, so `dotnet run`
// works on a clean machine with no database. State is lost on restart, which is
// the honest trade and the reason the SQL implementation exists.
var connectionString = builder.Configuration.GetConnectionString("JobLog");
if (string.IsNullOrWhiteSpace(connectionString))
{
    // Singleton: the dictionary IS the store. Scoped would discard it per request.
    builder.Services.AddSingleton<IJobRepository, InMemoryJobRepository>();
}
else
{
    // Scoped: one connection per unit of work, which is why the worker and the
    // monitor each open their own scope rather than sharing one.
    builder.Services.AddScoped<IJobRepository>(_ => new SqlJobRepository(connectionString));
}

builder.Services.AddScoped<IDocumentGenerator, SpreadsheetGenerator>();

builder.Services.AddHostedService<QueuedHostedService>();
builder.Services.AddHostedService<StalledJobMonitor>();

var app = builder.Build();

if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

app.MapControllers();

app.MapGet("/health", (IBackgroundTaskQueue queue, IConfiguration config) => Results.Ok(new
{
    status = "ok",
    queueDepth = queue.Depth,
    store = string.IsNullOrWhiteSpace(config.GetConnectionString("JobLog")) ? "in-memory" : "sql-server"
}));

app.Run();

/// <summary>Exposed so the test project can reference the entry point assembly.</summary>
public partial class Program;
