using System.Runtime.CompilerServices;
using System.Text.Json;
using Conveyor.Batch.Abstractions;
using Conveyor.Batch.Core.Job;
using Conveyor.Batch.Core.Partitioning;
using Conveyor.Batch.Core.Repository;
using Conveyor.Batch.Core.Step;
using Conveyor.Batch.IO.Json;

namespace Conveyor.Batch.UnitTests.Job;

/// <summary>A resumed job skips completed steps, except where skipping could lose data.</summary>
public sealed class SkipCompletedStepsTests : IDisposable
{
    private readonly InMemoryJobRepository _repository = new();
    private readonly string _filePath = Path.Combine(Path.GetTempPath(), $"conveyor_batch_skip_{Guid.NewGuid()}.json");

    public void Dispose() => File.Delete(_filePath);

    private sealed class CountingTasklet(int failures = 0) : ITasklet
    {
        public int Runs { get; private set; }

        public ValueTask<RepeatStatus> ExecuteAsync(StepExecutionContext context, CancellationToken cancellationToken) =>
            ++Runs <= failures ? throw new InvalidOperationException("boom") : ValueTask.FromResult(RepeatStatus.Finished);
    }

    private class NumberReader : IItemReader<int>
    {
        protected int Position { get; set; }

        public int Reads { get; private set; }

        public async IAsyncEnumerable<int> ReadAsync(StepExecutionContext context, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            Reads++;
            while (Position < 3)
            {
                await Task.Yield();
                yield return ++Position;
            }
        }
    }

    private sealed class CheckpointedReader : NumberReader, IItemStream
    {
        public ValueTask OpenAsync(BatchExecutionContext context, CancellationToken cancellationToken)
        {
            Position = context.Get<int>("position");
            return ValueTask.CompletedTask;
        }

        public ValueTask UpdateAsync(BatchExecutionContext context, CancellationToken cancellationToken)
        {
            context.Put("position", Position);
            return ValueTask.CompletedTask;
        }

        public ValueTask CloseAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;
    }

    private sealed class PassThrough : IItemProcessor<int, int>
    {
        public ValueTask<int> ProcessAsync(int item, StepExecutionContext context, CancellationToken cancellationToken) =>
            ValueTask.FromResult(item);
    }

    private sealed class ListWriter(List<int> written, bool fails = false) : IItemWriter<int>
    {
        public ValueTask WriteAsync(IReadOnlyList<int> items, StepExecutionContext context, CancellationToken cancellationToken)
        {
            if (fails)
                throw new InvalidOperationException("boom");
            written.AddRange(items);
            return ValueTask.CompletedTask;
        }
    }

    private IStep Tasklet(string name, ITasklet tasklet) => new TaskletStepBuilder(_repository).Tasklet(tasklet).Build(name);

    private IStep Chunks(string name, IItemReader<int> reader, params IItemWriter<int>[] writers) =>
        new StepBuilder<int, int>(_repository).Reader(reader).Processor(new PassThrough()).Writers(writers).ChunkSize(2).Build(name);

    private Task<JobExecution> RunAsync(params IStep[] steps)
    {
        var job = new JobBuilder("job", _repository);
        foreach (var step in steps)
            job.AddStep(step);
        return RunAsync(job);
    }

    private static async Task<JobExecution> RunAsync(JobBuilder job) =>
        await job.Build().ExecuteAsync(JobParameters.Empty, CancellationToken.None);

    [Fact]
    public async Task CompletedStep_IsSkippedOnEveryResume_ThenRunsAgainInANewRun()
    {
        var first = new CountingTasklet();
        var second = new CountingTasklet(failures: 2);
        IStep[] steps = [Tasklet("first", first), Tasklet("second", second)];

        for (var i = 0; i < 2; i++)
        {
            var failed = await RunAsync(steps);
            Assert.Equal(BatchStatus.Failed, failed.Status);
            // Repositories that only look at the previous run need the record in every run.
            var record = await _repository.GetLastStepExecutionAsync(failed.Id, "first");
            Assert.Equal(BatchStatus.Completed, record!.Status);
            Assert.NotNull(record.EndTime);
        }

        Assert.Equal(BatchStatus.Completed, (await RunAsync(steps)).Status);
        Assert.Equal((1, 3), (first.Runs, second.Runs));

        Assert.Equal(BatchStatus.Completed, (await RunAsync(steps)).Status);
        Assert.Equal((2, 4), (first.Runs, second.Runs));
    }

    [Fact]
    public async Task RerunOnResume_RunsACompletedStepAgain()
    {
        var first = new CountingTasklet();
        var job = new JobBuilder("job", _repository)
            .AddStep(Tasklet("first", first), rerunOnResume: true)
            .AddStep(Tasklet("second", new CountingTasklet(failures: 1)));

        await RunAsync(job);
        Assert.Equal(BatchStatus.Completed, (await RunAsync(job)).Status);

        Assert.Equal(2, first.Runs);
    }

    [Fact]
    public async Task ChunkStepWithoutCheckpoints_IsSkipped()
    {
        var written = new List<int>();
        var second = Tasklet("second", new CountingTasklet(failures: 1));

        await RunAsync(Chunks("first", new NumberReader(), new ListWriter(written)), second);
        Assert.Equal(BatchStatus.Completed, (await RunAsync(Chunks("first", new NumberReader(), new ListWriter(written)), second)).Status);

        Assert.Equal([1, 2, 3], written);
    }

    [Fact]
    public async Task StepsSharingAName_AreNotSkipped()
    {
        // The second one never started, so the last record saved under the name says Completed.
        var second = new CountingTasklet();
        using var stop = new CancellationTokenSource();
        var job = new JobBuilder("job", _repository)
            .AddStep(Tasklet("same", new CancellingTasklet(stop)))
            .AddStep(Tasklet("same", second))
            .Build();

        Assert.Equal(BatchStatus.Failed, (await job.ExecuteAsync(JobParameters.Empty, stop.Token)).Status);
        Assert.Equal(0, second.Runs);
        Assert.Equal(BatchStatus.Completed, (await job.ExecuteAsync(JobParameters.Empty, CancellationToken.None)).Status);

        Assert.Equal(1, second.Runs);
    }

    private sealed class CancellingTasklet(CancellationTokenSource stop) : ITasklet
    {
        public ValueTask<RepeatStatus> ExecuteAsync(StepExecutionContext context, CancellationToken cancellationToken)
        {
            stop.Cancel();
            return ValueTask.FromResult(RepeatStatus.Finished);
        }
    }

    [Fact]
    public async Task PartitionStep_IsNotSkipped_WhenItsWorkersSaveUnderTheSameName()
    {
        // One partition fails, then the other completes: the last record under the name says Completed.
        var worker = new CountingTasklet(failures: 1);
        var step = new PartitionStepBuilder(_repository)
            .Worker(Tasklet("load", worker))
            .Partitioner(new RangePartitioner(1, 10))
            .GridSize(2)
            .MaxDegreeOfParallelism(1)
            .Build("load");

        Assert.Equal(BatchStatus.Failed, (await RunAsync(step)).Status);
        Assert.Equal(BatchStatus.Completed, (await RunAsync(step)).Status);

        Assert.Equal(4, worker.Runs);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SkippedStep_StillFinishesItsFile_WhenTheProcessDiedBeforeClosingIt(bool inComposite)
    {
        IItemWriter<int>[] Writers(JsonItemWriter<int> json) => inComposite ? [json, new ListWriter([])] : [json];
        var second = Tasklet("second", new CountingTasklet(failures: 1));

        var killed = new JsonItemWriter<int>(_filePath);
        await RunAsync(Chunks("first", new CheckpointedReader(), Writers(killed)), second);
        await LeaveUnfinishedAsync(killed);

        var reader = new CheckpointedReader();
        await using (var json = new JsonItemWriter<int>(_filePath))
            Assert.Equal(BatchStatus.Completed, (await RunAsync(Chunks("first", reader, Writers(json)), second)).Status);

        Assert.Equal(0, reader.Reads);
        Assert.Equal([1, 2, 3], ReadFile());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StepsSharingAFileWriter_KeepTheSkippedStepsOutput(bool checkpointed)
    {
        NumberReader Reader() => checkpointed ? new CheckpointedReader() : new NumberReader();

        // The second step fails before its first checkpoint, so it has no position of its own.
        await using (var json = new JsonItemWriter<int>(_filePath))
            await RunAsync(Chunks("first", Reader(), json), Chunks("second", Reader(), new ListWriter([], fails: true), json));

        await using (var json = new JsonItemWriter<int>(_filePath))
            Assert.Equal(BatchStatus.Completed, (await RunAsync(Chunks("first", Reader(), json), Chunks("second", Reader(), json))).Status);

        Assert.Equal([1, 2, 3, 1, 2, 3], ReadFile());
    }

    [Fact]
    public async Task ParallelStepWritingAFile_RunsAgain_BecauseItsPositionWasNotSaved()
    {
        IStep First(IItemWriter<int> writer) => new StepBuilder<int, int>(_repository)
            .Reader(new CheckpointedReader()).Processor(new PassThrough()).Writer(writer)
            .ChunkSize(2).DegreeOfParallelism(2).Build("first");
        var second = Tasklet("second", new CountingTasklet(failures: 1));

        var killed = new JsonItemWriter<int>(_filePath);
        await RunAsync(First(killed), second);
        await LeaveUnfinishedAsync(killed);
        await using (var json = new JsonItemWriter<int>(_filePath))
            Assert.Equal(BatchStatus.Completed, (await RunAsync(First(json), second)).Status);

        Assert.Equal([1, 2, 3], ReadFile().Order());
    }

    /// <summary>Leaves the file as a killed process would: without its closing bracket.</summary>
    private async Task LeaveUnfinishedAsync(JsonItemWriter<int> writer)
    {
        await writer.DisposeAsync();
        await File.WriteAllTextAsync(_filePath, (await File.ReadAllTextAsync(_filePath)).TrimEnd(']'));
    }

    private int[] ReadFile() => JsonSerializer.Deserialize<int[]>(File.ReadAllText(_filePath))!;
}
