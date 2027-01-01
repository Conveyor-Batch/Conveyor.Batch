using System.Collections.Concurrent;
using Conveyor.Batch.Abstractions;
using Conveyor.Batch.Core.Job;
using Conveyor.Batch.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Conveyor.Batch.IntegrationTests;

public sealed class BatchJobHostedServiceTests
{
    private readonly RecordingLoggerProvider _logs = new();

    // Development is where the host validates service lifetimes.
    private IHost BuildHost(Action<IServiceCollection> configure)
    {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = Environments.Development });
        builder.ConfigureContainer(new DefaultServiceProviderFactory(
            new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true }));
        builder.Logging.AddProvider(_logs);
        builder.Services.AddConveyorBatch();
        configure(builder.Services);
        return builder.Build();
    }

    private async Task<string> WaitForLogAsync(string text)
    {
        for (var i = 0; i < 500; i++)
        {
            if (_logs.Lines.FirstOrDefault(l => l.Contains(text)) is { } line)
                return line;
            await Task.Delay(10);
        }

        throw new TimeoutException($"'{text}' was never logged. Logged: {string.Join(" | ", _logs.Lines)}");
    }

    [Fact]
    public async Task EveryRegisteredJobRuns_WithScopeValidationOn()
    {
        using var host = BuildHost(s => s.AddBatchJob<CompletedJob>().AddBatchJob<FailedJob>());
        await host.StartAsync();

        Assert.StartsWith("Information", await WaitForLogAsync("'completed-job' completed successfully"));
        Assert.StartsWith("Error", await WaitForLogAsync("'failed-job' ended with status Failed"));
        Assert.DoesNotContain(_logs.Lines, l => l.Contains("'failed-job' completed"));
        Assert.False(host.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping.IsCancellationRequested);
        await host.StopAsync();
    }

    [Fact]
    public async Task StopHostWhenJobEnds_StopsTheHost_AndReportsTheOutcome()
    {
        var originalExitCode = Environment.ExitCode;
        try
        {
            Environment.ExitCode = 0;
            using (var host = BuildHost(s => s.AddBatchJob<CompletedJob>(o => o.StopHostWhenJobEnds = true)))
                await host.RunAsync().WaitAsync(TimeSpan.FromSeconds(30));
            Assert.Equal(0, Environment.ExitCode);

            using (var host = BuildHost(s => s.AddBatchJob<FailedJob>(o => o.StopHostWhenJobEnds = true)))
                await host.RunAsync().WaitAsync(TimeSpan.FromSeconds(30));
            Assert.Equal(1, Environment.ExitCode);
        }
        finally
        {
            Environment.ExitCode = originalExitCode;
        }
    }

    private sealed class CompletedJob(IJobRepository repository) : StubJob("completed-job", false, repository);

    private sealed class FailedJob(IJobRepository repository) : StubJob("failed-job", true, repository);

    private abstract class StubJob(string name, bool fails, IJobRepository repository) : IJob
    {
        public string Name => name;

        public Task<JobExecution> ExecuteAsync(JobParameters parameters, CancellationToken cancellationToken) =>
            new JobBuilder(name, repository).AddStep(new StubStep(fails)).Build().ExecuteAsync(parameters, cancellationToken);
    }

    private sealed class StubStep(bool fails) : IStep
    {
        public string Name => "step";

        public Task<Core.Step.StepExecution> ExecuteAsync(JobExecution jobExecution, CancellationToken cancellationToken) =>
            fails
                ? throw new InvalidOperationException("boom")
                : Task.FromResult(new Core.Step.StepExecution { StepName = Name, JobExecution = jobExecution, Status = BatchStatus.Completed });
    }

    private sealed class RecordingLoggerProvider : ILoggerProvider, ILogger
    {
        private readonly ConcurrentQueue<string> _lines = new();

        public IReadOnlyCollection<string> Lines => _lines;
        public ILogger CreateLogger(string categoryName) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            _lines.Enqueue($"{logLevel}: {formatter(state, exception)}");
        public void Dispose() { }
    }
}
