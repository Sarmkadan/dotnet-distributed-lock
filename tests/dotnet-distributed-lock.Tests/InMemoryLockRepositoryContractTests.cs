#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using FluentAssertions;
using SarmKadan.DistributedLock.Enums;
using SarmKadan.DistributedLock.Exceptions;
using SarmKadan.DistributedLock.Models;
using SarmKadan.DistributedLock.Repository;
using Xunit;

namespace SarmKadan.DistributedLock.Tests;

/// <summary>
/// Verifies the concurrency and expiry contract of <see cref="InMemoryLockRepository"/>:
/// single winner under parallel acquisition, reacquisition of expired locks, owner checks,
/// renewal of expired locks, fencing token validation and compare-and-delete on expiration.
/// </summary>
public class InMemoryLockRepositoryContractTests
{
    private const string Key = "contract-resource";

    [Fact]
    public async Task AcquireAsync_FiftyParallelCallsOnSameKey_ExactlyOneSucceeds()
    {
        // Arrange
        var repository = new InMemoryLockRepository();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tasks = Enumerable.Range(0, 50)
            .Select(i => Task.Run(async () =>
            {
                await gate.Task;
                return await repository.AcquireAsync(new Lock(Key, $"owner-{i}", TimeSpan.FromMinutes(1)));
            }))
            .ToArray();

        // Act
        gate.SetResult();
        var results = await Task.WhenAll(tasks);

        // Assert
        results.Count(acquired => acquired).Should().Be(1);

        var stored = await repository.GetByKeyAsync(Key);
        stored.Should().NotBeNull();
        stored!.Status.Should().Be(LockStatus.Acquired);
        stored.OwnerId.Should().StartWith("owner-");
    }

    [Fact]
    public async Task AcquireAsync_ExpiredLock_CanBeAcquiredByDifferentOwner()
    {
        // Arrange
        var repository = new InMemoryLockRepository();
        var first = new Lock(Key, "owner-a", TimeSpan.FromMinutes(1));
        (await repository.AcquireAsync(first)).Should().BeTrue();
        first.ExpiresAt = DateTime.UtcNow.AddSeconds(-1);

        // Act
        var acquired = await repository.AcquireAsync(new Lock(Key, "owner-b", TimeSpan.FromMinutes(1)));

        // Assert
        acquired.Should().BeTrue();

        var stored = await repository.GetByKeyAsync(Key);
        stored.Should().NotBeNull();
        stored!.OwnerId.Should().Be("owner-b");
        stored.Status.Should().Be(LockStatus.Acquired);
        stored.IsExpired.Should().BeFalse();

        (await repository.GetByKeyAndOwnerAsync(Key, "owner-a")).Should().BeNull();
    }

    [Fact]
    public async Task ReleaseAsync_WrongOwner_ReturnsFalseAndLeavesLockInPlace()
    {
        // Arrange
        var repository = new InMemoryLockRepository();
        (await repository.AcquireAsync(new Lock(Key, "owner-a", TimeSpan.FromMinutes(1)))).Should().BeTrue();

        // Act
        var released = await repository.ReleaseAsync(Key, "owner-b");

        // Assert
        released.Should().BeFalse();

        var stored = await repository.GetByKeyAsync(Key);
        stored.Should().NotBeNull();
        stored!.OwnerId.Should().Be("owner-a");
        stored.Status.Should().Be(LockStatus.Acquired);
        (await repository.ExistsAsync(Key)).Should().BeTrue();
    }

    [Fact]
    public async Task RenewAsync_ExpiredLock_ThrowsLockExpiredExceptionAndDoesNotExtendLock()
    {
        // Arrange
        var repository = new InMemoryLockRepository();
        var lockToExpire = new Lock(Key, "owner-a", TimeSpan.FromMinutes(1));
        (await repository.AcquireAsync(lockToExpire)).Should().BeTrue();
        lockToExpire.ExpiresAt = DateTime.UtcNow.AddSeconds(-1);

        // Act
        var act = () => repository.RenewAsync(Key, "owner-a", TimeSpan.FromMinutes(1));

        // Assert
        await act.Should().ThrowAsync<LockExpiredException>();

        lockToExpire.IsExpired.Should().BeTrue();
        lockToExpire.RenewalCount.Should().Be(0);
    }

    [Fact]
    public async Task ValidateFencingTokenAsync_MismatchedToken_ReturnsFalse()
    {
        // Arrange
        var repository = new InMemoryLockRepository();
        var acquiredLock = new Lock(Key, "owner-a", TimeSpan.FromMinutes(1))
        {
            FencingToken = new FencingToken("token-5", 5)
        };
        (await repository.AcquireAsync(acquiredLock)).Should().BeTrue();

        // Act & Assert
        (await repository.ValidateFencingTokenAsync(Key, 4)).Should().BeFalse();
        (await repository.ValidateFencingTokenAsync(Key, 6)).Should().BeFalse();
        (await repository.ValidateFencingTokenAsync(Key, 5)).Should().BeTrue();
    }

    [Fact]
    public async Task DeleteLockIfExpirationMatchesAsync_LockRenewedAfterExpiryWasRead_IsNotDeleted()
    {
        // Arrange
        var repository = new InMemoryLockRepository();
        var original = new Lock(Key, "owner-a", TimeSpan.FromMinutes(1));
        (await repository.AcquireAsync(original)).Should().BeTrue();
        var observedExpiresAt = (await repository.GetByKeyAsync(Key))!.ExpiresAt;

        (await repository.RenewAsync(Key, "owner-a", TimeSpan.FromMinutes(10))).Should().BeTrue();

        // Act
        var deleted = await repository.DeleteLockIfExpirationMatchesAsync(Key, observedExpiresAt);

        // Assert
        deleted.Should().BeFalse();

        var stored = await repository.GetByKeyAsync(Key);
        stored.Should().NotBeNull();
        stored!.OwnerId.Should().Be("owner-a");
        stored.ExpiresAt.Should().NotBe(observedExpiresAt);
    }

    [Fact]
    public async Task DeleteLockIfExpirationMatchesAsync_CurrentExpiresAt_DeletesLock()
    {
        // Arrange
        var repository = new InMemoryLockRepository();
        var lockToDelete = new Lock(Key, "owner-a", TimeSpan.FromMinutes(1));
        (await repository.AcquireAsync(lockToDelete)).Should().BeTrue();
        (await repository.RenewAsync(Key, "owner-a", TimeSpan.FromMinutes(10))).Should().BeTrue();
        var currentExpiresAt = (await repository.GetByKeyAsync(Key))!.ExpiresAt;

        // Act
        var deleted = await repository.DeleteLockIfExpirationMatchesAsync(Key, currentExpiresAt);

        // Assert
        deleted.Should().BeTrue();
        (await repository.ExistsAsync(Key)).Should().BeFalse();
    }
}
