namespace Conveyor.Batch.Core.Job;

/// <summary>
/// Configures periodic heartbeat writes for a long-running job execution. When enabled, a
/// <see cref="SimpleJobLauncher"/> updates <see cref="JobExecution.LastHeartbeatAt"/> on this
/// interval for the duration of the run, letting operators detect stuck jobs by alerting on
/// "no heartbeat in N minutes".
/// </summary>
public sealed class HeartbeatOptions
{
    /// <summary>How often to write a heartbeat. Default: 30 seconds.</summary>
    public TimeSpan Interval { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How long a run's heartbeat may be silent before a new launch treats it as crashed, marks it
    /// <see cref="BatchStatus.Failed"/>, and resumes from its last checkpoint. Default:
    /// <see langword="null"/>, meaning a crashed run blocks relaunching with the same parameters.
    /// </summary>
    /// <remarks>
    /// A process that is only paused or cut off from the database also goes silent, and would then
    /// run alongside its replacement. Use a value many times larger than <see cref="Interval"/> and
    /// larger than any clock difference between machines. Runs launched without a heartbeat are
    /// never treated as crashed.
    /// </remarks>
    public TimeSpan? StaleAfter { get; init; }

    /// <summary>The default options instance.</summary>
    public static readonly HeartbeatOptions Default = new();
}
