using System.Diagnostics;
using System.Text.Json;
using Conveyor.Batch.Core.Job;
using Conveyor.Batch.CrashWorker;
using Conveyor.Batch.IntegrationTests.Fixtures;
using Microsoft.EntityFrameworkCore;

namespace Conveyor.Batch.IntegrationTests.Crash;

/// <summary>Kills a real batch process mid-job on a real database server, then relaunches it.</summary>
public abstract class ProcessKillTests(ITestDatabaseFixture fixture, string provider) : IDisposable
{
    private readonly string _outputDirectory = Directory.CreateTempSubdirectory("conveyor_batch_kill_").FullName;

    public void Dispose() => Directory.Delete(_outputDirectory, recursive: true);

    private async Task<(int ExitCode, string Output)> RunWorkerAsync(CrashDatabase database, string? crashPoint = null)
    {
        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        start.ArgumentList.Add(typeof(CrashTestJob).Assembly.Location);
        start.ArgumentList.Add(provider);
        start.ArgumentList.Add(database.ConnectionString);
        start.ArgumentList.Add(_outputDirectory);
        if (crashPoint is not null)
            start.ArgumentList.Add(crashPoint);

        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        using var process = Process.Start(start)!;
        try
        {
            var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var error = process.StandardError.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
            return (process.ExitCode, await output + await error);
        }
        finally
        {
            if (!process.HasExited)
                process.Kill();
        }
    }

    [Theory]
    [InlineData("before write second#2", 0)]
    [InlineData("after write second#2", CrashTestJob.ChunkSize)]
    public async Task KilledJob_IsRefusedWhileItMayBeAlive_ThenResumes(string crashPoint, int expectedDuplicates)
    {
        var database = await CrashDatabase.CreateAsync(fixture);

        var killed = await RunWorkerAsync(database, crashPoint);
        Assert.True(killed.ExitCode is not (0 or 1 or 3), $"Expected the worker to be killed, but it exited {killed.ExitCode}: {killed.Output}");
        await using (var db = database.Open())
        {
            Assert.Equal(nameof(BatchStatus.Started), (await db.JobExecutions.SingleAsync()).Status);
            Assert.Equal(1, await db.JobLocks.CountAsync());
        }

        var tooSoon = await RunWorkerAsync(database);
        Assert.True(tooSoon.ExitCode == 3, tooSoon.Output);

        await database.LetTimePassAsync();
        var relaunched = await RunWorkerAsync(database);

        Assert.True(relaunched.ExitCode == 0, relaunched.Output);
        Assert.Equal(expectedDuplicates, await database.AssertNothingLostAsync(crashPoint));
        // Unlike a table, a file can be cut back to the checkpoint, so it never holds the chunk twice.
        foreach (var (step, count) in CrashTestJob.ItemsPerStep)
        {
            var file = Path.Combine(_outputDirectory, step);
            Assert.Equal(Enumerable.Range(1, count), (await File.ReadAllLinesAsync($"{file}.csv")).Select(int.Parse));
            Assert.Equal(Enumerable.Range(1, count), JsonSerializer.Deserialize<int[]>(await File.ReadAllTextAsync($"{file}.json"))!);
        }

        await using (var db = database.Open())
            Assert.Equal(0, await db.JobLocks.CountAsync());
    }
}

[Collection(PostgresCollection.Name)]
[Trait("Category", "RequiresDocker")]
public sealed class PostgresProcessKillTests(PostgresContainerFixture fixture) : ProcessKillTests(fixture, "npgsql");

[Collection(SqlServerCollection.Name)]
[Trait("Category", "RequiresDocker")]
public sealed class SqlServerProcessKillTests(SqlServerContainerFixture fixture) : ProcessKillTests(fixture, "sqlserver");
