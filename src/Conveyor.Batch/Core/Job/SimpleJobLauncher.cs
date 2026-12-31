using System.Diagnostics;
using Conveyor.Batch.Abstractions;
using Conveyor.Batch.Telemetry;
using Microsoft.Extensions.Logging;

namespace Conveyor.Batch.Core.Job;

/// <summary>
/// Default implementation of <see cref="IJobLauncher"/> that executes jobs synchronously
/// within the caller's context. Suitable for single-process and hosted scenarios.
/// </summary>
internal sealed class SimpleJobLauncher : IJobLauncher
{
    private readonly IJobRepository _jobRepository;
    private readonly IJobLockProvider _lockProvider;
    private readonly HeartbeatOptions? _heartbeat;
    private readonly ILogger<SimpleJobLauncher>? _logger;

    /// <summary>
    /// Initialises a new instance of <see cref="SimpleJobLauncher"/>.
    /// </summary>
    /// <param name="jobRepository">The repository used to persist execution state.</param>
    /// <param name="lockProvider">
    /// The cross-process lock provider guarding against concurrent execution of the same job
    /// identity. Defaults to <see cref="NoOpJobLockProvider"/> for single-process deployments.
    /// </param>
    /// <param name="heartbeat">
    /// When supplied, periodically updates <see cref="JobExecution.LastHeartbeatAt"/> at
    /// <see cref="HeartbeatOptions.Interval"/> for the duration of the run. Defaults to
    /// <see langword="null"/> (heartbeat disabled).
    /// </param>
    /// <param name="logger">Optional logger used to report non-fatal heartbeat write failures.</param>
    public SimpleJobLauncher(
        IJobRepository jobRepository,
        IJobLockProvider? lockProvider = null,
        HeartbeatOptions? heartbeat = null,
        ILogger<SimpleJobLauncher>? logger = null)
    {
        if (heartbeat?.StaleAfter <= heartbeat?.Interval)
            throw new ArgumentException(
                $"{nameof(HeartbeatOptions.StaleAfter)} must be longer than {nameof(HeartbeatOptions.Interval)}, " +
                "or running jobs would be treated as crashed.", nameof(heartbeat));

        _jobRepository = jobRepository;
        _lockProvider = lockProvider ?? NoOpJobLockProvider.Instance;
        _heartbeat = heartbeat;
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task<JobExecution> RunAsync(
        IJob job,
        JobParameters parameters,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(job);

        var running = await _jobRepository
            .GetRunningJobExecutionAsync(job.Name, parameters, cancellationToken)
            .ConfigureAwait(false);
        if (running is not null && !IsCrashed(running))
            throw AlreadyRunning(running);

        await using var jobLock = await _lockProvider
            .TryAcquireAsync(job.Name, parameters, cancellationToken)
            .ConfigureAwait(false);
        if (!jobLock.IsAcquired)
            throw new InvalidOperationException(
                $"Could not acquire lock for job '{job.Name}'. " +
                "Another process may be running this job.");

        // Under the lock, so two launches can't both take over the same crashed run.
        if (running is not null)
            await FailCrashedExecutionsAsync(job.Name, parameters, cancellationToken).ConfigureAwait(false);

        var previous = await _jobRepository
            .GetLastJobExecutionAsync(job.Name, parameters, cancellationToken)
            .ConfigureAwait(false);

        var instance = await _jobRepository.CreateJobInstanceAsync(job.Name, parameters, cancellationToken).ConfigureAwait(false);
        var execution = await _jobRepository.CreateJobExecutionAsync(instance, parameters, cancellationToken).ConfigureAwait(false);
        execution.Status = BatchStatus.Started;
        // Written up front so a run that crashes before its first tick can still be recognized.
        if (_heartbeat is not null)
            execution.LastHeartbeatAt = DateTimeOffset.UtcNow;
        await _jobRepository.UpdateJobExecutionAsync(execution, cancellationToken).ConfigureAwait(false);

        var activity = ConveyorBatchTelemetry.ActivitySource.StartActivity(ConveyorBatchTelemetry.JobActivityName);
        activity?.SetTag(ConveyorBatchTelemetry.JobNameTag, job.Name);
        activity?.SetTag(ConveyorBatchTelemetry.JobExecutionIdTag, execution.Id);

        var stopwatch = Stopwatch.StartNew();

        CancellationTokenSource? heartbeatCts = null;
        Task? heartbeatTask = null;
        if (_heartbeat is not null)
        {
            // Independent of the caller's cancellationToken: the heartbeat must keep beating
            // (and must stop) based on the job's own lifetime, not on whether the caller ever
            // requests cancellation.
            heartbeatCts = new CancellationTokenSource();
            heartbeatTask = RunHeartbeatLoopAsync(execution, _heartbeat.Interval, heartbeatCts.Token);
        }

        try
        {
            LaunchedExecution.Offer(new LaunchedExecution(execution, previous));
            var result = await job.ExecuteAsync(parameters, cancellationToken).ConfigureAwait(false);

            execution.Status = result.Status;
            execution.EndTime = DateTimeOffset.UtcNow;
        }
        catch (OperationCanceledException)
        {
            execution.Status = BatchStatus.Stopped;
            execution.EndTime = DateTimeOffset.UtcNow;
            throw;
        }
        catch (Exception ex)
        {
            execution.Status = BatchStatus.Failed;
            execution.EndTime = DateTimeOffset.UtcNow;
            execution.FailureException = ex;
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            throw;
        }
        finally
        {
            if (heartbeatCts is not null)
            {
                heartbeatCts.Cancel();
                await heartbeatTask!.ConfigureAwait(false);
                heartbeatCts.Dispose();
            }

            stopwatch.Stop();
            // CancellationToken.None: this persists the run's final outcome (including
            // Stopped/Failed after a cancellation) and must not itself be aborted by the very
            // token that may have just been cancelled.
            await _jobRepository.UpdateJobExecutionAsync(execution, CancellationToken.None).ConfigureAwait(false);

            activity?.SetTag(ConveyorBatchTelemetry.JobStatusTag, execution.Status.ToString());
            RecordJobMetrics(job.Name, execution.Status, stopwatch.Elapsed.TotalMilliseconds);
            activity?.Stop();
        }

        return execution;
    }

    private bool IsCrashed(JobExecution running) =>
        _heartbeat?.StaleAfter is { } staleAfter
        && running.LastHeartbeatAt is { } lastHeartbeat
        && DateTimeOffset.UtcNow - lastHeartbeat > staleAfter;

    private async Task FailCrashedExecutionsAsync(string jobName, JobParameters parameters, CancellationToken cancellationToken)
    {
        while (await _jobRepository.GetRunningJobExecutionAsync(jobName, parameters, cancellationToken).ConfigureAwait(false) is { } running)
        {
            if (!IsCrashed(running))
                throw AlreadyRunning(running);

            _logger?.LogWarning(
                "Job execution {JobExecutionId} of '{JobName}' has had no heartbeat since {LastHeartbeatAt}. Marking it failed and taking over.",
                running.Id, jobName, running.LastHeartbeatAt);

            running.Status = BatchStatus.Failed;
            running.EndTime = DateTimeOffset.UtcNow;
            running.FailureException = new InvalidOperationException(
                $"No heartbeat since {running.LastHeartbeatAt:O}; the process was presumed dead and a new launch took over.");
            await _jobRepository.UpdateJobExecutionAsync(running, cancellationToken).ConfigureAwait(false);
        }
    }

    private static InvalidOperationException AlreadyRunning(JobExecution running) =>
        new($"Job '{running.JobInstance.JobName}' with the given parameters is already running " +
            $"(ExecutionId: {running.Id}). " +
            "Wait for it to complete or use different parameters. If its process crashed, set " +
            $"{nameof(HeartbeatOptions)}.{nameof(HeartbeatOptions.StaleAfter)} to let a new launch take over.");

    private async Task RunHeartbeatLoopAsync(JobExecution execution, TimeSpan interval, CancellationToken cancellationToken)
    {
        while (true)
        {
            try
            {
                await Task.Delay(interval, cancellationToken).ConfigureAwait(false);
                execution.LastHeartbeatAt = DateTimeOffset.UtcNow;
                await _jobRepository.UpdateJobExecutionAsync(execution, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "Heartbeat update failed for job execution {JobExecutionId}", execution.Id);
                // Deliberately does not break/rethrow: a transient repository failure on one
                // heartbeat tick must not kill the loop or abort the job — the next tick retries.
            }
        }
    }

    private static void RecordJobMetrics(string jobName, BatchStatus status, double elapsedMilliseconds)
    {
        var nameTag = new TagList { { ConveyorBatchTelemetry.JobNameTag, jobName } };

        if (status == BatchStatus.Completed)
            ConveyorBatchTelemetry.JobsCompleted.Add(1, nameTag);
        else if (status == BatchStatus.Failed)
            ConveyorBatchTelemetry.JobsFailed.Add(1, nameTag);

        var durationTags = new TagList
        {
            { ConveyorBatchTelemetry.JobNameTag, jobName },
            { ConveyorBatchTelemetry.JobStatusTag, status.ToString() }
        };
        ConveyorBatchTelemetry.JobDuration.Record(elapsedMilliseconds, durationTags);
    }
}
