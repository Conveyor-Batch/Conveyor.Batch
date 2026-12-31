using Conveyor.Batch.Abstractions;

namespace Conveyor.Batch.Core.Job;

/// <summary>
/// Hands the record a launcher created to the built job it launches, so both share one record.
/// Flows through the async context because the launched <see cref="IJob"/> is often a user class
/// that builds and runs the real job inside its own <c>ExecuteAsync</c>.
/// </summary>
internal sealed class LaunchedExecution(JobExecution execution, JobExecution? previous)
{
    private static readonly AsyncLocal<LaunchedExecution?> Current = new();

    private int _claimed;

    /// <summary>The already-persisted record for this run.</summary>
    public JobExecution Execution { get; } = execution;

    /// <summary>The run before this one with the same parameters, if any.</summary>
    public JobExecution? Previous { get; } = previous;

    /// <summary>Offers <paramref name="launched"/> to jobs run later in the current async flow.</summary>
    public static void Offer(LaunchedExecution launched) => Current.Value = launched;

    /// <summary>
    /// Returns the launcher's record if it was created for this job and has not been claimed yet;
    /// otherwise <see langword="null"/>, and the job must create its own.
    /// </summary>
    public static async Task<LaunchedExecution?> TryClaimAsync(
        string jobName, JobParameters parameters, IJobRepository repository, CancellationToken cancellationToken)
    {
        if (Current.Value is not { } launched
            || launched.Execution.JobInstance.JobName != jobName
            || !launched.Execution.Parameters.Equals(parameters))
            return null;

        // The job may be built on a different store than the launcher's (e.g. the default in-memory
        // one). Separate stores can hand out the same Id, and databases may round the start time.
        var last = await repository.GetLastJobExecutionAsync(jobName, parameters, cancellationToken).ConfigureAwait(false);
        if (last?.Id != launched.Execution.Id
            || (last.StartTime - launched.Execution.StartTime).Duration() >= TimeSpan.FromMilliseconds(1))
            return null;

        return Interlocked.Exchange(ref launched._claimed, 1) == 0 ? launched : null;
    }
}
