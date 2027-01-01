using Conveyor.Batch.Abstractions;
using Conveyor.Batch.Core.Job;
using Conveyor.Batch.Core.Step;
using Conveyor.Batch.EntityFrameworkCore;
using Conveyor.Batch.Hosting;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Conveyor.Batch.IntegrationTests.EfCore;

public sealed class FailureMessageTests
{
    private const string Secret = "card 4111 rejected";

    private sealed class FailingTasklet : ITasklet
    {
        public ValueTask<RepeatStatus> ExecuteAsync(StepExecutionContext context, CancellationToken cancellationToken) =>
            throw new InvalidOperationException(Secret);
    }

    /// <summary>Runs a failing job with the repository built by DI, and returns what was saved.</summary>
    private static async Task<(string? Job, string? Step)> RunFailingJobAsync(EfCoreJobRepositoryOptions? options)
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();

        var services = new ServiceCollection();
        services.AddConveyorBatch<EfCoreJobRepository>();
        services.AddDbContext<ConveyorBatchDbContext>(db => db.UseSqlite(connection));
        if (options is not null)
            services.AddSingleton(options);

        await using var provider = services.BuildServiceProvider(validateScopes: true);
        await using var scope = provider.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<ConveyorBatchDbContext>();
        await context.Database.MigrateAsync();

        var repository = scope.ServiceProvider.GetRequiredService<IJobRepository>();
        var job = new JobBuilder("failing-job", repository)
            .AddStep(new TaskletStepBuilder(repository).Tasklet(new FailingTasklet()).Build("failing-step"))
            .Build();
        var execution = await scope.ServiceProvider.GetRequiredService<IJobLauncher>().RunAsync(job, JobParameters.Empty);
        Assert.Equal(BatchStatus.Failed, execution.Status);

        context.ChangeTracker.Clear();
        var savedJob = await context.JobExecutions.SingleAsync();
        var savedStep = await context.StepExecutions.SingleAsync();
        Assert.Equal(nameof(BatchStatus.Failed), savedJob.Status);
        Assert.Equal(nameof(BatchStatus.Failed), savedStep.Status);
        return (savedJob.FailureMessage, savedStep.FailureMessage);
    }

    [Fact]
    public async Task WithoutOptions_SavesTheOriginalMessage() =>
        Assert.Equal((Secret, Secret), await RunFailingJobAsync(null));

    [Fact]
    public async Task FormatFailureMessage_ReplacesTheSavedMessage_ForJobAndStep() =>
        Assert.Equal(
            ("[InvalidOperationException]", "[InvalidOperationException]"),
            await RunFailingJobAsync(new() { FormatFailureMessage = ex => $"[{ex.GetType().Name}]" }));

    [Fact]
    public async Task ThrowingCallback_StillRecordsTheFailure_WithoutTheOriginalMessage()
    {
        var typeName = typeof(InvalidOperationException).FullName;

        Assert.Equal(
            (typeName, typeName),
            await RunFailingJobAsync(new() { FormatFailureMessage = _ => throw new FormatException(Secret) }));
    }
}
