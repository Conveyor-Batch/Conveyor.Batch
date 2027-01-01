using Conveyor.Batch.CrashWorker;
using Conveyor.Batch.EntityFrameworkCore;
using Conveyor.Batch.IntegrationTests.Fixtures;
using Microsoft.EntityFrameworkCore;

namespace Conveyor.Batch.IntegrationTests.Crash;

/// <summary>A migrated database for one crash scenario, with the checks every scenario shares.</summary>
internal sealed class CrashDatabase(ITestDatabaseFixture fixture, string connectionString)
{
    public string ConnectionString => connectionString;

    public static async Task<CrashDatabase> CreateAsync(ITestDatabaseFixture fixture)
    {
        var database = new CrashDatabase(fixture, await fixture.CreateFreshDatabaseAsync());
        await using var db = database.Open();
        await db.Database.MigrateAsync();
        await db.Database.ExecuteSqlRawAsync(CrashTestJob.CreateOutputTable);
        return database;
    }

    public void Configure(DbContextOptionsBuilder builder) => fixture.ConfigureProvider(builder, connectionString);

    public ConveyorBatchDbContext Open()
    {
        var builder = new DbContextOptionsBuilder<ConveyorBatchDbContext>();
        Configure(builder);
        return new ConveyorBatchDbContext(builder.Options);
    }

    /// <summary>Makes what a dead process left behind look an hour old, instead of waiting for it to expire.</summary>
    public async Task LetTimePassAsync()
    {
        var past = DateTimeOffset.UtcNow.AddHours(-1);
        await using var db = Open();
        await db.JobExecutions.Where(e => e.LastHeartbeatAt != null)
            .ExecuteUpdateAsync(s => s.SetProperty(e => e.LastHeartbeatAt, past));
        await db.JobLocks.ExecuteUpdateAsync(s => s.SetProperty(l => l.ExpiresAt, past));
    }

    /// <summary>Asserts that no item is missing, and returns how many were written more than once.</summary>
    public async Task<int> AssertNothingLostAsync(string scenario)
    {
        await using var db = Open();
        var duplicates = 0;
        foreach (var (step, count) in CrashTestJob.ItemsPerStep)
        {
            var items = await db.Database
                .SqlQuery<int>($"SELECT item AS \"Value\" FROM crash_output WHERE step = {step}").ToListAsync();
            var missing = Enumerable.Range(1, count).Except(items).ToList();
            Assert.True(missing.Count == 0, $"{scenario}: step '{step}' lost items {string.Join(", ", missing)}");
            duplicates += items.Count - count;
        }

        return duplicates;
    }
}
