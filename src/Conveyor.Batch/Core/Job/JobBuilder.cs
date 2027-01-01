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
    private readonly HashSet<IStep> _rerunOnResume = [];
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
    /// Appends a step to the job's execution sequence. A resumed job skips it if it already completed.
    /// </summary>
    /// <param name="step">The step to add.</param>
    /// <returns>This builder for chaining.</returns>
    public JobBuilder AddStep(IStep step) => AddStep(step, rerunOnResume: false);

    /// <summary>
    /// Appends a step to the job's execution sequence.
    /// </summary>
    /// <param name="step">The step to add.</param>
    /// <param name="rerunOnResume">
    /// Whether a resumed job runs the step again even if it already completed. Use it when later steps
    /// need something the step leaves in memory or on a temporary disk. A step whose reader saves
    /// checkpoints still continues from its last one.
    /// </param>
    /// <returns>This builder for chaining.</returns>
    public JobBuilder AddStep(IStep step, bool rerunOnResume)
    {
        ArgumentNullException.ThrowIfNull(step);
        _steps.Add(step);
        if (rerunOnResume)
            _rerunOnResume.Add(step);
        return this;
    }

    /// <summary>
    /// Builds and returns the configured <see cref="IJob"/>.
    /// </summary>
    /// <returns>A new <see cref="IJob"/> that executes all configured steps in order.</returns>
    public IJob Build() => new SequentialJob(_name, [.. _steps], [.. _rerunOnResume], _repository);
}

internal sealed class SequentialJob : IJob
{
    private readonly IReadOnlyList<IStep> _steps;
    private readonly HashSet<IStep> _skippable;
    private readonly IJobRepository _repository;

    public string Name { get; }

    internal SequentialJob(string name, IReadOnlyList<IStep> steps, HashSet<IStep> rerunOnResume, IJobRepository repository)
    {
        Name = name;
        _steps = steps;

        // Executions are looked up by name, so with a shared name one step's Completed could hide that
        // another never finished. Ignores case because some databases do.
        var uniqueNames = steps
            .SelectMany(s => s is ISkippableStep skippable ? skippable.SavedNames : [s.Name])
            .GroupBy(n => n, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() == 1)
            .Select(g => g.Key)
            .ToHashSet();
        _skippable = steps
            .Where(s => s is ISkippableStep && uniqueNames.Contains(s.Name) && !rerunOnResume.Contains(s))
            .ToHashSet();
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
                if (isRestart && await TrySkipAsync(step, execution, cancellationToken).ConfigureAwait(false))
                    continue;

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

    /// <summary>Skips <paramref name="step"/> if an earlier run being resumed already completed it.</summary>
    private async Task<bool> TrySkipAsync(IStep step, JobExecution execution, CancellationToken cancellationToken)
    {
        if (!_skippable.Contains(step))
            return false;

        var last = await _repository.GetStepExecutionToResumeAsync(execution, step.Name, cancellationToken).ConfigureAwait(false);
        if (last?.Status != BatchStatus.Completed
            || !await ((ISkippableStep)step).TrySkipAsync(last, cancellationToken).ConfigureAwait(false))
            return false;

        // Recorded in this run too, so the next resume still finds it if older runs are deleted, or if
        // the repository only looks at the previous run.
        var skipped = await _repository.CreateStepExecutionAsync(execution, step.Name, cancellationToken).ConfigureAwait(false);
        skipped.ExecutionContext = last.ExecutionContext.Copy();
        skipped.Status = BatchStatus.Completed;
        skipped.EndTime = DateTimeOffset.UtcNow;
        await _repository.UpdateStepExecutionAsync(skipped, cancellationToken).ConfigureAwait(false);
        return true;
    }
}
