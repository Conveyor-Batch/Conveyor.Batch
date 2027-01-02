using System.Runtime.CompilerServices;
using Conveyor.Batch.Abstractions;
using Conveyor.Batch.Core.Job;
using Conveyor.Batch.Core.Step;
using Conveyor.Batch.EntityFrameworkCore;
using Conveyor.Batch.Hosting;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Conveyor.Batch.IntegrationTests;

/// <summary>
/// Crash recovery through the public DI surface and a real <see cref="EfCoreJobRepository"/>, with
/// each "process" played by its own service provider.
/// </summary>
public sealed class LauncherCrashRecoveryTests : IDisposable
{
    private const string JobName = "import";
    private readonly string _connectionString =
        $"Data Source={Path.Combine(Path.GetTempPath(), $"conveyor_batch_crash_{Guid.NewGuid()}.db")}";

    private sealed class CheckpointedReader : IItemReader<int>, IItemStream
    {
        private int _position;

        public ValueTask OpenAsync(BatchExecutionContext context, CancellationToken cancellationToken)
        {
            _position = context.Get<int>("position");
            return ValueTask.CompletedTask;
        }

        public ValueTask UpdateAsync(BatchExecutionContext context, CancellationToken cancellationToken)
        {
            context.Put("position", _position);
            return ValueTask.CompletedTask;
        }

        public ValueTask CloseAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;

        public async IAsyncEnumerable<int> ReadAsync(StepExecutionContext context, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            while (_position < 6)
            {
                await Task.Yield();
                yield return ++_position;
            }
        }
    }

    private sealed class PassThrough : IItemProcessor<int, int>
    {
        public ValueTask<int> ProcessAsync(int item, StepExecutionContext context, CancellationToken cancellationToken) => ValueTask.FromResult(item);
    }

    private sealed class ListWriter(List<int> written, int? failOn) : IItemWriter<int>
    {
        public ValueTask WriteAsync(IReadOnlyList<int> items, StepExecutionContext context, CancellationToken cancellationToken)
        {
            if (failOn is { } bad && items.Contains(bad))
                throw new InvalidOperationException("boom");
            written.AddRange(items);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class ActionTasklet(Action action) : ITasklet
    {
        public ValueTask<RepeatStatus> ExecuteAsync(StepExecutionContext context, CancellationToken cancellationToken)
        {
            action();
            return ValueTask.FromResult(RepeatStatus.Finished);
        }
    }

    private ServiceProvider NewProcess(TimeSpan? staleAfter = null)
    {
        var services = new ServiceCollection();
        services.AddConveyorBatch(o => o.HeartbeatStaleAfter = staleAfter);
        services.AddConveyorBatchEntityFrameworkCore<object>(db => db.UseSqlite(_connectionString));
        return services.BuildServiceProvider();
    }

    private static Task<JobExecution> LaunchAsync(IServiceScope scope, List<int> written, int? failOn = null)
    {
        var repository = scope.ServiceProvider.GetRequiredService<IJobRepository>();
        var step = new StepBuilder<int, int>(repository)
            .Reader(new CheckpointedReader())
            .Processor(new PassThrough())
            .Writer(new ListWriter(written, failOn))
            .ChunkSize(2)
            .Build("step");
        var job = new JobBuilder(JobName, repository).AddStep(step).Build();
        return scope.ServiceProvider.GetRequiredService<IJobLauncher>().RunAsync(job, JobParameters.Empty);
    }

    /// <summary>Fails a run on its last chunk, then rewrites its row to what a killed process leaves behind.</summary>
    private async Task CrashAfterFourItemsAsync(List<int> written, TimeSpan silentFor)
    {
        await using var process = NewProcess();
        await using var scope = process.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ConveyorBatchDbContext>();
        await db.Database.MigrateAsync();
        await LaunchAsync(scope, written, failOn: 5);
        await SetRunningAsync(db, silentFor);
    }

    private static Task SetRunningAsync(ConveyorBatchDbContext db, TimeSpan silentFor)
    {
        var lastHeartbeat = DateTimeOffset.UtcNow - silentFor;
        return db.JobExecutions.ExecuteUpdateAsync(s => s
            .SetProperty(e => e.Status, nameof(BatchStatus.Started))
            .SetProperty(e => e.EndTime, (DateTimeOffset?)null)
            .SetProperty(e => e.LastHeartbeatAt, lastHeartbeat));
    }

    [Fact]
    public async Task FailedRun_ResumesFromCheckpoint_WhenRelaunchedByAnotherProcess()
    {
        var written = new List<int>();
        await using (var first = NewProcess())
        await using (var scope = first.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<ConveyorBatchDbContext>().Database.MigrateAsync();
            Assert.Equal(BatchStatus.Failed, (await LaunchAsync(scope, written, failOn: 5)).Status);
        }

        await using var second = NewProcess();
        await using var secondScope = second.CreateAsyncScope();
        await LaunchAsync(secondScope, written);

        Assert.Equal([1, 2, 3, 4, 5, 6], written);
        Assert.Equal(2, await secondScope.ServiceProvider.GetRequiredService<ConveyorBatchDbContext>().JobExecutions.CountAsync());
    }

    [Fact]
    public async Task CrashedRun_IsTakenOverAndResumed()
    {
        var written = new List<int>();
        await CrashAfterFourItemsAsync(written, silentFor: TimeSpan.FromMinutes(10));

        await using var process = NewProcess(staleAfter: TimeSpan.FromMinutes(5));
        await using var scope = process.CreateAsyncScope();
        var execution = await LaunchAsync(scope, written);

        Assert.Equal(BatchStatus.Completed, execution.Status);
        Assert.Equal([1, 2, 3, 4, 5, 6], written);
        var statuses = await scope.ServiceProvider.GetRequiredService<ConveyorBatchDbContext>()
            .JobExecutions.AsNoTracking().OrderBy(e => e.Id).Select(e => e.Status).ToListAsync();
        Assert.Equal(["Failed", "Completed"], statuses);
    }

    [Fact]
    public async Task CompletedStep_IsNotRepeated_HoweverManyProcessesItTakesToFinish()
    {
        var firstRuns = 0;
        var secondRuns = 0;
        await using (var process = NewProcess())
        await using (var scope = process.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<ConveyorBatchDbContext>().Database.MigrateAsync();

        BatchStatus last = default;
        for (var launch = 0; launch < 3; launch++)
        {
            await using var process = NewProcess();
            await using var scope = process.CreateAsyncScope();
            var repository = scope.ServiceProvider.GetRequiredService<IJobRepository>();
            var job = new JobBuilder(JobName, repository)
                .AddStep(new TaskletStepBuilder(repository).Tasklet(new ActionTasklet(() => firstRuns++)).Build("first"))
                .AddStep(new TaskletStepBuilder(repository).Tasklet(new ActionTasklet(() =>
                {
                    if (++secondRuns < 3)
                        throw new InvalidOperationException("boom");
                })).Build("second"))
                .Build();
            last = (await scope.ServiceProvider.GetRequiredService<IJobLauncher>().RunAsync(job, JobParameters.Empty)).Status;
        }

        Assert.Equal(BatchStatus.Completed, last);
        Assert.Equal((1, 3), (firstRuns, secondRuns));
    }

    [Fact]
    public async Task LiveRun_IsNotTakenOver_WhenItsHeartbeatMovedSinceTheContextLastReadIt()
    {
        var written = new List<int>();
        await CrashAfterFourItemsAsync(written, silentFor: TimeSpan.FromMinutes(10));

        await using var process = NewProcess(staleAfter: TimeSpan.FromMinutes(5));
        await using var scope = process.CreateAsyncScope();
        // Load the row into this context while its heartbeat is old, then let the other process beat again.
        _ = await scope.ServiceProvider.GetRequiredService<ConveyorBatchDbContext>().JobExecutions.ToListAsync();
        await using (var other = NewProcess())
        await using (var otherScope = other.CreateAsyncScope())
            await SetRunningAsync(otherScope.ServiceProvider.GetRequiredService<ConveyorBatchDbContext>(), TimeSpan.Zero);

        await Assert.ThrowsAsync<InvalidOperationException>(() => LaunchAsync(scope, written));

        Assert.Equal([1, 2, 3, 4], written);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        File.Delete(new SqliteConnectionStringBuilder(_connectionString).DataSource);
    }
}
