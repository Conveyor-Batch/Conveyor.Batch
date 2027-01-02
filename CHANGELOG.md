# Changelog

All notable changes to Conveyor.Batch are documented here.

Format: [Keep a Changelog](https://keepachangelog.com/en/1.1.0/).
Versioning: [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

---

## [Unreleased]

---

## [0.1.0-beta.8] — 2027-01-02

### Added
- **`EfCoreJobRepositoryOptions.FormatFailureMessage`** — chooses the error text saved for failed jobs
  and steps, so sensitive details can be left out. Without it, the exception's message is saved as before.
- **`JobBuilder.AddStep(step, rerunOnResume: true)`** — makes a resumed job run a step again even if it
  already completed.

### Changed
- **Resumed jobs skip the steps they already completed** — they used to run every step again, which
  repeated the work of tasklets and of steps whose reader has no checkpoints. If a step prepares something
  in memory or on a temporary disk for a later step, add it with `rerunOnResume: true`. Your own `IStep`
  classes, steps that share a name, and steps that write a file without checkpoints still run again.
- **`dotnet batch jobs`** — parameter values are now hidden. Add `--show-values` to print them.

### Fixed
- **`SECURITY.md`** — the link for reporting a vulnerability privately now works.

---

## [0.1.0-beta.7] — 2027-01-01

### Added
- **Crash tests** — a job is now stopped at every point where it changes stored state, and real
  processes are killed on PostgreSQL and SQL Server, to check that relaunching loses nothing.
- **`IJobRepository.GetStepExecutionToResumeAsync`** — finds the checkpoint a step resumes from. It has
  a default implementation; custom repositories should override it to survive several crashes in a row.
- **`IItemStream` for writers** — a writer that implements it now takes part in checkpoints, like readers
  do. Its position is only restored when the step's reader can resume too.
- **`BatchJobHostedService.StopHostWhenJobEnds`** — stops the host when the job ends and sets the exit
  code to 1 unless it completed, for processes started by a scheduler.

### Changed
- **`EfCoreJobLockProvider`** — locks are renewed while a job runs and expire five minutes after its
  process dies. They used to last a fixed 30 minutes, which blocked relaunching after a crash and
  ended too early for longer jobs.
- **`AddBatchJob`** — each job now runs in its own service scope, so a scoped repository resolved from
  the host is a different instance from the one the job used.
- **`JsonItemWriter`** — disposing a writer that was never used no longer replaces an existing file with
  an empty array.

### Fixed
- **File writers erased earlier output when a job resumed** — `JsonItemWriter`, and `FlatFileItemWriter`
  unless `append` was set, started their file again. Both now continue from the last checkpoint, and fail
  if the file is missing or too short. Runs that failed on an earlier version have no saved file position,
  so their file still starts over: keep a copy before resuming them on this version.
- **`XmlItemWriter`** — a crash while saving can no longer destroy the file.
- **`AddBatchJob`** — no longer stops the host from starting in the `Development` environment, runs every
  registered job instead of only the last, and no longer logs failed jobs as completed.
- **Graceful shutdown could lose items** — when a stop signal ended a job's last step early, the job was
  recorded as `Completed`, so the next launch didn't resume and the remaining items could be missed.
  The job is now recorded as `Stopped`.
- **Crashing again while recovering** — if a resumed run failed before reaching the interrupted step,
  that step's checkpoint was forgotten and its items were written again.
- **`EfCoreJobLockProvider`** — now works on SQLite, treats the same parameters in a different order as
  the same job, and no longer throws when two launches compete for an expired lock.

---

## [0.1.0-beta.6] — 2026-12-31

### Added
- **`Conveyor.Batch.EntityFrameworkCore.Npgsql`** — `NpgsqlBulkItemWriter<TContext, TEntity>`
  writes each chunk with a binary `COPY`.
- **`Conveyor.Batch.EntityFrameworkCore.SqlServer`** — `SqlServerBulkItemWriter<TContext, TEntity>`
  writes each chunk with `SqlBulkCopy`.
- In our benchmark at 5,000 items per chunk, these were about 7x (PostgreSQL) and 2.7x (SQL Server)
  faster than `EfCoreItemWriter`. See `docs/benchmarks/bulk-writers.md`.
- **Crashed-run takeover** — `HeartbeatOptions.StaleAfter` (`ConveyorBatchOptions.HeartbeatStaleAfter`)
  lets a new launch mark a run whose heartbeat has gone silent as `Failed` and resume from its last
  checkpoint. Off by default, because a paused process can look the same as a dead one. Runs that
  crashed on an earlier version are not taken over; set their status to `Failed` in the database.

### Fixed
- **Restart through the launcher** — jobs started with `IJobLauncher` or `AddBatchJob` never resumed
  after a failure: they started from the first item again, which could write items twice. They now
  resume from the last checkpoint, as jobs run directly already did.
- **One execution record per launch** — the launcher and the job each created a record. They now share
  one, so the heartbeat is on the same record as the job's steps.
- **Concurrent launch guard** — `GetRunningJobExecutionAsync` now also finds executions in the
  `Restarted` state. Custom `IJobRepository` implementations should do the same.
- **`EfCoreJobRepository`** — execution lookups no longer return stale rows cached by the `DbContext`.
- **NuGet publishing** — `Conveyor.Batch.Dapper`, `Conveyor.Batch.Tools`,
  `Conveyor.Batch.EntityFrameworkCore.Migrations.Npgsql`, and
  `Conveyor.Batch.EntityFrameworkCore.Migrations.SqlServer` were never packed by the publish
  workflow and so were missing from NuGet. The workflow now packs every project under `src/`.

---

## [0.1.0-beta.5] — 2026-07

### Changed (breaking — final API hardening before freeze)
- **`IChunkListener`** — all six methods now have `default` implementations returning
  `ValueTask.CompletedTask`. Implementers only need to override the callbacks they use.
  The engine now fires all six: `BeforeChunkAsync` and `AfterChunkAsync` bracket each
  committed chunk; `OnChunkErrorAsync` fires when the writer throws; `BeforeWriteAsync`,
  `AfterWriteAsync`, and `OnSkipAsync` fire as before.
- **`IJobExecutionListener`** + **`IStepExecutionListener`** — same treatment: both methods
  on each interface now have `default` no-op implementations.
- **`IJobRepository`** — all nine methods now accept `CancellationToken cancellationToken = default`
  as their last parameter. The default value preserves source compatibility for existing callers;
  implementations that talk to an external store (EF Core, etc.) propagate the token to every
  underlying async call.
- **`StepExecution`** — `Status`, `EndTime`, and `FailureException` setters are now
  `internal set`. Readers, processors, and writers can no longer write execution state
  through `StepExecutionContext.StepExecution`.

### Infrastructure
- New unit tests covering `BeforeChunkAsync` / `AfterChunkAsync` / `OnChunkErrorAsync` on
  both `ChunkOrientedEngine` and `ConcurrentChunkOrientedEngine`.

---

## [0.1.0-beta.4] — 2026-07-11

### Added
- **Graceful shutdown** — `GracefulShutdownOptions` on `StepBuilder`: a stop signal lets the
  current chunk finish processing and commit before the engine exits cleanly with
  `BatchStatus.Stopped`. Configurable `DrainTimeout` aborts if the drain stalls. (#14)
- **Job heartbeat** — `HeartbeatOptions` on `SimpleJobLauncher`: writes `LastHeartbeatAt` to
  the job execution record on a configurable interval. Heartbeat failures are swallowed and
  logged — they never abort the job. (#15)
- **XmlItemReader\<T\>** and **XmlItemWriter\<T\>** in `Conveyor.Batch.IO` — element-level XML
  streaming via `System.Xml.Linq`; `XmlItemReader` implements `IItemStream` for restartable
  reads. No external packages required. (#15)
- **Three new samples**: `CsvToDatabase` (skip policy + EF Core writer), `PartitionedProcessing`
  (RangePartitioner + 4 parallel workers over 10 000 rows), `RestartableJob` (failure and resume
  with checkpoint verification). (#15)
- **Integration test suite** (`Conveyor.Batch.IntegrationTests`) — Testcontainers-backed tests
  running against real PostgreSQL and SQL Server instances, covering: EF Core repository
  persistence, `JobParameters` order-independent equality regression, checkpoint round-trip,
  heartbeat persistence, concurrent launch guard, and restartability end-to-end. (#16)
- **`Conveyor.Batch.Dapper`** — `DapperItemReader<T>` with keyset/offset pagination, `IItemStream`
  for restartable reads, and a `connectionFactory` delegate so callers control connection
  lifetime. (#17, #20)
- **VitePress documentation site** — full docs at `docs/site/` with Getting Started guide, per-package
  API reference, feature guides (restartability, partitioning, conditional flow, graceful shutdown,
  heartbeat, dead-lettering, observability), and ADR index. Deployed to GitHub Pages via Actions. (#18)
- **`dotnet-batch` CLI tool** (`Conveyor.Batch.Tools`) — `dotnet batch jobs`, `dotnet batch executions
  <jobName>`, `dotnet batch steps <executionId>`, `dotnet batch rerun <executionId>`. Connects to
  any EF Core–backed job repository via `--connection` and `--provider`. (#19)

---

## [0.1.0-beta.3] — 2026-07

### Changed
- CI publish workflow now derives the NuGet package version directly from the release tag,
  removing the need for a manual version bump commit before each release.

---

## [0.1.0-beta.2] — 2026-07

### Added
- **EfCoreItemReader\<TContext, T, TKey\>** — keyset-paginated reader over any EF Core
  `DbContext`; implements `IItemStream` for restartable reads across process restarts.
- **EfCoreItemWriter\<TContext, T\>** — bulk-adds items to a `DbContext` and saves per chunk.
- **Dead-lettering** — `IDeadLetterWriter<T>` abstraction with three built-in implementations:
  `JsonDeadLetterWriter`, `CsvDeadLetterWriter`, and `ChannelDeadLetterWriter`. Wire up via
  `DeadLetterChunkListener<T>` so poison items are routed to an inspectable sink rather than
  silently dropped.

### Fixed
- **`JobParameters` value equality** — `record struct` auto-generated equality used reference
  equality on `IReadOnlyDictionary`, causing `GetLastJobExecutionAsync` to never find a prior
  execution. Overrode `Equals`/`GetHashCode` with sorted key-value comparison.
- **Concurrent launch guard** — `SimpleJobLauncher` now calls `GetRunningJobExecutionAsync`
  before creating a new execution and throws `InvalidOperationException` if the same job is
  already running with the same parameters.

### Infrastructure
- CI enforces ≥ 80% line coverage on `Conveyor.Batch` core package.

---

## [0.1.0-beta.1] — 2026-07

### Added
- **Restartability** — `IItemStream` lifecycle (`OpenAsync` / `UpdateAsync` / `CloseAsync`) and
  `BatchExecutionContext` (typed key-value store serialized via `System.Text.Json`). The
  `ChunkOrientedEngine` calls `UpdateAsync` and persists the step execution after every committed
  chunk. On re-launch with the same `JobParameters`, the engine reloads the checkpoint and the
  reader resumes from the last committed position.
- **Partitioning** — `IPartitioner`, `PartitionStep`, `PartitionStepBuilder`, `RangePartitioner`,
  `LocalPartitionHandler` (parallel execution via `SemaphoreSlim`). Splits large datasets into
  named partitions and fans them out to worker steps.
- **Concurrent chunk engine** — `ConcurrentChunkOrientedEngine<TInput, TOutput>` using
  `System.Threading.Channels`: producer reads items into a channel, N processor workers consume
  in parallel, a chunk assembler batches results, writer commits sequentially. Output order is
  non-deterministic by design.
- **Conditional job flow** — `FluentJobBuilder` with `.Start().On("STATUS").To()/.Fail()/.Stop()/.End()` DSL. Graph is validated on `Build()`: unreachable steps and missing terminal rules are detected.
- **Composite patterns** — `CompositeItemProcessor<T>` (homogeneous chain) and
  `ProcessorChain<TIn, TMid, TOut>` (two-step typed chain); `CompositeItemWriter<T>` (fan-out
  to multiple writers).
- **OpenTelemetry instrumentation** — `ActivitySource("Conveyor.Batch")` and
  `Meter("Conveyor.Batch")` with instruments: `JobsCompleted`, `JobsFailed`, `JobDuration`,
  `ChunksCommitted`, `ChunkSize`, `ItemsRead`, `ItemsWritten`, `ItemsSkipped`. Zero extra
  NuGet packages — uses inbox `System.Diagnostics` APIs.
- **`Conveyor.Batch.Http`** — `HttpPaginatedItemReader<T>` with configurable page size, URL
  factory, response deserializer, and stop predicate.
- **`Conveyor.Batch.Testing`** — `InMemoryItemReader<T>`, `InMemoryItemWriter<T>`,
  `IdentityProcessor<T>`, `FuncProcessor<TIn, TOut>`, `AlwaysSkipPolicy`.

---

## [0.1.0-alpha.1] — 2026-06

Initial pre-release. Establishes the full public API surface and package structure.

### Added
- **Core abstractions** — `IJob`, `IStep`, `ITasklet`, `IItemReader<T>`, `IItemProcessor<TIn, TOut>`,
  `IItemWriter<T>`, `IJobRepository`, `IJobLauncher`, `IJobParameters`.
- **Chunk-oriented engine** — `ChunkOrientedEngine<TInput, TOutput>` with configurable chunk
  size, full `CancellationToken` propagation, skip policy integration, Polly v8 retry adapter,
  and chunk listener hooks (`BeforeWrite`, `AfterWrite`, `OnSkip`).
- **`InMemoryJobRepository`** — thread-safe in-memory repository for unit testing.
- **`JobBuilder`** and **`StepBuilder`** — fluent builders for constructing jobs and steps.
- **`SimpleJobLauncher`** — default `IJobLauncher` implementation.
- **`Conveyor.Batch.EntityFrameworkCore`** — `EfCoreJobRepository` with EF Core migrations for
  PostgreSQL, SQL Server, and SQLite. Multi-provider migration support via `ADR-005`.
- **`Conveyor.Batch.IO`** — `FlatFileItemReader<T>` / `FlatFileItemWriter<T>`,
  `JsonItemReader<T>` / `JsonItemWriter<T>`.
- **`Conveyor.Batch.Hosting`** — `services.AddConveyorBatch()` DI registration,
  `IHostedService` / Worker Service integration.
- **Architecture Decision Records** — ADR-001 through ADR-004 covering async enumerable reader
  contract, EF Core persistence, Polly adapter pattern, and Channels chunk transport.
- **CI pipeline** — multi-OS (Linux, Windows, macOS) × multi-TFM (.NET 8/9/10) matrix.
- **BenchmarkDotNet baseline** — throughput baseline for the sequential chunk engine.
- **`GettingStarted` sample** — verified on CI.
- OSS hygiene: MIT license, CONTRIBUTING.md, CODE_OF_CONDUCT.md, SECURITY.md.

[Unreleased]: https://github.com/Conveyor-Batch/Conveyor.Batch/compare/v0.1.0-beta.8...HEAD
[0.1.0-beta.8]: https://github.com/Conveyor-Batch/Conveyor.Batch/compare/v0.1.0-beta.7...v0.1.0-beta.8
[0.1.0-beta.7]: https://github.com/Conveyor-Batch/Conveyor.Batch/compare/v0.1.0-beta.6...v0.1.0-beta.7
[0.1.0-beta.6]: https://github.com/Conveyor-Batch/Conveyor.Batch/compare/v0.1.0-beta.5...v0.1.0-beta.6
[0.1.0-beta.5]: https://github.com/Conveyor-Batch/Conveyor.Batch/compare/v0.1.0-beta.4...v0.1.0-beta.5
[0.1.0-beta.4]: https://github.com/Conveyor-Batch/Conveyor.Batch/compare/0.1.0-beta.3...v0.1.0-beta.4
[0.1.0-beta.3]: https://github.com/Conveyor-Batch/Conveyor.Batch/compare/v0.1.0-beta.2...0.1.0-beta.3
[0.1.0-beta.2]: https://github.com/Conveyor-Batch/Conveyor.Batch/compare/v0.1.0-alpha.1...v0.1.0-beta.2
[0.1.0-beta.1]: https://github.com/Conveyor-Batch/Conveyor.Batch/compare/v0.1.0-alpha.1...v0.1.0-beta.2
[0.1.0-alpha.1]: https://github.com/Conveyor-Batch/Conveyor.Batch/releases/tag/v0.1.0-alpha.1
