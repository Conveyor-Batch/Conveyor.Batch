# Heartbeat

Long-running jobs need a way to signal they're still alive. When heartbeat is enabled, the launcher updates `JobExecution.LastHeartbeatAt` in the repository on a configurable interval — an external monitor or alerting system can watch that timestamp and flag a job as stuck if it goes stale.

## Enabling heartbeat via dependency injection

The `IJobLauncher` that ships with Conveyor.Batch is registered through `AddConveyorBatch`, which is where the heartbeat interval is configured:

```csharp
using Conveyor.Batch.Hosting;

builder.Services.AddConveyorBatch(options =>
{
    options.HeartbeatInterval = TimeSpan.FromSeconds(30);
});
```

With heartbeat configured, the registered `IJobLauncher` updates `JobExecution.LastHeartbeatAt` in the repository every `HeartbeatInterval`, on a background loop independent of the caller's cancellation token. Heartbeat failures are swallowed and logged — they never abort the job.

## Recovering from a crashed process

If a process dies mid-job, its execution stays marked as running, and launching the same job with the same parameters throws "already running". Set `HeartbeatStaleAfter` to let a new launch take over:

```csharp
builder.Services.AddConveyorBatch(options =>
{
    options.HeartbeatInterval = TimeSpan.FromSeconds(30);
    options.HeartbeatStaleAfter = TimeSpan.FromMinutes(10);
});
```

When the last heartbeat is older than `HeartbeatStaleAfter`, the new launch marks the old execution `Failed` and resumes from its last checkpoint (see [Restartability](/guide/restartability)). It is off by default.

::: warning
A process that is only paused, or cut off from the database, also goes silent. If it wakes up after a takeover, both runs are active at once. Choose a value many times larger than `HeartbeatInterval` and larger than any clock difference between your machines, and prefer writers that are safe to run twice.
:::

- Executions launched without a heartbeat are never taken over, because their silence proves nothing.
- With `EfCoreJobLockProvider`, a crashed process also leaves its lock behind. The lock is renewed while the job runs, so it expires within five minutes of the crash. Until then, relaunching fails.

::: tip When to use
Monitor `JobExecution.LastHeartbeatAt` from an external process or alerting system for any job expected to run longer than a few minutes, so a hung job can be detected even though it hasn't technically failed.
:::
