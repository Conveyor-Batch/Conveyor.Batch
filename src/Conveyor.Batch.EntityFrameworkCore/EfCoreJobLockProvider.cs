using Conveyor.Batch.Abstractions;
using Conveyor.Batch.Core.Job;
using Conveyor.Batch.EntityFrameworkCore.Entities;
using Microsoft.EntityFrameworkCore;

namespace Conveyor.Batch.EntityFrameworkCore;

/// <summary>
/// EF Core-backed <see cref="IJobLockProvider"/> that coordinates exclusive job execution
/// across processes via a <c>batch_job_locks</c> table. A unique index on (job name, parameters)
/// makes acquisition atomic: only one process can successfully insert the lock row for a given
/// job identity at a time.
/// </summary>
/// <remarks>
/// A lock lasts five minutes and is renewed for as long as it is held. If its process dies, the
/// renewals stop and the lock can be taken again within five minutes.
/// </remarks>
public sealed class EfCoreJobLockProvider : IJobLockProvider
{
    private readonly ConveyorBatchDbContext _dbContext;
    private readonly TimeSpan _leaseDuration;

    /// <summary>
    /// Initializes a new instance of <see cref="EfCoreJobLockProvider"/>.
    /// </summary>
    /// <param name="dbContext">The EF Core database context to use for persistence.</param>
    public EfCoreJobLockProvider(ConveyorBatchDbContext dbContext)
        : this(dbContext, TimeSpan.FromMinutes(5))
    {
    }

    internal EfCoreJobLockProvider(ConveyorBatchDbContext dbContext, TimeSpan leaseDuration)
    {
        _dbContext = dbContext ?? throw new ArgumentNullException(nameof(dbContext));
        _leaseDuration = leaseDuration;
    }

    /// <inheritdoc />
    public async Task<IJobLock> TryAcquireAsync(
        string jobName,
        JobParameters parameters,
        CancellationToken cancellationToken)
    {
        var parametersJson = EfCoreJobRepository.SerializeParameters(parameters);

        await _dbContext.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var now = DateTimeOffset.UtcNow;
            var existing = await _dbContext.JobLocks
                .AsNoTracking()
                .FirstOrDefaultAsync(l => l.JobName == jobName && l.ParametersJson == parametersJson, cancellationToken)
                .ConfigureAwait(false);

            if (existing is not null)
            {
                if (existing.ExpiresAt >= now)
                    return NotAcquiredLock.Instance;

                // Matching ExpiresAt keeps the lock if its owner renewed it since it was read.
                await _dbContext.JobLocks
                    .Where(l => l.LockToken == existing.LockToken && l.ExpiresAt == existing.ExpiresAt)
                    .ExecuteDeleteAsync(cancellationToken)
                    .ConfigureAwait(false);
            }

            var entity = new JobLockEntity
            {
                JobName = jobName,
                ParametersJson = parametersJson,
                LockToken = Guid.NewGuid().ToString("N"),
                AcquiredAt = now,
                ExpiresAt = now + _leaseDuration
            };
            _dbContext.JobLocks.Add(entity);

            try
            {
                await _dbContext.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (DbUpdateException)
            {
                return NotAcquiredLock.Instance;
            }
            finally
            {
                // The lock row is only changed with direct statements from here on.
                _dbContext.Entry(entity).State = EntityState.Detached;
            }

            return new AcquiredLock(_dbContext, entity.LockToken, _leaseDuration);
        }
        finally
        {
            _dbContext.Gate.Release();
        }
    }

    private sealed class NotAcquiredLock : IJobLock
    {
        public static readonly NotAcquiredLock Instance = new();

        public bool IsAcquired => false;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class AcquiredLock : IJobLock
    {
        private readonly ConveyorBatchDbContext _dbContext;
        private readonly string _token;
        private readonly CancellationTokenSource _released = new();
        private readonly Task _renewal;

        public AcquiredLock(ConveyorBatchDbContext dbContext, string token, TimeSpan leaseDuration)
        {
            _dbContext = dbContext;
            _token = token;
            _renewal = RenewUntilReleasedAsync(leaseDuration);
        }

        public bool IsAcquired => true;

        private async Task RenewUntilReleasedAsync(TimeSpan leaseDuration)
        {
            while (true)
            {
                try
                {
                    await Task.Delay(leaseDuration / 5, _released.Token).ConfigureAwait(false);
                    await _dbContext.Gate.WaitAsync(_released.Token).ConfigureAwait(false);
                    try
                    {
                        var expiresAt = DateTimeOffset.UtcNow + leaseDuration;
                        await _dbContext.JobLocks
                            .Where(l => l.LockToken == _token)
                            .ExecuteUpdateAsync(s => s.SetProperty(l => l.ExpiresAt, expiresAt), _released.Token)
                            .ConfigureAwait(false);
                    }
                    finally
                    {
                        _dbContext.Gate.Release();
                    }
                }
                catch (Exception) when (_released.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception)
                {
                    // A brief database outage must not fail the job; there is time for four more tries
                    // before the lock expires.
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (_released.IsCancellationRequested)
                return;

            await _released.CancelAsync().ConfigureAwait(false);
            await _renewal.ConfigureAwait(false);

            await _dbContext.Gate.WaitAsync().ConfigureAwait(false);
            try
            {
                await _dbContext.JobLocks.Where(l => l.LockToken == _token).ExecuteDeleteAsync().ConfigureAwait(false);
            }
            finally
            {
                _dbContext.Gate.Release();
            }
        }
    }
}
