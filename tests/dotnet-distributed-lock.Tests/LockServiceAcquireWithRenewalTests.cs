#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using System.Collections.Concurrent;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using SarmKadan.DistributedLock.Constants;
using SarmKadan.DistributedLock.Models;
using SarmKadan.DistributedLock.Repository;
using SarmKadan.DistributedLock.Services;
using Xunit;

namespace SarmKadan.DistributedLock.Tests;

/// <summary>
/// Tests for <see cref="LockService.AcquireWithRenewalAsync(string, string, LockAcquisitionOptions?, TimeSpan?, CancellationToken)"/>
/// covering the duration overload and each <see cref="LockAcquisitionOptions"/> setting.
/// </summary>
public class LockServiceAcquireWithRenewalTests
{
    private const string Key = "orders:42";
    private const string Owner = "owner-1";

    private readonly Mock<ILockRepository> _repository = new();
    private readonly LockService _service;
    private readonly ConcurrentQueue<Lock> _acquiredLocks = new();
    private readonly ConcurrentQueue<TimeSpan> _renewalDurations = new();
    private int _renewalCalls;

    public LockServiceAcquireWithRenewalTests()
    {
        _repository
            .Setup(r => r.AcquireAsync(It.IsAny<Lock>(), It.IsAny<CancellationToken>()))
            .Callback<Lock, CancellationToken>((l, _) => _acquiredLocks.Enqueue(l))
            .ReturnsAsync(true);

        _repository
            .Setup(r => r.RenewAsync(Key, Owner, It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, TimeSpan, CancellationToken>((_, _, d, _) =>
            {
                _renewalDurations.Enqueue(d);
                Interlocked.Increment(ref _renewalCalls);
            })
            .ReturnsAsync(true);

        _service = new LockService(_repository.Object, NullLogger<LockService>.Instance);
    }

    /// <summary>
    /// Duration overload with a null duration acquires the lock for the default lock timeout.
    /// </summary>
    [Fact]
    public async Task AcquireWithRenewal_WhenDurationIsNull_UsesDefaultLockTimeout()
    {
        await using var handle = await _service.AcquireWithRenewalAsync(Key, Owner, new LockAcquisitionOptions(), duration: null);

        handle.Lock.Duration.Should().Be(LockConstants.DefaultLockTimeout);
        _acquiredLocks.Should().ContainSingle().Which.Duration.Should().Be(LockConstants.DefaultLockTimeout);
    }

    /// <summary>
    /// Duration overload passes the requested duration to the acquisition.
    /// </summary>
    [Fact]
    public async Task AcquireWithRenewal_WhenDurationProvided_AcquiresLockWithThatDuration()
    {
        var duration = TimeSpan.FromSeconds(45);

        await using var handle = await _service.AcquireWithRenewalAsync(Key, Owner, new LockAcquisitionOptions(), duration);

        handle.Lock.Duration.Should().Be(duration);
        _acquiredLocks.Should().ContainSingle().Which.Duration.Should().Be(duration);
    }

    /// <summary>
    /// Each automatic renewal uses the requested duration, not the default timeout.
    /// </summary>
    [Fact]
    public async Task AcquireWithRenewal_WhenDurationProvided_RenewsWithThatDuration()
    {
        var duration = TimeSpan.FromSeconds(2);
        var options = new LockAcquisitionOptions { RenewalFraction = 0.1 };

        await using var handle = await _service.AcquireWithRenewalAsync(Key, Owner, options, duration);

        await WaitUntilAsync(() => _renewalCalls >= 1);

        _renewalDurations.Should().OnlyContain(d => d == duration);
    }

    /// <summary>
    /// The existing signature keeps working and acquires with the default duration.
    /// </summary>
    [Fact]
    public async Task AcquireWithRenewal_WithoutDuration_AcquiresWithDefaultLockTimeout()
    {
        await using var handle = await _service.AcquireWithRenewalAsync(Key, Owner);

        _acquiredLocks.Should().ContainSingle().Which.Duration.Should().Be(LockConstants.DefaultLockTimeout);
    }

    /// <summary>
    /// With <see cref="LockAcquisitionOptions.EnableAutoRenewal"/> true, the handle renews in the background.
    /// </summary>
    [Fact]
    public async Task AcquireWithRenewal_WhenAutoRenewalEnabled_RenewsInBackground()
    {
        var options = new LockAcquisitionOptions { EnableAutoRenewal = true, RenewalFraction = 0.1 };

        await using var handle = await _service.AcquireWithRenewalAsync(Key, Owner, options, TimeSpan.FromSeconds(2));

        await WaitUntilAsync(() => _renewalCalls >= 2);

        handle.IsValid.Should().BeTrue();
    }

    /// <summary>
    /// With <see cref="LockAcquisitionOptions.EnableAutoRenewal"/> false, no renewal loop runs and the lock is not renewed.
    /// </summary>
    [Fact]
    public async Task AcquireWithRenewal_WhenAutoRenewalDisabled_DoesNotRenew()
    {
        var options = new LockAcquisitionOptions { EnableAutoRenewal = false, RenewalFraction = 0.1 };

        await using var handle = await _service.AcquireWithRenewalAsync(Key, Owner, options, TimeSpan.FromSeconds(2));

        // Several renewal intervals (200 ms each) pass without any automatic renewal.
        await Task.Delay(700);

        _renewalCalls.Should().Be(0);
        handle.RenewalFailedToken.IsCancellationRequested.Should().BeFalse();
        handle.IsValid.Should().BeTrue();
    }

    /// <summary>
    /// With <see cref="LockAcquisitionOptions.EnableAutoRenewal"/> false, releasing the handle still releases the lock.
    /// </summary>
    [Fact]
    public async Task AcquireWithRenewal_WhenAutoRenewalDisabled_DisposeCancelsRenewalFailedToken()
    {
        var options = new LockAcquisitionOptions { EnableAutoRenewal = false };
        var handle = await _service.AcquireWithRenewalAsync(Key, Owner, options, TimeSpan.FromSeconds(2));
        var cancelled = new TaskCompletionSource();
        using var registration = handle.RenewalFailedToken.Register(() => cancelled.TrySetResult());

        await handle.DisposeAsync();

        cancelled.Task.IsCompleted.Should().BeTrue();
        _renewalCalls.Should().Be(0);
    }

    /// <summary>
    /// After <see cref="LockAcquisitionOptions.MaxRenewals"/> automatic renewals, renewal stops and the token is cancelled.
    /// </summary>
    [Fact]
    public async Task AcquireWithRenewal_WhenMaxRenewalsReached_StopsRenewingAndCancelsToken()
    {
        var options = new LockAcquisitionOptions { MaxRenewals = 2, RenewalFraction = 0.1 };

        await using var handle = await _service.AcquireWithRenewalAsync(Key, Owner, options, TimeSpan.FromSeconds(2));

        await WaitUntilAsync(() => handle.RenewalFailedToken.IsCancellationRequested);

        _renewalCalls.Should().Be(2);
        handle.Lock.RenewalCount.Should().Be(2);
        handle.IsValid.Should().BeFalse();
    }

    /// <summary>
    /// After the limit is reached, no further automatic renewals are sent to the repository.
    /// </summary>
    [Fact]
    public async Task AcquireWithRenewal_WhenMaxRenewalsReached_DoesNotRenewAgain()
    {
        var options = new LockAcquisitionOptions { MaxRenewals = 2, RenewalFraction = 0.1 };

        await using var handle = await _service.AcquireWithRenewalAsync(Key, Owner, options, TimeSpan.FromSeconds(2));

        await WaitUntilAsync(() => handle.RenewalFailedToken.IsCancellationRequested);
        var callsAtCap = Volatile.Read(ref _renewalCalls);
        await Task.Delay(500);

        Volatile.Read(ref _renewalCalls).Should().Be(callsAtCap);
    }

    /// <summary>
    /// <see cref="LockAcquisitionOptions.MaxRenewals"/> of 0 performs no automatic renewals.
    /// </summary>
    [Fact]
    public async Task AcquireWithRenewal_WhenMaxRenewalsIsZero_PerformsNoAutomaticRenewals()
    {
        var options = new LockAcquisitionOptions { MaxRenewals = 0, RenewalFraction = 0.1 };

        await using var handle = await _service.AcquireWithRenewalAsync(Key, Owner, options, TimeSpan.FromSeconds(2));

        await WaitUntilAsync(() => handle.RenewalFailedToken.IsCancellationRequested);

        _renewalCalls.Should().Be(0);
    }

    /// <summary>
    /// Manual <see cref="LockHandle.RenewAsync"/> calls do not count towards <see cref="LockAcquisitionOptions.MaxRenewals"/>.
    /// </summary>
    [Fact]
    public async Task AcquireWithRenewal_WhenManualRenewals_DoNotCountTowardsMaxRenewals()
    {
        // 1 s renewal interval keeps the first automatic renewal well after the two manual calls.
        var options = new LockAcquisitionOptions { MaxRenewals = 1, RenewalFraction = 0.5 };

        await using var handle = await _service.AcquireWithRenewalAsync(Key, Owner, options, TimeSpan.FromSeconds(2));

        await handle.RenewAsync();
        await handle.RenewAsync();
        var manualCalls = Volatile.Read(ref _renewalCalls);

        // Exactly one automatic renewal is still allowed after the two manual renewals.
        await WaitUntilAsync(() => handle.RenewalFailedToken.IsCancellationRequested);

        _renewalCalls.Should().Be(manualCalls + 1);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException("Condition was not met in time.");

            await Task.Delay(5);
        }
    }
}
