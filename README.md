# Asynchronous report generation in ASP.NET Core

Document generation that takes minutes per request, moved off the request thread
onto a bounded work queue, so the API answers immediately and clients poll for
status instead of holding a connection open.

.NET 8 · bounded `System.Threading.Channels` · hosted `BackgroundService` workers ·
OpenXML SDK, spreadsheet and template-driven presentation pipelines ·
SQL Server or in-memory job state · Blazor dashboard · 98 tests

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

```mermaid
flowchart TD
    A["POST /api/reports<br/>or the Blazor form at /new"]
    S[("Job store<br/>SQL Server JobLog<br/>or in-memory")]
    C(["Caller<br/>polls for status"])
    Q{{"BackgroundTaskQueue<br/>bounded Channel<br/>capacity 100 · FullMode = Wait"}}
    W["QueuedHostedService<br/>BackgroundService<br/>one work item at a time"]
    R["ReportJobRunner<br/>opens a NEW DI scope"]
    G{"IDocumentGeneratorSelector<br/>reads request.OutputFormat"}
    XL["SpreadsheetGenerator<br/>one worksheet per section"]
    PP["PresentationGenerator<br/>template → section decks → merge"]
    CH["BarChartBuilder<br/>cached values + embedded workbook"]
    D["IReportDataSource<br/>synthetic or SQL"]
    M["StalledJobMonitor<br/>BackgroundService<br/>sweeps on an interval"]
    DASH["Blazor dashboard at /<br/>polls every 2s"]

    A -->|"1 · record as Queued"| S
    A -->|"2 · enqueue work item"| Q
    A -->|"3 · 202 Accepted + job id"| C

    Q --> W
    W --> R
    R --> G
    G -->|Spreadsheet| XL
    G -->|Presentation| PP
    PP --> CH
    XL --> D
    PP --> D

    R -.->|"Processing · per-section progress · Completed / Failed"| S
    M -.->|"close out jobs stuck in Processing"| S
    S -.->|"reads the same state the API does"| DASH
```

Solid arrows are the path a report takes. Dashed arrows are state: everything that
reports or reads status goes through the job store, never directly to the UI.

| endpoint | purpose |
|:--|:--|
| `POST /api/reports` | queue a report, returns `202` with a job id |
| `GET /api/reports/{jobId}` | one job's state, including the stage it has reached |
| `GET /api/reports` | recent jobs |
| `GET /api/reports/queue` | current queue depth |
| `GET /health` | queue depth, which store and data source are active |
| `/` · `/new` | dashboard and submit form |
| `/swagger` | API explorer |

### Concurrency: what is and is not parallel here

Worth being precise, because "asynchronous" and "parallel" get used
interchangeably and they are not the same thing.

**Concurrent.** The HTTP request thread and the queue worker are independent. A
request records the job, drops a work item on the channel and returns, while the
worker processes items on its own. Every step is `async`/`await` over real I/O, so
no thread sits blocked waiting on a disk write or a database round trip. The
channel itself is thread-safe and accepts writers from any number of request
threads at once.

**Not parallel.** `QueuedHostedService` runs one work item at a time:

```csharp
var workItem = await _taskQueue.DequeueAsync(stoppingToken);
await workItem(stoppingToken);
```

That `await` is the decision. Jobs run in the order they were queued, one after
another, and the sections within a job are sequential too. Four reports queued
together finish in sequence, not at once.

**Why.** Generation is CPU and file-I/O bound. Running several on a small host
trades throughput for contention and makes any individual report's duration
unpredictable, which matters when a user is watching a progress indicator. In-order
processing is also a property worth having: it makes queue depth mean something.

**How you would add it.** Start *n* workers reading the same channel, with *n* from
configuration. What you must not do is replace the `await` with
`_ = Task.Run(() => workItem(token))`. That returns to the dequeue loop
immediately, so the channel drains as fast as it fills, the bound stops applying,
nothing observes the task, and a failure inside it is unhandled. The queue would
appear to be working perfectly while providing none of the guarantees it exists
for.

### The dashboard

A Blazor Server page at `/` lists recent jobs and refreshes every two seconds, so
you can watch a job move `Queued` → `Processing` → `Completed` with its duration,
the stage it has reached, and its output path. `/new` submits one.

A job in `Processing` shows a spinner and the section it is on — "Section 2 of 4:
South". The spinner is rendered only for jobs the **store** reports as processing,
so it stops when the work stops. A spinner driven by a browser timer keeps turning
after a worker has died, which is worse than no indicator at all: it reports
progress that is not happening.

Progress is written to the job store by the generator, not pushed to the browser,
for the same reason the dashboard polls rather than subscribes. A push shows nothing
to someone who opens the page halfway through a job, and nothing at all when
another instance is the one doing the work.

It reads the repository directly rather than calling its own API over HTTP. Going
through HTTP would mean a second code path to the same data and a second place for
it to disagree. Polling rather than pushing is deliberate too: a push would need
the worker to notify the UI, which couples them and shows nothing when a second
instance ran the job. Polling reads the same persisted state the API does, so the
dashboard is correct regardless of which instance did the work.

### Seeing it work

Synthetic sections generate in milliseconds, so out of the box every job goes
`Queued` → `Completed` between two polls and the queue looks like it does nothing.
`Documents:SimulatedWorkPerSection` adds a cancellable pause per section;
development configuration sets it to two seconds, production configuration leaves
it unset, and the default is `TimeSpan.Zero`.

It makes the demo representative of a system whose reports took minutes, rather
than making it slow. With it set you can watch a job hold `Processing` while its
stage advances, see `Queue depth` build as more arrive, and watch them complete in
the order they were queued.

## Two output pipelines

Both satisfy `IDocumentGenerator`. Which one runs is chosen **per request**, by the
`format` field, not by configuration — two users wanting different formats at the
same time is ordinary, and a global setting cannot serve both. The dashboard form
has a dropdown; the API takes `"format": "Spreadsheet"` or `"Presentation"`.

### Spreadsheet (default)

Writes an `.xlsx` from scratch, one worksheet per section, with full row detail.
Handles Excel's constraints on sheet names: 31 characters, no `: \ / ? * [ ]`, no
duplicates within a workbook.

### Presentation

Template-driven, and a closer match to how document pipelines are usually built:

```
ITemplateSource.CreateWorkingCopyAsync()     a copy per section, never the original
        |
        v
locate named placeholders, fill from IReportDataSource
        |
        v
one deck saved per section
        |
        v
IDeckMerger.MergeAsync(decks, final)         merged into one deliverable
        |
        v
intermediates deleted
```

**Shapes are located by name, and that is the point.** Every shape in a `.pptx`
carries a name in `NonVisualDrawingProperties.Name`. This looks placeholders up by
name — `ph-title`, `ph-subtitle`, `ph-table`, `ph-chart` — and writes into them.

The alternative, which systems like this usually grow into, is computing layout in
code: walking to a slide by index, reaching a shape by position, setting `Offset`
and `Extents` by hand. That works, and it puts layout in C#. Every new template
variant then needs its own generation method because the coordinates differ, and a
system with fifty variants ends up with fifty near-identical methods and thousands
of hardcoded coordinates.

Name-based lookup inverts it. Layout belongs to the template, where a designer can
change it without a deployment, and one generator serves every template honouring
the naming contract.

`ph-table` works slightly differently from the two text placeholders. The generator
reads its position and size, deletes it, and puts a real PowerPoint table — `a:tbl`
inside a `GraphicFrame` — in exactly that space. So the table is a table that a
reader can select, sort and restyle, while the template still decides where it sits
and how large it is. The first attempt wrote pipe-delimited text into the shape
instead; that renders as ragged columns, because a proportional font gives `|` no
fixed width, and no structural assertion would have flagged it.

`ph-chart` works the same way and swaps in a chart. That one is worth its own
section.

### A chart stores its numbers twice

This is the part of OpenXML that bites, and it is why charts are harder than tables
by a wide margin. Every chart in a `.pptx` holds the same figures in two places:

1. **a cache** in the chart XML — `c:numCache` for values, `c:strCache` for category
   labels
2. **a complete `.xlsx` workbook**, embedded in the package as a binary part

PowerPoint draws the chart from the cache. It never opens the workbook to render;
the workbook is what appears when a reader chooses **Edit Data**. Nothing in the
file format keeps the two in step, so there are two ways to be wrong and they fail
differently:

| what you wrote | what happens |
|:--|:--|
| cache only | chart renders correctly, **Edit Data** opens a blank or contradictory sheet |
| workbook only | workbook is right, and **the slide shows no bars, or last month's** |

The second is the dangerous one. The file opens, passes schema validation, has every
relationship intact, and quietly shows the wrong figures to whoever is reading the
deck. Nothing structural detects it, because structurally nothing is wrong — the two
parts are both valid and they disagree.

`BarChartBuilder` writes both from a single `ChartSeries`, and derives the cache's
cell-range formulas (`Sheet1!$B$2:$B$9`) from the same row count that lays out the
worksheet, so the ranges cannot address rows the workbook does not have.
`ChartIntegrityTests.Cached_values_match_the_embedded_workbook` opens the saved
package, reads the cache, opens the embedded workbook, and compares them. That
comparison is the only check that can catch this class of fault.

One more trap worth naming: numbers in the file format are always invariant. On a
machine whose locale uses a comma decimal separator, a careless `ToString()` writes
`1234,56` into `c:v`. The package still opens. The chart reads it as `123456` or
drops the point, so the deck is wrong by two orders of magnitude in one region and
correct in another. `Numbers_are_invariant_under_a_comma_decimal_culture` pins it.

**The template is authored in code, not committed as a `.pptx`.** A binary template
cannot be reviewed in a diff, so nobody notices when branding or client content
creeps in. A generated one is guaranteed to carry no logo, no theme and no
trademark, and it can be tested — `GeneratedTemplateSourceTests` validates it
against the OpenXML schema and asserts every placeholder name exists. Swapping in
a real `.pptx` means one new `ITemplateSource`; nothing else changes.

**Merging clones slide parts between packages.** A slide is not self-contained: it
references a layout, which references a master, which references a theme.
`PresentationPart.AddPart(sourceSlidePart)` deep-copies the part and everything it
relates to, which is why `DeckMerger` is short. The remaining work is giving each
slide a unique `SlideId` and appending them in `SlideIdList` order rather than part
enumeration order, which is not reliably the same.

```bash
# switch pipelines
Documents__Format=Presentation dotnet run --project TaskQueue.Api
```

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
| `Documents:OutputDirectory` | temp path | where output is written |
| `Documents:SimulatedWorkPerSection` | `00:00:00` | demo pause per section; Development sets `00:00:02` |
| `Templates:WorkingDirectory` | temp path | where intermediate decks are built |
| `ConnectionStrings:JobLog` | unset | unset means in-memory job state |
| `ConnectionStrings:Reporting` | unset | unset means synthetic data |

Output format is not configuration. It is `outputFormat` on the request, because one
deployment serves both formats and the caller is the one who knows which it wants.

---

## Tests

```bash
dotnet test
```

98 tests, no database and no network required.

| file | covers |
|:--|:--|
| `BackgroundTaskQueueTests` | ordering, depth, backpressure at capacity, cancellation, argument validation |
| `QueuedHostedServiceTests` | work executes, one failing job does not stop the worker, clean shutdown |
| `StalledJobMonitorTests` | the precedence regression, queued jobs untouched, finished jobs never reopened |
| `ReportsControllerTests` | 202 with a job id, nothing generated during the request, completion and failure recorded |
| `SpreadsheetGeneratorTests` | the file opens, one sheet per section, duplicate and over-long names, forbidden characters, cancellation |
| `GeneratedTemplateSourceTests` | schema validation, every placeholder name present, a separate copy per call |
| `PresentationGeneratorTests` | schema validation, one slide per section, unique slide ids, placeholders actually filled, intermediates cleaned up |
| `DocumentGeneratorSelectorTests` | each format resolves to its generator, an unmapped format throws rather than falling back |
| `PackageIntegrityTests` | relationships resolve both ways, one layout and one master survive a merge, the table has the expected columns and rows, no placeholder text remains |
| `ChartSeriesTests` | which column becomes the series, empty and mixed columns, point caps, categories and values staying the same length |
| `ChartIntegrityTests` | the slide's chart reference resolves, every chart carries an embedded workbook, **the cache matches that workbook**, formulas address rows that exist, numbers stay invariant under a comma-decimal culture |
| `ReportJobRunnerTests` | Processing then Completed, a failure recorded and rethrown, cancellation not recorded as a failure, the generator actually receives a progress sink |
| `ProgressReportingTests` | every section reported, the merge reported separately, a configured pause is applied and stays cancellable |
| `JobProgressPersistenceTests` | progress readable while running, cleared on completion, kept on failure |

The document tests write real files to a temp directory and delete it afterwards.
They assert each package's shape and validate it against the OpenXML schema, and
nothing about formatting — asserting on styling is brittle and tells you nothing a
reader of the file would not see immediately.

Three of them are worth singling out.

`Passes_openxml_schema_validation` exists because OpenXML will happily write a
package that PowerPoint then refuses to open; a slide master without a theme is the
classic example, and the SDK validator catches it where no assertion about the
object model would.

`Every_slide_layout_relates_back_to_a_slide_master` exists because the schema
validator is not enough, which this repository learned the hard way. The schema
describes the XML *inside* each part. It says nothing about the relationships
*between* parts, so a package can be fully schema-valid and still structurally
broken. The real defect: `masterPart.AddNewPart<SlideLayoutPart>()` creates
master → layout but not its reverse, which left `ppt/slideLayouts/_rels/` empty and
the layout orphaned. Validation passed, every structural assertion passed, and
PowerPoint offered to repair the file on open. Schema validity and package integrity
are separate properties and need separate tests.

`Fills_the_named_placeholders` asserts that `{{title}}` is *gone* — if a shape
lookup silently misses, the deck still opens and still looks plausible, it just says
`{{title}}`.

---

## Limitations

**Single instance.** The queue lives in process memory, so two instances behind a
load balancer each keep their own, and a job enqueued on one does not exist on the
other. Scaling out needs a shared broker. An in-process channel is deliberately the
simpler choice for a single service, and job state is already external, so the
dashboard stays consistent either way.

**Sequential processing.** One work item at a time, by choice rather than by
omission — see [Concurrency](#concurrency-what-is-and-is-not-parallel-here) for
what that does and does not mean, and for the wrong way to change it.

**Stall detection still measures elapsed time, not progress.** Now that jobs report
a stage, a stuck job could be identified by its stage not advancing, which is a far
better signal than a fixed threshold that has to exceed the slowest legitimate
report. Doing that properly means storing a last-progress timestamp and sweeping on
it; the threshold approach is what is implemented.

**No authentication.** `RequestedBy` is taken from the request body and trusted.
Real deployments would take it from the authenticated principal.

**One chart type.** Clustered bar only, with a single series. Line, pie and stacked
variants are each a different element under `c:plotArea` and a different series
shape; the cache-and-workbook machinery is shared, so adding one is a builder
alongside `BarChartBuilder` rather than a change to the pipeline. Multi-series
charts also need a column-selection rule better than "first numeric column", which
belongs in the request rather than in the generator.

**Synthetic data.** The default data source writes deterministic sample rows rather
than reading a real system, so the repository demonstrates the pipeline rather than
any particular dataset.
