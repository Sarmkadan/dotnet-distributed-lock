#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

namespace SarmKadan.DistributedLock.Events;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SarmKadan.DistributedLock.Services;

/// <summary>
/// Base class for subscribing to lock events.
/// Implements common subscription patterns and error handling.
/// </summary>
public abstract class LockEventSubscriber
{
    protected readonly ILogger _logger;

    protected LockEventSubscriber(ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(logger);
        _logger = logger;
    }

    /// <summary>
    /// Registers all event handlers with the publisher.
    /// </summary>
    public abstract Task RegisterAsync(ILockEventPublisher publisher);

    protected async Task HandleEventAsync<TEvent>(
        TEvent @event,
        Func<TEvent, Task> handler) where TEvent : LockEvent
    {
        ArgumentNullException.ThrowIfNull(handler);

        try
        {
            _logger.LogDebug("Handling event: {EventType}", typeof(TEvent).Name);
            await handler(@event);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error handling event: {EventType}", typeof(TEvent).Name);
        }
    }
}

/// <summary>
/// Example subscriber that logs all lock events.
/// </summary>
public sealed class LoggingLockEventSubscriber : LockEventSubscriber
{
    public LoggingLockEventSubscriber(ILogger<LoggingLockEventSubscriber> logger) : base(logger)
    {
    }

    public override async Task RegisterAsync(ILockEventPublisher publisher)
    {
        ArgumentNullException.ThrowIfNull(publisher);

        publisher.Subscribe<LockAcquiredEvent>(OnLockAcquired);
        publisher.Subscribe<LockReleasedEvent>(OnLockReleased);
        publisher.Subscribe<LockExpiredEvent>(OnLockExpired);
        publisher.Subscribe<LockRenewedEvent>(OnLockRenewed);
        publisher.Subscribe<LockAcquisitionFailedEvent>(OnAcquisitionFailed);
        publisher.Subscribe<LockContentionEvent>(OnContention);
        publisher.Subscribe<LockErrorEvent>(OnError);

        await Task.CompletedTask;
    }

    private async Task OnLockAcquired(LockAcquiredEvent @event)
    {
        _logger.LogInformation(
            "Lock acquired: {LockName} by {OwnerId}, expires {ExpiresAt:O}",
            @event.LockName,
            @event.OwnerId,
            @event.ExpiresAt);

        await Task.CompletedTask;
    }

    private async Task OnLockReleased(LockReleasedEvent @event)
    {
        _logger.LogInformation(
            "Lock released: {LockName}, held for {Duration}",
            @event.LockName,
            @event.HeldDuration);

        await Task.CompletedTask;
    }

    private async Task OnLockExpired(LockExpiredEvent @event)
    {
        _logger.LogInformation(
            "Lock expired: {LockName} (held for {Duration})",
            @event.LockName,
            @event.TotalDuration);

        await Task.CompletedTask;
    }

    private async Task OnLockRenewed(LockRenewedEvent @event)
    {
        _logger.LogInformation(
            "Lock renewed: {LockName}, new expiration {NewExpiresAt:O}",
            @event.LockName,
            @event.NewExpiresAt);

        await Task.CompletedTask;
    }

    private async Task OnAcquisitionFailed(LockAcquisitionFailedEvent @event)
    {
        _logger.LogWarning(
            "Failed to acquire lock: {LockName} - {Reason}",
            @event.LockName,
            @event.Reason);

        await Task.CompletedTask;
    }

    private async Task OnContention(LockContentionEvent @event)
    {
        _logger.LogWarning(
            "Lock contention detected: {LockName}, level: {Level}, parties: {Count}",
            @event.LockName,
            @event.ContentionLevel,
            @event.CompetingParties.Count);

        await Task.CompletedTask;
    }

    private async Task OnError(LockErrorEvent @event)
    {
        _logger.LogError(
            "Lock operation error: {LockId} ({Operation}) - {Message}",
            @event.LockId,
            @event.OperationType,
            @event.ErrorMessage);

        await Task.CompletedTask;
    }
}

/// <summary>
/// Subscriber that tracks metrics based on lock events.
/// </summary>
public sealed class MetricsTrackingEventSubscriber : LockEventSubscriber
{
    private readonly IMetricsStore _metricsStore;
    private long _acquisitions;
    private long _releases;
    private long _failures;
    private long _contentionEvents;

    /// <summary>
    /// Initializes a new instance of the <see cref="MetricsTrackingEventSubscriber"/> class.
    /// </summary>
    /// <param name="logger">The logger used for diagnostic output.</param>
    /// <param name="metricsStore">
    /// The store that per-lock metrics are written to as events are observed. When omitted, a private
    /// <see cref="InMemoryMetricsStore"/> is used, matching the previous self-contained behavior.
    /// </param>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="logger"/> is null.</exception>
    public MetricsTrackingEventSubscriber(ILogger<MetricsTrackingEventSubscriber> logger, IMetricsStore? metricsStore = null) : base(logger)
    {
        _metricsStore = metricsStore ?? new InMemoryMetricsStore();
    }

    public override async Task RegisterAsync(ILockEventPublisher publisher)
    {
        ArgumentNullException.ThrowIfNull(publisher);

        publisher.Subscribe<LockAcquiredEvent>(OnLockAcquired);
        publisher.Subscribe<LockReleasedEvent>(OnLockReleased);
        publisher.Subscribe<LockAcquisitionFailedEvent>(OnAcquisitionFailed);
        publisher.Subscribe<LockContentionEvent>(OnContention);

        await Task.CompletedTask;
    }

    private async Task OnLockAcquired(LockAcquiredEvent @event)
    {
        Interlocked.Increment(ref _acquisitions);
        _metricsStore.RecordAcquisitionAttempt(@event.LockName, successful: true, holdTimeMs: 0, contentionDetected: false);
        await Task.CompletedTask;
    }

    private async Task OnLockReleased(LockReleasedEvent @event)
    {
        Interlocked.Increment(ref _releases);
        _metricsStore.RecordAcquisitionAttempt(@event.LockName, successful: true, holdTimeMs: (long)@event.HeldDuration.TotalMilliseconds, contentionDetected: false);
        await Task.CompletedTask;
    }

    private async Task OnAcquisitionFailed(LockAcquisitionFailedEvent @event)
    {
        Interlocked.Increment(ref _failures);
        _metricsStore.RecordAcquisitionAttempt(@event.LockName, successful: false, holdTimeMs: 0, contentionDetected: false);
        await Task.CompletedTask;
    }

    private async Task OnContention(LockContentionEvent @event)
    {
        Interlocked.Increment(ref _contentionEvents);
        _metricsStore.RecordAcquisitionAttempt(@event.LockName, successful: false, holdTimeMs: 0, contentionDetected: true);
        await Task.CompletedTask;
    }

    /// <summary>
    /// Gets a snapshot of the global, in-process event counters tracked by this subscriber.
    /// </summary>
    /// <returns>An <see cref="EventMetrics"/> snapshot of acquisitions, releases, failures and contention events.</returns>
    public EventMetrics GetMetrics()
    {
        return new EventMetrics
        {
            Acquisitions = Interlocked.Read(ref _acquisitions),
            Releases = Interlocked.Read(ref _releases),
            Failures = Interlocked.Read(ref _failures),
            ContentionEvents = Interlocked.Read(ref _contentionEvents),
            Timestamp = DateTime.UtcNow
        };
    }
}

/// <summary>
/// Metrics collected from lock events.
/// </summary>
public record EventMetrics
{
    public long Acquisitions { get; init; }
    public long Releases { get; init; }
    public long Failures { get; init; }
    public long ContentionEvents { get; init; }
    public DateTime Timestamp { get; init; }
}

/// <summary>
/// Extension methods for event subscription.
/// </summary>
public static class LockEventSubscriberExtensions
{
    /// <summary>
    /// Registers all lock event subscribers in the dependency injection container.
    /// Each subscriber is also registered under <see cref="LockEventSubscriber"/> so that
    /// <see cref="InitializeLockEventSubscribersAsync"/> discovers it.
    /// </summary>
    /// <param name="services">The service collection to register the subscribers in.</param>
    /// <returns>The same service collection, for chaining.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="services"/> is null.</exception>
    public static IServiceCollection AddLockEventSubscribers(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddSingleton<LoggingLockEventSubscriber>();
        services.AddSingleton<LockEventSubscriber>(provider => provider.GetRequiredService<LoggingLockEventSubscriber>());
        services.AddSingleton<MetricsTrackingEventSubscriber>();
        services.AddSingleton<LockEventSubscriber>(provider => provider.GetRequiredService<MetricsTrackingEventSubscriber>());

        return services;
    }

    /// <summary>
    /// Initializes every registered <see cref="LockEventSubscriber"/> by calling its
    /// <see cref="LockEventSubscriber.RegisterAsync"/> against the <see cref="ILockEventPublisher"/>.
    /// Subscribers are initialized in registration order. Should be called during application startup.
    /// </summary>
    /// <param name="serviceProvider">The provider used to resolve the publisher and subscribers.</param>
    /// <returns>A task that completes once all subscribers have registered their handlers.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="serviceProvider"/> is null.</exception>
    /// <exception cref="InvalidOperationException">Thrown when no <see cref="ILockEventPublisher"/> is registered.</exception>
    public static async Task InitializeLockEventSubscribersAsync(this IServiceProvider serviceProvider)
    {
        ArgumentNullException.ThrowIfNull(serviceProvider);

        var publisher = serviceProvider.GetRequiredService<ILockEventPublisher>();

        foreach (var subscriber in serviceProvider.GetServices<LockEventSubscriber>())
        {
            await subscriber.RegisterAsync(publisher);
        }
    }
}
