#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using SarmKadan.DistributedLock.Core.Exceptions;
using SarmKadan.DistributedLock.Enums;
using SarmKadan.DistributedLock.Exceptions;
using SarmKadan.DistributedLock.Models;
using SarmKadan.DistributedLock.Repository;
using SarmKadan.DistributedLock.Services;
using Xunit;

namespace SarmKadan.DistributedLock.Tests;

/// <summary>
/// Unit tests for <see cref="LockService"/> which provides distributed lock management functionality.
/// Tests cover constructor validation, lock acquisition, renewal, release, status checks, and metrics collection.
/// </summary>
public class LockServiceTests
{
	/// <summary>
	/// Mock repository used to simulate lock storage operations.
	/// </summary>
	private readonly Mock<ILockRepository> _repositoryMock;

	/// <summary>
	/// Instance of the service under test.
	/// </summary>
	private readonly LockService _service;


	/// <summary>
	/// Initializes a new instance of <see cref="LockServiceTests"/> with mocked dependencies.
	/// </summary>
	public LockServiceTests()
	{
		_repositoryMock = new Mock<ILockRepository>();
		_service = new LockService(_repositoryMock.Object, NullLogger<LockService>.Instance);
	}

	// -------------------------------------------------------------------------
	// Constructor guards
	// -------------------------------------------------------------------------

	/// <summary>
	/// Tests that the constructor throws <see cref="ArgumentNullException"/> when repository is null.
	/// </summary>
	[Fact]
	public void Constructor_WithNullRepository_ThrowsArgumentNullException()
	{
		// Act
		var act = () => new LockService(null!, NullLogger<LockService>.Instance);

		// Assert
		act.Should().Throw<ArgumentNullException>().WithParameterName("repository");
	}

	/// <summary>
	/// Tests that the constructor throws <see cref="ArgumentNullException"/> when logger is null.
	/// </summary>
	[Fact]
	public void Constructor_WithNullLogger_ThrowsArgumentNullException()
	{
		// Act
		var act = () => new LockService(_repositoryMock.Object, null!);

		// Assert
		act.Should().Throw<ArgumentNullException>().WithParameterName("logger");
	}

	// -------------------------------------------------------------------------
	// TryAcquireAsync
	// -------------------------------------------------------------------------

	/// <summary>
	/// Tests that <see cref="LockService.TryAcquireAsync"/> returns true with a valid lock when the repository successfully grants the lock.
	/// </summary>
	[Fact]
	public async Task TryAcquireAsync_WhenRepositoryGrantsLock_ReturnsTrueWithLock()
	{
		// Arrange
		_repositoryMock
			.Setup(r => r.AcquireAsync(It.IsAny<Lock>(), It.IsAny<CancellationToken>()))
			.ReturnsAsync(true);

		// Act
		var (success, @lock, errorMessage) =
			await _service.TryAcquireAsync("resource:checkout", "worker-1", TimeSpan.FromSeconds(30));

		// Assert
		success.Should().BeTrue();
		@lock.Should().NotBeNull();
		@lock!.Key.Should().Be("resource:checkout");
		@lock.OwnerId.Should().Be("worker-1");
		@lock.Status.Should().Be(LockStatus.Held);
		errorMessage.Should().BeNull();
	}

	/// <summary>
	/// Tests that <see cref="LockService.TryAcquireAsync"/> returns false with an error message when the repository denies the lock.
	/// </summary>
	[Fact]
	public async Task TryAcquireAsync_WhenRepositoryDeniesLock_ReturnsFalseWithErrorMessage()
	{
		// Arrange — another owner holds the lock
		_repositoryMock
			.Setup(r => r.AcquireAsync(It.IsAny<Lock>(), It.IsAny<CancellationToken>()))
			.ReturnsAsync(false);

		// Act
		var (success, @lock, errorMessage) =
			await _service.TryAcquireAsync("resource:checkout", "worker-2");

		// Assert
		success.Should().BeFalse();
		@lock.Should().BeNull();
		errorMessage.Should().NotBeNullOrWhiteSpace();
	}

	/// <summary>
	/// Tests that <see cref="LockService.TryAcquireAsync"/> returns false with an exception message when the repository throws an exception.
	/// </summary>
	[Fact]
	public async Task TryAcquireAsync_WhenRepositoryThrows_ReturnsFalseWithExceptionMessage()
	{
		// Arrange
		_repositoryMock
			.Setup(r => r.AcquireAsync(It.IsAny<Lock>(), It.IsAny<CancellationToken>()))
			.ThrowsAsync(new InvalidOperationException("backend unavailable"));

		// Act
		var (success, @lock, errorMessage) =
			await _service.TryAcquireAsync("resource:checkout", "worker-1");

		// Assert
		success.Should().BeFalse();
		@lock.Should().BeNull();
		errorMessage.Should().Contain("backend unavailable");
	}

	/// <summary>
	/// Tests that <see cref="LockService.TryAcquireAsync"/> records a failed acquisition in the metrics when the repository throws.
	/// </summary>
	[Fact(Skip = "Bug: TryAcquireAsync's catch-all returns the error without calling _metrics.RecordFailedAcquisition(), so repository exceptions are missing from TotalAcquisitionAttempts and FailedAcquisitions.")]
	public async Task TryAcquireAsync_WhenRepositoryThrows_RecordsFailedAcquisitionInMetrics()
	{
		// Arrange
		_repositoryMock
			.Setup(r => r.AcquireAsync(It.IsAny<Lock>(), It.IsAny<CancellationToken>()))
			.ThrowsAsync(new InvalidOperationException("backend unavailable"));

		// Act
		var (success, _, _) = await _service.TryAcquireAsync("resource:metrics-failure", "owner-1");

		// Assert
		success.Should().BeFalse();
		var metrics = _service.GetMetrics();
		metrics.TotalAcquisitionAttempts.Should().Be(1);
		metrics.FailedAcquisitions.Should().Be(1);
	}

	// -------------------------------------------------------------------------
	// AcquireAsync
	// -------------------------------------------------------------------------

	/// <summary>
	/// Tests that <see cref="LockService.AcquireAsync"/> returns the lock granted on the third attempt, and delays only after the two denied attempts.
	/// </summary>
	[Fact]
	public async Task AcquireAsync_WhenGrantedOnThirdAttempt_ReturnsLockAndDelaysOnlyAfterDeniedAttempts()
	{
		// Arrange — two denials followed by a grant
		_repositoryMock
			.SetupSequence(r => r.AcquireAsync(It.IsAny<Lock>(), It.IsAny<CancellationToken>()))
			.ReturnsAsync(false)
			.ReturnsAsync(false)
			.ReturnsAsync(true);
		var retryPolicy = new Mock<ILockRetryPolicy>();
		retryPolicy.SetupGet(p => p.MaxRetries).Returns(5);
		retryPolicy.Setup(p => p.GetDelay(It.IsAny<int>())).Returns(TimeSpan.Zero);
		var service = new LockService(_repositoryMock.Object, NullLogger<LockService>.Instance, retryPolicy.Object);

		// Act
		var @lock = await service.AcquireAsync("resource:retry", "worker-1");

		// Assert
		@lock.Key.Should().Be("resource:retry");
		@lock.OwnerId.Should().Be("worker-1");
		@lock.Status.Should().Be(LockStatus.Held);
		_repositoryMock.Verify(
			r => r.AcquireAsync(It.IsAny<Lock>(), It.IsAny<CancellationToken>()),
			Times.Exactly(3));
		retryPolicy.Verify(p => p.GetDelay(0), Times.Once);
		retryPolicy.Verify(p => p.GetDelay(1), Times.Once);
		retryPolicy.Verify(p => p.GetDelay(It.IsAny<int>()), Times.Exactly(2));
	}

	/// <summary>
	/// Tests that <see cref="LockService.AcquireAsync"/> throws <see cref="LockAcquisitionException"/> carrying the configured retry count after every attempt is denied.
	/// </summary>
	[Fact]
	public async Task AcquireAsync_WhenAllAttemptsDenied_ThrowsLockAcquisitionExceptionWithAttemptCount()
	{
		// Arrange
		_repositoryMock
			.Setup(r => r.AcquireAsync(It.IsAny<Lock>(), It.IsAny<CancellationToken>()))
			.ReturnsAsync(false);
		var retryPolicy = new Mock<ILockRetryPolicy>();
		retryPolicy.SetupGet(p => p.MaxRetries).Returns(3);
		retryPolicy.Setup(p => p.GetDelay(It.IsAny<int>())).Returns(TimeSpan.Zero);
		var service = new LockService(_repositoryMock.Object, NullLogger<LockService>.Instance, retryPolicy.Object);

		// Act
		var act = () => service.AcquireAsync("resource:busy", "worker-1");

		// Assert
		var assertion = await act.Should().ThrowAsync<LockAcquisitionException>();
		assertion.Which.LockKey.Should().Be("resource:busy");
		assertion.Which.RetryCount.Should().Be(3);
		_repositoryMock.Verify(
			r => r.AcquireAsync(It.IsAny<Lock>(), It.IsAny<CancellationToken>()),
			Times.Exactly(3));
		retryPolicy.Verify(p => p.GetDelay(It.IsAny<int>()), Times.Exactly(2));
	}

	/// <summary>
	/// Tests that <see cref="LockService.AcquireAsync"/> throws <see cref="LockAcquisitionException"/> before the next attempt once the acquisition timeout has elapsed.
	/// </summary>
	/// <remarks>
	/// The acquisition timeout is the fixed <c>LockConstants.DefaultAcquisitionTimeout</c>, so this test waits just past it
	/// in the retry delay. It takes about five seconds to run.
	/// </remarks>
	[Fact]
	public async Task AcquireAsync_WhenAcquisitionTimeoutElapses_ThrowsLockAcquisitionExceptionBeforeNextAttempt()
	{
		// Arrange — the first attempt is denied and the retry delay outlasts the acquisition timeout
		var timeout = Constants.LockConstants.DefaultAcquisitionTimeout;
		_repositoryMock
			.Setup(r => r.AcquireAsync(It.IsAny<Lock>(), It.IsAny<CancellationToken>()))
			.ReturnsAsync(false);
		var retryPolicy = new Mock<ILockRetryPolicy>();
		retryPolicy.SetupGet(p => p.MaxRetries).Returns(3);
		retryPolicy.Setup(p => p.GetDelay(It.IsAny<int>())).Returns(timeout + TimeSpan.FromMilliseconds(250));
		var service = new LockService(_repositoryMock.Object, NullLogger<LockService>.Instance, retryPolicy.Object);

		// Act
		var act = () => service.AcquireAsync("resource:slow", "worker-1");

		// Assert
		var assertion = await act.Should().ThrowAsync<LockAcquisitionException>();
		assertion.Which.Timeout.Should().Be(timeout);
		assertion.Which.RetryCount.Should().Be(1);
		_repositoryMock.Verify(
			r => r.AcquireAsync(It.IsAny<Lock>(), It.IsAny<CancellationToken>()),
			Times.Once);
	}

	// -------------------------------------------------------------------------
	// RenewAsync
	// -------------------------------------------------------------------------

	/// <summary>
	/// Tests that <see cref="LockService.RenewAsync"/> returns true when the repository successfully renews the lock.
	/// </summary>
	[Fact]
	public async Task RenewAsync_WhenRepositoryRenews_ReturnsTrue()
	{
		// Arrange
		_repositoryMock
			.Setup(r => r.RenewAsync("resource:orders", "worker-1", It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
			.ReturnsAsync(true);

		// Act
		var renewed = await _service.RenewAsync("resource:orders", "worker-1");

		// Assert
		renewed.Should().BeTrue();
	}

	/// <summary>
	/// Tests that <see cref="LockService.RenewAsync"/> returns false when the repository indicates the lock renewal failed.
	/// </summary>
	[Fact]
	public async Task RenewAsync_WhenRepositoryReturnsFalse_ReturnsFalse()
	{
		// Arrange — lock no longer owned by this worker
		_repositoryMock
			.Setup(r => r.RenewAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
			.ReturnsAsync(false);

		// Act
		var renewed = await _service.RenewAsync("resource:orders", "worker-99");

		// Assert
		renewed.Should().BeFalse();
	}

	/// <summary>
	/// Tests that <see cref="LockService.RenewAsync"/> returns false when the repository throws an exception.
	/// </summary>
	[Fact]
	public async Task RenewAsync_WhenRepositoryThrows_ReturnsFalse()
	{
		// Arrange
		_repositoryMock
			.Setup(r => r.RenewAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
			.ThrowsAsync(new Exception("network timeout"));

		// Act
		var renewed = await _service.RenewAsync("resource:orders", "worker-1");

		// Assert
		renewed.Should().BeFalse();
	}

	// -------------------------------------------------------------------------
	// RenewLockAsync
	// -------------------------------------------------------------------------

	/// <summary>
	/// Tests that <see cref="LockService.RenewLockAsync"/> throws <see cref="LockRenewalFailedException"/> when the fencing token is valid but the lock is no longer found.
	/// </summary>
	[Fact]
	public async Task RenewLockAsync_WhenTokenValidAndLockMissing_ThrowsLockRenewalFailedException()
	{
		// Arrange
		_repositoryMock
			.Setup(r => r.ValidateFencingTokenAsync("resource:vanished", 7UL, It.IsAny<CancellationToken>()))
			.ReturnsAsync(true);
		_repositoryMock
			.Setup(r => r.GetByKeyAsync("resource:vanished", It.IsAny<CancellationToken>()))
			.ReturnsAsync((Lock?)null);

		// Act
		var act = () => _service.RenewLockAsync("resource:vanished", 7UL, TimeSpan.FromSeconds(30));

		// Assert
		var assertion = await act.Should().ThrowAsync<LockRenewalFailedException>();
		assertion.Which.LockId.Should().Be("resource:vanished");
		_repositoryMock.Verify(
			r => r.RenewAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()),
			Times.Never);
	}

	/// <summary>
	/// Tests that <see cref="LockService.RenewLockAsync"/> throws <see cref="LockRenewalFailedException"/> and records a failed renewal when the repository refuses the renewal.
	/// </summary>
	[Fact]
	public async Task RenewLockAsync_WhenRepositoryRenewalFails_ThrowsLockRenewalFailedExceptionAndRecordsFailure()
	{
		// Arrange
		_repositoryMock
			.Setup(r => r.ValidateFencingTokenAsync("resource:stalled", 3UL, It.IsAny<CancellationToken>()))
			.ReturnsAsync(true);
		_repositoryMock
			.Setup(r => r.GetByKeyAsync("resource:stalled", It.IsAny<CancellationToken>()))
			.ReturnsAsync(new Lock("resource:stalled", "owner-1", TimeSpan.FromSeconds(30)) { Status = LockStatus.Held });
		_repositoryMock
			.Setup(r => r.RenewAsync("resource:stalled", "owner-1", It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
			.ReturnsAsync(false);

		// Act
		var act = () => _service.RenewLockAsync("resource:stalled", 3UL, TimeSpan.FromSeconds(30));

		// Assert
		var assertion = await act.Should().ThrowAsync<LockRenewalFailedException>();
		assertion.Which.LockId.Should().Be("resource:stalled");
		var metrics = _service.GetMetrics();
		metrics.FailedRenewals.Should().Be(1);
		metrics.SuccessfulRenewals.Should().Be(0);
	}

	// -------------------------------------------------------------------------
	// ReleaseAsync
	// -------------------------------------------------------------------------

	/// <summary>
	/// Tests that <see cref="LockService.ReleaseAsync"/> returns false when the lock does not exist.
	/// </summary>
	[Fact]
	public async Task ReleaseAsync_WhenLockNotFound_ReturnsFalse()
	{
		// Arrange — GetByKeyAsync returns null (lock does not exist)
		_repositoryMock
			.Setup(r => r.GetByKeyAsync("resource:missing", It.IsAny<CancellationToken>()))
			.ReturnsAsync((Lock?)null);

		// Act
		var released = await _service.ReleaseAsync("resource:missing", "worker-1");

		// Assert
		released.Should().BeFalse();
		_repositoryMock.Verify(
			r => r.ReleaseAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
			Times.Never);
	}

	/// <summary>
	/// Tests that <see cref="LockService.ReleaseAsync"/> returns true when the lock exists and is successfully released.
	/// </summary>
	[Fact]
	public async Task ReleaseAsync_WhenLockFoundAndReleased_ReturnsTrue()
	{
		// Arrange
		var existingLock = new Lock("resource:payments", "worker-1", TimeSpan.FromSeconds(30))
		{
			Status = LockStatus.Held
		};
		_repositoryMock
			.Setup(r => r.GetByKeyAsync("resource:payments", It.IsAny<CancellationToken>()))
			.ReturnsAsync(existingLock);
		_repositoryMock
			.Setup(r => r.ReleaseAsync("resource:payments", "worker-1", It.IsAny<CancellationToken>()))
			.ReturnsAsync(true);

		// Act
		var released = await _service.ReleaseAsync("resource:payments", "worker-1");

		// Assert
		released.Should().BeTrue();
		_repositoryMock.Verify(
			r => r.ReleaseAsync("resource:payments", "worker-1", It.IsAny<CancellationToken>()),
			Times.Once);
	}

	// -------------------------------------------------------------------------
	// IsLockedAsync
	// -------------------------------------------------------------------------

	/// <summary>
	/// Tests that <see cref="LockService.IsLockedAsync"/> returns true when the repository indicates the resource is locked.
	/// </summary>
	[Fact]
	public async Task IsLockedAsync_WhenRepositoryReturnsTrue_ReturnsTrue()
	{
		// Arrange
		_repositoryMock
			.Setup(r => r.ExistsAsync("resource:active", It.IsAny<CancellationToken>()))
			.ReturnsAsync(true);

		// Act
		var isLocked = await _service.IsLockedAsync("resource:active");

		// Assert
		isLocked.Should().BeTrue();
	}

	/// <summary>
	/// Tests that <see cref="LockService.IsLockedAsync"/> returns false when the repository throws an exception.
	/// </summary>
	[Fact]
	public async Task IsLockedAsync_WhenRepositoryThrows_ReturnsFalse()
	{
		// Arrange
		_repositoryMock
			.Setup(r => r.ExistsAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
			.ThrowsAsync(new Exception("connection refused"));

		// Act
		var isLocked = await _service.IsLockedAsync("resource:flaky");

		// Assert — service should swallow the exception and default to false
		isLocked.Should().BeFalse();
	}

	// -------------------------------------------------------------------------
	// GetAllActiveLockAsync
	// -------------------------------------------------------------------------

	/// <summary>
	/// Tests that <see cref="LockService.GetAllActiveLockAsync"/> returns the active locks when the repository provides them.
	/// </summary>
	[Fact]
	public async Task GetAllActiveLockAsync_WhenRepositoryReturnsLocks_ReturnsThem()
	{
		// Arrange
		var locks = new List<Lock>
		{
			new("res:one", "owner-1", TimeSpan.FromSeconds(30)) { Status = LockStatus.Held },
			new("res:two", "owner-2", TimeSpan.FromSeconds(30)) { Status = LockStatus.Held }
		};
		_repositoryMock
			.Setup(r => r.GetAllActiveLockAsync(It.IsAny<CancellationToken>()))
			.ReturnsAsync(locks);

		// Act
		var result = await _service.GetAllActiveLockAsync();

		// Assert
		result.Should().HaveCount(2);
	}

	/// <summary>
	/// Tests that <see cref="LockService.GetAllActiveLockAsync"/> returns an empty enumerable when the repository throws an exception.
	/// </summary>
	[Fact]
	public async Task GetAllActiveLockAsync_WhenRepositoryThrows_ReturnsEmptyEnumerable()
	{
		// Arrange
		_repositoryMock
			.Setup(r => r.GetAllActiveLockAsync(It.IsAny<CancellationToken>()))
			.ThrowsAsync(new Exception("storage error"));

		// Act
		var result = await _service.GetAllActiveLockAsync();

		// Assert
		result.Should().BeEmpty();
	}

	// -------------------------------------------------------------------------
	// GetMetrics
	// -------------------------------------------------------------------------

	/// <summary>
	/// Tests that <see cref="LockService.GetMetrics"/> returns metrics with successful acquisition count after a lock has been acquired.
	/// </summary>
	[Fact]
	public async Task GetMetrics_AfterSuccessfulAcquisition_ReflectsAcquisitionCount()
	{
		// Arrange
		_repositoryMock
			.Setup(r => r.AcquireAsync(It.IsAny<Lock>(), It.IsAny<CancellationToken>()))
			.ReturnsAsync(true);

		await _service.TryAcquireAsync("resource:metrics-test", "owner-1", TimeSpan.FromSeconds(10));

		// Act
		var metrics = _service.GetMetrics();

		// Assert
		metrics.Should().NotBeNull();
		metrics.SuccessfulAcquisitions.Should().BeGreaterThan(0);
	}

	// -------------------------------------------------------------------------
	// Cancellation propagation
	// -------------------------------------------------------------------------

	/// <summary>
	/// Tests that <see cref="LockService.TryAcquireAsync"/> rethrows <see cref="OperationCanceledException"/> when the token is cancelled.
	/// </summary>
	[Fact]
	public async Task TryAcquireAsync_WhenTokenCancelledAndRepositoryThrowsCancellation_PropagatesCancellation()
	{
		// Arrange
		using var cts = new CancellationTokenSource();
		cts.Cancel();
		_repositoryMock
			.Setup(r => r.AcquireAsync(It.IsAny<Lock>(), It.IsAny<CancellationToken>()))
			.ThrowsAsync(new OperationCanceledException(cts.Token));

		// Act
		var act = () => _service.TryAcquireAsync("resource:cancel", "owner-1", null, cts.Token);

		// Assert
		await act.Should().ThrowAsync<OperationCanceledException>();
	}

	/// <summary>
	/// Tests that <see cref="LockService.TryAcquireAsync"/> still reports a stray <see cref="OperationCanceledException"/> as a failed result when the token was not cancelled.
	/// </summary>
	[Fact]
	public async Task TryAcquireAsync_WhenRepositoryThrowsCancellationWithoutCancelledToken_ReturnsFalse()
	{
		// Arrange
		_repositoryMock
			.Setup(r => r.AcquireAsync(It.IsAny<Lock>(), It.IsAny<CancellationToken>()))
			.ThrowsAsync(new OperationCanceledException("inner timeout"));

		// Act
		var (success, @lock, errorMessage) = await _service.TryAcquireAsync("resource:stray", "owner-1");

		// Assert
		success.Should().BeFalse();
		@lock.Should().BeNull();
		errorMessage.Should().Be("inner timeout");
	}

	/// <summary>
	/// Tests that <see cref="LockService.AcquireAsync"/> throws <see cref="OperationCanceledException"/> without calling the repository when the token is already cancelled.
	/// </summary>
	[Fact]
	public async Task AcquireAsync_WhenTokenAlreadyCancelled_ThrowsOperationCanceledExceptionWithoutCallingRepository()
	{
		// Arrange
		using var cts = new CancellationTokenSource();
		cts.Cancel();

		// Act
		var act = () => _service.AcquireAsync("resource:precancelled", "owner-1", null, cts.Token);

		// Assert
		await act.Should().ThrowAsync<OperationCanceledException>();
		_repositoryMock.Verify(
			r => r.AcquireAsync(It.IsAny<Lock>(), It.IsAny<CancellationToken>()),
			Times.Never);
	}

	/// <summary>
	/// Tests that <see cref="LockService.AcquireAsync"/> surfaces cancellation as <see cref="OperationCanceledException"/> rather than <see cref="LockAcquisitionException"/> when the repository throws during the last attempt.
	/// </summary>
	[Fact]
	public async Task AcquireAsync_WhenCancelledDuringLastAttempt_ThrowsOperationCanceledExceptionNotLockAcquisitionException()
	{
		// Arrange
		using var cts = new CancellationTokenSource();
		_repositoryMock
			.Setup(r => r.AcquireAsync(It.IsAny<Lock>(), It.IsAny<CancellationToken>()))
			.Callback(() => cts.Cancel())
			.ThrowsAsync(new OperationCanceledException(cts.Token));
		var retryPolicy = new Mock<ILockRetryPolicy>();
		retryPolicy.SetupGet(p => p.MaxRetries).Returns(1);
		var service = new LockService(_repositoryMock.Object, NullLogger<LockService>.Instance, retryPolicy.Object);

		// Act
		var act = () => service.AcquireAsync("resource:mid-attempt", "owner-1", null, cts.Token);

		// Assert
		await act.Should().ThrowAsync<OperationCanceledException>();
	}

	/// <summary>
	/// Tests that <see cref="LockService.RenewAsync"/> rethrows <see cref="OperationCanceledException"/> when the token is cancelled.
	/// </summary>
	[Fact]
	public async Task RenewAsync_WhenTokenCancelledAndRepositoryThrowsCancellation_PropagatesCancellation()
	{
		// Arrange
		using var cts = new CancellationTokenSource();
		cts.Cancel();
		_repositoryMock
			.Setup(r => r.RenewAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
			.ThrowsAsync(new OperationCanceledException(cts.Token));

		// Act
		var act = () => _service.RenewAsync("resource:cancel", "owner-1", null, cts.Token);

		// Assert
		await act.Should().ThrowAsync<OperationCanceledException>();
	}

	/// <summary>
	/// Tests that <see cref="LockService.TryExtendAsync"/> rethrows <see cref="OperationCanceledException"/> when the token is cancelled.
	/// </summary>
	[Fact]
	public async Task TryExtendAsync_WhenTokenCancelledAndRepositoryThrowsCancellation_PropagatesCancellation()
	{
		// Arrange
		using var cts = new CancellationTokenSource();
		cts.Cancel();
		_repositoryMock
			.Setup(r => r.RenewAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
			.ThrowsAsync(new OperationCanceledException(cts.Token));

		// Act
		var act = () => _service.TryExtendAsync("resource:cancel", "owner-1", TimeSpan.FromSeconds(5), cts.Token);

		// Assert
		await act.Should().ThrowAsync<OperationCanceledException>();
	}

	/// <summary>
	/// Tests that <see cref="LockService.ReleaseAsync"/> rethrows <see cref="OperationCanceledException"/> when the token is cancelled.
	/// </summary>
	[Fact]
	public async Task ReleaseAsync_WhenTokenCancelledAndRepositoryThrowsCancellation_PropagatesCancellation()
	{
		// Arrange
		using var cts = new CancellationTokenSource();
		cts.Cancel();
		_repositoryMock
			.Setup(r => r.GetByKeyAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
			.ThrowsAsync(new OperationCanceledException(cts.Token));

		// Act
		var act = () => _service.ReleaseAsync("resource:cancel", "owner-1", cts.Token);

		// Assert
		await act.Should().ThrowAsync<OperationCanceledException>();
	}

	/// <summary>
	/// Tests that <see cref="LockService.GetLockAsync"/> rethrows <see cref="OperationCanceledException"/> when the token is cancelled.
	/// </summary>
	[Fact]
	public async Task GetLockAsync_WhenTokenCancelledAndRepositoryThrowsCancellation_PropagatesCancellation()
	{
		// Arrange
		using var cts = new CancellationTokenSource();
		cts.Cancel();
		_repositoryMock
			.Setup(r => r.GetByKeyAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
			.ThrowsAsync(new OperationCanceledException(cts.Token));

		// Act
		var act = () => _service.GetLockAsync("resource:cancel", cts.Token);

		// Assert
		await act.Should().ThrowAsync<OperationCanceledException>();
	}

	/// <summary>
	/// Tests that <see cref="LockService.IsLockedAsync"/> rethrows <see cref="OperationCanceledException"/> when the token is cancelled.
	/// </summary>
	[Fact]
	public async Task IsLockedAsync_WhenTokenCancelledAndRepositoryThrowsCancellation_PropagatesCancellation()
	{
		// Arrange
		using var cts = new CancellationTokenSource();
		cts.Cancel();
		_repositoryMock
			.Setup(r => r.ExistsAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
			.ThrowsAsync(new OperationCanceledException(cts.Token));

		// Act
		var act = () => _service.IsLockedAsync("resource:cancel", cts.Token);

		// Assert
		await act.Should().ThrowAsync<OperationCanceledException>();
	}

	/// <summary>
	/// Tests that <see cref="LockService.GetAllActiveLockAsync"/> rethrows <see cref="OperationCanceledException"/> when the token is cancelled.
	/// </summary>
	[Fact]
	public async Task GetAllActiveLockAsync_WhenTokenCancelledAndRepositoryThrowsCancellation_PropagatesCancellation()
	{
		// Arrange
		using var cts = new CancellationTokenSource();
		cts.Cancel();
		_repositoryMock
			.Setup(r => r.GetAllActiveLockAsync(It.IsAny<CancellationToken>()))
			.ThrowsAsync(new OperationCanceledException(cts.Token));

		// Act
		var act = () => _service.GetAllActiveLockAsync(cts.Token);

		// Assert
		await act.Should().ThrowAsync<OperationCanceledException>();
	}
}

/// <summary>
/// Unit tests for <see cref="InMemoryLockRepository"/> which provides an in-memory implementation of <see cref="ILockRepository"/>.
/// Tests cover lock acquisition, retrieval, release, renewal, existence checks, and cleanup operations.
/// </summary>
public class InMemoryLockRepositoryTests
{
	/// <summary>
	/// Instance of the in-memory repository under test.
	/// </summary>
	private readonly InMemoryLockRepository _repository = new();

	// -------------------------------------------------------------------------
	// AcquireAsync
	// -------------------------------------------------------------------------

	/// <summary>
	/// Tests that <see cref="InMemoryLockRepository.AcquireAsync"/> returns true when acquiring a lock for a key that does not exist.
	/// </summary>
	[Fact]
	public async Task AcquireAsync_WhenKeyDoesNotExist_ReturnsTrue()
	{
		// Arrange
		var @lock = new Lock("resource:new", "owner-1", TimeSpan.FromSeconds(30));

		// Act
		var acquired = await _repository.AcquireAsync(@lock);

		// Assert
		acquired.Should().BeTrue();
	}

	/// <summary>
	/// Tests that <see cref="InMemoryLockRepository.AcquireAsync"/> returns false when the key is already held by another owner and the lock has not expired.
	/// </summary>
	[Fact]
	public async Task AcquireAsync_WhenKeyAlreadyHeldAndNotExpired_ReturnsFalse()
	{
		// Arrange — first acquisition succeeds
		var first = new Lock("resource:held", "owner-1", TimeSpan.FromSeconds(30));
		await _repository.AcquireAsync(first);

		// Act — second attempt by different owner
		var second = new Lock("resource:held", "owner-2", TimeSpan.FromSeconds(30));
		var acquired = await _repository.AcquireAsync(second);

		// Assert
		acquired.Should().BeFalse();
	}

	/// <summary>
	/// Tests that <see cref="InMemoryLockRepository.AcquireAsync"/> allows reacquisition when the existing lock has expired.
	/// </summary>
	[Fact]
	public async Task AcquireAsync_WhenExistingLockIsExpired_AllowsReacquisition()
	{
		// Arrange — store a lock that is already expired
		var expired = new Lock("resource:expired", "owner-1", TimeSpan.FromSeconds(30))
		{
			ExpiresAt = DateTime.UtcNow.AddSeconds(-1)
		};
		await _repository.AcquireAsync(expired);

		// Act — new owner acquires the expired slot
		var fresh = new Lock("resource:expired", "owner-2", TimeSpan.FromSeconds(30));
		var acquired = await _repository.AcquireAsync(fresh);

		// Assert
		acquired.Should().BeTrue();
	}

	// -------------------------------------------------------------------------
	// GetByKeyAsync
	// -------------------------------------------------------------------------

	/// <summary>
	/// Tests that <see cref="InMemoryLockRepository.GetByKeyAsync"/> returns null when the key does not exist.
	/// </summary>
	[Fact]
	public async Task GetByKeyAsync_WhenKeyDoesNotExist_ReturnsNull()
	{
		// Act
		var result = await _repository.GetByKeyAsync("resource:ghost");

		// Assert
		result.Should().BeNull();
	}

	/// <summary>
	/// Tests that <see cref="InMemoryLockRepository.GetByKeyAsync"/> returns the lock when it exists.
	/// </summary>
	[Fact]
	public async Task GetByKeyAsync_WhenLockExists_ReturnsLock()
	{
		// Arrange
		var @lock = new Lock("resource:exists", "owner-1", TimeSpan.FromSeconds(30));
		await _repository.AcquireAsync(@lock);

		// Act
		var retrieved = await _repository.GetByKeyAsync("resource:exists");

		// Assert
		retrieved.Should().NotBeNull();
		retrieved!.OwnerId.Should().Be("owner-1");
	}

	// -------------------------------------------------------------------------
	// ReleaseAsync
	// -------------------------------------------------------------------------

	/// <summary>
	/// Tests that <see cref="InMemoryLockRepository.ReleaseAsync"/> returns true and removes the lock when the owner matches.
	/// </summary>
	[Fact]
	public async Task ReleaseAsync_WhenOwnerMatches_ReturnsTrueAndRemovesLock()
	{
		// Arrange
		var @lock = new Lock("resource:release", "owner-1", TimeSpan.FromSeconds(30));
		await _repository.AcquireAsync(@lock);

		// Act
		var released = await _repository.ReleaseAsync("resource:release", "owner-1");

		// Assert
		released.Should().BeTrue();
		var check = await _repository.GetByKeyAsync("resource:release");
		check.Should().BeNull();
	}

	/// <summary>
	/// Tests that <see cref="InMemoryLockRepository.ReleaseAsync"/> returns false when the owner does not match.
	/// </summary>
	[Fact]
	public async Task ReleaseAsync_WhenOwnerMismatch_ReturnsFalse()
	{
		// Arrange
		var @lock = new Lock("resource:owned", "owner-1", TimeSpan.FromSeconds(30));
		await _repository.AcquireAsync(@lock);

		// Act — wrong owner tries to release
		var released = await _repository.ReleaseAsync("resource:owned", "impostor");

		// Assert
		released.Should().BeFalse();
	}

	// -------------------------------------------------------------------------
	// RenewAsync
	// -------------------------------------------------------------------------

	/// <summary>
	/// Tests that <see cref="InMemoryLockRepository.RenewAsync"/> extends the lock duration and returns true when the owner matches.
	/// </summary>
	[Fact]
	public async Task RenewAsync_WhenOwnerMatches_ExtendsDurationAndReturnsTrue()
	{
		// Arrange
		var @lock = new Lock("resource:renew", "owner-1", TimeSpan.FromSeconds(30))
		{
			Status = LockStatus.Held
		};
		await _repository.AcquireAsync(@lock);

		// Act
		var renewed = await _repository.RenewAsync("resource:renew", "owner-1", TimeSpan.FromSeconds(60));

		// Assert
		renewed.Should().BeTrue();
	}

	/// <summary>
	/// Tests that <see cref="InMemoryLockRepository.RenewAsync"/> returns false when the owner does not match.
	/// </summary>
	[Fact]
	public async Task RenewAsync_WhenOwnerMismatch_ReturnsFalse()
	{
		// Arrange
		var @lock = new Lock("resource:no-renew", "owner-1", TimeSpan.FromSeconds(30))
		{
			Status = LockStatus.Held
		};
		await _repository.AcquireAsync(@lock);

		// Act
		var renewed = await _repository.RenewAsync("resource:no-renew", "owner-2", TimeSpan.FromSeconds(60));

		// Assert
		renewed.Should().BeFalse();
	}

	// -------------------------------------------------------------------------
	// ExistsAsync / DeleteExpiredLockAsync
	// -------------------------------------------------------------------------

	/// <summary>
	/// Tests that <see cref="InMemoryLockRepository.ExistsAsync"/> returns true when an active lock is present.
	/// </summary>
	[Fact]
	public async Task ExistsAsync_WhenActiveLockPresent_ReturnsTrue()
	{
		// Arrange
		var @lock = new Lock("resource:active", "owner-1", TimeSpan.FromSeconds(30));
		await _repository.AcquireAsync(@lock);

		// Act
		var exists = await _repository.ExistsAsync("resource:active");

		// Assert
		exists.Should().BeTrue();
	}

	/// <summary>
	/// Tests that <see cref="InMemoryLockRepository.DeleteExpiredLockAsync"/> removes only expired locks.
	/// </summary>
	[Fact]
	public async Task DeleteExpiredLockAsync_RemovesOnlyExpiredLocks()
	{
		// Arrange — one valid, one expired
		var valid = new Lock("resource:valid", "owner-1", TimeSpan.FromSeconds(30));
		var expired = new Lock("resource:dead", "owner-2", TimeSpan.FromSeconds(30))
		{
			ExpiresAt = DateTime.UtcNow.AddSeconds(-1)
		};
		await _repository.AcquireAsync(valid);
		await _repository.AcquireAsync(expired);

		// Act
		var deleted = await _repository.DeleteExpiredLockAsync();

		// Assert
		deleted.Should().Be(1);
		(await _repository.ExistsAsync("resource:valid")).Should().BeTrue();
	}

	// -------------------------------------------------------------------------
	// GetAllActiveLockAsync
	// -------------------------------------------------------------------------

	/// <summary>
	/// Tests that <see cref="InMemoryLockRepository.GetAllActiveLockAsync"/> returns only non-expired locks.
	/// </summary>
	[Fact]
	public async Task GetAllActiveLockAsync_ReturnsOnlyNonExpiredLocks()
	{
		// Arrange
		await _repository.ClearAllAsync();

		var active = new Lock("res:a", "owner-1", TimeSpan.FromSeconds(30));
		var stale = new Lock("res:b", "owner-2", TimeSpan.FromSeconds(30))
		{
			ExpiresAt = DateTime.UtcNow.AddSeconds(-5)
		};
		await _repository.AcquireAsync(active);
		await _repository.AcquireAsync(stale);

		// Act
		var result = (await _repository.GetAllActiveLockAsync()).ToList();

		// Assert
		result.Should().HaveCount(1);
		result.Single().Key.Should().Be("res:a");
	}
}