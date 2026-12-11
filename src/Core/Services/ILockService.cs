#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =====================================================================

using SarmKadan.DistributedLock.Exceptions;
using SarmKadan.DistributedLock.Models;

namespace SarmKadan.DistributedLock.Services;

/// <summary>
/// Defines the contract for distributed lock operations.
/// </summary>
public interface ILockService
{
    /// <summary>
    /// Attempts to acquire a lock in a non-blocking manner.
    /// </summary>
    /// <param name="lockKey">The unique identifier for the resource.</param>
    /// <param name="ownerId">The unique identifier for the lock owner.</param>
    /// <param name="duration">The optional duration to hold the lock.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A tuple indicating success, the lock instance (if successful), and an error message (if failed).</returns>
    /// <exception cref="ArgumentNullException">Thrown if <paramref name="lockKey"/> or <paramref name="ownerId"/> is null.</exception>
    Task<(bool Success, Lock? Lock, string? ErrorMessage)> TryAcquireAsync(
        string lockKey,
        string ownerId,
        TimeSpan? duration = null,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Acquires a lock with retry logic, blocking until successful or timeout reached.
    /// </summary>
    /// <param name="lockKey">The unique identifier for the resource.</param>
    /// <param name="ownerId">The unique identifier for the lock owner.</param>
    /// <param name="duration">The optional duration to hold the lock.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The acquired lock.</returns>
    /// <exception cref="LockAcquisitionException">Thrown if the lock cannot be acquired.</exception>
    /// <exception cref="ArgumentNullException">Thrown if <paramref name="lockKey"/> or <paramref name="ownerId"/> is null.</exception>
    Task<Lock> AcquireAsync(
        string lockKey,
        string ownerId,
        TimeSpan? duration = null,
        CancellationToken cancellationToken = default
    );

/// <summary>
/// Acquires a lock with automatic renewal support.
/// </summary>
/// <param name="lockKey">The unique identifier for the resource.</param>
/// <param name="ownerId">The unique identifier for the lock owner.</param>
/// <param name="options">The acquisition options including renewal settings.</param>
/// <param name="cancellationToken">The cancellation token.</param>
/// <returns>A handle that provides access to the lock and renewal monitoring.</returns>
/// <exception cref="LockAcquisitionException">Thrown if the lock cannot be acquired.</exception>
/// <exception cref="ArgumentNullException">Thrown if <paramref name="lockKey"/> or <paramref name="ownerId"/> is null.</exception>
Task<LockHandle> AcquireWithRenewalAsync(
    string lockKey,
    string ownerId,
    LockAcquisitionOptions? options = null,
    CancellationToken cancellationToken = default
);

/// <summary>
/// Acquires a lock for the given duration with automatic renewal support.
/// </summary>
/// <param name="lockKey">The unique identifier for the resource.</param>
/// <param name="ownerId">The unique identifier for the lock owner.</param>
/// <param name="options">The acquisition options including renewal settings. If null, defaults are used.</param>
/// <param name="duration">The lock duration, also used for each automatic renewal. If null, the default lock timeout is used.</param>
/// <param name="cancellationToken">The cancellation token.</param>
/// <returns>A handle that provides access to the lock and renewal monitoring.</returns>
/// <exception cref="LockAcquisitionException">Thrown if the lock cannot be acquired.</exception>
/// <exception cref="ArgumentException">Thrown if <paramref name="lockKey"/> or <paramref name="ownerId"/> is null, empty, or whitespace, or if the options are invalid.</exception>
Task<LockHandle> AcquireWithRenewalAsync(
    string lockKey,
    string ownerId,
    LockAcquisitionOptions? options,
    TimeSpan? duration = null,
    CancellationToken cancellationToken = default
);

    /// <summary>
    /// Renews an existing lock.
    /// </summary>
    /// <param name="lockKey">The unique identifier for the resource.</param>
    /// <param name="ownerId">The unique identifier for the lock owner.</param>
    /// <param name="newDuration">The optional new duration to hold the lock.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>True if the renewal was successful; otherwise, false.</returns>
    /// <exception cref="ArgumentNullException">Thrown if <paramref name="lockKey"/> or <paramref name="ownerId"/> is null.</exception>
    Task<bool> RenewAsync(
        string lockKey,
        string ownerId,
        TimeSpan? newDuration = null,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Extends the lease/expiration time of an existing lock.
    /// Only succeeds if the current ownerId holds the lock.
    /// </summary>
    /// <param name="lockKey">The unique identifier for the resource.</param>
    /// <param name="ownerId">The unique identifier for the lock owner.</param>
    /// <param name="extension">The duration to extend the lock by.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>True if the extension was successful; otherwise, false.</returns>
    /// <exception cref="ArgumentNullException">Thrown if <paramref name="lockKey"/> or <paramref name="ownerId"/> is null.</exception>
    Task<bool> TryExtendAsync(
        string lockKey,
        string ownerId,
        TimeSpan extension,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Renews an existing lock using its fencing token, guaranteeing the caller still holds
    /// the most recently issued token before extending the lock's duration.
    /// </summary>
    /// <param name="lockKey">The unique identifier for the resource.</param>
    /// <param name="fencingToken">The fencing token previously issued for this lock.</param>
    /// <param name="newDuration">The new duration to hold the lock.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The renewed lock.</returns>
    /// <exception cref="SarmKadan.DistributedLock.Exceptions.InvalidFencingTokenException">Thrown if the fencing token is no longer valid.</exception>
    /// <exception cref="ArgumentNullException">Thrown if <paramref name="lockKey"/> is null.</exception>
    Task<Lock> RenewLockAsync(
        string lockKey,
        ulong fencingToken,
        TimeSpan newDuration,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Releases a lock.
    /// </summary>
    /// <param name="lockKey">The unique identifier for the resource.</param>
    /// <param name="ownerId">The unique identifier for the lock owner.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>True if the lock was successfully released; otherwise, false.</returns>
    /// <exception cref="ArgumentNullException">Thrown if <paramref name="lockKey"/> or <paramref name="ownerId"/> is null.</exception>
    Task<bool> ReleaseAsync(
        string lockKey,
        string ownerId,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Retrieves lock information.
    /// </summary>
    /// <param name="lockKey">The unique identifier for the resource.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The lock information, or null if the lock does not exist.</returns>
    /// <exception cref="ArgumentNullException">Thrown if <paramref name="lockKey"/> is null.</exception>
    Task<Lock?> GetLockAsync(string lockKey, CancellationToken cancellationToken = default);

    /// <summary>
    /// Checks if a lock is currently held.
    /// </summary>
    /// <param name="lockKey">The unique identifier for the resource.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>True if the lock is currently held; otherwise, false.</returns>
    /// <exception cref="ArgumentNullException">Thrown if <paramref name="lockKey"/> is null.</exception>
    Task<bool> IsLockedAsync(string lockKey, CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets all active locks.
    /// </summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A list of all currently active locks.</returns>
    Task<IEnumerable<Lock>> GetAllActiveLockAsync(CancellationToken cancellationToken = default);
}
