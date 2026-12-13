using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace MultiLock;

/// <summary>
/// Extension methods for configuring distributed semaphore services.
/// </summary>
public static class SemaphoreServiceExtensions
{
    /// <summary>
    /// Adds distributed semaphore services to the dependency injection container.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configureOptions">An action to configure the semaphore options.</param>
    /// <returns>The service collection for chaining.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="services"/> is null.</exception>
    /// <remarks>
    /// Registers <see cref="ISemaphoreService"/> as a single shared singleton (also surfaced as a
    /// hosted service), so the unkeyed registration supports <b>one semaphore</b>: the one named by
    /// <see cref="SemaphoreOptions.SemaphoreName"/>. To use more than one semaphore in one
    /// application, register each one with a unique name with
    /// <see cref="AddKeyedSemaphore{TProvider}"/> or a provider's <c>AddKeyed...Semaphore</c> method.
    /// </remarks>
    public static IServiceCollection AddSemaphore(
        this IServiceCollection services,
        Action<SemaphoreOptions>? configureOptions = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        if (configureOptions != null)
            services.Configure(configureOptions);

        // One clock for every service and provider in the container, so that they agree on lease times.
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<ISemaphoreService, SemaphoreService>();
        services.AddHostedService<SemaphoreService>(provider =>
            (SemaphoreService)provider.GetRequiredService<ISemaphoreService>());

        return services;
    }

    /// <summary>
    /// Adds distributed semaphore services with a specific provider to the dependency injection container.
    /// </summary>
    /// <typeparam name="TProvider">The type of the semaphore provider.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <param name="configureOptions">An action to configure the semaphore options.</param>
    /// <returns>The service collection for chaining.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="services"/> is null.</exception>
    public static IServiceCollection AddSemaphore<TProvider>(
        this IServiceCollection services,
        Action<SemaphoreOptions>? configureOptions = null)
        where TProvider : class, ISemaphoreProvider
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddSingleton<ISemaphoreProvider, TProvider>();
        return services.AddSemaphore(configureOptions);
    }

    /// <summary>
    /// Adds distributed semaphore services with a provider factory to the dependency injection container.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="providerFactory">A factory function to create the provider.</param>
    /// <param name="configureOptions">An action to configure the semaphore options.</param>
    /// <returns>The service collection for chaining.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="services"/> or <paramref name="providerFactory"/> is null.</exception>
    public static IServiceCollection AddSemaphore(
        this IServiceCollection services,
        Func<IServiceProvider, ISemaphoreProvider> providerFactory,
        Action<SemaphoreOptions>? configureOptions = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(providerFactory);

        services.TryAddSingleton(providerFactory);
        return services.AddSemaphore(configureOptions);
    }

    /// <summary>
    /// Adds a named (keyed) distributed semaphore with a specific provider to the dependency injection container.
    /// Use this to have more than one semaphore in the same application.
    /// </summary>
    /// <typeparam name="TProvider">The type of the semaphore provider.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <param name="name">
    /// The name of the semaphore. It is the service key of the registered <see cref="ISemaphoreService"/>
    /// (resolve it with <c>[FromKeyedServices(name)]</c>) and the name of its <see cref="SemaphoreOptions"/>.
    /// It is also the default <see cref="SemaphoreOptions.SemaphoreName"/>.
    /// </param>
    /// <param name="configureOptions">An action to configure the semaphore options of this semaphore.</param>
    /// <returns>The service collection for chaining.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="services"/> or <paramref name="name"/> is null.</exception>
    /// <exception cref="ArgumentException">Thrown when <paramref name="name"/> is empty or whitespace.</exception>
    /// <exception cref="InvalidOperationException">Thrown when a semaphore with the same name is already registered.</exception>
    /// <remarks>
    /// The semaphore gets its own provider instance, its own <see cref="SemaphoreOptions"/> and its own hosted service.
    /// Options configured for the unkeyed semaphore do not apply to it.
    /// </remarks>
    public static IServiceCollection AddKeyedSemaphore<TProvider>(
        this IServiceCollection services,
        string name,
        Action<SemaphoreOptions>? configureOptions = null)
        where TProvider : class, ISemaphoreProvider
    {
        return services.AddKeyedSemaphore(
            name,
            serviceProvider => ActivatorUtilities.CreateInstance<TProvider>(serviceProvider),
            configureOptions);
    }

    /// <summary>
    /// Adds a named (keyed) distributed semaphore with a provider factory to the dependency injection container.
    /// Use this to have more than one semaphore in the same application.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="name">
    /// The name of the semaphore. It is the service key of the registered <see cref="ISemaphoreService"/>
    /// (resolve it with <c>[FromKeyedServices(name)]</c>) and the name of its <see cref="SemaphoreOptions"/>.
    /// It is also the default <see cref="SemaphoreOptions.SemaphoreName"/>.
    /// </param>
    /// <param name="providerFactory">
    /// A factory function to create the provider for this semaphore. It is called once for this semaphore. The
    /// container disposes the provider that the factory returns, so return a new provider unless the same
    /// instance can be disposed more than once.
    /// </param>
    /// <param name="configureOptions">An action to configure the semaphore options of this semaphore.</param>
    /// <returns>The service collection for chaining.</returns>
    /// <exception cref="ArgumentNullException">
    /// Thrown when <paramref name="services"/>, <paramref name="name"/> or <paramref name="providerFactory"/> is null.
    /// </exception>
    /// <exception cref="ArgumentException">Thrown when <paramref name="name"/> is empty or whitespace.</exception>
    /// <exception cref="InvalidOperationException">Thrown when a semaphore with the same name is already registered.</exception>
    /// <remarks>
    /// The semaphore gets its own <see cref="ISemaphoreService"/>, its own <see cref="SemaphoreOptions"/> and its own
    /// hosted service. Options configured for the unkeyed semaphore do not apply to it.
    /// </remarks>
    public static IServiceCollection AddKeyedSemaphore(
        this IServiceCollection services,
        string name,
        Func<IServiceProvider, ISemaphoreProvider> providerFactory,
        Action<SemaphoreOptions>? configureOptions = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(providerFactory);
        ThrowIfAlreadyRegistered(services, name);

        services.AddKeyedSingleton(name, new SemaphoreRegistration(name));
        // One clock for every service and provider in the container, so that they agree on lease times.
        services.TryAddSingleton(TimeProvider.System);

        // The semaphore name defaults to the name. This runs before the caller's action, so the caller can override it.
        services.AddOptions<SemaphoreOptions>(name).Configure(options => options.SemaphoreName = name);
        if (configureOptions != null)
            services.Configure(name, configureOptions);

        services.AddKeyedSingleton<ISemaphoreProvider>(name, (serviceProvider, _) => providerFactory(serviceProvider));
        services.AddKeyedSingleton<ISemaphoreService>(name, (serviceProvider, _) => CreateKeyedService(serviceProvider, name));

        // Add the hosted service with a plain Add, not AddHostedService: AddHostedService uses TryAddEnumerable,
        // which keeps only one hosted service per implementation type, so it would drop all but one semaphore.
        services.AddSingleton<IHostedService>(serviceProvider =>
            (SemaphoreService)serviceProvider.GetRequiredKeyedService<ISemaphoreService>(name));

        return services;
    }

    private static SemaphoreService CreateKeyedService(IServiceProvider serviceProvider, string name)
    {
        ISemaphoreProvider provider = serviceProvider.GetRequiredKeyedService<ISemaphoreProvider>(name);
        SemaphoreOptions options = serviceProvider.GetRequiredService<IOptionsMonitor<SemaphoreOptions>>().Get(name);

        return ActivatorUtilities.CreateInstance<SemaphoreService>(serviceProvider, provider, Options.Create(options));
    }

    private static void ThrowIfAlreadyRegistered(IServiceCollection services, string name)
    {
        foreach (ServiceDescriptor descriptor in services)
        {
            if (descriptor.ServiceType == typeof(SemaphoreRegistration)
                && descriptor.IsKeyedService
                && Equals(descriptor.ServiceKey, name))
            {
                throw new InvalidOperationException(
                    $"A semaphore with the name '{name}' is already registered. Each keyed semaphore must have a unique name.");
            }
        }
    }

    /// <summary>
    /// Marks that a keyed semaphore was registered, so a second registration with the same name fails instead of being ignored.
    /// </summary>
    internal sealed class SemaphoreRegistration(string name)
    {
        public string Name { get; } = name;
    }
}
