using Conveyor.Batch.Abstractions;
using Conveyor.Batch.Core.Step;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace Conveyor.Batch.EntityFrameworkCore;

/// <summary>
/// Writes each chunk to PostgreSQL with a single binary <c>COPY</c>, bypassing the change tracker.
/// Faster than <see cref="EfCoreItemWriter{TContext,TEntity}"/> for insert-only steps. A chunk is
/// written completely or not at all.
/// </summary>
/// <remarks>
/// <c>SaveChanges</c> overrides and interceptors do not run, database-generated values are not
/// copied back to the items, and database errors surface as <see cref="PostgresException"/>.
/// Entities with inheritance, owned or complex types, or populated navigations are rejected.
/// </remarks>
/// <typeparam name="TContext">The application <see cref="DbContext"/> to write to.</typeparam>
/// <typeparam name="TEntity">The entity type to write.</typeparam>
public sealed class NpgsqlBulkItemWriter<TContext, TEntity> : IItemWriter<TEntity>
    where TContext : DbContext
    where TEntity : class
{
    private readonly IDbContextFactory<TContext> _contextFactory;

    /// <summary>Initializes a new <see cref="NpgsqlBulkItemWriter{TContext,TEntity}"/>.</summary>
    /// <param name="contextFactory">
    /// Factory used to create a fresh <typeparamref name="TContext"/> for each committed chunk.
    /// </param>
    public NpgsqlBulkItemWriter(IDbContextFactory<TContext> contextFactory)
    {
        ArgumentNullException.ThrowIfNull(contextFactory);
        _contextFactory = contextFactory;
    }

    /// <inheritdoc />
    public async ValueTask WriteAsync(IReadOnlyList<TEntity> items, StepExecutionContext context, CancellationToken cancellationToken)
    {
        if (items.Count == 0)
            return;

        await using var dbContext = await _contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);

        var map = BulkColumnMap.Create(dbContext, items);
        var sql = dbContext.GetService<ISqlGenerationHelper>();
        var command = $"COPY {sql.DelimitIdentifier(map.Table, map.Schema)} " +
                      $"({string.Join(", ", map.Columns.Select(c => sql.DelimitIdentifier(c.Name)))}) FROM STDIN (FORMAT BINARY)";

        await dbContext.Database.CreateExecutionStrategy()
            .ExecuteAsync(ct => CopyAsync(dbContext, command, map.Columns, items, ct), cancellationToken)
            .ConfigureAwait(false);
    }

    private static async Task CopyAsync(
        TContext dbContext,
        string command,
        IReadOnlyList<BulkColumn> columns,
        IReadOnlyList<TEntity> items,
        CancellationToken cancellationToken)
    {
        await dbContext.Database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var connection = (NpgsqlConnection)dbContext.Database.GetDbConnection();

            // Disposing the importer without CompleteAsync cancels the COPY, so a failed chunk leaves no rows.
            await using var importer = await connection.BeginBinaryImportAsync(command, cancellationToken).ConfigureAwait(false);
            if (dbContext.Database.GetCommandTimeout() is { } seconds)
                importer.Timeout = TimeSpan.FromSeconds(seconds);

            foreach (var item in items)
            {
                await importer.StartRowAsync(cancellationToken).ConfigureAwait(false);
                foreach (var column in columns)
                {
                    if (column.GetValue(item) is { } value)
                        await importer.WriteAsync(value, column.StoreType, cancellationToken).ConfigureAwait(false);
                    else
                        await importer.WriteNullAsync(cancellationToken).ConfigureAwait(false);
                }
            }

            await importer.CompleteAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            await dbContext.Database.CloseConnectionAsync().ConfigureAwait(false);
        }
    }
}
