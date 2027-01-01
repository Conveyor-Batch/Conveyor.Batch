using Conveyor.Batch.Abstractions;
using Conveyor.Batch.Core.Job;
using Conveyor.Batch.Core.Repository;
using Conveyor.Batch.Core.Step;

namespace Conveyor.Batch.UnitTests.Job;

public sealed class HeartbeatTests
{
    /// <summary>
    /// SimpleJobLauncher.RunAsync always calls UpdateJobExecutionAsync exactly twice per run
    /// regardless of heartbeat — once after Status=Started, once in the terminal `finally`. This
    /// baseline is pre-existing and unrelated to heartbeat; tests below assert against it by name
    /// rather than a bare literal, so it's clear which calls are "the baseline" vs. "a heartbeat tick".
    /// </summary>
    private const int BaselineUpdateCallCount = 2;

    // ──────────────────────────────────────────────────────────────
    // Fakes
    // ──────────────────────────────────────────────────────────────

    private sealed class DelayJob(int delayMilliseconds) : IJob
    {
        public string Name => "delay-job";

        public async Task<JobExecution> ExecuteAsync(JobParameters parameters, CancellationToken cancellationToken)
        {
            await Task.Delay(delayMilliseconds, cancellationToken).ConfigureAwait(false);
            return new JobExecution { JobInstance = new JobInstance { JobName = Name }, Status = BatchStatus.Completed };
        }
    }

    /// <summary>Runs until its stored heartbeat moves, so the test doesn't depend on machine speed.</summary>
    private sealed class WaitForHeartbeatJob(IJobRepository repository) : IJob
    {
        public string Name => "wait-for-heartbeat-job";

        public async Task<JobExecution> ExecuteAsync(JobParameters parameters, CancellationToken cancellationToken)
        {
            var first = await ReadHeartbeatAsync().ConfigureAwait(false);
            while (await ReadHeartbeatAsync().ConfigureAwait(false) == first)
                await Task.Delay(10, cancellationToken).ConfigureAwait(false);

            return new JobExecution { JobInstance = new JobInstance { JobName = Name }, Status = BatchStatus.Completed };

            async Task<DateTimeOffset?> ReadHeartbeatAsync() =>
                (await repository.GetRunningJobExecutionAsync(Name, parameters, cancellationToken).ConfigureAwait(false))!.LastHeartbeatAt;
        }
    }

    /// <summary>
    /// Wraps an inner <see cref="IJobRepository"/> and counts <see cref="UpdateJobExecutionAsync"/>
    /// calls, optionally throwing on specific (1-based) call numbers to simulate a transient
    /// heartbeat write failure — same decorator shape as the <c>SpyJobRepository</c> used by the
    /// graceful-shutdown tests, just instrumenting a different method.
    /// </summary>
    private sealed class HeartbeatSpyRepository(IJobRepository inner) : IJobRepository
    {
        private int _updateJobExecutionCallCount;

        public int UpdateJobExecutionCallCount => _updateJobExecutionCallCount;

        public Func<int, bool>? ThrowOnCall { get; set; }

        public Task<JobInstance> CreateJobInstanceAsync(string jobName, JobParameters parameters, CancellationToken cancellationToken = default) =>
            inner.CreateJobInstanceAsync(jobName, parameters, cancellationToken);

        public Task<JobExecution> CreateJobExecutionAsync(JobInstance instance, JobParameters parameters, CancellationToken cancellationToken = default) =>
            inner.CreateJobExecutionAsync(instance, parameters, cancellationToken);

        public async Task UpdateJobExecutionAsync(JobExecution execution, CancellationToken cancellationToken = default)
        {
            var callNumber = Interlocked.Increment(ref _updateJobExecutionCallCount);
            if (ThrowOnCall?.Invoke(callNumber) == true)
                throw new InvalidOperationException("simulated heartbeat failure");

            await inner.UpdateJobExecutionAsync(execution, cancellationToken).ConfigureAwait(false);
        }

        public Task<StepExecution> CreateStepExecutionAsync(JobExecution jobExecution, string stepName, CancellationToken cancellationToken = default) =>
            inner.CreateStepExecutionAsync(jobExecution, stepName, cancellationToken);

        public Task UpdateStepExecutionAsync(StepExecution stepExecution, CancellationToken cancellationToken = default) =>
            inner.UpdateStepExecutionAsync(stepExecution, cancellationToken);

        public Task<JobExecution?> GetLastJobExecutionAsync(string jobName, JobParameters parameters, CancellationToken cancellationToken = default) =>
            inner.GetLastJobExecutionAsync(jobName, parameters, cancellationToken);

        public Task<JobExecution?> GetRunningJobExecutionAsync(
            string jobName, JobParameters parameters, CancellationToken cancellationToken = default) =>
            inner.GetRunningJobExecutionAsync(jobName, parameters, cancellationToken);

        public Task<IReadOnlyList<JobExecution>> GetJobExecutionsAsync(JobInstance instance, CancellationToken cancellationToken = default) =>
            inner.GetJobExecutionsAsync(instance, cancellationToken);

        public Task<StepExecution?> GetLastStepExecutionAsync(long jobExecutionId, string stepName, CancellationToken cancellationToken = default) =>
            inner.GetLastStepExecutionAsync(jobExecutionId, stepName, cancellationToken);
    }

    // ──────────────────────────────────────────────────────────────
    // Tests
    // ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task HeartbeatWritten_DuringLongRunningJob()
    {
        var repository = new InMemoryJobRepository();
        var launcher = new SimpleJobLauncher(repository, heartbeat: new HeartbeatOptions { Interval = TimeSpan.FromMilliseconds(100) });

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        var execution = await launcher.RunAsync(new WaitForHeartbeatJob(repository), JobParameters.Empty, timeout.Token);

        Assert.Equal(BatchStatus.Completed, execution.Status);
        Assert.NotNull(execution.LastHeartbeatAt);
    }

    [Fact]
    public async Task HeartbeatTicks_MultipleTimesForLongJob()
    {
        var spy = new HeartbeatSpyRepository(new InMemoryJobRepository());
        var launcher = new SimpleJobLauncher(spy, heartbeat: new HeartbeatOptions { Interval = TimeSpan.FromMilliseconds(100) });

        await launcher.RunAsync(new DelayJob(600), JobParameters.Empty, CancellationToken.None);

        // A 600ms run at a 100ms interval should add several heartbeat ticks on top of the baseline.
        Assert.True(
            spy.UpdateJobExecutionCallCount > BaselineUpdateCallCount + 1,
            $"Expected more than {BaselineUpdateCallCount + 1} UpdateJobExecutionAsync calls, got {spy.UpdateJobExecutionCallCount}");
    }

    [Fact]
    public async Task HeartbeatDisabled_NoExtraUpdates()
    {
        var spy = new HeartbeatSpyRepository(new InMemoryJobRepository());
        var launcher = new SimpleJobLauncher(spy); // heartbeat: null (default) — disabled

        await launcher.RunAsync(new DelayJob(300), JobParameters.Empty, CancellationToken.None);

        // With heartbeat disabled, no calls beyond BaselineUpdateCallCount should occur.
        Assert.Equal(BaselineUpdateCallCount, spy.UpdateJobExecutionCallCount);
    }

    [Fact]
    public async Task HeartbeatFailure_DoesNotAbortJob()
    {
        var spy = new HeartbeatSpyRepository(new InMemoryJobRepository())
        {
            ThrowOnCall = callNumber => callNumber == 2 // the first heartbeat tick (call #1 is the "Started" write)
        };
        // A wide margin between the interval and the job duration (~50 possible ticks here) so
        // that Task.Delay scheduling jitter on a loaded CI runner can't eat the single required
        // post-failure tick and produce a flaky failure — this was previously 50ms/400ms (~8
        // possible ticks), which was tight enough that CI jitter occasionally consumed it all.
        var launcher = new SimpleJobLauncher(spy, heartbeat: new HeartbeatOptions { Interval = TimeSpan.FromMilliseconds(30) });

        var execution = await launcher.RunAsync(new DelayJob(1500), JobParameters.Empty, CancellationToken.None);

        Assert.Equal(BatchStatus.Completed, execution.Status);
        Assert.True(
            spy.UpdateJobExecutionCallCount > BaselineUpdateCallCount + 1,
            "Expected heartbeat ticks to continue after the injected failure on tick #1.");
    }

    [Fact]
    public async Task HeartbeatStopped_AfterJobCompletes()
    {
        var spy = new HeartbeatSpyRepository(new InMemoryJobRepository());
        var launcher = new SimpleJobLauncher(spy, heartbeat: new HeartbeatOptions { Interval = TimeSpan.FromMilliseconds(50) });

        await launcher.RunAsync(new DelayJob(200), JobParameters.Empty, CancellationToken.None);
        var countAfterReturn = spy.UpdateJobExecutionCallCount;

        await Task.Delay(300);

        Assert.Equal(countAfterReturn, spy.UpdateJobExecutionCallCount);
    }
}
