#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =====================================================================

using SarmKadan.DistributedLock.Enums;
using SarmKadan.DistributedLock.Exceptions;
using SarmKadan.DistributedLock.Services;

using System.Threading;

namespace SarmKadan.DistributedLock.Models;

/// <summary>
/// Represents a handle to a distributed lock that supports automatic renewal and provides
/// a cancellation token that fires when the lock is lost or renewal fails.
/// </summary>
/// <remarks>
/// Implements <see cref="IAsyncDisposable"/> to stop the background renewal loop and release the lock.
/// </remarks>
public sealed class LockHandle : IAsyncDisposable
{
    private readonly CancellationTokenSource _renewalFailedCts = new();
    private readonly CancellationTokenSource _disposalCts = new();
    private readonly ILockService _lockService;
    private readonly string _lockKey;
    private readonly string _ownerId;
    private readonly TimeSpan _renewalInterval;
    private readonly TimeSpan _lockDuration;
    private readonly Task _renewalLoop;
    private readonly int _maxAutomaticRenewals;
    private int _automaticRenewalCount;
    private int _disposed;

    /// <summary>
    /// Gets the lock associated with this handle.
    /// </summary>
    public Lock Lock { get; }

    /// <summary>
    /// Gets a <see cref="CancellationToken"/> that fires when the lock renewal fails or the lock is lost.
    /// </summary>
    /// <remarks>
    /// This token should be passed to long-running operations to allow them to abort
    /// when they can no longer maintain the lock.
    /// </remarks>
    public CancellationToken RenewalFailedToken => _renewalFailedCts.Token;

    /// <summary>
    /// Gets a <see cref="CancellationToken"/> that fires when the handle is disposed.
    /// </summary>
    public CancellationToken DisposalToken => _disposalCts.Token;

    /// <summary>
    /// Gets whether the lock is still valid and held.
    /// </summary>
    public bool IsValid => Lock.IsValid && !RenewalFailedToken.IsCancellationRequested;

    /// <summary>
    /// Gets the current status of the lock.
    /// </summary>
    public LockStatus Status => Lock.Status;

    /// <summary>
    /// Gets the time remaining until the lock expires.
    /// </summary>
    public TimeSpan TimeRemaining => Lock.ExpiresAt - DateTime.UtcNow;

    /// <summary>
    /// Initializes a new instance of the <see cref="LockHandle"/> class.
    /// </summary>
    /// <param name="lockService">The lock service for performing renewals.</param>
    /// <param name="lock">The acquired lock.</param>
    /// <param name="renewalInterval">The interval at which to renew the lock.</param>
    /// <param name="lockDuration">The duration of each renewal.</param>
    /// <exception cref="ArgumentNullException">Thrown if any parameter is null.</exception>
    public LockHandle(ILockService lockService, Lock @lock, TimeSpan renewalInterval, TimeSpan lockDuration)
        : this(
            lockService,
            @lock,
            renewalInterval,
            lockDuration,
            enableAutoRenewal: true,
            maxAutomaticRenewals: int.MaxValue)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="LockHandle"/> class with optional automatic renewal settings.
    /// </summary>
    /// <param name="lockService">The lock service for performing renewals.</param>
    /// <param name="lock">The acquired lock.</param>
    /// <param name="renewalInterval">The interval at which to renew the lock.</param>
    /// <param name="lockDuration">The duration of each renewal.</param>
    /// <param name="enableAutoRenewal">When false, no background renewal loop is started.</param>
    /// <param name="maxAutomaticRenewals">The automatic renewals allowed; once reached, <see cref="RenewalFailedToken"/> is cancelled.</param>
    internal LockHandle(
        ILockService lockService,
        Lock @lock,
        TimeSpan renewalInterval,
        TimeSpan lockDuration,
        bool enableAutoRenewal,
        int maxAutomaticRenewals)
    {
        ArgumentNullException.ThrowIfNull(lockService);
        ArgumentNullException.ThrowIfNull(@lock);

        _lockService = lockService;
        Lock = @lock;
        _lockKey = @lock.Key;
        _ownerId = @lock.OwnerId;
        _renewalInterval = renewalInterval;
        _lockDuration = lockDuration;
        _maxAutomaticRenewals = maxAutomaticRenewals;

        _renewalLoop = enableAutoRenewal ? RunRenewalLoopAsync() : Task.CompletedTask;
    }

    /// <summary>
    /// Manually renews the lock immediately.
    /// </summary>
    /// <returns>True if renewal was successful; otherwise, false.</returns>
    /// <exception cref="ObjectDisposedException">Thrown if the handle has been disposed.</exception>
    public async Task<bool> RenewAsync()
    {
        if (_disposed == 1)
            throw new ObjectDisposedException(nameof(LockHandle), "Handle has been disposed.");

        try
        {
            var renewed = await _lockService.RenewAsync(_lockKey, _ownerId, _lockDuration);
            if (renewed)
            {
                Lock.Renew(_lockDuration);
                return true;
            }

            // Renewal failed - trigger cancellation
            _renewalFailedCts.Cancel();
            return false;
        }
        catch (LockExpiredException)
        {
            // Lock has already expired - trigger cancellation
            _renewalFailedCts.Cancel();
            throw;
        }
        catch (LockNotOwnedException)
        {
            // We no longer own the lock - trigger cancellation
            _renewalFailedCts.Cancel();
            throw;
        }
        catch (InvalidFencingTokenException)
        {
            // Fencing token is invalid - we lost the lock
            _renewalFailedCts.Cancel();
            throw;
        }
        catch (Exception)
        {
            // Any other error means renewal failed
            _renewalFailedCts.Cancel();
            throw;
        }
    }

    /// <summary>
    /// Releases the lock manually.
    /// </summary>
    /// <returns>True if the lock was released; otherwise, false.</returns>
    /// <exception cref="ObjectDisposedException">Thrown if the handle has been disposed.</exception>
    public async Task<bool> ReleaseAsync()
    {
        if (_disposed == 1)
            throw new ObjectDisposedException(nameof(LockHandle), "Handle has been disposed.");

        try
        {
            var released = await _lockService.ReleaseAsync(_lockKey, _ownerId);
            if (released)
            {
                Lock.Release();
                // Trigger cancellation on successful release
                _renewalFailedCts.Cancel();
            }
            return released;
        }
        finally
        {
            await DisposeAsync();
        }
    }

    private async Task RunRenewalLoopAsync()
    {
        var disposalToken = _disposalCts.Token;
        try
        {
            // First renewal after 2/3 of the interval to be safe, then one renewal per interval.
            // Renewals run sequentially, so a slow RenewAsync delays the next one instead of overlapping it.
            await Task.Delay(_renewalInterval.Multiply(0.66), disposalToken);
            if (!await RenewInBackgroundAsync())
                return;

            using var timer = new PeriodicTimer(_renewalInterval);
            while (await timer.WaitForNextTickAsync(disposalToken))
            {
                if (!await RenewInBackgroundAsync())
                    return;
            }
        }
        catch (OperationCanceledException) when (disposalToken.IsCancellationRequested)
        {
            // Handle was disposed; the loop ends.
        }
    }

    /// <summary>
    /// Performs one automatic renewal and updates <see cref="Lock"/> on success.
    /// </summary>
    /// <returns>True if the lock was renewed; false if renewal failed and
    /// <see cref="RenewalFailedToken"/> was cancelled.</returns>
    private async Task<bool> RenewInBackgroundAsync()
    {
        if (_disposalCts.IsCancellationRequested)
            return false;

        // Automatic renewal limit reached: stop renewing and signal the holder to stop work.
        if (_automaticRenewalCount >= _maxAutomaticRenewals)
        {
            _renewalFailedCts.Cancel();
            return false;
        }

        try
        {
            var renewed = await _lockService.RenewAsync(_lockKey, _ownerId, _lockDuration);
            if (renewed)
            {
                Lock.Renew(_lockDuration);
                _automaticRenewalCount++;
                return true;
            }
        }
        catch (Exception)
        {
            // Expired, not owned, invalid fencing token or any other error: the lock can no longer be trusted.
        }

        _renewalFailedCts.Cancel();
        return false;
    }

    /// <summary>
    /// Returns a string representation of this handle for diagnostics.
    /// </summary>
    /// <returns>A string containing the lock key, owner id and current status.</returns>
    public override string ToString()
        => $"LockHandle {{ Key = {_lockKey}, OwnerId = {_ownerId}, Status = {Status} }}";

    /// <summary>
    /// Disposes the handle and stops auto-renewal.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
            return;

        // Signal disposal and wait for any in-flight renewal to finish before touching the token sources
        _disposalCts.Cancel();
        await _renewalLoop;

        // Attempt to release the lock if it's still held
        try
        {
            if (Lock.Status == LockStatus.Held)
            {
                await _lockService.ReleaseAsync(_lockKey, _ownerId);
            }
        }
        catch
        {
            // Ignore errors during disposal cleanup
        }

        // Trigger cancellation for renewal failures
        _renewalFailedCts.Cancel();

        // Dispose cancellation tokens
        _renewalFailedCts.Dispose();
        _disposalCts.Dispose();
    }
}
