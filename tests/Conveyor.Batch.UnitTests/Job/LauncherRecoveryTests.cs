using Conveyor.Batch.Abstractions;
using Conveyor.Batch.Core.Job;
using Conveyor.Batch.Core.Job.Flow;
using Conveyor.Batch.Core.Repository;
using Conveyor.Batch.Core.Step;

namespace Conveyor.Batch.UnitTests.Job;

/// <summary>Restart and crash-recovery behavior of jobs started through <see cref="SimpleJobLauncher"/>.</summary>
public sealed class LauncherRecoveryTests
{
    private const string JobName = "job";

    private static readonly HeartbeatOptions TakeOverAfterFiveMinutes = new() { StaleAfter = TimeSpan.FromMinutes(5) };

    private readonly InMemoryJobRepository _repository = new();

    private sealed class RecordingStep(params BatchStatus[] results) : IStep
    {
        public string Name => "step";

        public List<JobExecution> Runs { get; } = [];

        public Task<StepExecution> ExecuteAsync(JobExecution jobExecution, CancellationToken cancellationToken)
        {
            Runs.Add(jobExecution);
            var status = results.ElementAtOrDefault(Runs.Count - 1) is var s && s == default ? BatchStatus.Completed : s;
            return Task.FromResult(new StepExecution { StepName = Name, JobExecution = jobExecution, Status = status });
        }
    }

    /// <summary>The documented hosting pattern: a user's job class that builds and runs the real job.</summary>
    private sealed class WrapperJob(IStep step, IJobRepository repository) : IJob
    {
        public string Name => JobName;

        public Task<JobExecution> ExecuteAsync(JobParameters parameters, CancellationToken cancellationToken) =>
            BuildJob(step, repository).ExecuteAsync(parameters, cancellationToken);
    }

    private static IJob BuildJob(IStep step, IJobRepository repository) =>
        new JobBuilder(JobName, repository).AddStep(step).Build();

    private async Task<JobExecution> AddRunningAsync(TimeSpan? heartbeatAge, BatchStatus status = BatchStatus.Started)
    {
        var instance = await _repository.CreateJobInstanceAsync(JobName, JobParameters.Empty);
        var running = await _repository.CreateJobExecutionAsync(instance, JobParameters.Empty);
        running.Status = status;
        running.LastHeartbeatAt = DateTimeOffset.UtcNow - heartbeatAge;
        return running;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RelaunchAfterFailure_ResumesFromFailedExecution(bool wrapped)
    {
        var step = new RecordingStep(BatchStatus.Failed);
        var job = wrapped ? new WrapperJob(step, _repository) : BuildJob(step, _repository);
        var launcher = new SimpleJobLauncher(_repository);

        var first = await launcher.RunAsync(job, JobParameters.Empty);
        var second = await launcher.RunAsync(job, JobParameters.Empty);

        Assert.Equal(BatchStatus.Failed, first.Status);
        Assert.Equal(BatchStatus.Completed, second.Status);
        Assert.Null(step.Runs[0].RestartedFromExecutionId);
        Assert.Equal(first.Id, step.Runs[1].RestartedFromExecutionId);
        // One record per launch, shared by the launcher and the job.
        Assert.Same(first, step.Runs[0]);
        Assert.Same(second, step.Runs[1]);
    }

    [Fact]
    public async Task FlowJob_SharesTheLaunchersRecord()
    {
        var step = new RecordingStep();
        var job = new FluentJobBuilder(JobName, _repository).Start(step).On("*").End().Build();

        var execution = await new SimpleJobLauncher(_repository).RunAsync(job, JobParameters.Empty);

        Assert.Same(execution, Assert.Single(step.Runs));
    }

    [Fact]
    public async Task JobOnDifferentStore_KeepsItsOwnRecord()
    {
        var jobRepository = new InMemoryJobRepository();
        var step = new RecordingStep(BatchStatus.Failed);
        var job = BuildJob(step, jobRepository);

        await new SimpleJobLauncher(_repository).RunAsync(job, JobParameters.Empty);
        await new SimpleJobLauncher(_repository).RunAsync(job, JobParameters.Empty);

        Assert.Equal(step.Runs[0].Id, step.Runs[1].RestartedFromExecutionId);
        Assert.Same(step.Runs[1], await jobRepository.GetLastJobExecutionAsync(JobName, JobParameters.Empty));
    }

    [Fact]
    public async Task JobRunTwiceInsideOneLaunch_GetsSeparateRecords()
    {
        var step = new RecordingStep();
        var job = new TwiceJob(BuildJob(step, _repository));

        await new SimpleJobLauncher(_repository).RunAsync(job, JobParameters.Empty);

        Assert.NotEqual(step.Runs[0].Id, step.Runs[1].Id);
    }

    private sealed class TwiceJob(IJob inner) : IJob
    {
        public string Name => JobName;

        public async Task<JobExecution> ExecuteAsync(JobParameters parameters, CancellationToken cancellationToken)
        {
            await inner.ExecuteAsync(parameters, cancellationToken);
            return await inner.ExecuteAsync(parameters, cancellationToken);
        }
    }

    [Theory]
    [InlineData(BatchStatus.Started)]
    [InlineData(BatchStatus.Restarted)]
    public async Task SilentRun_IsMarkedFailedAndResumed_WhenTakeoverEnabled(BatchStatus status)
    {
        var crashed = await AddRunningAsync(TimeSpan.FromMinutes(6), status);
        var step = new RecordingStep();

        var execution = await new SimpleJobLauncher(_repository, heartbeat: TakeOverAfterFiveMinutes)
            .RunAsync(BuildJob(step, _repository), JobParameters.Empty);

        Assert.Equal(BatchStatus.Completed, execution.Status);
        Assert.Equal(crashed.Id, Assert.Single(step.Runs).RestartedFromExecutionId);
        Assert.Equal(BatchStatus.Failed, crashed.Status);
        Assert.NotNull(crashed.EndTime);
        Assert.NotNull(crashed.FailureException);
    }

    [Theory]
    [InlineData(4, true, BatchStatus.Started)]      // still beating
    [InlineData(4, true, BatchStatus.Restarted)]
    [InlineData(null, true, BatchStatus.Started)]   // never had a heartbeat, so silence proves nothing
    [InlineData(600, false, BatchStatus.Started)]   // takeover not enabled
    public async Task RunNotKnownToBeDead_StillBlocksLaunch(int? heartbeatAgeMinutes, bool takeoverEnabled, BatchStatus status)
    {
        TimeSpan? age = heartbeatAgeMinutes is { } minutes ? TimeSpan.FromMinutes(minutes) : null;
        var running = await AddRunningAsync(age, status);
        var step = new RecordingStep();
        var launcher = new SimpleJobLauncher(
            _repository, heartbeat: takeoverEnabled ? TakeOverAfterFiveMinutes : HeartbeatOptions.Default);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            launcher.RunAsync(BuildJob(step, _repository), JobParameters.Empty));

        Assert.Empty(step.Runs);
        Assert.Equal(status, running.Status);
    }

    [Fact]
    public async Task Heartbeat_IsWrittenBeforeTheJobStarts()
    {
        var step = new RecordingStep();

        await new SimpleJobLauncher(_repository, heartbeat: HeartbeatOptions.Default)
            .RunAsync(BuildJob(step, _repository), JobParameters.Empty);

        Assert.NotNull(step.Runs[0].LastHeartbeatAt);
    }

    [Fact]
    public void StaleAfter_NotLongerThanInterval_IsRejected() =>
        Assert.Throws<ArgumentException>(() => new SimpleJobLauncher(_repository, heartbeat: new HeartbeatOptions
        {
            Interval = TimeSpan.FromMinutes(5),
            StaleAfter = TimeSpan.FromMinutes(5)
        }));
}
