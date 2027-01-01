using Conveyor.Batch.Abstractions;
using Conveyor.Batch.Core.Step;

namespace Conveyor.Batch.Core.Job;

/// <summary>
/// Fluent builder for constructing an <see cref="IJob"/> that executes a sequence of steps.
/// </summary>
public sealed class JobBuilder
{
    private readonly string _name;
    private readonly List<IStep> _steps = [];
    private readonly IJobRepository _repository;

    /// <summary>
    /// Initializes a new <see cref="JobBuilder"/> with the given job name and repository.
    /// </summary>
    /// <param name="name">The unique name of the job.</param>
    /// <param name="repository">The job repository used to persist execution state.</param>
    public JobBuilder(string name, IJobRepository repository)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(repository);
        _name = name;
        _repository = repository;
    }

    /// <summary>
    /// Appends a step to the job's execution sequence.
    /// </summary>
    /// <param name="step">The step to add.</param>
    /// <returns>This builder for chaining.</returns>
    public JobBuilder AddStep(IStep step)
    {
        ArgumentNullException.ThrowIfNull(step);
        _steps.Add(step);
        return this;
    }

    /// <summary>
    /// Builds and returns the configured <see cref="IJob"/>.
    /// </summary>
    /// <returns>A new <see cref="IJob"/> that executes all configured steps in order.</returns>
    public IJob Build() => new SequentialJob(_name, [.. _steps], _repository);
}

internal sealed class SequentialJob : IJob
{
    private readonly IReadOnlyList<IStep> _steps;
    private readonly IJobRepository _repository;

    public string Name { get; }

    internal SequentialJob(string name, IReadOnlyList<IStep> steps, IJobRepository repository)
    {
        Name = name;
        _steps = steps;
        _repository = repository;
    }

    /// <inheritdoc />
    public async Task<JobExecution> ExecuteAsync(JobParameters parameters, CancellationToken cancellationToken)
    {
        var launched = await LaunchedExecution.TryClaimAsync(Name, parameters, _repository, cancellationToken).ConfigureAwait(false);
        var previousExecution = launched is not null
            ? launched.Previous
            : await _repository.GetLastJobExecutionAsync(Name, parameters, cancellationToken).ConfigureAwait(false);

        var execution = launched?.Execution;
        if (execution is null)
        {
            var instance = await _repository.CreateJobInstanceAsync(Name, parameters, cancellationToken).ConfigureAwait(false);
            execution = await _repository.CreateJobExecutionAsync(instance, parameters, cancellationToken).ConfigureAwait(false);
        }

        // Starting: that launch died before its first step, possibly while recovering an earlier run.
        bool isRestart = previousExecution?.Status is BatchStatus.Failed or BatchStatus.Stopped or BatchStatus.Starting;

        if (isRestart)
        {
            execution.RestartedFromExecutionId = previousExecution!.Id;
            execution.Status = BatchStatus.Restarted;
        }
        else
        {
            execution.Status = BatchStatus.Started;
        }

        await _repository.UpdateJobExecutionAsync(execution, cancellationToken).ConfigureAwait(false);

        try
        {
            foreach (var step in _steps)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var stepExecution = await step.ExecuteAsync(execution, cancellationToken).ConfigureAwait(false);

                if (stepExecution.Status == BatchStatus.Failed)
                {
                    execution.Status = BatchStatus.Failed;
                    execution.FailureException = stepExecution.FailureException;
                    execution.EndTime = DateTimeOffset.UtcNow;
                    // CancellationToken.None: persists the job's terminal Failed status, which
                    // must survive even if cancellationToken itself is what caused the failure.
                    await _repository.UpdateJobExecutionAsync(execution, CancellationToken.None).ConfigureAwait(false);
                    return execution;
                }

                // Completed here would hide the unread items: the next launch would not resume.
                if (stepExecution.Status == BatchStatus.Stopped)
                {
                    execution.Status = BatchStatus.Stopped;
                    return execution;
                }
            }

            execution.Status = BatchStatus.Completed;
        }
        catch (Exception ex)
        {
            execution.Status = BatchStatus.Failed;
            execution.FailureException = ex;
        }
        finally
        {
            execution.EndTime = DateTimeOffset.UtcNow;
            // CancellationToken.None: same reasoning as above — this finally block is the one
            // place that must always persist the job's terminal state.
            await _repository.UpdateJobExecutionAsync(execution, CancellationToken.None).ConfigureAwait(false);
        }

        return execution;
    }
}
