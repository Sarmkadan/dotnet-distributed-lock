#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using System.Diagnostics;
using FluentAssertions;
using Moq;
using SarmKadan.DistributedLock.Enums;
using SarmKadan.DistributedLock.Models;
using SarmKadan.DistributedLock.Services;
using Xunit;

namespace SarmKadan.DistributedLock.Tests;

public class LockHandleTests
{
    private const string Key = "orders:42";
    private const string Owner = "owner-1";

    private static Lock CreateLock(TimeSpan duration)
    {
        var @lock = new Lock(Key, Owner, duration);
        @lock.Status = LockStatus.Held;
        return @lock;
    }

    private static Mock<ILockService> CreateLockService()
    {
        var mock = new Mock<ILockService>();
        mock.Setup(s => s.ReleaseAsync(Key, Owner)).ReturnsAsync(true);
        return mock;
    }

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var sw = Stopwatch.StartNew();
        while (!condition())
        {
            if (sw.Elapsed > timeout)
                throw new TimeoutException("Condition was not met in time.");

            await Task.Delay(5);
        }
    }

    [Fact]
    public async Task AutomaticRenewals_DoNotOverlap_WhenRenewalIsSlowerThanInterval()
    {
        var lockService = CreateLockService();
        var inFlight = 0;
        var maxInFlight = 0;
        var calls = 0;

        lockService
            .Setup(s => s.RenewAsync(Key, Owner, It.IsAny<TimeSpan>()))
            .Returns(async () =>
            {
                var current = Interlocked.Increment(ref inFlight);
                InterlockedMax(ref maxInFlight, current);
                Interlocked.Increment(ref calls);
                await Task.Delay(60);
                Interlocked.Decrement(ref inFlight);
                return true;
            });

        await using var handle = new LockHandle(
            lockService.Object,
            CreateLock(TimeSpan.FromSeconds(30)),
            TimeSpan.FromMilliseconds(10),
            TimeSpan.FromSeconds(30));

        await WaitUntilAsync(() => Volatile.Read(ref calls) >= 3, TimeSpan.FromSeconds(10));

        maxInFlight.Should().Be(1);
    }

    [Fact]
    public async Task DisposeDuringInFlightRenewal_CompletesWithoutThrowing()
    {
        var lockService = CreateLockService();
        var renewalStarted = new SemaphoreSlim(0);
        var releaseRenewal = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        lockService
            .Setup(s => s.RenewAsync(Key, Owner, It.IsAny<TimeSpan>()))
            .Returns(async () =>
            {
                renewalStarted.Release();
                return await releaseRenewal.Task;
            });

        var handle = new LockHandle(
            lockService.Object,
            CreateLock(TimeSpan.FromSeconds(30)),
            TimeSpan.FromMilliseconds(10),
            TimeSpan.FromSeconds(30));

        await renewalStarted.WaitAsync(TimeSpan.FromSeconds(10));

        var disposeTask = handle.DisposeAsync().AsTask();
        releaseRenewal.SetResult(true);

        var act = async () => await disposeTask.WaitAsync(TimeSpan.FromSeconds(10));
        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task AutomaticRenewal_UpdatesLockTimeRemaining()
    {
        var lockService = CreateLockService();
        lockService
            .Setup(s => s.RenewAsync(Key, Owner, It.IsAny<TimeSpan>()))
            .ReturnsAsync(true);

        // Lock starts with ~10s remaining; each automatic renewal extends it to 60s.
        var @lock = CreateLock(TimeSpan.FromSeconds(10));
        await using var handle = new LockHandle(
            lockService.Object,
            @lock,
            TimeSpan.FromMilliseconds(20),
            TimeSpan.FromSeconds(60));

        handle.TimeRemaining.Should().BeLessThan(TimeSpan.FromSeconds(11));

        await WaitUntilAsync(() => handle.TimeRemaining > TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(10));

        @lock.RenewalCount.Should().BeGreaterThan(0);
        @lock.RenewedAt.Should().NotBeNull();
        handle.IsValid.Should().BeTrue();
    }

    [Fact]
    public async Task FalseRenewal_CancelsRenewalFailedToken()
    {
        var lockService = CreateLockService();
        lockService
            .Setup(s => s.RenewAsync(Key, Owner, It.IsAny<TimeSpan>()))
            .ReturnsAsync(false);

        await using var handle = new LockHandle(
            lockService.Object,
            CreateLock(TimeSpan.FromSeconds(30)),
            TimeSpan.FromMilliseconds(10),
            TimeSpan.FromSeconds(30));

        var failed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = handle.RenewalFailedToken.Register(() => failed.TrySetResult());

        await failed.Task.WaitAsync(TimeSpan.FromSeconds(10));

        handle.RenewalFailedToken.IsCancellationRequested.Should().BeTrue();
        handle.IsValid.Should().BeFalse();
    }

    private static void InterlockedMax(ref int target, int value)
    {
        int seen;
        do
        {
            seen = Volatile.Read(ref target);
            if (value <= seen)
                return;
        }
        while (Interlocked.CompareExchange(ref target, value, seen) != seen);
    }
}
