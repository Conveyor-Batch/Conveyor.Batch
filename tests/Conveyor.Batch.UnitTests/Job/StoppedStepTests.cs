using Conveyor.Batch.Abstractions;
using Conveyor.Batch.Core.Job;
using Conveyor.Batch.Core.Repository;
using Conveyor.Batch.Core.Step;

namespace Conveyor.Batch.UnitTests.Job;

public sealed class StoppedStepTests
{
    private sealed class FakeStep(string name, params BatchStatus[] results) : IStep
    {
        public string Name => name;

        public List<JobExecution> Runs { get; } = [];

        public Task<StepExecution> ExecuteAsync(JobExecution jobExecution, CancellationToken cancellationToken)
        {
            Runs.Add(jobExecution);
            return Task.FromResult(new StepExecution
            {
                StepName = name,
                JobExecution = jobExecution,
                Status = results[Runs.Count - 1]
            });
        }
    }

    [Fact]
    public async Task StoppedStep_StopsTheJob_AndTheNextLaunchResumesIt()
    {
        var repository = new InMemoryJobRepository();
        var first = new FakeStep("first", BatchStatus.Stopped, BatchStatus.Completed);
        var second = new FakeStep("second", BatchStatus.Completed);
        var job = new JobBuilder("job", repository).AddStep(first).AddStep(second).Build();

        var stopped = await job.ExecuteAsync(JobParameters.Empty, CancellationToken.None);

        Assert.Equal(BatchStatus.Stopped, stopped.Status);
        Assert.NotNull(stopped.EndTime);
        Assert.Empty(second.Runs);

        var resumed = await job.ExecuteAsync(JobParameters.Empty, CancellationToken.None);

        Assert.Equal(BatchStatus.Completed, resumed.Status);
        Assert.Equal(stopped.Id, resumed.RestartedFromExecutionId);
        Assert.Single(second.Runs);
    }
}
