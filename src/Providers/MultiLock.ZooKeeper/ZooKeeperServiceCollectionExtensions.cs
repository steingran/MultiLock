using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace MultiLock.ZooKeeper;

/// <summary>
/// Extension methods for configuring ZooKeeper leader election and semaphore services.
/// </summary>
public static class ZooKeeperServiceCollectionExtensions
{
    // Leader Election Methods

    /// <summary>
    /// Adds ZooKeeper leader election services to the dependency injection container.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configureOptions">An action to configure the ZooKeeper options.</param>
    /// <param name="configureLeaderElectionOptions">An action to configure the leader election options.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddZooKeeperLeaderElection(
        this IServiceCollection services,
        Action<ZooKeeperLeaderElectionOptions> configureOptions,
        Action<LeaderElectionOptions>? configureLeaderElectionOptions = null)
    {
        services.Configure(configureOptions);

        if (configureLeaderElectionOptions != null)
            services.Configure(configureLeaderElectionOptions);

        return services.AddLeaderElection<ZooKeeperLeaderElectionProvider>();
    }

    /// <summary>
    /// Adds ZooKeeper leader election services to the dependency injection container with connection string.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="connectionString">The ZooKeeper connection string.</param>
    /// <param name="configureLeaderElectionOptions">An action to configure the leader election options.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddZooKeeperLeaderElection(
        this IServiceCollection services,
        string connectionString,
        Action<LeaderElectionOptions>? configureLeaderElectionOptions = null)
    {
        return services.AddZooKeeperLeaderElection(
            options => options.ConnectionString = connectionString,
            configureLeaderElectionOptions);
    }

    /// <summary>
    /// Adds ZooKeeper leader election services to the dependency injection container with connection string and root path.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="connectionString">The ZooKeeper connection string.</param>
    /// <param name="rootPath">The root path for leader election nodes.</param>
    /// <param name="configureLeaderElectionOptions">An action to configure the leader election options.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddZooKeeperLeaderElection(
        this IServiceCollection services,
        string connectionString,
        string rootPath,
        Action<LeaderElectionOptions>? configureLeaderElectionOptions = null)
    {
        return services.AddZooKeeperLeaderElection(
            options =>
            {
                options.ConnectionString = connectionString;
                options.RootPath = rootPath;
            },
            configureLeaderElectionOptions);
    }

    /// <summary>
    /// Adds ZooKeeper leader election services to the dependency injection container with full configuration.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="connectionString">The ZooKeeper connection string.</param>
    /// <param name="rootPath">The root path for leader election nodes.</param>
    /// <param name="sessionTimeout">The session timeout for ZooKeeper connections.</param>
    /// <param name="configureLeaderElectionOptions">An action to configure the leader election options.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddZooKeeperLeaderElection(
        this IServiceCollection services,
        string connectionString,
        string rootPath,
        TimeSpan sessionTimeout,
        Action<LeaderElectionOptions>? configureLeaderElectionOptions = null)
    {
        return services.AddZooKeeperLeaderElection(
            options =>
            {
                options.ConnectionString = connectionString;
                options.RootPath = rootPath;
                options.SessionTimeout = sessionTimeout;
            },
            configureLeaderElectionOptions);
    }

    // Keyed Leader Election Methods

    /// <summary>
    /// Adds a named (keyed) ZooKeeper leader election to the dependency injection container.
    /// Use this to take part in more than one election from the same application.
    /// Each named election gets its own provider, its own provider options and its own leader election options.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="name">
    /// The name of the election. Resolve the election with <c>[FromKeyedServices(name)]</c> <see cref="ILeaderElectionService"/>.
    /// The name is also the default <see cref="LeaderElectionOptions.ElectionGroup"/>.
    /// </param>
    /// <param name="configureOptions">An action to configure the ZooKeeper options of this election.</param>
    /// <param name="configureLeaderElectionOptions">An action to configure the leader election options of this election.</param>
    /// <returns>The service collection for chaining.</returns>
    /// <exception cref="InvalidOperationException">Thrown when an election with the same name is already registered.</exception>
    public static IServiceCollection AddKeyedZooKeeperLeaderElection(
        this IServiceCollection services,
        string name,
        Action<ZooKeeperLeaderElectionOptions> configureOptions,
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
    /// Adds a named (keyed) ZooKeeper leader election to the dependency injection container with connection string.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="name">
    /// The name of the election. Resolve the election with <c>[FromKeyedServices(name)]</c> <see cref="ILeaderElectionService"/>.
    /// The name is also the default <see cref="LeaderElectionOptions.ElectionGroup"/>.
    /// </param>
    /// <param name="connectionString">The ZooKeeper connection string.</param>
    /// <param name="configureLeaderElectionOptions">An action to configure the leader election options of this election.</param>
    /// <returns>The service collection for chaining.</returns>
    /// <exception cref="InvalidOperationException">Thrown when an election with the same name is already registered.</exception>
    public static IServiceCollection AddKeyedZooKeeperLeaderElection(
        this IServiceCollection services,
        string name,
        string connectionString,
        Action<LeaderElectionOptions>? configureLeaderElectionOptions = null)
    {
        return services.AddKeyedZooKeeperLeaderElection(
            name,
            options => options.ConnectionString = connectionString,
            configureLeaderElectionOptions);
    }

    /// <summary>
    /// Adds a named (keyed) ZooKeeper leader election to the dependency injection container with connection string and root path.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="name">
    /// The name of the election. Resolve the election with <c>[FromKeyedServices(name)]</c> <see cref="ILeaderElectionService"/>.
    /// The name is also the default <see cref="LeaderElectionOptions.ElectionGroup"/>.
    /// </param>
    /// <param name="connectionString">The ZooKeeper connection string.</param>
    /// <param name="rootPath">The root path for leader election nodes.</param>
    /// <param name="configureLeaderElectionOptions">An action to configure the leader election options of this election.</param>
    /// <returns>The service collection for chaining.</returns>
    /// <exception cref="InvalidOperationException">Thrown when an election with the same name is already registered.</exception>
    public static IServiceCollection AddKeyedZooKeeperLeaderElection(
        this IServiceCollection services,
        string name,
        string connectionString,
        string rootPath,
        Action<LeaderElectionOptions>? configureLeaderElectionOptions = null)
    {
        return services.AddKeyedZooKeeperLeaderElection(
            name,
            options =>
            {
                options.ConnectionString = connectionString;
                options.RootPath = rootPath;
            },
            configureLeaderElectionOptions);
    }

    /// <summary>
    /// Adds a named (keyed) ZooKeeper leader election to the dependency injection container with full configuration.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="name">
    /// The name of the election. Resolve the election with <c>[FromKeyedServices(name)]</c> <see cref="ILeaderElectionService"/>.
    /// The name is also the default <see cref="LeaderElectionOptions.ElectionGroup"/>.
    /// </param>
    /// <param name="connectionString">The ZooKeeper connection string.</param>
    /// <param name="rootPath">The root path for leader election nodes.</param>
    /// <param name="sessionTimeout">The session timeout for ZooKeeper connections.</param>
    /// <param name="configureLeaderElectionOptions">An action to configure the leader election options of this election.</param>
    /// <returns>The service collection for chaining.</returns>
    /// <exception cref="InvalidOperationException">Thrown when an election with the same name is already registered.</exception>
    public static IServiceCollection AddKeyedZooKeeperLeaderElection(
        this IServiceCollection services,
        string name,
        string connectionString,
        string rootPath,
        TimeSpan sessionTimeout,
        Action<LeaderElectionOptions>? configureLeaderElectionOptions = null)
    {
        return services.AddKeyedZooKeeperLeaderElection(
            name,
            options =>
            {
                options.ConnectionString = connectionString;
                options.RootPath = rootPath;
                options.SessionTimeout = sessionTimeout;
            },
            configureLeaderElectionOptions);
    }

    private static ZooKeeperLeaderElectionProvider CreateKeyedLeaderElectionProvider(IServiceProvider serviceProvider, string name)
    {
        ZooKeeperLeaderElectionOptions options = serviceProvider.GetRequiredService<IOptionsMonitor<ZooKeeperLeaderElectionOptions>>().Get(name);
        return ActivatorUtilities.CreateInstance<ZooKeeperLeaderElectionProvider>(serviceProvider, Options.Create(options));
    }

    // Semaphore Methods

    /// <summary>
    /// Adds ZooKeeper semaphore services to the dependency injection container.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configureOptions">An action to configure the ZooKeeper options.</param>
    /// <param name="configureSemaphoreOptions">An action to configure the semaphore options.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddZooKeeperSemaphore(
        this IServiceCollection services,
        Action<ZooKeeperSemaphoreOptions> configureOptions,
        Action<SemaphoreOptions>? configureSemaphoreOptions = null)
    {
        services.Configure(configureOptions);

        if (configureSemaphoreOptions != null)
            services.Configure(configureSemaphoreOptions);

        return services.AddSemaphore<ZooKeeperSemaphoreProvider>();
    }

    /// <summary>
    /// Adds ZooKeeper semaphore services to the dependency injection container with connection string.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="connectionString">The ZooKeeper connection string.</param>
    /// <param name="configureSemaphoreOptions">An action to configure the semaphore options.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddZooKeeperSemaphore(
        this IServiceCollection services,
        string connectionString,
        Action<SemaphoreOptions>? configureSemaphoreOptions = null)
    {
        return services.AddZooKeeperSemaphore(
            options => options.ConnectionString = connectionString,
            configureSemaphoreOptions);
    }

    /// <summary>
    /// Adds ZooKeeper semaphore services to the dependency injection container with connection string and root path.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="connectionString">The ZooKeeper connection string.</param>
    /// <param name="rootPath">The root path for semaphore nodes.</param>
    /// <param name="configureSemaphoreOptions">An action to configure the semaphore options.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddZooKeeperSemaphore(
        this IServiceCollection services,
        string connectionString,
        string rootPath,
        Action<SemaphoreOptions>? configureSemaphoreOptions = null)
    {
        return services.AddZooKeeperSemaphore(
            options =>
            {
                options.ConnectionString = connectionString;
                options.RootPath = rootPath;
            },
            configureSemaphoreOptions);
    }

    /// <summary>
    /// Adds ZooKeeper semaphore services to the dependency injection container with full configuration.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="connectionString">The ZooKeeper connection string.</param>
    /// <param name="rootPath">The root path for semaphore nodes.</param>
    /// <param name="sessionTimeout">The session timeout for ZooKeeper connections.</param>
    /// <param name="configureSemaphoreOptions">An action to configure the semaphore options.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddZooKeeperSemaphore(
        this IServiceCollection services,
        string connectionString,
        string rootPath,
        TimeSpan sessionTimeout,
        Action<SemaphoreOptions>? configureSemaphoreOptions = null)
    {
        return services.AddZooKeeperSemaphore(
            options =>
            {
                options.ConnectionString = connectionString;
                options.RootPath = rootPath;
                options.SessionTimeout = sessionTimeout;
            },
            configureSemaphoreOptions);
    }

    // Keyed Semaphore Methods

    /// <summary>
    /// Adds a named (keyed) ZooKeeper semaphore to the dependency injection container.
    /// Use this to have more than one semaphore in the same application.
    /// Each named semaphore gets its own provider, its own provider options and its own semaphore options.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="name">
    /// The name of the semaphore. Resolve the semaphore with <c>[FromKeyedServices(name)]</c> <see cref="ISemaphoreService"/>.
    /// The name is also the default <see cref="SemaphoreOptions.SemaphoreName"/>.
    /// </param>
    /// <param name="configureOptions">An action to configure the ZooKeeper options of this semaphore.</param>
    /// <param name="configureSemaphoreOptions">An action to configure the semaphore options of this semaphore.</param>
    /// <returns>The service collection for chaining.</returns>
    /// <exception cref="InvalidOperationException">Thrown when a semaphore with the same name is already registered.</exception>
    public static IServiceCollection AddKeyedZooKeeperSemaphore(
        this IServiceCollection services,
        string name,
        Action<ZooKeeperSemaphoreOptions> configureOptions,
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
    /// Adds a named (keyed) ZooKeeper semaphore to the dependency injection container with connection string.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="name">
    /// The name of the semaphore. Resolve the semaphore with <c>[FromKeyedServices(name)]</c> <see cref="ISemaphoreService"/>.
    /// The name is also the default <see cref="SemaphoreOptions.SemaphoreName"/>.
    /// </param>
    /// <param name="connectionString">The ZooKeeper connection string.</param>
    /// <param name="configureSemaphoreOptions">An action to configure the semaphore options of this semaphore.</param>
    /// <returns>The service collection for chaining.</returns>
    /// <exception cref="InvalidOperationException">Thrown when a semaphore with the same name is already registered.</exception>
    public static IServiceCollection AddKeyedZooKeeperSemaphore(
        this IServiceCollection services,
        string name,
        string connectionString,
        Action<SemaphoreOptions>? configureSemaphoreOptions = null)
    {
        return services.AddKeyedZooKeeperSemaphore(
            name,
            options => options.ConnectionString = connectionString,
            configureSemaphoreOptions);
    }

    /// <summary>
    /// Adds a named (keyed) ZooKeeper semaphore to the dependency injection container with connection string and root path.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="name">
    /// The name of the semaphore. Resolve the semaphore with <c>[FromKeyedServices(name)]</c> <see cref="ISemaphoreService"/>.
    /// The name is also the default <see cref="SemaphoreOptions.SemaphoreName"/>.
    /// </param>
    /// <param name="connectionString">The ZooKeeper connection string.</param>
    /// <param name="rootPath">The root path for semaphore nodes.</param>
    /// <param name="configureSemaphoreOptions">An action to configure the semaphore options of this semaphore.</param>
    /// <returns>The service collection for chaining.</returns>
    /// <exception cref="InvalidOperationException">Thrown when a semaphore with the same name is already registered.</exception>
    public static IServiceCollection AddKeyedZooKeeperSemaphore(
        this IServiceCollection services,
        string name,
        string connectionString,
        string rootPath,
        Action<SemaphoreOptions>? configureSemaphoreOptions = null)
    {
        return services.AddKeyedZooKeeperSemaphore(
            name,
            options =>
            {
                options.ConnectionString = connectionString;
                options.RootPath = rootPath;
            },
            configureSemaphoreOptions);
    }

    /// <summary>
    /// Adds a named (keyed) ZooKeeper semaphore to the dependency injection container with full configuration.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="name">
    /// The name of the semaphore. Resolve the semaphore with <c>[FromKeyedServices(name)]</c> <see cref="ISemaphoreService"/>.
    /// The name is also the default <see cref="SemaphoreOptions.SemaphoreName"/>.
    /// </param>
    /// <param name="connectionString">The ZooKeeper connection string.</param>
    /// <param name="rootPath">The root path for semaphore nodes.</param>
    /// <param name="sessionTimeout">The session timeout for ZooKeeper connections.</param>
    /// <param name="configureSemaphoreOptions">An action to configure the semaphore options of this semaphore.</param>
    /// <returns>The service collection for chaining.</returns>
    /// <exception cref="InvalidOperationException">Thrown when a semaphore with the same name is already registered.</exception>
    public static IServiceCollection AddKeyedZooKeeperSemaphore(
        this IServiceCollection services,
        string name,
        string connectionString,
        string rootPath,
        TimeSpan sessionTimeout,
        Action<SemaphoreOptions>? configureSemaphoreOptions = null)
    {
        return services.AddKeyedZooKeeperSemaphore(
            name,
            options =>
            {
                options.ConnectionString = connectionString;
                options.RootPath = rootPath;
                options.SessionTimeout = sessionTimeout;
            },
            configureSemaphoreOptions);
    }

    // Semaphore Factory Methods

    /// <summary>
    /// Adds a ZooKeeper semaphore factory to the dependency injection container: semaphores on keys that are known
    /// only at run time, for example a lock on <c>order:123</c>. The factory gets its own provider and its own
    /// provider options.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="name">
    /// The name of the factory. Resolve the factory with <c>[FromKeyedServices(name)]</c> <see cref="ISemaphoreFactory"/>.
    /// The name is also the namespace of its keys in the store: the key <c>123</c> of the factory <c>orders</c> is the
    /// semaphore <c>orders.123</c>.
    /// </param>
    /// <param name="configureOptions">An action to configure the ZooKeeper options of this factory.</param>
    /// <param name="configureFactoryOptions">An action to configure the options of this factory.</param>
    /// <returns>The service collection for chaining.</returns>
    /// <exception cref="InvalidOperationException">Thrown when a factory with the same name is already registered.</exception>
    public static IServiceCollection AddZooKeeperSemaphoreFactory(
        this IServiceCollection services,
        string name,
        Action<ZooKeeperSemaphoreOptions> configureOptions,
        Action<SemaphoreFactoryOptions>? configureFactoryOptions = null)
    {
        return services.AddSemaphoreFactory<ZooKeeperSemaphoreProvider, ZooKeeperSemaphoreOptions>(name, configureOptions, configureFactoryOptions);
    }

    /// <summary>
    /// Adds a ZooKeeper semaphore factory to the dependency injection container: semaphores on keys that are known
    /// only at run time, for example a lock on <c>order:123</c>.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="name">
    /// The name of the factory. Resolve the factory with <c>[FromKeyedServices(name)]</c> <see cref="ISemaphoreFactory"/>.
    /// The name is also the namespace of its keys in the store: the key <c>123</c> of the factory <c>orders</c> is the
    /// semaphore <c>orders.123</c>.
    /// </param>
    /// <param name="connectionString">The ZooKeeper connection string.</param>
    /// <param name="configureFactoryOptions">An action to configure the options of this factory.</param>
    /// <returns>The service collection for chaining.</returns>
    /// <exception cref="InvalidOperationException">Thrown when a factory with the same name is already registered.</exception>
    public static IServiceCollection AddZooKeeperSemaphoreFactory(
        this IServiceCollection services,
        string name,
        string connectionString,
        Action<SemaphoreFactoryOptions>? configureFactoryOptions = null)
    {
        return services.AddZooKeeperSemaphoreFactory(
            name,
            options => options.ConnectionString = connectionString,
            configureFactoryOptions);
    }

    private static ZooKeeperSemaphoreProvider CreateKeyedSemaphoreProvider(IServiceProvider serviceProvider, string name)
    {
        ZooKeeperSemaphoreOptions options = serviceProvider.GetRequiredService<IOptionsMonitor<ZooKeeperSemaphoreOptions>>().Get(name);
        return ActivatorUtilities.CreateInstance<ZooKeeperSemaphoreProvider>(serviceProvider, Options.Create(options));
    }
}
