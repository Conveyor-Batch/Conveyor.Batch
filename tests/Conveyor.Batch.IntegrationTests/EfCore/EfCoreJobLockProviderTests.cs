using Conveyor.Batch.Core.Job;
using Conveyor.Batch.EntityFrameworkCore;
using Conveyor.Batch.EntityFrameworkCore.Entities;
using Conveyor.Batch.IntegrationTests.Fixtures;
using Microsoft.EntityFrameworkCore;

namespace Conveyor.Batch.IntegrationTests.EfCore;

public abstract class EfCoreJobLockProviderTests(ITestDatabaseFixture fixture)
{
    private string _connectionString = null!;

    private ConveyorBatchDbContext Open()
    {
        var builder = new DbContextOptionsBuilder<ConveyorBatchDbContext>();
        fixture.ConfigureProvider(builder, _connectionString);
        return new ConveyorBatchDbContext(builder.Options);
    }

    private async Task MigrateAsync()
    {
        _connectionString = await fixture.CreateFreshDatabaseAsync();
        await using var db = Open();
        await db.Database.MigrateAsync();
    }

    private async Task LeaveExpiredLockAsync()
    {
        await using var db = Open();
        db.JobLocks.Add(new JobLockEntity
        {
            JobName = "job",
            ParametersJson = "{}",
            LockToken = "dead",
            AcquiredAt = DateTimeOffset.UtcNow.AddHours(-2),
            ExpiresAt = DateTimeOffset.UtcNow.AddHours(-1)
        });
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task HeldLock_BlocksOthers_UntilReleased()
    {
        await MigrateAsync();
        await using var db1 = Open();
        await using var db2 = Open();

        var held = await new EfCoreJobLockProvider(db1).TryAcquireAsync("job", JobParameters.Empty, default);
        Assert.True(held.IsAcquired);
        Assert.False((await new EfCoreJobLockProvider(db2).TryAcquireAsync("job", JobParameters.Empty, default)).IsAcquired);

        await held.DisposeAsync();
        await using var next = await new EfCoreJobLockProvider(db2).TryAcquireAsync("job", JobParameters.Empty, default);
        Assert.True(next.IsAcquired);
    }

    [Fact]
    public async Task SameParametersInDifferentOrder_ShareOneLock()
    {
        await MigrateAsync();
        await using var db1 = Open();
        await using var db2 = Open();
        var ab = new JobParameters(new Dictionary<string, string> { ["a"] = "1", ["b"] = "2" });
        var ba = new JobParameters(new Dictionary<string, string> { ["b"] = "2", ["a"] = "1" });

        await using var held = await new EfCoreJobLockProvider(db1).TryAcquireAsync("job", ab, default);

        Assert.False((await new EfCoreJobLockProvider(db2).TryAcquireAsync("job", ba, default)).IsAcquired);
    }

    [Fact]
    public async Task HeldLock_IsRenewed_WhileItsContextIsBusy()
    {
        await MigrateAsync();
        await using var db1 = Open();
        await using var db2 = Open();
        var lease = TimeSpan.FromSeconds(3);
        using var repository = new EfCoreJobRepository(db1);

        await using var held = await new EfCoreJobLockProvider(db1, lease).TryAcquireAsync("job", JobParameters.Empty, default);

        // The job's own bookkeeping runs on the same DbContext, which can't do two things at once.
        var end = DateTime.UtcNow + lease * 1.5;
        while (DateTime.UtcNow < end)
            await repository.GetLastJobExecutionAsync("job", JobParameters.Empty);

        Assert.False((await new EfCoreJobLockProvider(db2).TryAcquireAsync("job", JobParameters.Empty, default)).IsAcquired);
    }

    [Fact]
    public async Task ReleasingALostLock_LeavesTheNewOwnersLock()
    {
        await MigrateAsync();
        await using var db1 = Open();
        await using var db2 = Open();
        var lost = await new EfCoreJobLockProvider(db1).TryAcquireAsync("job", JobParameters.Empty, default);
        var past = DateTimeOffset.UtcNow.AddHours(-1);
        await db2.JobLocks.ExecuteUpdateAsync(s => s.SetProperty(l => l.ExpiresAt, past));
        await using var current = await new EfCoreJobLockProvider(db2).TryAcquireAsync("job", JobParameters.Empty, default);
        Assert.True(current.IsAcquired);

        await lost.DisposeAsync();

        Assert.Equal(1, await db2.JobLocks.CountAsync());
    }

    [Fact]
    public async Task ExpiredLock_IsTakenByExactlyOneContender()
    {
        await MigrateAsync();
        await LeaveExpiredLockAsync();
        var contexts = Enumerable.Range(0, 8).Select(_ => Open()).ToList();

        var locks = await Task.WhenAll(contexts.Select(db =>
            Task.Run(() => new EfCoreJobLockProvider(db).TryAcquireAsync("job", JobParameters.Empty, default))));

        Assert.Single(locks, l => l.IsAcquired);
        foreach (var l in locks)
            await l.DisposeAsync();
        foreach (var db in contexts)
            await db.DisposeAsync();
    }
}

public sealed class SqliteJobLockProviderTests(SqliteFixture fixture)
    : EfCoreJobLockProviderTests(fixture), IClassFixture<SqliteFixture>;

[Collection(PostgresCollection.Name)]
[Trait("Category", "RequiresDocker")]
public sealed class PostgresJobLockProviderTests(PostgresContainerFixture fixture) : EfCoreJobLockProviderTests(fixture);

[Collection(SqlServerCollection.Name)]
[Trait("Category", "RequiresDocker")]
public sealed class SqlServerJobLockProviderTests(SqlServerContainerFixture fixture) : EfCoreJobLockProviderTests(fixture);
