using System.Data;
using System.Globalization;
using Conveyor.Batch.Abstractions;
using Conveyor.Batch.Core.Step;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Storage;

namespace Conveyor.Batch.EntityFrameworkCore;

/// <summary>
/// Writes each chunk to SQL Server with a single <see cref="SqlBulkCopy"/>, bypassing the change
/// tracker. Faster than <see cref="EfCoreItemWriter{TContext,TEntity}"/> for insert-only steps.
/// A chunk is written completely or not at all.
/// </summary>
/// <remarks>
/// Constraints and triggers still apply. <c>SaveChanges</c> overrides and interceptors do not run,
/// database-generated values are not copied back to the items, and database errors surface as
/// <see cref="SqlException"/>. Entities with inheritance, owned or complex types, or populated
/// navigations are rejected.
/// </remarks>
/// <typeparam name="TContext">The application <see cref="DbContext"/> to write to.</typeparam>
/// <typeparam name="TEntity">The entity type to write.</typeparam>
public sealed class SqlServerBulkItemWriter<TContext, TEntity> : IItemWriter<TEntity>
    where TContext : DbContext
    where TEntity : class
{
    private readonly IDbContextFactory<TContext> _contextFactory;

    /// <summary>Initializes a new <see cref="SqlServerBulkItemWriter{TContext,TEntity}"/>.</summary>
    /// <param name="contextFactory">
    /// Factory used to create a fresh <typeparamref name="TContext"/> for each committed chunk.
    /// </param>
    public SqlServerBulkItemWriter(IDbContextFactory<TContext> contextFactory)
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
        using var rows = ToDataTable(map.Columns, items);

        await dbContext.Database.CreateExecutionStrategy()
            .ExecuteAsync(ct => CopyAsync(dbContext, map, rows, ct), cancellationToken)
            .ConfigureAwait(false);
    }

    private static async Task CopyAsync(TContext dbContext, BulkColumnMap map, DataTable rows, CancellationToken cancellationToken)
    {
        // Constraints, triggers and explicit nulls are off by default in SqlBulkCopy but always honored by SaveChanges.
        var options = SqlBulkCopyOptions.CheckConstraints | SqlBulkCopyOptions.FireTriggers
            | SqlBulkCopyOptions.KeepNulls | SqlBulkCopyOptions.UseInternalTransaction;

        // Without KeepIdentity, SQL Server silently replaces identity values the caller supplied.
        if (map.Columns.Any(c => c.Property.GetValueGenerationStrategy() == SqlServerValueGenerationStrategy.IdentityColumn))
            options |= SqlBulkCopyOptions.KeepIdentity;

        await dbContext.Database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var bulkCopy = new SqlBulkCopy((SqlConnection)dbContext.Database.GetDbConnection(), options, null)
            {
                DestinationTableName = dbContext.GetService<ISqlGenerationHelper>().DelimitIdentifier(map.Table, map.Schema)
            };
            if (dbContext.Database.GetCommandTimeout() is { } seconds)
                bulkCopy.BulkCopyTimeout = seconds;
            foreach (var column in map.Columns)
                bulkCopy.ColumnMappings.Add(column.Name, column.Name);

            await bulkCopy.WriteToServerAsync(rows, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            await dbContext.Database.CloseConnectionAsync().ConfigureAwait(false);
        }
    }

    // shortcut: buffers a copy of the chunk in memory, stream through a DbDataReader if very large chunks need it.
    private static DataTable ToDataTable(IReadOnlyList<BulkColumn> columns, IReadOnlyList<TEntity> items)
    {
        var table = new DataTable { Locale = CultureInfo.InvariantCulture };
        foreach (var column in columns)
            table.Columns.Add(column.Name, column.ProviderType);

        foreach (var item in items)
            table.Rows.Add(columns.Select(c => c.GetValue(item) ?? DBNull.Value).ToArray());

        return table;
    }
}
