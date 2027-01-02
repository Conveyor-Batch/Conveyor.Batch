# Restartability

Jobs that fail mid-run resume from the last saved checkpoint instead of starting over. A reader opts into this by implementing `IItemStream` alongside `IItemReader<T>`: it saves its position into the execution context after every committed chunk, and restores it when the step restarts.

## Implementing a restartable reader

```csharp
using Conveyor.Batch.Abstractions;

sealed class RestartableCsvReader(string filePath) : IItemReader<Order>, IItemStream
{
    private int _currentIndex;

    public async ValueTask OpenAsync(BatchExecutionContext context, CancellationToken cancellationToken)
        => _currentIndex = context.Get<int>("reader.offset");

    public async ValueTask UpdateAsync(BatchExecutionContext context, CancellationToken cancellationToken)
        => context.Put("reader.offset", _currentIndex);

    public ValueTask CloseAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;

    public async IAsyncEnumerable<Order> ReadAsync(
        StepExecutionContext context,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var lines = await File.ReadAllLinesAsync(filePath, cancellationToken);
        foreach (var line in lines.Skip(_currentIndex))
        {
            _currentIndex++;
            yield return Order.Parse(line);
        }
    }
}
```

- `OpenAsync` is called when the step starts — it reads any previously saved offset out of the `BatchExecutionContext`.
- `UpdateAsync` is called after each committed chunk — it persists the current offset.
- `CloseAsync` is called when the step finishes or fails.

## Persisting the checkpoint across process restarts

For the checkpoint to survive a process crash or restart, use `EfCoreJobRepository` (see [Repository API](/api/repository)) instead of `InMemoryJobRepository`, which only lives for the duration of the process:

```csharp
var step = new StepBuilder<Order, ProcessedOrder>(jobRepository) // jobRepository is an EfCoreJobRepository
    .Reader(new RestartableCsvReader("orders.csv"))
    .Processor(new OrderProcessor())
    .Writer(new DatabaseWriter(db))
    .ChunkSize(100)
    .Build("process-orders");

var job = new JobBuilder("restartable-job", jobRepository).AddStep(step).Build();

// Re-launching with the SAME JobParameters is all it takes: Conveyor.Batch detects the
// prior failed execution, loads the saved checkpoint, and the reader resumes automatically.
var firstExecution = await job.ExecuteAsync(JobParameters.Empty, CancellationToken.None);
var secondExecution = await job.ExecuteAsync(JobParameters.Empty, CancellationToken.None);
```

When the job is re-launched with the same `JobParameters`, Conveyor.Batch detects the prior failed execution, loads the saved checkpoint, and the reader skips the already-processed records automatically.

This works the same way for jobs started through `IJobLauncher` or `AddBatchJob`. If the process was killed rather than the job failing, the old execution is still marked as running; see [Recovering from a crashed process](/guide/heartbeat#recovering-from-a-crashed-process).

## Completed steps are skipped

A resumed job goes straight to the first step that didn't complete. Steps that already completed are skipped, and each gets a `Completed` record with zero counts in the new run.

Skipping a step also skips anything it leaves in memory or on a temporary disk. If a later step needs that, make the earlier one run again:

```csharp
var job = new JobBuilder("import", jobRepository)
    .AddStep(loadRatesIntoMemory, rerunOnResume: true)
    .AddStep(importOrders) // uses the rates
    .Build();
```

These steps run again even if they completed, because skipping them could lose data:

- **Your own `IStep` classes.** Conveyor.Batch can't tell whether their saved status covers all of their work. Steps made with the builders are skipped.
- **Steps that share a name.** Give every step in a job its own name, different from the names of partitions and their worker steps.
- **Steps that write a file without checkpoints:** the reader doesn't save its position, or the step processes items in parallel. Partitioned steps whose workers write files also run again.

With `rerunOnResume`, a step whose reader saves checkpoints continues from its last one, so it usually has nothing left to read.

If your own writer finishes its output only when it's disposed, finish it in `IItemStream.CloseAsync` instead. Otherwise a crash later in the job can leave it unfinished, and the step that wrote it won't run again.

## Writing to files

`FlatFileItemWriter` and `JsonItemWriter` save their position with each checkpoint. A resumed step continues the file from there and drops anything written after it, so the file has no missing or repeated items. If the file is missing or shorter than the checkpoint, the step fails instead of leaving you with partial output. Keep the output on storage that survives a restart, not on a container's own disk.

If the reader doesn't save checkpoints, the step reads everything again and the file starts over.

Your own writer can do the same by implementing `IItemStream`. If you wrap one of these writers in your own, forward the `IItemStream` calls to it, or the file starts over on resume.

## What can run twice

No item is skipped after a failure or crash, but some work can be repeated:

- **One chunk, if the process dies at the wrong moment.** A chunk is written first and its checkpoint is saved right after. If the process is killed between the two, that chunk is written again on resume. Flat and JSON files are cut back first, so this affects databases, XML files and other outputs. If that matters, make the writer safe to repeat, for example with a unique key or an upsert.
- **An interrupted step that doesn't save checkpoints.** A tasklet, a partitioned step, a step that processes items in parallel, or a step whose reader doesn't save its position starts from the beginning.
- **The few completed steps that [can't be skipped](#completed-steps-are-skipped).** They repeat their work unless their reader saves checkpoints.

Jobs built with `FluentJobBuilder` don't resume; they always run from their first step.

::: tip When to use
Use whenever a job's reader can fail or the process can be killed mid-run and starting over would be too slow or would repeat too much work — long file imports, large database migrations, or any job that touches external systems.
:::
