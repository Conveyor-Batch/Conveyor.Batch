# Production Deployment

This guide takes a job from your machine to a scheduled production run that survives restarts and crashes. It uses PostgreSQL and Kubernetes as the example; the same steps apply to SQL Server and to other schedulers.

## Install

```bash
dotnet add package Microsoft.Extensions.Hosting
dotnet add package Conveyor.Batch.Hosting
dotnet add package Conveyor.Batch.EntityFrameworkCore
dotnet add package Conveyor.Batch.EntityFrameworkCore.Migrations.Npgsql
```

On SQL Server, use `Conveyor.Batch.EntityFrameworkCore.Migrations.SqlServer` instead. All packages are pre-release, so add `--prerelease` to the `Conveyor.Batch` ones.

## Run the job once and exit

A scheduler needs the process to end when the job ends, and to report failure through its exit code. Launch the job from `Program.cs`:

```csharp
using Conveyor.Batch.Abstractions;
using Conveyor.Batch.Core.Job;
using Conveyor.Batch.EntityFrameworkCore;
using Conveyor.Batch.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

var builder = Host.CreateApplicationBuilder(args);

builder.Services.AddDbContext<ConveyorBatchDbContext>(options => options.UseNpgsql(
    builder.Configuration.GetConnectionString("Batch"),
    npgsql => npgsql.MigrationsAssembly("Conveyor.Batch.EntityFrameworkCore.Migrations.Npgsql")));

builder.Services.AddConveyorBatch<EfCoreJobRepository>(options =>
{
    options.HeartbeatInterval = TimeSpan.FromSeconds(30);
    options.HeartbeatStaleAfter = TimeSpan.FromMinutes(5);
});
builder.Services.AddScoped<IJobLockProvider, EfCoreJobLockProvider>();
builder.Services.AddScoped<OrderImportJob>();

using var host = builder.Build();
await using var scope = host.Services.CreateAsyncScope();

if (args.Contains("migrate"))
{
    await scope.ServiceProvider.GetRequiredService<ConveyorBatchDbContext>().Database.MigrateAsync();
    return 0;
}

await host.StartAsync(); // from here on, SIGTERM and Ctrl+C trigger ApplicationStopping

var parameters = new JobParameters(new Dictionary<string, string>
{
    ["date"] = builder.Configuration["date"] ?? DateTime.UtcNow.ToString("yyyy-MM-dd")
});

var execution = await scope.ServiceProvider.GetRequiredService<IJobLauncher>().RunAsync(
    scope.ServiceProvider.GetRequiredService<OrderImportJob>(),
    parameters,
    host.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping);

await host.StopAsync();

if (execution.FailureException is { } error)
    Console.Error.WriteLine(error);

return execution.Status == BatchStatus.Completed ? 0 : 1;
```

`OrderImportJob` is your own `IJob`, as shown in [Hosting](/guide/hosting). A failed job returns an execution with status `Failed` rather than throwing, so always check `Status`.

### Choose parameters carefully

The job name and parameters together identify a run:

- After a failure, relaunching with the **same** parameters skips the completed steps and resumes from the last checkpoint. Different parameters start from the beginning.
- After a success, relaunching with the same parameters runs the job again from the beginning.
- Parameters are stored as plain text. **Never put passwords or tokens in them**; read secrets from configuration instead.
- On SQL Server, `EfCoreJobLockProvider` limits the parameters to 450 characters in total, stored as JSON.

## Create the tables

The migrations packages contain the schema. Run the `migrate` command above once per deployment, before the new version starts:

```bash
dotnet OrderImport.dll migrate
```

Running it again is safe. Use a database account that can create tables for this step; the job itself only needs to read and write rows.

SQLite needs no extra package: its migrations are in `Conveyor.Batch.EntityFrameworkCore`, so leave out `MigrationsAssembly`.

::: warning Using SQLite from several threads
Add `Pooling=False` to the connection string if jobs, partitions or concurrent steps in one process share a SQLite file. Before version 10.0.13, `Microsoft.Data.Sqlite` can [give the same pooled connection to two threads](https://github.com/dotnet/efcore/issues/39008), and Conveyor.Batch uses version 9 by default.
:::

## Stop cleanly

On a deployment or node shutdown, the process receives SIGTERM and is killed a little later. Use the time between the two to finish the current chunk:

```csharp
.GracefulShutdown(new GracefulShutdownOptions { DrainTimeout = TimeSpan.FromSeconds(30) })
```

The job then ends as `Stopped`, and the next launch with the same parameters resumes it. Give the platform **more** time than `DrainTimeout`. Kubernetes allows 30 seconds by default, which leaves no margin. See [Graceful Shutdown](/guide/graceful-shutdown).

## Schedule it on Kubernetes

```yaml
apiVersion: batch/v1
kind: CronJob
metadata:
  name: order-import
spec:
  schedule: "0 2 * * *"
  concurrencyPolicy: Forbid
  jobTemplate:
    spec:
      backoffLimit: 6
      template:
        spec:
          restartPolicy: Never
          terminationGracePeriodSeconds: 60
          containers:
            - name: order-import
              image: registry.example.com/order-import:1.0.0
              env:
                - name: ConnectionStrings__Batch
                  valueFrom:
                    secretKeyRef:
                      name: order-import
                      key: connection-string
```

If the job fails, Kubernetes starts a new pod, which resumes the run. The `date` default above is read at start, so a retry after midnight UTC counts as a new run; pass `--date` yourself if that can happen.

## Recover from crashes

If the process is killed, it can't record that it stopped. A new launch is refused until both of these have passed:

| Setting | Wait after the crash |
|---|---|
| `HeartbeatStaleAfter` | the value you set, 5 minutes above |
| `EfCoreJobLockProvider` | up to 5 minutes |

Retries during that time fail with "already running" or "could not acquire lock", so allow enough of them to outlast it. Without `HeartbeatStaleAfter`, a crashed run blocks its parameters until someone changes its status in the database. Read [the risks](/guide/heartbeat#recovering-from-a-crashed-process) before lowering it.

## Make writes safe to repeat

A crash can cause one chunk to be written twice, and an interrupted step without checkpoints starts over. Use a unique key, an upsert, or a delete-then-insert for the run's date. [What can run twice](/guide/restartability#what-can-run-twice) lists every case.

## Monitor

Export the [traces and metrics](/guide/observability), and alert on:

- **Failed runs:** the `conveyor.batch.jobs.failed` counter, or a non-zero exit code from your scheduler.
- **Runs that never started:** no completed run in the expected period. Only an alert on missing success catches a broken schedule.
- **Silent runs:** a run with no end time whose heartbeat has stopped:

```sql
SELECT "Id", "Status", "StartTime", "LastHeartbeatAt"
FROM batch_job_executions
WHERE "EndTime" IS NULL
  AND "LastHeartbeatAt" < now() - interval '5 minutes';
```

To look at runs by hand, install the command-line tool. It needs the .NET 8 runtime:

```bash
dotnet tool install --global Conveyor.Batch.Tools --prerelease

dotnet-batch executions order-import --provider postgres --connection "$BATCH_DB"
dotnet-batch steps 42 --provider postgres --connection "$BATCH_DB"
```

`dotnet-batch jobs` lists every job and hides parameter values unless you add `--show-values`. `dotnet-batch rerun <id>` makes the next launch start a failed run from the beginning instead of resuming it.

## Clean up old runs

Nothing is deleted automatically. Run this from time to time, with a cutoff older than any run you might still want to resume:

```sql
DELETE FROM batch_job_instances
WHERE "Id" IN (
    SELECT "JobInstanceId" FROM batch_job_executions
    WHERE "StartTime" < now() - interval '90 days');

DELETE FROM batch_dead_letter_entries
WHERE "OccurredAt" < now() - interval '90 days';
```

The first statement also removes the matching job and step executions. Delete by age only: removing a completed run but keeping an older failed one with the same parameters would make the next launch resume the failed one.

Error messages and dead-lettered items are stored as plain text and can contain personal data, so include these tables in your retention rules.

## Keep sensitive data out of error messages

An exception's message is saved with the failed run, and it may quote the data that caused it. Register `EfCoreJobRepositoryOptions` to choose what is saved instead:

```csharp
builder.Services.AddSingleton(new EfCoreJobRepositoryOptions
{
    FormatFailureMessage = exception => exception.GetType().Name
});
```

This covers the saved job and step executions only. The original message still reaches:

- **Logs**, which receive the whole exception. Filter it in your logging setup.
- **Traces**, as the span's status description when your own `IJob` throws. Jobs made with `JobBuilder` record the failure without throwing.
- **Dead letters**, which also contain the item. Encrypt or trim entries in your own `IDeadLetterWriter`.

## Checklist

- `EfCoreJobRepository`, not the in-memory one
- Migrations run before each deployment
- Exit code reflects the job status
- Platform shutdown time is longer than `DrainTimeout`
- `EfCoreJobLockProvider`, heartbeat and `HeartbeatStaleAfter` configured
- Writers are safe to repeat
- No secrets in job parameters, and no sensitive data in saved error messages
- Alerts for failed, missing and silent runs
- Old runs cleaned up
