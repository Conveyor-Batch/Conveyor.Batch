namespace Conveyor.Batch.EntityFrameworkCore;

/// <summary>Configures an <see cref="EfCoreJobRepository"/>.</summary>
public sealed class EfCoreJobRepositoryOptions
{
    /// <summary>
    /// Turns the exception that failed a job or step into the text saved in the database, so that
    /// sensitive details can be left out. Default: <see langword="null"/>, which saves
    /// <see cref="Exception.Message"/> unchanged.
    /// </summary>
    /// <remarks>
    /// Only affects the saved job and step executions. Logs, traces, and dead letters can still contain
    /// the original message. If this callback throws, only the exception's type name is saved.
    /// </remarks>
    public Func<Exception, string?>? FormatFailureMessage { get; init; }
}
