# Asynchronous report generation in ASP.NET Core

Spreadsheet generation that takes minutes per request, moved off the request thread
onto a bounded work queue, so the API answers immediately and clients poll for
status instead of holding a connection open.

.NET 8 · bounded `System.Threading.Channels` · hosted `BackgroundService` workers ·
OpenXML SDK · SQL Server or in-memory job state · 34 tests

---

## The problem

Generating a report means opening a document, writing data into one worksheet per
section, and saving. For a request with many sections that runs for minutes. Doing
it inside an HTTP request means:

- the request holds a thread and a connection for the whole generation
- a client timeout discards work that was nearly finished
- concurrent requests compete for the same worker threads
- nobody can tell whether their report is running, finished, or dead

So generation does not happen in the request. The request validates the input,
records the job, puts a work item on a queue, and returns `202 Accepted` with a job
id and a `Location` header pointing at the status endpoint.

---

## Design

```
POST /api/reports   (or the dashboard form)
       |
       v
  job recorded as Queued  ---------------------> SQL Server (or in-memory)
       |
       v
  bounded Channel<Func<CancellationToken, Task>>      capacity 100, FullMode = Wait
       |
       v
  QueuedHostedService  (BackgroundService)
       |
       +-- opens a NEW DI scope per work item
       +-- IReportDataSource.GetSectionAsync(...)      where the rows come from
       +-- IDocumentGenerator.GenerateAsync(...)       how the workbook is written
       +-- marks Processing -> Completed / Failed
       |
  StalledJobMonitor  (BackgroundService, sweeps on an interval)
       |
       +-- closes out jobs stuck in Processing past a threshold
       v
  /                             Blazor dashboard, polls every 2s
  /new                          submit form
  GET /api/reports/{jobId}      job state
  GET /api/reports              recent jobs
  GET /api/reports/queue        current queue depth
  GET /health                   queue depth, which store and source are active
  /swagger                      API explorer
```

### The dashboard

A Blazor Server page at `/` lists recent jobs and refreshes every two seconds, so
you can watch a job move `Queued` → `Processing` → `Completed` with its duration
and output path. `/new` submits one.

It reads the repository directly rather than calling its own API over HTTP. Going
through HTTP would mean a second code path to the same data and a second place for
it to disagree. Polling rather than pushing is deliberate too: a push would need
the worker to notify the UI, which couples them and shows nothing when a second
instance ran the job. Polling reads the same persisted state the API does, so the
dashboard is correct regardless of which instance did the work.

### Where data comes from

`IReportDataSource` is separate from `IDocumentGenerator` on purpose: one answers
"what data", the other "what file". Collapsing them is what makes a generator
impossible to reuse, because every new data shape then needs a new generation
method rather than a new query.

`ReportDataSet` carries column names alongside rows, so the writer handles any
shape of tabular data and changing the query does not touch the writer. Two
implementations: synthetic (deterministic, the default, no database) and SQL
Server.

### Four decisions worth explaining

**Bounded, not unbounded.** `Channel.CreateBounded(capacity)` with `FullMode = Wait`
applies backpressure: at capacity the producer waits rather than the queue growing
until the process runs out of memory, which would surface later and somewhere
unrelated. A request that cannot be queued is something you want to find out about
immediately. `BackgroundTaskQueueTests.Enqueue_waits_when_the_queue_is_full` pins it.

**A DI scope per work item, not per request.** The work item runs long after the
HTTP request ended, so capturing a scoped service from the controller hands the
worker a `DbContext` or connection that is already disposed. Each work item opens
its own scope:

```csharp
using var scope = _scopeFactory.CreateScope();
var jobs = scope.ServiceProvider.GetRequiredService<IJobRepository>();
```

This is the most common bug in .NET background processing, and it only shows up
under load — a fast request can finish before the worker even starts.

**Job state is persisted, not held in memory.** An in-memory dictionary loses every
in-flight job on restart and cannot answer "what ran last week". `IJobRepository`
has two implementations: in-memory by default so the API runs with no database, and
SQL Server when a connection string is configured.

**Jobs that stall are closed out.** A worker killed mid-generation leaves a row in
`Processing` for ever: the dashboard reports work in flight that no longer exists
and the user waits on nothing. `StalledJobMonitor` sweeps on an interval and closes
anything processing past a threshold, recording `Stalled` rather than `Failed` —
a job that failed told you why; a job that stalled stopped reporting, which is a
different operational signal.

---

## Why the interfaces exist

Two seams carry most of the value, and both were added for testability rather than
for abstraction's own sake.

**`IDocumentGenerator`** is the only thing that touches the OpenXML SDK. Calling a
document library through static methods and inline `new` leaves no seam, so nothing
above it can be tested either — a controller test would write real spreadsheets to
disk on every run. One interface makes the controller and the worker unit-testable
with a mock, and reduces document generation to a handful of integration tests that
assert a real file opens.

**`IJobRepository`** keeps every SQL statement in one place. The alternative — raw
`SqlConnection` and inline SQL inside a `BackgroundService` — cannot be tested
without a live database, and that is how the following bug survived:

```sql
WHERE State = 'Processing' OR State = 'Failed'
  AND CompletedOn IS NULL
  AND DATEDIFF(MINUTE, CreatedOn, GETUTCDATE()) >= 5
```

`AND` binds tighter than `OR`, so SQL reads that as:

```sql
WHERE State = 'Processing'
   OR (State = 'Failed' AND CompletedOn IS NULL AND DATEDIFF(...) >= 5)
```

Every row in `Processing` was failed regardless of age — a job that started ten
seconds earlier was killed on the next sweep, and the age guard never applied to
the state it was written for. Behind an interface the rule is five assertions, and
`StalledJobMonitorTests.Does_not_fail_a_job_that_started_recently` is the one that
would have caught it.

Note also that the age is measured from `StartedOnUtc`, not `CreatedOnUtc`. Time
spent waiting in the queue is not evidence of a fault.

---

## OpenXML rather than Office Interop

`SpreadsheetGenerator` writes the file format directly through the OpenXML SDK.
Office Interop drives a real Office installation over COM: it requires Office
licensed on the server, is not supported by Microsoft for server-side automation,
is not thread-safe, and leaks processes when a caller dies mid-document. OpenXML
has no Office dependency and no COM lifetime to manage.

---

## Running it

No database required. The API starts with the in-memory store and synthetic data.

```bash
dotnet restore
dotnet run --project TaskQueue.Api
```

Open the URL it prints. The dashboard is at `/`, the submit form at `/new`, the
API explorer at `/swagger`.

From the command line instead:

```bash
curl -X POST http://localhost:5221/api/reports \
  -H "Content-Type: application/json" \
  -d '{"reportName":"Quarterly Sales","requestedBy":"me","rowsPerSection":500,
       "sections":["North","South","East","West"]}'
```

```json
{ "jobId": "57663b77-...", "state": "Queued", "outputPath": null }
```

The POST returns immediately. Poll `/api/reports/{jobId}` and the state becomes
`Completed`, with `outputPath` pointing at the `.xlsx`.

### With SQL Server

```bash
sqlcmd -S (localdb)\MSSQLLocalDB -i db/schema.sql

dotnet user-secrets set "ConnectionStrings:JobLog" "<connection string>" --project TaskQueue.Api
dotnet user-secrets set "ConnectionStrings:Reporting" "<connection string>" --project TaskQueue.Api
```

Set through user secrets, never in `appsettings.json`. The committed config holds
structure only, no values. `JobLog` switches job state to SQL; `Reporting`
switches the data source. They are independent — either, both, or neither.

### Configuration

| key | default | meaning |
|:--|:--|:--|
| `Queue:Capacity` | 100 | bounded channel size |
| `StalledJobMonitor:SweepInterval` | 00:03:00 | how often to sweep |
| `StalledJobMonitor:StalledAfter` | 00:15:00 | must exceed the slowest legitimate report |
| `Documents:OutputDirectory` | temp path | where workbooks are written |
| `ConnectionStrings:JobLog` | unset | unset means in-memory job state |
| `ConnectionStrings:Reporting` | unset | unset means synthetic data |

---

## Tests

```bash
dotnet test
```

34 tests, no database and no network required.

| file | covers |
|:--|:--|
| `BackgroundTaskQueueTests` | ordering, depth, backpressure at capacity, cancellation, argument validation |
| `QueuedHostedServiceTests` | work executes, one failing job does not stop the worker, clean shutdown |
| `StalledJobMonitorTests` | the precedence regression, queued jobs untouched, finished jobs never reopened |
| `ReportsControllerTests` | 202 with a job id, nothing generated during the request, completion and failure recorded |
| `SpreadsheetGeneratorTests` | the file opens, one sheet per section, duplicate and over-long names, forbidden characters, cancellation |

The spreadsheet tests write real files to a temp directory and delete it afterwards.
They assert the workbook's shape, not its formatting — asserting on cell styling is
brittle and tells you nothing a reader of the file would not see immediately.

---

## Limitations

**Single instance.** The queue lives in process memory, so two instances behind a
load balancer each keep their own, and a job enqueued on one does not exist on the
other. Scaling out needs a shared broker. An in-process channel is deliberately the
simpler choice for a single service, and job state is already external, so the
dashboard stays consistent either way.

**Sequential processing.** One work item at a time. Generation is CPU and file-IO
bound, so parallelism on a small host trades throughput for contention and makes
durations unpredictable. A configured worker count would be the way to add it, not
an unawaited `Task.Run`.

**No authentication.** `RequestedBy` is taken from the request body and trusted.
Real deployments would take it from the authenticated principal.

**Synthetic data.** The generator writes deterministic sample rows rather than
reading a real source, so the repository demonstrates the pipeline rather than any
particular dataset.
