using System.Collections.Concurrent;
using Conveyor.Batch.Abstractions;
using Conveyor.Batch.Core.Job;
using Conveyor.Batch.Core.Step;

namespace Conveyor.Batch.Core.Repository;

/// <summary>
/// Thread-safe in-memory implementation of <see cref="IJobRepository"/>.
/// Suitable for testing and single-process scenarios without persistence.
/// </summary>
public sealed class InMemoryJobRepository : IJobRepository
{
    private long _instanceIdCounter;
    private long _executionIdCounter;
    private long _stepExecutionIdCounter;

    private readonly ConcurrentDictionary<long, JobInstance> _instances = new();
    private readonly ConcurrentDictionary<long, JobExecution> _executions = new();
    private readonly ConcurrentDictionary<long, StepExecution> _stepExecutions = new();

    /// <inheritdoc />
    public Task<JobInstance> CreateJobInstanceAsync(string jobName, JobParameters parameters, CancellationToken cancellationToken = default)
    {
        var instance = new JobInstance
        {
            Id = Interlocked.Increment(ref _instanceIdCounter),
            JobName = jobName,
            Parameters = parameters
        };
        _instances[instance.Id] = instance;
        return Task.FromResult(instance);
    }

    /// <inheritdoc />
    public Task<JobExecution> CreateJobExecutionAsync(JobInstance instance, JobParameters parameters, CancellationToken cancellationToken = default)
    {
        var execution = new JobExecution
        {
            Id = Interlocked.Increment(ref _executionIdCounter),
            JobInstance = instance,
            Parameters = parameters,
            Status = BatchStatus.Starting
        };
        _executions[execution.Id] = execution;
        return Task.FromResult(execution);
    }

    /// <inheritdoc />
    public Task UpdateJobExecutionAsync(JobExecution execution, CancellationToken cancellationToken = default)
    {
        _executions[execution.Id] = execution;
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task<StepExecution> CreateStepExecutionAsync(JobExecution jobExecution, string stepName, CancellationToken cancellationToken = default)
    {
        var stepExecution = new StepExecution
        {
            Id = Interlocked.Increment(ref _stepExecutionIdCounter),
            StepName = stepName,
            JobExecution = jobExecution,
            Status = BatchStatus.Starting
        };
        _stepExecutions[stepExecution.Id] = stepExecution;
        return Task.FromResult(stepExecution);
    }

    /// <inheritdoc />
    public Task UpdateStepExecutionAsync(StepExecution stepExecution, CancellationToken cancellationToken = default)
    {
        _stepExecutions[stepExecution.Id] = stepExecution;
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task<JobExecution?> GetLastJobExecutionAsync(string jobName, JobParameters parameters, CancellationToken cancellationToken = default)
    {
        var last = _executions.Values
            .Where(e => e.JobInstance.JobName == jobName && e.JobInstance.Parameters.Equals(parameters))
            .OrderByDescending(e => e.Id)
            .FirstOrDefault();
        return Task.FromResult(last);
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<JobExecution>> GetJobExecutionsAsync(JobInstance instance, CancellationToken cancellationToken = default)
    {
        IReadOnlyList<JobExecution> result = _executions.Values
            .Where(e => e.JobInstance.Id == instance.Id)
            .OrderBy(e => e.StartTime)
            .ToList();
        return Task.FromResult(result);
    }

    /// <inheritdoc />
    public Task<StepExecution?> GetLastStepExecutionAsync(long jobExecutionId, string stepName, CancellationToken cancellationToken = default)
    {
        var last = _stepExecutions.Values
            .Where(s => s.JobExecution.Id == jobExecutionId && s.StepName == stepName)
            .OrderByDescending(s => s.StartTime)
            .FirstOrDefault();
        return Task.FromResult(last);
    }

    /// <inheritdoc />
    public Task<StepExecution?> GetStepExecutionToResumeAsync(JobExecution jobExecution, string stepName, CancellationToken cancellationToken = default)
    {
        var earlierRuns = _executions.Values
            .Where(e => e.JobInstance.JobName == jobExecution.JobInstance.JobName
                     && e.JobInstance.Parameters.Equals(jobExecution.Parameters)
                     && e.Id < jobExecution.Id)
            .OrderByDescending(e => e.Id)
            .TakeWhile(e => e.Status is not (BatchStatus.Completed or BatchStatus.Abandoned))
            .Select(e => e.Id)
            .ToHashSet();

        var step = _stepExecutions.Values
            .Where(s => earlierRuns.Contains(s.JobExecution.Id)
                     && s.StepName == stepName
                     && s.Status != BatchStatus.Starting)
            .OrderByDescending(s => s.Id)
            .FirstOrDefault();
        return Task.FromResult(step);
    }

    /// <inheritdoc />
    public Task<JobExecution?> GetRunningJobExecutionAsync(
        string jobName,
        JobParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var running = _executions.Values
            .Where(e => e.JobInstance.JobName == jobName
                     && e.JobInstance.Parameters.Equals(parameters)
                     && e.Status is BatchStatus.Started or BatchStatus.Restarted)
            .OrderByDescending(e => e.Id)
            .FirstOrDefault();
        return Task.FromResult(running);
    }
}
