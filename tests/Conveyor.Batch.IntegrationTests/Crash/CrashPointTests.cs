using Conveyor.Batch.Core.Job;
using Conveyor.Batch.CrashWorker;
using Conveyor.Batch.IntegrationTests.Fixtures;

namespace Conveyor.Batch.IntegrationTests.Crash;

/// <summary>
/// Stops a job at every point where it changes stored state, relaunches it, and checks the output.
/// The "crash" here is an await that never finishes, which leaves the same database state as a dead
/// process but is fast enough to try every point. <see cref="ProcessKillTests"/> kills real processes.
/// </summary>
public sealed class CrashPointTests(SqliteFixture fixture) : IClassFixture<SqliteFixture>
{
    private static async Task CrashAtAsync(CrashDatabase database, string point)
    {
        var crashed = new TaskCompletionSource();
        var plan = new CrashPlan(point, () =>
        {
            crashed.SetResult();
            return Task.Delay(Timeout.Infinite);
        });

        var run = CrashTestJob.LaunchAsync(database.Configure, plan, withLock: false);
        if (await Task.WhenAny(run, crashed.Task) == run)
        {
            await run;
            Assert.Fail($"The job finished without reaching '{point}'.");
        }

        await database.LetTimePassAsync();
    }

    private static async Task<List<string>> RunToCompletionAsync(CrashDatabase database)
    {
        var plan = new CrashPlan();
        var execution = await CrashTestJob.LaunchAsync(database.Configure, plan, withLock: false);
        Assert.Equal(BatchStatus.Completed, execution.Status);
        return plan.Points;
    }

    /// <summary>
    /// A chunk is written and its checkpoint saved in two separate transactions, so a crash between
    /// them repeats that one chunk. A crash anywhere else must repeat nothing.
    /// </summary>
    private static int ExpectedDuplicates(string point, IReadOnlyList<string> points)
    {
        var index = points.ToList().IndexOf(point);
        return point.StartsWith("after write") || points.ElementAtOrDefault(index - 1)?.StartsWith("after write") == true
            ? CrashTestJob.ChunkSize
            : 0;
    }

    [Fact]
    public async Task CrashAtEveryPoint_LosesNothing_AndRepeatsAtMostTheUnsavedChunk()
    {
        var points = await RunToCompletionAsync(await CrashDatabase.CreateAsync(fixture));
        var failures = new List<string>();

        foreach (var point in points)
        {
            var database = await CrashDatabase.CreateAsync(fixture);
            await CrashAtAsync(database, point);
            await RunToCompletionAsync(database);

            var duplicates = await database.AssertNothingLostAsync(point);
            // Once the job is recorded as completed, relaunching it is a new run over all the items.
            var expected = point == "after set job Completed#1" || points.IndexOf(point) > points.IndexOf("after set job Completed#1")
                ? CrashTestJob.ItemsPerStep.Values.Sum()
                : ExpectedDuplicates(point, points);
            if (duplicates != expected)
                failures.Add($"crash at '{point}': {duplicates} repeated, expected {expected}");
        }

        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
    }

    [Fact]
    public async Task SecondCrashWhileRecovering_KeepsTheFirstRunsCheckpoint()
    {
        const string firstCrash = "before write second#3";

        var reference = await CrashDatabase.CreateAsync(fixture);
        await CrashAtAsync(reference, firstCrash);
        var points = await RunToCompletionAsync(reference);
        var failures = new List<string>();

        foreach (var point in points.TakeWhile(p => p != "after set job Completed#1"))
        {
            var database = await CrashDatabase.CreateAsync(fixture);
            await CrashAtAsync(database, firstCrash);
            await CrashAtAsync(database, point);
            await RunToCompletionAsync(database);

            var duplicates = await database.AssertNothingLostAsync(point);
            var expected = ExpectedDuplicates(point, points);
            if (duplicates != expected)
                failures.Add($"second crash at '{point}': {duplicates} repeated, expected {expected}");
        }

        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
    }
}
