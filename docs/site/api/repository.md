# Repository

Job and step execution state is persisted through `IJobRepository` — see its full signature on the [Core API page](/api/core#ijobrepository). Two implementations ship today: an in-memory one for testing, and an EF Core–backed one for production, restartable jobs.

## InMemoryJobRepository

Namespace `Conveyor.Batch.Core.Repository` — ships in the core `Conveyor.Batch` package (no separate package needed).

```csharp
public sealed class InMemoryJobRepository : IJobRepository
{
    public InMemoryJobRepository();
}
```

No constructor parameters. State lives only for the lifetime of the process — use this for tests and simple, single-run jobs. It does **not** provide durable checkpoints across process restarts; for that, use `EfCoreJobRepository`.

## EfCoreJobRepository

Namespace `Conveyor.Batch.EntityFrameworkCore`.

```csharp
public sealed class EfCoreJobRepository : IJobRepository, IDisposable
{
    public EfCoreJobRepository(ConveyorBatchDbContext dbContext);
    public EfCoreJobRepository(ConveyorBatchDbContext dbContext, EfCoreJobRepositoryOptions options);
}
```

| Parameter | Description |
|---|---|
| `dbContext` | The `ConveyorBatchDbContext` used to persist job/step execution state. |
| `options` | Optional. `FormatFailureMessage` chooses the error text saved for a failed job or step; by default it is the exception's message. Picked up automatically when registered as a singleton. See [Production Deployment](/guide/deployment#keep-sensitive-data-out-of-error-messages). |

Persists every `JobInstance`, `JobExecution`, and `StepExecution` (including a reader's restart checkpoint, stored in the step's execution context) to the database backing `dbContext` — see [ADR-002](/adr/002) for why EF Core was chosen. Supports PostgreSQL, SQL Server, and SQLite via the corresponding EF Core provider package.

## ConveyorBatchDbContext

```csharp
public class ConveyorBatchDbContext : DbContext
{
    public ConveyorBatchDbContext(DbContextOptions<ConveyorBatchDbContext> options);

    public DbSet<JobInstanceEntity> JobInstances { get; }
    public DbSet<JobExecutionEntity> JobExecutions { get; }
    public DbSet<StepExecutionEntity> StepExecutions { get; }
    public DbSet<JobLockEntity> JobLocks { get; }
    public DbSet<DeadLetterEntryEntity> DeadLetterEntries { get; }
}
```

Tables are prefixed `batch_`. Create them with `Database.MigrateAsync()`. PostgreSQL and SQL Server need their migrations package, selected when you configure the provider:

```csharp
builder.Services.AddDbContext<ConveyorBatchDbContext>(options =>
    options.UseNpgsql(connectionString, npgsql =>
        npgsql.MigrationsAssembly("Conveyor.Batch.EntityFrameworkCore.Migrations.Npgsql")));
```

For SQL Server, use `Conveyor.Batch.EntityFrameworkCore.Migrations.SqlServer`. SQLite needs no extra package or setting. See [Production Deployment](/guide/deployment#create-the-tables).

## EfCoreJobLockProvider

Stops two processes from launching the same job with the same parameters at once. It uses the `batch_job_locks` table in the same database:

```csharp
builder.Services.AddScoped<IJobLockProvider, EfCoreJobLockProvider>();
```

The lock is renewed while the job runs and released when it ends. If the process dies, it expires within five minutes.

## EfCoreItemReader\<TContext, TEntity, TKey\>

An `IItemReader<TEntity>` that also implements `IItemStream`, reading rows from an EF Core query with restartable, keyset-based pagination.

```csharp
public sealed class EfCoreItemReader<TContext, TEntity, TKey> : IItemReader<TEntity>, IItemStream
    where TContext : DbContext
    where TEntity : class
    where TKey : IComparable<TKey>
{
    public EfCoreItemReader(
        IDbContextFactory<TContext> contextFactory,
        Func<TContext, IQueryable<TEntity>> queryBuilder,
        Func<TEntity, TKey> keySelector,
        string contextKey = "EfCoreItemReader.lastKey");
}
```

| Parameter | Description |
|---|---|
| `contextFactory` | Factory used to create a fresh `TContext` per page of results. |
| `queryBuilder` | Builds the base query against `TContext` (filters, includes, ordering). |
| `keySelector` | Selects the key `EfCoreItemReader` uses for keyset pagination and checkpointing. |
| `contextKey` | The execution-context key the current position is checkpointed under. |

## EfCoreItemWriter\<TContext, TEntity\>

```csharp
public sealed class EfCoreItemWriter<TContext, TEntity> : IItemWriter<TEntity>
    where TContext : DbContext
    where TEntity : class
{
    public EfCoreItemWriter(
        IDbContextFactory<TContext> contextFactory,
        bool clearChangeTrackerAfterChunk = true);
}
```

| Parameter | Description |
|---|---|
| `contextFactory` | Factory used to create a `TContext` for writing each chunk. |
| `clearChangeTrackerAfterChunk` | When `true` (default), clears the change tracker after each chunk is saved to keep memory bounded on long-running steps. |

## Bulk writers

For insert-only steps on PostgreSQL or SQL Server, a bulk writer is a faster replacement for `EfCoreItemWriter`. It takes the same `IDbContextFactory` and reads table and column mappings from your EF Core model.

| Type | Package | Uses |
|---|---|---|
| `NpgsqlBulkItemWriter<TContext, TEntity>` | `Conveyor.Batch.EntityFrameworkCore.Npgsql` | binary `COPY` |
| `SqlServerBulkItemWriter<TContext, TEntity>` | `Conveyor.Batch.EntityFrameworkCore.SqlServer` | `SqlBulkCopy` |

```csharp
.Writer(new NpgsqlBulkItemWriter<AppDbContext, ProcessedOrder>(contextFactory))
```

Each chunk is written completely or not at all. Differences from `EfCoreItemWriter`:

- `SaveChanges` overrides and interceptors do not run.
- Database-generated values are not copied back to the items.
- EF Core does not generate client-side values, such as `Guid` keys. Set them in your processor.
- A generated column must be set on every item in a chunk or on none; a mix throws.
- Database errors surface as `PostgresException` or `SqlException`, not `DbUpdateException`.
- Entities with inheritance, owned or complex types, required shadow properties, or populated navigations throw `NotSupportedException`. Use `EfCoreItemWriter` for those.

## EfCoreDeadLetterWriter

An `IDeadLetterWriter` that persists dead-lettered items to the database. See [Dead-Lettering](/guide/dead-lettering).

```csharp
public sealed class EfCoreDeadLetterWriter : IDeadLetterWriter
{
    public EfCoreDeadLetterWriter(ConveyorBatchDbContext dbContext);
}
```

| Parameter | Description |
|---|---|
| `dbContext` | The `ConveyorBatchDbContext` whose `DeadLetterEntries` table entries are written to. |
