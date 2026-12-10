#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using SarmKadan.DistributedLock.Exceptions;
using SarmKadan.DistributedLock.Models;
using SarmKadan.DistributedLock.Repository;
using SarmKadan.DistributedLock.Services;
using Xunit;

namespace SarmKadan.DistributedLock.Tests;

/// <summary>
/// Tests that locks acquired through <see cref="LockService"/> carry a fencing token that
/// <see cref="LockService.RenewLockAsync"/> accepts for the current holder and rejects once stale.
/// </summary>
public class LockServiceFencingTokenTests
{
    private const string LockKey = "fencing-resource";

    [Fact]
    public async Task RenewLockAsync_WithTokenFromAcquisition_Succeeds()
    {
        // Arrange
        var service = CreateService();
        var (success, acquired, _) = await service.TryAcquireAsync(LockKey, "owner-1");
        success.Should().BeTrue();
        acquired!.FencingToken.Should().NotBeNull();

        // Act
        var act = () => service.RenewLockAsync(
            LockKey, (ulong)acquired.FencingToken!.SequenceNumber, TimeSpan.FromMinutes(1));

        // Assert
        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task RenewLockAsync_WithStaleToken_ThrowsInvalidFencingTokenException()
    {
        // Arrange
        var service = CreateService();
        var (_, first, _) = await service.TryAcquireAsync(LockKey, "owner-1");
        var staleSequence = (ulong)first!.FencingToken!.SequenceNumber;
        (await service.ReleaseAsync(LockKey, "owner-1")).Should().BeTrue();

        var (_, second, _) = await service.TryAcquireAsync(LockKey, "owner-2");
        var currentSequence = (ulong)second!.FencingToken!.SequenceNumber;
        currentSequence.Should().BeGreaterThan(staleSequence);

        // Act
        var staleRenew = () => service.RenewLockAsync(LockKey, staleSequence, TimeSpan.FromMinutes(1));
        var currentRenew = () => service.RenewLockAsync(LockKey, currentSequence, TimeSpan.FromMinutes(1));

        // Assert
        await staleRenew.Should().ThrowAsync<InvalidFencingTokenException>();
        await currentRenew.Should().NotThrowAsync();
    }

    private static LockService CreateService() =>
        new(new InMemoryLockRepository(), NullLogger<LockService>.Instance, new DefaultLockRetryPolicy(), null);
}
