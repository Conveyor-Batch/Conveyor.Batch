using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Xml.Linq;
using Conveyor.Batch.Abstractions;
using Conveyor.Batch.Core.Job;
using Conveyor.Batch.Core.Repository;
using Conveyor.Batch.Core.Step;
using Conveyor.Batch.IO.FlatFile;
using Conveyor.Batch.IO.Json;
using Conveyor.Batch.IO.Xml;

namespace Conveyor.Batch.UnitTests.IO;

/// <summary>Runs a job that fails partway, relaunches it with new writers, and checks the output file.</summary>
public sealed class ResumedFileOutputTests : IDisposable
{
    private const int ItemCount = 10;
    private readonly string _filePath = Path.Combine(Path.GetTempPath(), $"conveyor_batch_resume_{Guid.NewGuid()}");
    private readonly InMemoryJobRepository _repository = new();

    public static TheoryData<string> Formats => ["csv", "csv-append", "json", "json-indented", "xml"];

    private IItemWriter<int> CreateWriter(string format) => format switch
    {
        "csv" => new FlatFileItemWriter<int>(_filePath, i => $"{i}"),
        "csv-append" => new FlatFileItemWriter<int>(_filePath, i => $"{i}", append: true),
        "json" => new JsonItemWriter<int>(_filePath),
        "json-indented" => new JsonItemWriter<int>(_filePath, new JsonSerializerOptions { WriteIndented = true }),
        "xml" => new XmlItemWriter<int>(_filePath, "items", "item", i => new XElement("item", i)),
        _ => throw new ArgumentOutOfRangeException(nameof(format))
    };

    private IEnumerable<int> ReadOutput(string format) => format switch
    {
        "xml" => XDocument.Load(_filePath).Root!.Elements().Select(e => (int)e),
        "json" or "json-indented" => JsonSerializer.Deserialize<int[]>(File.ReadAllText(_filePath))!,
        _ => File.ReadAllLines(_filePath).Select(int.Parse)
    };

    private async Task<JobExecution> RunAsync(IItemWriter<int> writer, int? failAt = null, bool restartable = true)
    {
        IItemReader<int> reader = new NumberReader(failAt);
        if (!restartable)
            reader = new NotRestartable(reader);

        var step = new StepBuilder<int, int>(_repository)
            .Reader(reader).Processor(new PassThrough()).Writer(writer).ChunkSize(2).Build("step");
        try
        {
            return await new JobBuilder("job", _repository).AddStep(step).Build()
                .ExecuteAsync(JobParameters.Empty, CancellationToken.None);
        }
        finally
        {
            if (writer is IAsyncDisposable disposable)
                await disposable.DisposeAsync();
        }
    }

    [Theory]
    [MemberData(nameof(Formats))]
    public async Task ResumedJob_ContinuesTheFile(string format)
    {
        Assert.Equal(BatchStatus.Failed, (await RunAsync(CreateWriter(format), failAt: 4)).Status);
        Assert.Equal(BatchStatus.Failed, (await RunAsync(CreateWriter(format), failAt: 8)).Status);
        Assert.Equal(BatchStatus.Completed, (await RunAsync(CreateWriter(format))).Status);

        Assert.Equal(Enumerable.Range(1, ItemCount), ReadOutput(format));
    }

    [Theory]
    [InlineData("csv")]
    [InlineData("csv-append")]
    [InlineData("json")]
    public async Task ResumedJob_DropsOutputWrittenAfterTheLastCheckpoint(string format)
    {
        await RunAsync(CreateWriter(format), failAt: 6);
        await File.AppendAllTextAsync(_filePath, ",7,8 and half a li");

        await RunAsync(CreateWriter(format));

        Assert.Equal(Enumerable.Range(1, ItemCount), ReadOutput(format));
    }

    [Fact]
    public async Task ResumedIndentedJson_IsIdenticalToAnUninterruptedRun()
    {
        await RunAsync(CreateWriter("json-indented"));
        var uninterrupted = await File.ReadAllTextAsync(_filePath);

        await RunAsync(CreateWriter("json-indented"), failAt: 4);
        await RunAsync(CreateWriter("json-indented"));

        Assert.Equal(uninterrupted, await File.ReadAllTextAsync(_filePath));
    }

    [Theory]
    [InlineData("csv")]
    [InlineData("json")]
    public async Task ReaderThatCannotResume_StartsTheFileOver(string format)
    {
        await RunAsync(CreateWriter(format), failAt: 6, restartable: false);
        await RunAsync(CreateWriter(format), restartable: false);

        Assert.Equal(Enumerable.Range(1, ItemCount), ReadOutput(format));
    }

    [Theory]
    [InlineData("csv")]
    [InlineData("json")]
    public async Task ResumedJob_FailsInsteadOfLosingOutput_WhenTheFileIsGone(string format)
    {
        await RunAsync(CreateWriter(format), failAt: 6);
        File.Delete(_filePath);

        var resumed = await RunAsync(CreateWriter(format));

        Assert.Equal(BatchStatus.Failed, resumed.Status);
        Assert.Contains("Cannot resume writing", resumed.FailureException!.Message);
    }

    [Fact]
    public async Task JsonWriter_ThatWasNeverUsed_LeavesTheExistingFileAlone()
    {
        await File.WriteAllTextAsync(_filePath, "[1,2");

        await new JsonItemWriter<int>(_filePath).DisposeAsync();

        Assert.Equal("[1,2", await File.ReadAllTextAsync(_filePath));
    }

    public void Dispose() => File.Delete(_filePath);

    private sealed class NumberReader(int? failAt) : IItemReader<int>, IItemStream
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
            while (_position < ItemCount)
            {
                await Task.Yield();
                if (_position == failAt)
                    throw new IOException("boom");
                yield return ++_position;
            }
        }
    }

    private sealed class NotRestartable(IItemReader<int> inner) : IItemReader<int>
    {
        public IAsyncEnumerable<int> ReadAsync(StepExecutionContext context, CancellationToken cancellationToken) =>
            inner.ReadAsync(context, cancellationToken);
    }

    private sealed class PassThrough : IItemProcessor<int, int>
    {
        public ValueTask<int> ProcessAsync(int item, StepExecutionContext context, CancellationToken cancellationToken) =>
            ValueTask.FromResult(item);
    }
}
