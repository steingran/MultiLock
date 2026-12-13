using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace MultiLock;

/// <summary>
/// Extension methods for registering semaphore factories: semaphores on keys that are known only at run time.
/// </summary>
public static class SemaphoreFactoryServiceExtensions
{
    /// <summary>
    /// Adds a semaphore factory with a specific provider to the dependency injection container.
    /// </summary>
    /// <typeparam name="TProvider">The type of the semaphore provider.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <param name="name">
    /// The name of the factory. It is the service key of the registered <see cref="ISemaphoreFactory"/> (resolve it
    /// with <c>[FromKeyedServices(name)]</c>), the name of its <see cref="SemaphoreFactoryOptions"/>, and the
    /// default <see cref="SemaphoreFactoryOptions.Name"/>: the namespace of its keys in the store.
    /// </param>
    /// <param name="configureOptions">An action to configure the options of this factory.</param>
    /// <returns>The service collection for chaining.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="services"/> is null.</exception>
    /// <exception cref="ArgumentException">Thrown when <paramref name="name"/> is not a valid factory name.</exception>
    /// <exception cref="InvalidOperationException">Thrown when a factory with the same name is already registered.</exception>
    public static IServiceCollection AddSemaphoreFactory<TProvider>(
        this IServiceCollection services,
        string name,
        Action<SemaphoreFactoryOptions>? configureOptions = null)
        where TProvider : class, ISemaphoreProvider
    {
        return services.AddSemaphoreFactory(
            name,
            serviceProvider => ActivatorUtilities.CreateInstance<TProvider>(serviceProvider),
            configureOptions);
    }

    /// <summary>
    /// Adds a semaphore factory with a provider that takes its options as <see cref="IOptions{TOptions}"/>. The
    /// provider options of this factory are separate from the provider options of all other registrations.
    /// </summary>
    /// <typeparam name="TProvider">The type of the semaphore provider.</typeparam>
    /// <typeparam name="TProviderOptions">The type of the options of the provider.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <param name="name">The name of the factory. See <see cref="AddSemaphoreFactory{TProvider}"/>.</param>
    /// <param name="configureProviderOptions">An action to configure the provider options of this factory.</param>
    /// <param name="configureOptions">An action to configure the options of this factory.</param>
    /// <returns>The service collection for chaining.</returns>
    /// <exception cref="ArgumentNullException">
    /// Thrown when <paramref name="services"/> or <paramref name="configureProviderOptions"/> is null.
    /// </exception>
    /// <exception cref="ArgumentException">Thrown when <paramref name="name"/> is not a valid factory name.</exception>
    /// <exception cref="InvalidOperationException">Thrown when a factory with the same name is already registered.</exception>
    /// <remarks>Provider packages use this method for their <c>Add...SemaphoreFactory</c> methods.</remarks>
    public static IServiceCollection AddSemaphoreFactory<TProvider, TProviderOptions>(
        this IServiceCollection services,
        string name,
        Action<TProviderOptions> configureProviderOptions,
        Action<SemaphoreFactoryOptions>? configureOptions = null)
        where TProvider : class, ISemaphoreProvider
        where TProviderOptions : class
    {
        ArgumentNullException.ThrowIfNull(configureProviderOptions);

        // A separate options name, so that a named semaphore with the same name does not share these options.
        string providerOptionsName = "MultiLock.SemaphoreFactory." + name;

        services.AddSemaphoreFactory(
            name,
            serviceProvider =>
            {
                TProviderOptions providerOptions = serviceProvider
                    .GetRequiredService<IOptionsMonitor<TProviderOptions>>()
                    .Get(providerOptionsName);
                return ActivatorUtilities.CreateInstance<TProvider>(serviceProvider, Options.Create(providerOptions));
            },
            configureOptions);
        services.Configure(providerOptionsName, configureProviderOptions);

        return services;
    }

    /// <summary>
    /// Adds a semaphore factory with a provider factory to the dependency injection container.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="name">The name of the factory. See <see cref="AddSemaphoreFactory{TProvider}"/>.</param>
    /// <param name="providerFactory">
    /// A function that creates the provider of this factory. It is called once. The container disposes the
    /// provider that it returns, after the factory.
    /// </param>
    /// <param name="configureOptions">An action to configure the options of this factory.</param>
    /// <returns>The service collection for chaining.</returns>
    /// <exception cref="ArgumentNullException">
    /// Thrown when <paramref name="services"/> or <paramref name="providerFactory"/> is null.
    /// </exception>
    /// <exception cref="ArgumentException">Thrown when <paramref name="name"/> is not a valid factory name.</exception>
    /// <exception cref="InvalidOperationException">Thrown when a factory with the same name is already registered.</exception>
    /// <remarks>
    /// <para>
    /// The factory is a singleton and has its own provider instance. It is not a hosted service: it does no
    /// work until a caller acquires a key. When the container is disposed, the factory releases the leases that
    /// are not disposed yet, and then the container disposes the provider.
    /// </para>
    /// <para>
    /// A factory and a named semaphore (<c>AddKeyedSemaphore</c>) with the same name are independent services.
    /// The store names of the factory are <c>{name}.{key}</c>, so do not give a named semaphore a
    /// <see cref="SemaphoreOptions.SemaphoreName"/> that starts with the name of a factory and a period.
    /// </para>
    /// </remarks>
    public static IServiceCollection AddSemaphoreFactory(
        this IServiceCollection services,
        string name,
        Func<IServiceProvider, ISemaphoreProvider> providerFactory,
        Action<SemaphoreFactoryOptions>? configureOptions = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        SemaphoreKeyEncoder.ValidateFactoryName(name, nameof(name));
        ArgumentNullException.ThrowIfNull(providerFactory);
        ThrowIfAlreadyRegistered(services, name);

        // One clock for every service and provider in the container, so that they agree on lease times.
        services.TryAddSingleton(TimeProvider.System);

        // The factory name defaults to the name. This runs before the caller's action, so the caller can override it.
        services.AddOptions<SemaphoreFactoryOptions>(name).Configure(options => options.Name = name);
        if (configureOptions != null)
            services.Configure(name, configureOptions);

        var providerKey = new ProviderKey(name);
        services.AddKeyedSingleton<ISemaphoreProvider>(providerKey, (serviceProvider, _) => providerFactory(serviceProvider));
        services.AddKeyedSingleton<ISemaphoreFactory>(name, (serviceProvider, _) =>
        {
            // Resolving the provider first makes the container create it first, so it disposes it after the factory.
            ISemaphoreProvider provider = serviceProvider.GetRequiredKeyedService<ISemaphoreProvider>(providerKey);
            SemaphoreFactoryOptions options = serviceProvider.GetRequiredService<IOptionsMonitor<SemaphoreFactoryOptions>>().Get(name);
            return ActivatorUtilities.CreateInstance<SemaphoreFactory>(serviceProvider, provider, Options.Create(options));
        });

        return services;
    }

    private static void ThrowIfAlreadyRegistered(IServiceCollection services, string name)
    {
        foreach (ServiceDescriptor descriptor in services)
        {
            if (descriptor.ServiceType == typeof(ISemaphoreFactory)
                && descriptor.IsKeyedService
                && Equals(descriptor.ServiceKey, name))
            {
                throw new InvalidOperationException(
                    $"A semaphore factory with the name '{name}' is already registered. Each semaphore factory must have a unique name.");
            }
        }
    }

    /// <summary>
    /// The service key of the provider of a factory. A type of its own, so that it never equals the key of a
    /// provider of a named semaphore.
    /// </summary>
    private sealed record ProviderKey(string Name);
}
