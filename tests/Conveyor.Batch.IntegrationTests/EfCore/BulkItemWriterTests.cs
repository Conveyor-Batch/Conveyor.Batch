using System.Data.Common;
using Conveyor.Batch.Abstractions;
using Conveyor.Batch.Core.Engine;
using Conveyor.Batch.Core.Step;
using Conveyor.Batch.EntityFrameworkCore;
using Conveyor.Batch.IntegrationTests.Fixtures;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace Conveyor.Batch.IntegrationTests.EfCore;

/// <summary>
/// Shared test bodies for the bulk item writers, run against a real PostgreSQL and a real SQL
/// Server database by <see cref="NpgsqlBulkItemWriterTests"/> and
/// <see cref="SqlServerBulkItemWriterTests"/>. Each test gets its own throwaway database.
/// </summary>
public abstract class BulkItemWriterTestsBase : IAsyncLifetime
{
    private IDbContextFactory<BulkDbContext> _contextFactory = null!;

    protected abstract ITestDatabaseFixture Fixture { get; }

    protected abstract IItemWriter<T> CreateWriter<T>(IDbContextFactory<BulkDbContext> contextFactory) where T : class;

    public async Task InitializeAsync()
    {
        var builder = new DbContextOptionsBuilder<BulkDbContext>();
        Fixture.ConfigureProvider(builder, await Fixture.CreateFreshDatabaseAsync());
        _contextFactory = new PooledDbContextFactory<BulkDbContext>(builder.Options);

        await using var context = _contextFactory.CreateDbContext();
        await context.Database.EnsureCreatedAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private static StepExecutionContext NewContext() => new(new StepExecution { StepName = "test" });

    private ValueTask WriteAsync<T>(params T[] items) where T : class =>
        CreateWriter<T>(_contextFactory).WriteAsync(items, NewContext(), CancellationToken.None);

    private async Task<List<T>> ReadAllAsync<T>() where T : class
    {
        await using var context = _contextFactory.CreateDbContext();
        return await context.Set<T>().AsNoTracking().ToListAsync();
    }

    [Fact]
    public async Task RoundTripsAllColumnTypes_WithCustomTableAndColumnNames()
    {
        var full = new TypedRow
        {
            Id = 1,
            Name = "naïve \"quoted\", tab\there",
            Note = "note",
            Status = RowStatus.Done,
            Amount = 12345.67m,
            Ratio = 0.1,
            Flag = true,
            Count = 7,
            Key = Guid.NewGuid(),
            Day = new DateOnly(2026, 2, 28),
            Time = new TimeOnly(23, 59, 58),
            At = new DateTimeOffset(2026, 7, 1, 12, 30, 15, TimeSpan.Zero),
            Payload = [0, 1, 255]
        };
        var sparse = new TypedRow { Id = 2, Name = "" };

        await WriteAsync(full, sparse);

        var rows = (await ReadAllAsync<TypedRow>()).OrderBy(r => r.Id).ToList();
        Assert.Equivalent(new[] { full, sparse }, rows, strict: true);
    }

    [Fact]
    public async Task EmptyChunk_WritesNothing()
    {
        await WriteAsync<TypedRow>();

        Assert.Empty(await ReadAllAsync<TypedRow>());
    }

    [Fact]
    public async Task GeneratedKey_UnsetOnAllItems_IsGeneratedByDatabase()
    {
        await WriteAsync(new GeneratedRow { Value = "a" }, new GeneratedRow { Value = "b" });

        var rows = await ReadAllAsync<GeneratedRow>();
        Assert.Equal(["a", "b"], rows.Select(r => r.Value).Order());
        Assert.Equal(2, rows.Select(r => r.Id).Distinct().Count());
        Assert.All(rows, r => Assert.True(r.Id > 0));
    }

    [Fact]
    public async Task GeneratedKey_SetOnAllItems_IsPreserved()
    {
        await WriteAsync(new GeneratedRow { Id = 500, Value = "a" }, new GeneratedRow { Id = 700, Value = "b" });

        Assert.Equal([500, 700], (await ReadAllAsync<GeneratedRow>()).Select(r => r.Id).Order());
    }

    [Fact]
    public async Task GeneratedKey_SetOnSomeItems_ThrowsAndWritesNothing()
    {
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            WriteAsync(new GeneratedRow { Id = 500, Value = "a" }, new GeneratedRow { Value = "b" }).AsTask());

        Assert.Contains("GeneratedRow.Id", ex.Message);
        Assert.Empty(await ReadAllAsync<GeneratedRow>());
    }

    [Fact]
    public async Task ComputedColumn_IsLeftToDatabase()
    {
        await WriteAsync(new ComputedRow { Id = 1, Price = 5, Doubled = 999 });

        Assert.Equal(10, Assert.Single(await ReadAllAsync<ComputedRow>()).Doubled);
    }

    [Fact]
    public async Task DuplicateKey_LeavesNothingFromChunk()
    {
        await WriteAsync(new TypedRow { Id = 5, Name = "existing" });

        var chunk = Enumerable.Range(1, 10).Select(i => new TypedRow { Id = i, Name = $"row-{i}" }).ToArray();
        await Assert.ThrowsAnyAsync<DbException>(() => WriteAsync(chunk).AsTask());

        Assert.Equal("existing", Assert.Single(await ReadAllAsync<TypedRow>()).Name);
    }

    [Fact]
    public async Task ForeignKeyViolation_IsEnforced()
    {
        await Assert.ThrowsAnyAsync<DbException>(() => WriteAsync(new Child { Id = 1, ParentId = 42 }).AsTask());

        Assert.Empty(await ReadAllAsync<Child>());
    }

    [Fact]
    public async Task Navigations_AreAcceptedWhenEmpty_AndRejectedWhenPopulated()
    {
        await WriteAsync(new Parent { Id = 1 });
        await WriteAsync(new Child { Id = 1, ParentId = 1 });

        await Assert.ThrowsAsync<NotSupportedException>(() =>
            WriteAsync(new Parent { Id = 2, Children = { new Child { Id = 2 } } }).AsTask());
        await Assert.ThrowsAsync<NotSupportedException>(() =>
            WriteAsync(new Child { Id = 3, Parent = new Parent { Id = 3 } }).AsTask());

        Assert.Single(await ReadAllAsync<Parent>());
        Assert.Single(await ReadAllAsync<Child>());
    }

    [Fact]
    public async Task UnsupportedMappings_Throw()
    {
        await Assert.ThrowsAsync<NotSupportedException>(() => WriteAsync(new Animal { Id = 1 }).AsTask());
        await Assert.ThrowsAsync<NotSupportedException>(() => WriteAsync(new OwnerRow { Id = 1 }).AsTask());
        await Assert.ThrowsAsync<NotSupportedException>(() => WriteAsync(new ComplexRow { Id = 1 }).AsTask());
        await Assert.ThrowsAsync<NotSupportedException>(() => WriteAsync(new ShadowRow { Id = 1 }).AsTask());
        await Assert.ThrowsAsync<InvalidOperationException>(() => WriteAsync("not an entity").AsTask());
    }

    [Fact]
    public async Task ChunkOrientedEngine_WritesEveryChunk()
    {
        var items = Enumerable.Range(1, 25).Select(i => new TypedRow { Id = i, Name = $"row-{i}" }).ToList();
        var engine = new ChunkOrientedEngine<TypedRow, TypedRow>(
            new InMemoryItemReader<TypedRow>(items),
            new IdentityProcessor<TypedRow>(),
            CreateWriter<TypedRow>(_contextFactory),
            chunkSize: 10);

        await engine.ExecuteAsync(NewContext(), CancellationToken.None);

        Assert.Equal(Enumerable.Range(1, 25), (await ReadAllAsync<TypedRow>()).Select(r => r.Id).Order());
    }
}

/// <summary>Runs <see cref="BulkItemWriterTestsBase"/> for <see cref="NpgsqlBulkItemWriter{TContext,TEntity}"/>.</summary>
[Collection(PostgresCollection.Name)]
[Trait("Category", "RequiresDocker")]
public sealed class NpgsqlBulkItemWriterTests(PostgresContainerFixture fixture) : BulkItemWriterTestsBase
{
    protected override ITestDatabaseFixture Fixture => fixture;

    protected override IItemWriter<T> CreateWriter<T>(IDbContextFactory<BulkDbContext> contextFactory) =>
        new NpgsqlBulkItemWriter<BulkDbContext, T>(contextFactory);
}

/// <summary>Runs <see cref="BulkItemWriterTestsBase"/> for <see cref="SqlServerBulkItemWriter{TContext,TEntity}"/>.</summary>
[Collection(SqlServerCollection.Name)]
[Trait("Category", "RequiresDocker")]
public sealed class SqlServerBulkItemWriterTests(SqlServerContainerFixture fixture) : BulkItemWriterTestsBase
{
    protected override ITestDatabaseFixture Fixture => fixture;

    protected override IItemWriter<T> CreateWriter<T>(IDbContextFactory<BulkDbContext> contextFactory) =>
        new SqlServerBulkItemWriter<BulkDbContext, T>(contextFactory);
}

public enum RowStatus { New, Done }

public sealed class TypedRow
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public string? Note { get; set; }
    public RowStatus Status { get; set; }
    public decimal Amount { get; set; }
    public double Ratio { get; set; }
    public bool Flag { get; set; }
    public int? Count { get; set; }
    public Guid Key { get; set; }
    public DateOnly Day { get; set; } = new(2000, 1, 1);
    public TimeOnly Time { get; set; }
    public DateTimeOffset At { get; set; } = new(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);
    public byte[]? Payload { get; set; }
}

public sealed class GeneratedRow
{
    public int Id { get; set; }
    public string Value { get; set; } = "";
}

public sealed class ComputedRow
{
    public int Id { get; set; }
    public int Price { get; set; }
    public int Doubled { get; set; }
}

public sealed class Parent
{
    public int Id { get; set; }
    public List<Child> Children { get; } = [];
}

public sealed class Child
{
    public int Id { get; set; }
    public int ParentId { get; set; }
    public Parent? Parent { get; set; }
}

public class Animal
{
    public int Id { get; set; }
}

public sealed class Dog : Animal;

public sealed class Address
{
    public string City { get; set; } = "";
}

public sealed class OwnerRow
{
    public int Id { get; set; }
    public Address? Address { get; set; }
}

public sealed class ComplexRow
{
    public int Id { get; set; }
    public Address Address { get; set; } = new();
}

public sealed class ShadowRow
{
    public int Id { get; set; }
}

public sealed class BulkDbContext(DbContextOptions<BulkDbContext> options) : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<TypedRow>(entity =>
        {
            entity.ToTable("Typed Rows", "bulk");
            entity.Property(e => e.Id).ValueGeneratedNever();
            entity.Property(e => e.Name).HasColumnName("display \"name\"").HasMaxLength(100);
            entity.Property(e => e.Status).HasConversion<string>();
            entity.Property(e => e.Amount).HasPrecision(18, 2);
        });
        modelBuilder.Entity<GeneratedRow>();
        modelBuilder.Entity<ComputedRow>(entity =>
        {
            entity.Property(e => e.Id).ValueGeneratedNever();
            entity.Property(e => e.Price).HasColumnName("price");
            entity.Property(e => e.Doubled).HasComputedColumnSql("price * 2", stored: true);
        });
        modelBuilder.Entity<Parent>().Property(e => e.Id).ValueGeneratedNever();
        modelBuilder.Entity<Child>().Property(e => e.Id).ValueGeneratedNever();
        modelBuilder.Entity<Animal>();
        modelBuilder.Entity<Dog>();
        modelBuilder.Entity<OwnerRow>().OwnsOne(e => e.Address);
        modelBuilder.Entity<ComplexRow>().ComplexProperty(e => e.Address);
        modelBuilder.Entity<ShadowRow>().Property<int>("Tenant");
    }
}
