using BenchmarkDotNet.Attributes;
using Conveyor.Batch.Abstractions;
using Conveyor.Batch.Core.Step;
using Conveyor.Batch.EntityFrameworkCore;
using DotNet.Testcontainers.Containers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Testcontainers.MsSql;
using Testcontainers.PostgreSql;

namespace Conveyor.Batch.Benchmarks;

/// <summary>
/// Compares <see cref="EfCoreItemWriter{TContext,TEntity}"/> with the provider's bulk writer on the
/// same real database. Requires Docker. Results: docs/benchmarks/bulk-writers.md.
/// </summary>
[MemoryDiagnoser]
public class BulkItemWriterBenchmarks
{
    public enum Provider { PostgreSql, SqlServer }

    [Params(Provider.PostgreSql, Provider.SqlServer)]
    public Provider Database { get; set; }

    [Params(100, 1_000, 5_000)]
    public int ChunkSize { get; set; }

    private readonly StepExecutionContext _context = new(new StepExecution { StepName = "benchmark" });
    private IContainer _container = null!;
    private IDbContextFactory<BulkBenchmarkDbContext> _contextFactory = null!;
    private IItemWriter<BulkBenchmarkRow> _efCoreWriter = null!;
    private IItemWriter<BulkBenchmarkRow> _bulkWriter = null!;
    private List<BulkBenchmarkRow> _items = null!;

    [GlobalSetup]
    public async Task GlobalSetupAsync()
    {
        var options = new DbContextOptionsBuilder<BulkBenchmarkDbContext>();
        if (Database == Provider.PostgreSql)
        {
            var postgres = new PostgreSqlBuilder("postgres:16-alpine").Build();
            await postgres.StartAsync();
            options.UseNpgsql(postgres.GetConnectionString());
            _container = postgres;
        }
        else
        {
            var sqlServer = new MsSqlBuilder("mcr.microsoft.com/mssql/server:2022-latest").Build();
            await sqlServer.StartAsync();
            options.UseSqlServer(sqlServer.GetConnectionString());
            _container = sqlServer;
        }

        _contextFactory = new PooledDbContextFactory<BulkBenchmarkDbContext>(options.Options);
        await using (var context = await _contextFactory.CreateDbContextAsync())
        {
            // The containers' default databases already exist, so EnsureCreated could skip the table.
            await context.Database.ExecuteSqlRawAsync(context.Database.GenerateCreateScript().Replace("GO", ""));
        }

        _efCoreWriter = new EfCoreItemWriter<BulkBenchmarkDbContext, BulkBenchmarkRow>(_contextFactory);
        _bulkWriter = Database == Provider.PostgreSql
            ? new NpgsqlBulkItemWriter<BulkBenchmarkDbContext, BulkBenchmarkRow>(_contextFactory)
            : new SqlServerBulkItemWriter<BulkBenchmarkDbContext, BulkBenchmarkRow>(_contextFactory);

        _items = Enumerable.Range(1, ChunkSize)
            .Select(i => new BulkBenchmarkRow { Id = i, Name = $"item-{i}", Value = i * 1.5m })
            .ToList();
    }

    [IterationSetup]
    public void IterationSetup()
    {
        using var context = _contextFactory.CreateDbContext();
        context.Set<BulkBenchmarkRow>().ExecuteDelete();
    }

    [Benchmark(Baseline = true)]
    public async Task EfCoreItemWriter() => await _efCoreWriter.WriteAsync(_items, _context, CancellationToken.None);

    [Benchmark]
    public async Task BulkItemWriter() => await _bulkWriter.WriteAsync(_items, _context, CancellationToken.None);

    [GlobalCleanup]
    public async Task GlobalCleanupAsync() => await _container.DisposeAsync();

    private sealed class BulkBenchmarkRow
    {
        public int Id { get; set; }
        public string Name { get; set; } = string.Empty;
        public decimal Value { get; set; }
    }

    private sealed class BulkBenchmarkDbContext(DbContextOptions<BulkBenchmarkDbContext> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder) =>
            modelBuilder.Entity<BulkBenchmarkRow>(entity =>
            {
                entity.Property(e => e.Id).ValueGeneratedNever();
                entity.Property(e => e.Value).HasPrecision(18, 2);
            });
    }
}
