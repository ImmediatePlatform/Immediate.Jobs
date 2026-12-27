# Architecture

Immediate.Jobs is a reflection-free background job scheduler. A source generator turns each
`[Job]`-annotated Immediate.Handlers handler into a typed scheduler, an invoker, and JSON metadata;
a hosted service acquires due work from a storage provider and runs it.

## Projects

| Project | Ships as | Role |
| --- | --- | --- |
| `src/Immediate.Jobs.Shared` | inside `Immediate.Jobs` | Runtime: schedulers, `JobSchedulingService`, storage contracts, in-memory and single-server storage, monitoring API, telemetry. |
| `src/Immediate.Jobs.Generators` | inside `Immediate.Jobs` | Incremental source generator (Scriban templates in `Templates/`). |
| `src/Immediate.Jobs.Analyzers` | inside `Immediate.Jobs` | `IJOB####` diagnostics and one suppressor. |
| `src/Immediate.Jobs` | `Immediate.Jobs` | Packaging-only project that bundles the three above. |
| `src/Immediate.Jobs.EntityFrameworkCore` | own package | EF Core storage. |
| `src/Immediate.Jobs.LinqToDB` | own package | LinqToDB storage. |
| `src/Immediate.Jobs.Redis` | own package | Redis storage (no batches or continuations). |
| `src/Immediate.Jobs.Dashboard` | own package | Dashboard HTTP API and embedded Vue client. |
| `src/Immediate.Jobs.NodaTime` | own package | NodaTime scheduling overloads and serialization. |
| `src/Immediate.Jobs.Testing` | own package | `JobTestHarness`, `CapturingJobStorage`, and the storage conformance suite. |
| `samples/*` | not packed | Basic, Aspire, distributed Aspire, SQLite, and Native AOT samples. |

## What the generator emits

For each `[Job]` class (see `Templates/Job.sbntxt`), nested in the user's partial class:

- **`Scheduler`**: a scoped `JobScheduler<TPayload>` subclass that also implements
  `IJobScheduler<TPayload>`. A payloadless job's scheduler also implements `IRecurringJobScheduler`
  (dynamic schedules), or `IRecurringJobTrigger` when the job declares a code-defined `Cron`. All scheduling
  logic lives in the base class; the generated type only supplies the job name, JSON metadata,
  and context capture. Submission routing and definition pause/resume/state queries resolve the
  current persisted definition on each call, including its acquisition limits.
- **`Invoker`**: a singleton `IJobInvoker` that deserializes the payload and runs the handler through
  the Immediate.Handlers pipeline.
- **`JobDefinition`**: the runtime description (name, queue, attempts, timeout, backoff, cron,
  overlap and misfire policies, concurrency, acquisition windows, and normalized routing tags).
- **`PayloadJsonContext`**: hand-emitted System.Text.Json metadata for the payload and context
  types, so serialization never uses reflection.

`[assembly: JobDefaults(...)]` supplies defaults for `Tags`, `TimeZone`, `MaxAttempts`, and `Timeout`
for jobs declared in that assembly. The generator merges explicitly supplied assembly arguments
with each job's explicit arguments, then applies built-in defaults to unspecified settings. Job
arguments always take precedence: null or empty job tags use `["default"]`, a null timeout disables
the inherited timeout, and a null time zone uses UTC. The generated `JobDefinition` contains the
effective settings that startup persists. See [assembly defaults](../readme.md#assembly-defaults).

Assembly defaults are validated even when the assembly has no jobs. Invalid defaults prevent
generation for that assembly, including jobs that override the invalid setting, so an invalid
configuration cannot produce a partially registered catalogue.

`ServiceCollectionExtensions.sbntxt` emits one `Add{Assembly}Jobs()` method per assembly that calls
`AddImmediateJobsCore()` and registers every job. It returns `IImmediateJobsBuilder`, the fluent
configuration surface (`ConfigureStorage`, `ConfigureWorkers`, `UseFairQueues`, `AddHealthCheck`, …).

## Runtime

`JobSchedulingService` (`Internals/JobSchedulingService.cs`) is one hosted service per process:

- **Startup.** Initializes storage and submits the complete definition catalogue and code-defined
  schedules through `MergeJobDefinitionsListAsync`, even when workers are disabled. Registration
  precedes acquisition. Storage reconciles only definitions intersecting the server's effective
  tags. Persisted metadata contains configuration; invokers and CLR types stay in the application.
- **Polling loop.** Each iteration materializes due recurring schedules, builds a
  `JobAcquisitionRequest` from tag-eligible local definitions, free worker capacity, and queue/job concurrency limits, calls
  `IJobStorage.AcquireDueJobsAsync`, and writes the claimed records to an unbounded channel. On
  `PurgeInterval` it also purges job and batch history. It then waits `PollingInterval`.
- **Workers.** `WorkerCount` tasks read the channel and run `ExecuteJobAsync`: a new DI scope, a
  timeout token, an `Activity` linked to the trace captured at enqueue, then the invoker. Success
  completes the job (through `CompleteWithContinuationsAsync` on graph storage, so buffered mid-job
  scheduling commits atomically); failure retries with backoff until `MaxAttempts`.
- **Lease renewal loop.** Renews leases for running jobs so another node doesn't reclaim them.
- **Heartbeat loop.** Persists a `JobServerSnapshot`, including effective server tags, for the dashboard's servers page.
- **Shutdown.** Completes the channel, lets workers drain for `ShutdownTimeout`, then cancels.

`DrainAsync` runs polling iterations and executes inline until nothing is due; it exists for
deterministic tests (`JobTestHarness` uses it).

Reservation accounting controls local admission to the worker pool. The handoff channel does not
introduce a second capacity limit that could block polling or heartbeat progress.

All options live in `ImmediateJobsOptions` and are validated with Immediate.Validations.

## Topologies

Selected through `ConfigureStorage(...)`:

| Mode | Storage | Use |
| --- | --- | --- |
| `UseInMemory()` | `InMemoryJobStorage` | Development and tests. Not durable. |
| `UseSingleServer()` | `SingleServerJobStorage` wrapping a durable provider | One scheduler process. Durable storage reserves definition limits and commits acquisition; the in-memory primary mirrors committed claims and handles local queries and graph state. Startup recovery restores the primary. The default when a durable provider is configured without a mode. |
| `UseDistributed()` | the durable provider directly | Several scheduler processes coordinating through the database or Redis. |

Use `UseSingleServer(heartbeatWhenIdle: false)` to publish server snapshots on demand. Heartbeats resume
when a job starts or the dashboard in the scheduler process opens a monitoring session. Dashboard sessions
share the heartbeat interval. The scheduler attempts a final idle snapshot when the last job finishes. If that
write fails, the previous snapshot expires on its usual schedule. Periodic heartbeats stop when all workers are
idle and all dashboard sessions have closed. Job lease renewal and recovery of interrupted jobs at startup
follow the same rules in both modes.

Keep the default `UseSingleServer()` heartbeat schedule for a dashboard that reads storage from a
separate process. Such a dashboard can read persisted server snapshots until they expire, and it cannot
wake the scheduler's local heartbeat loop.

## Data flow

```text
scheduler.EnqueueAsync(payload)
  → JobScheduler<T>.CreateRecord (id, serialized payload, captured context, trace parent)
  → IJobStorage.EnqueueAsync
polling loop
  → AcquireDueJobsAsync (Pending/Scheduled → Active, lease, new execution row)
worker
  → Invoker → handler
  → CompleteAsync / CompleteWithContinuationsAsync / FailAsync
```

Graph work (batches, continuations, waiting jobs) adds edges and counters on the way in; see
[batches and continuations](batches-and-continuations.md).
