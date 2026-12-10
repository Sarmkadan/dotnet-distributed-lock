#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

namespace SarmKadan.DistributedLock.Integration;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SarmKadan.DistributedLock.Events;

/// <summary>
/// Extension methods that wire webhook delivery into the lock event subscriber pipeline.
/// </summary>
/// <remarks>
/// Kept in <c>src/Integration</c> together with <see cref="WebhookConfig"/> and <see cref="IWebhookPublisher"/>.
/// The webhook subscriber is registered as a <see cref="LockEventSubscriber"/>, so
/// <see cref="LockEventSubscriberExtensions.InitializeLockEventSubscribersAsync"/> initializes it alongside
/// the built-in subscribers without any per-type wiring.
/// </remarks>
public static class WebhookLockEventSubscriberExtensions
{
    /// <summary>
    /// Registers an <see cref="HttpWebhookPublisher"/> and a <see cref="WebhookLockEventSubscriber"/>
    /// so that lock acquired, released, expired and renewed events are delivered to the configured
    /// webhook endpoints. Delivery is performed by <see cref="HttpWebhookPublisher"/>, which enforces
    /// <see cref="WebhookConfig.TimeoutMs"/> per attempt and the per-event <c>Enable*Event</c> flags.
    /// </summary>
    /// <param name="services">The service collection to register the webhook services in.</param>
    /// <param name="config">The webhook configuration. Its values are read when the publisher is first resolved.</param>
    /// <returns>The same service collection, for chaining.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="services"/> or <paramref name="config"/> is null.</exception>
    public static IServiceCollection AddLockWebhookSubscriber(this IServiceCollection services, WebhookConfig config)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(config);

        services.AddSingleton<IWebhookPublisher>(provider => new HttpWebhookPublisher(
            new HttpClient(),
            provider.GetRequiredService<ILogger<HttpWebhookPublisher>>(),
            config));

        services.AddSingleton<WebhookLockEventSubscriber>();
        services.AddSingleton<LockEventSubscriber>(provider => provider.GetRequiredService<WebhookLockEventSubscriber>());

        return services;
    }
}
