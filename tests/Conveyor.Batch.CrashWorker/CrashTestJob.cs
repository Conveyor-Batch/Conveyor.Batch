using System.Runtime.CompilerServices;
using Conveyor.Batch.Abstractions;
using Conveyor.Batch.Core.Job;
using Conveyor.Batch.Core.Step;
using Conveyor.Batch.EntityFrameworkCore;
using Conveyor.Batch.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Conveyor.Batch.CrashWorker;

/// <summary>A two-step job that copies numbers into a table and can crash at any <see cref="CrashPlan"/> point.</summary>
public static class CrashTestJob
{
    public const int ChunkSize = 2;
    public const string CreateOutputTable = "CREATE TABLE crash_output (step varchar(20) NOT NULL, item int NOT NULL)";

    public static readonly IReadOnlyDictionary<string, int> ItemsPerStep =
        new Dictionary<string, int> { ["first"] = 4, ["second"] = 6 };

    public static async Task<JobExecution> LaunchAsync(Action<DbContextOptionsBuilder> configureDb, CrashPlan plan, bool withLock)
    {
        var services = new ServiceCollection();
        services.AddConveyorBatch(o => o.HeartbeatStaleAfter = TimeSpan.FromMinutes(5));
        services.AddConveyorBatchEntityFrameworkCore<object>(configureDb);
        services.AddScoped<IJobRepository>(sp => new CrashingRepository(
            new EfCoreJobRepository(sp.GetRequiredService<ConveyorBatchDbContext>()), plan));
        if (withLock)
            services.AddScoped<IJobLockProvider, EfCoreJobLockProvider>();

        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var repository = scope.ServiceProvider.GetRequiredService<IJobRepository>();

        var outputOptions = new DbContextOptionsBuilder<DbContext>();
        configureDb(outputOptions);

        var job = new JobBuilder("crash-job", repository);
        foreach (var (name, count) in ItemsPerStep)
            job.AddStep(new StepBuilder<int, int>(repository)
                .Reader(new NumberReader(count))
                .Processor(new PassThrough())
                .Writer(new TableWriter(name, outputOptions.Options, plan))
                .ChunkSize(ChunkSize)
                .Build(name));

        return await scope.ServiceProvider.GetRequiredService<IJobLauncher>().RunAsync(job.Build(), JobParameters.Empty);
    }

    private sealed class NumberReader(int count) : IItemReader<int>, IItemStream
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
            while (_position < count)
            {
                await Task.Yield();
                yield return ++_position;
            }
        }
    }

    private sealed class PassThrough : IItemProcessor<int, int>
    {
        public ValueTask<int> ProcessAsync(int item, StepExecutionContext context, CancellationToken cancellationToken) =>
            ValueTask.FromResult(item);
    }

    private sealed class TableWriter(string step, DbContextOptions options, CrashPlan plan) : IItemWriter<int>
    {
        public async ValueTask WriteAsync(IReadOnlyList<int> items, StepExecutionContext context, CancellationToken cancellationToken)
        {
            var sql = "INSERT INTO crash_output (step, item) VALUES " + string.Join(", ", items.Select(i => $"('{step}', {i})"));
            await plan.AroundAsync($"write {step}", async () =>
            {
                await using var db = new DbContext(options);
                await db.Database.ExecuteSqlRawAsync(sql, cancellationToken);
            });
        }
    }

    private sealed class CrashingRepository(IJobRepository inner, CrashPlan plan) : IJobRepository
    {
        public Task<JobInstance> CreateJobInstanceAsync(string jobName, JobParameters parameters, CancellationToken ct = default) =>
            plan.AroundAsync("create instance", () => inner.CreateJobInstanceAsync(jobName, parameters, ct));

        public Task<JobExecution> CreateJobExecutionAsync(JobInstance instance, JobParameters parameters, CancellationToken ct = default) =>
            plan.AroundAsync("create execution", () => inner.CreateJobExecutionAsync(instance, parameters, ct));

        public Task UpdateJobExecutionAsync(JobExecution execution, CancellationToken ct = default) =>
            plan.AroundAsync($"set job {execution.Status}", () => inner.UpdateJobExecutionAsync(execution, ct));

        public Task<StepExecution> CreateStepExecutionAsync(JobExecution jobExecution, string stepName, CancellationToken ct = default) =>
            plan.AroundAsync($"create step {stepName}", () => inner.CreateStepExecutionAsync(jobExecution, stepName, ct));

        public Task UpdateStepExecutionAsync(StepExecution stepExecution, CancellationToken ct = default) =>
            plan.AroundAsync($"save step {stepExecution.StepName}", () => inner.UpdateStepExecutionAsync(stepExecution, ct));

        // Reads change nothing, so crashing around them adds no new outcome.
        public Task<JobExecution?> GetLastJobExecutionAsync(string jobName, JobParameters parameters, CancellationToken ct = default) =>
            inner.GetLastJobExecutionAsync(jobName, parameters, ct);

        public Task<IReadOnlyList<JobExecution>> GetJobExecutionsAsync(JobInstance instance, CancellationToken ct = default) =>
            inner.GetJobExecutionsAsync(instance, ct);

        public Task<StepExecution?> GetLastStepExecutionAsync(long jobExecutionId, string stepName, CancellationToken ct = default) =>
            inner.GetLastStepExecutionAsync(jobExecutionId, stepName, ct);

        public Task<StepExecution?> GetStepExecutionToResumeAsync(JobExecution jobExecution, string stepName, CancellationToken ct = default) =>
            inner.GetStepExecutionToResumeAsync(jobExecution, stepName, ct);

        public Task<JobExecution?> GetRunningJobExecutionAsync(string jobName, JobParameters parameters, CancellationToken ct = default) =>
            inner.GetRunningJobExecutionAsync(jobName, parameters, ct);
    }
}
