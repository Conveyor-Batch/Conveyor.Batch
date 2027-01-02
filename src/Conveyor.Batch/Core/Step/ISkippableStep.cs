using Conveyor.Batch.Abstractions;

namespace Conveyor.Batch.Core.Step;

/// <summary>
/// A step whose saved <see cref="Job.BatchStatus.Completed"/> record means all of its work is done, so a
/// resumed job can skip it. Not implemented by user-written steps, which may do more than they record.
/// </summary>
internal interface ISkippableStep : IStep
{
    /// <summary>Every name this step saves step executions under.</summary>
    IEnumerable<string> SavedNames => [Name];

    /// <summary>Whether the writer continues its output from a saved position, as file writers do.</summary>
    bool WriterHasPosition => false;

    /// <summary>
    /// Prepares to skip this step, or returns <see langword="false"/> if it must run again.
    /// </summary>
    /// <param name="completed">The execution in which the step completed.</param>
    /// <param name="cancellationToken">Token to cancel the operation.</param>
    ValueTask<bool> TrySkipAsync(StepExecution completed, CancellationToken cancellationToken) =>
        ValueTask.FromResult(!WriterHasPosition);
}
