using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace MultiLock.Consul;

/// <summary>
/// Extension methods for configuring Consul leader election and semaphore services.
/// </summary>
public static class ConsulServiceCollectionExtensions
{
    // Leader Election Methods

    /// <summary>
    /// Adds Consul leader election services to the dependency injection container.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configureOptions">An action to configure the Consul options.</param>
    /// <param name="configureLeaderElectionOptions">An action to configure the leader election options.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddConsulLeaderElection(
        this IServiceCollection services,
        Action<ConsulLeaderElectionOptions> configureOptions,
        Action<LeaderElectionOptions>? configureLeaderElectionOptions = null)
    {
        services.Configure(configureOptions);

        if (configureLeaderElectionOptions != null)
            services.Configure(configureLeaderElectionOptions);

        return services.AddLeaderElection<ConsulLeaderElectionProvider>();
    }

    /// <summary>
    /// Adds Consul leader election services to the dependency injection container with address.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="address">The Consul server address.</param>
    /// <param name="configureLeaderElectionOptions">An action to configure the leader election options.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddConsulLeaderElection(
        this IServiceCollection services,
        string address,
        Action<LeaderElectionOptions>? configureLeaderElectionOptions = null)
    {
        return services.AddConsulLeaderElection(
            options => options.Address = address,
            configureLeaderElectionOptions);
    }

    /// <summary>
    /// Adds Consul leader election services to the dependency injection container with address and token.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="address">The Consul server address.</param>
    /// <param name="token">The ACL token for authentication.</param>
    /// <param name="configureLeaderElectionOptions">An action to configure the leader election options.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddConsulLeaderElection(
        this IServiceCollection services,
        string address,
        string token,
        Action<LeaderElectionOptions>? configureLeaderElectionOptions = null)
    {
        return services.AddConsulLeaderElection(
            options =>
            {
                options.Address = address;
                options.Token = token;
            },
            configureLeaderElectionOptions);
    }

    // Keyed Leader Election Methods

    /// <summary>
    /// Adds a named (keyed) Consul leader election to the dependency injection container.
    /// Use this to take part in more than one election from the same application.
    /// Each named election gets its own provider, its own provider options and its own leader election options.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="name">
    /// The name of the election. Resolve the election with <c>[FromKeyedServices(name)]</c> <see cref="ILeaderElectionService"/>.
    /// The name is also the default <see cref="LeaderElectionOptions.ElectionGroup"/>.
    /// </param>
    /// <param name="configureOptions">An action to configure the Consul options of this election.</param>
    /// <param name="configureLeaderElectionOptions">An action to configure the leader election options of this election.</param>
    /// <returns>The service collection for chaining.</returns>
    /// <exception cref="InvalidOperationException">Thrown when an election with the same name is already registered.</exception>
    public static IServiceCollection AddKeyedConsulLeaderElection(
        this IServiceCollection services,
        string name,
        Action<ConsulLeaderElectionOptions> configureOptions,
        Action<LeaderElectionOptions>? configureLeaderElectionOptions = null)
    {
        ArgumentNullException.ThrowIfNull(configureOptions);

        services.AddKeyedLeaderElection(
            name,
            serviceProvider => CreateKeyedLeaderElectionProvider(serviceProvider, name),
            configureLeaderElectionOptions);
        services.Configure(name, configureOptions);

        return services;
    }

    /// <summary>
    /// Adds a named (keyed) Consul leader election to the dependency injection container with address.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="name">
    /// The name of the election. Resolve the election with <c>[FromKeyedServices(name)]</c> <see cref="ILeaderElectionService"/>.
    /// The name is also the default <see cref="LeaderElectionOptions.ElectionGroup"/>.
    /// </param>
    /// <param name="address">The Consul server address.</param>
    /// <param name="configureLeaderElectionOptions">An action to configure the leader election options of this election.</param>
    /// <returns>The service collection for chaining.</returns>
    /// <exception cref="InvalidOperationException">Thrown when an election with the same name is already registered.</exception>
    public static IServiceCollection AddKeyedConsulLeaderElection(
        this IServiceCollection services,
        string name,
        string address,
        Action<LeaderElectionOptions>? configureLeaderElectionOptions = null)
    {
        return services.AddKeyedConsulLeaderElection(
            name,
            options => options.Address = address,
            configureLeaderElectionOptions);
    }

    /// <summary>
    /// Adds a named (keyed) Consul leader election to the dependency injection container with address and token.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="name">
    /// The name of the election. Resolve the election with <c>[FromKeyedServices(name)]</c> <see cref="ILeaderElectionService"/>.
    /// The name is also the default <see cref="LeaderElectionOptions.ElectionGroup"/>.
    /// </param>
    /// <param name="address">The Consul server address.</param>
    /// <param name="token">The ACL token for authentication.</param>
    /// <param name="configureLeaderElectionOptions">An action to configure the leader election options of this election.</param>
    /// <returns>The service collection for chaining.</returns>
    /// <exception cref="InvalidOperationException">Thrown when an election with the same name is already registered.</exception>
    public static IServiceCollection AddKeyedConsulLeaderElection(
        this IServiceCollection services,
        string name,
        string address,
        string token,
        Action<LeaderElectionOptions>? configureLeaderElectionOptions = null)
    {
        return services.AddKeyedConsulLeaderElection(
            name,
            options =>
            {
                options.Address = address;
                options.Token = token;
            },
            configureLeaderElectionOptions);
    }

    private static ConsulLeaderElectionProvider CreateKeyedLeaderElectionProvider(IServiceProvider serviceProvider, string name)
    {
        ConsulLeaderElectionOptions options = serviceProvider.GetRequiredService<IOptionsMonitor<ConsulLeaderElectionOptions>>().Get(name);
        return ActivatorUtilities.CreateInstance<ConsulLeaderElectionProvider>(serviceProvider, Options.Create(options));
    }

    // Semaphore Methods

    /// <summary>
    /// Adds Consul semaphore services to the dependency injection container.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configureOptions">An action to configure the Consul options.</param>
    /// <param name="configureSemaphoreOptions">An action to configure the semaphore options.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddConsulSemaphore(
        this IServiceCollection services,
        Action<ConsulSemaphoreOptions> configureOptions,
        Action<SemaphoreOptions>? configureSemaphoreOptions = null)
    {
        services.Configure(configureOptions);

        if (configureSemaphoreOptions != null)
            services.Configure(configureSemaphoreOptions);

        return services.AddSemaphore<ConsulSemaphoreProvider>();
    }

    /// <summary>
    /// Adds Consul semaphore services to the dependency injection container with address.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="address">The Consul server address.</param>
    /// <param name="configureSemaphoreOptions">An action to configure the semaphore options.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddConsulSemaphore(
        this IServiceCollection services,
        string address,
        Action<SemaphoreOptions>? configureSemaphoreOptions = null)
    {
        return services.AddConsulSemaphore(
            options => options.Address = address,
            configureSemaphoreOptions);
    }

    /// <summary>
    /// Adds Consul semaphore services to the dependency injection container with address and token.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="address">The Consul server address.</param>
    /// <param name="token">The ACL token for authentication.</param>
    /// <param name="configureSemaphoreOptions">An action to configure the semaphore options.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddConsulSemaphore(
        this IServiceCollection services,
        string address,
        string token,
        Action<SemaphoreOptions>? configureSemaphoreOptions = null)
    {
        return services.AddConsulSemaphore(
            options =>
            {
                options.Address = address;
                options.Token = token;
            },
            configureSemaphoreOptions);
    }

    // Keyed Semaphore Methods

    /// <summary>
    /// Adds a named (keyed) Consul semaphore to the dependency injection container.
    /// Use this to have more than one semaphore in the same application.
    /// Each named semaphore gets its own provider, its own provider options and its own semaphore options.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="name">
    /// The name of the semaphore. Resolve the semaphore with <c>[FromKeyedServices(name)]</c> <see cref="ISemaphoreService"/>.
    /// The name is also the default <see cref="SemaphoreOptions.SemaphoreName"/>.
    /// </param>
    /// <param name="configureOptions">An action to configure the Consul options of this semaphore.</param>
    /// <param name="configureSemaphoreOptions">An action to configure the semaphore options of this semaphore.</param>
    /// <returns>The service collection for chaining.</returns>
    /// <exception cref="InvalidOperationException">Thrown when a semaphore with the same name is already registered.</exception>
    public static IServiceCollection AddKeyedConsulSemaphore(
        this IServiceCollection services,
        string name,
        Action<ConsulSemaphoreOptions> configureOptions,
        Action<SemaphoreOptions>? configureSemaphoreOptions = null)
    {
        ArgumentNullException.ThrowIfNull(configureOptions);

        services.AddKeyedSemaphore(
            name,
            serviceProvider => CreateKeyedSemaphoreProvider(serviceProvider, name),
            configureSemaphoreOptions);
        services.Configure(name, configureOptions);

        return services;
    }

    /// <summary>
    /// Adds a named (keyed) Consul semaphore to the dependency injection container with address.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="name">
    /// The name of the semaphore. Resolve the semaphore with <c>[FromKeyedServices(name)]</c> <see cref="ISemaphoreService"/>.
    /// The name is also the default <see cref="SemaphoreOptions.SemaphoreName"/>.
    /// </param>
    /// <param name="address">The Consul server address.</param>
    /// <param name="configureSemaphoreOptions">An action to configure the semaphore options of this semaphore.</param>
    /// <returns>The service collection for chaining.</returns>
    /// <exception cref="InvalidOperationException">Thrown when a semaphore with the same name is already registered.</exception>
    public static IServiceCollection AddKeyedConsulSemaphore(
        this IServiceCollection services,
        string name,
        string address,
        Action<SemaphoreOptions>? configureSemaphoreOptions = null)
    {
        return services.AddKeyedConsulSemaphore(
            name,
            options => options.Address = address,
            configureSemaphoreOptions);
    }

    /// <summary>
    /// Adds a named (keyed) Consul semaphore to the dependency injection container with address and token.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="name">
    /// The name of the semaphore. Resolve the semaphore with <c>[FromKeyedServices(name)]</c> <see cref="ISemaphoreService"/>.
    /// The name is also the default <see cref="SemaphoreOptions.SemaphoreName"/>.
    /// </param>
    /// <param name="address">The Consul server address.</param>
    /// <param name="token">The Consul ACL token.</param>
    /// <param name="configureSemaphoreOptions">An action to configure the semaphore options of this semaphore.</param>
    /// <returns>The service collection for chaining.</returns>
    /// <exception cref="InvalidOperationException">Thrown when a semaphore with the same name is already registered.</exception>
    public static IServiceCollection AddKeyedConsulSemaphore(
        this IServiceCollection services,
        string name,
        string address,
        string token,
        Action<SemaphoreOptions>? configureSemaphoreOptions = null)
    {
        return services.AddKeyedConsulSemaphore(
            name,
            options =>
            {
                options.Address = address;
                options.Token = token;
            },
            configureSemaphoreOptions);
    }

    // Semaphore Factory Methods

    /// <summary>
    /// Adds a Consul semaphore factory to the dependency injection container: semaphores on keys that are known
    /// only at run time, for example a lock on <c>order:123</c>. The factory gets its own provider and its own
    /// provider options.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="name">
    /// The name of the factory. Resolve the factory with <c>[FromKeyedServices(name)]</c> <see cref="ISemaphoreFactory"/>.
    /// The name is also the namespace of its keys in the store: the key <c>123</c> of the factory <c>orders</c> is the
    /// semaphore <c>orders.123</c>.
    /// </param>
    /// <param name="configureOptions">An action to configure the Consul options of this factory.</param>
    /// <param name="configureFactoryOptions">An action to configure the options of this factory.</param>
    /// <returns>The service collection for chaining.</returns>
    /// <exception cref="InvalidOperationException">Thrown when a factory with the same name is already registered.</exception>
    public static IServiceCollection AddConsulSemaphoreFactory(
        this IServiceCollection services,
        string name,
        Action<ConsulSemaphoreOptions> configureOptions,
        Action<SemaphoreFactoryOptions>? configureFactoryOptions = null)
    {
        return services.AddSemaphoreFactory<ConsulSemaphoreProvider, ConsulSemaphoreOptions>(name, configureOptions, configureFactoryOptions);
    }

    /// <summary>
    /// Adds a Consul semaphore factory to the dependency injection container: semaphores on keys that are known
    /// only at run time, for example a lock on <c>order:123</c>.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="name">
    /// The name of the factory. Resolve the factory with <c>[FromKeyedServices(name)]</c> <see cref="ISemaphoreFactory"/>.
    /// The name is also the namespace of its keys in the store: the key <c>123</c> of the factory <c>orders</c> is the
    /// semaphore <c>orders.123</c>.
    /// </param>
    /// <param name="address">The address of the Consul agent.</param>
    /// <param name="configureFactoryOptions">An action to configure the options of this factory.</param>
    /// <returns>The service collection for chaining.</returns>
    /// <exception cref="InvalidOperationException">Thrown when a factory with the same name is already registered.</exception>
    public static IServiceCollection AddConsulSemaphoreFactory(
        this IServiceCollection services,
        string name,
        string address,
        Action<SemaphoreFactoryOptions>? configureFactoryOptions = null)
    {
        return services.AddConsulSemaphoreFactory(
            name,
            options => options.Address = address,
            configureFactoryOptions);
    }

    private static ConsulSemaphoreProvider CreateKeyedSemaphoreProvider(IServiceProvider serviceProvider, string name)
    {
        ConsulSemaphoreOptions options = serviceProvider.GetRequiredService<IOptionsMonitor<ConsulSemaphoreOptions>>().Get(name);
        return ActivatorUtilities.CreateInstance<ConsulSemaphoreProvider>(serviceProvider, Options.Create(options));
    }
}
