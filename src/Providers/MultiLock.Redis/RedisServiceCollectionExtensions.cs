using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace MultiLock.Redis;

/// <summary>
/// Extension methods for configuring Redis leader election and semaphore services.
/// </summary>
public static class RedisServiceCollectionExtensions
{
    // Leader Election Methods
    /// <summary>
    /// Adds Redis leader election services to the dependency injection container.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configureOptions">An action to configure the Redis options.</param>
    /// <param name="configureLeaderElectionOptions">An action to configure the leader election options.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddRedisLeaderElection(
        this IServiceCollection services,
        Action<RedisLeaderElectionOptions> configureOptions,
        Action<LeaderElectionOptions>? configureLeaderElectionOptions = null)
    {
        services.Configure(configureOptions);

        if (configureLeaderElectionOptions != null)
        {
            services.Configure(configureLeaderElectionOptions);
        }

        return services.AddLeaderElection<RedisLeaderElectionProvider>();
    }

    /// <summary>
    /// Adds Redis leader election services to the dependency injection container with connection string.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="connectionString">The Redis connection string.</param>
    /// <param name="configureLeaderElectionOptions">An action to configure the leader election options.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddRedisLeaderElection(
        this IServiceCollection services,
        string connectionString,
        Action<LeaderElectionOptions>? configureLeaderElectionOptions = null)
    {
        return services.AddRedisLeaderElection(
            options => options.ConnectionString = connectionString,
            configureLeaderElectionOptions);
    }

    /// <summary>
    /// Adds Redis leader election services to the dependency injection container with connection string and database.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="connectionString">The Redis connection string.</param>
    /// <param name="database">The Redis database number.</param>
    /// <param name="configureLeaderElectionOptions">An action to configure the leader election options.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddRedisLeaderElection(
        this IServiceCollection services,
        string connectionString,
        int database,
        Action<LeaderElectionOptions>? configureLeaderElectionOptions = null)
    {
        return services.AddRedisLeaderElection(
            options =>
            {
                options.ConnectionString = connectionString;
                options.Database = database;
            },
            configureLeaderElectionOptions);
    }

    // Keyed Leader Election Methods

    /// <summary>
    /// Adds a named (keyed) Redis leader election to the dependency injection container.
    /// Use this to take part in more than one election from the same application.
    /// Each named election gets its own provider, its own provider options and its own leader election options.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="name">
    /// The name of the election. Resolve the election with <c>[FromKeyedServices(name)]</c> <see cref="ILeaderElectionService"/>.
    /// The name is also the default <see cref="LeaderElectionOptions.ElectionGroup"/>.
    /// </param>
    /// <param name="configureOptions">An action to configure the Redis options of this election.</param>
    /// <param name="configureLeaderElectionOptions">An action to configure the leader election options of this election.</param>
    /// <returns>The service collection for chaining.</returns>
    /// <exception cref="InvalidOperationException">Thrown when an election with the same name is already registered.</exception>
    public static IServiceCollection AddKeyedRedisLeaderElection(
        this IServiceCollection services,
        string name,
        Action<RedisLeaderElectionOptions> configureOptions,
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
    /// Adds a named (keyed) Redis leader election to the dependency injection container with connection string.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="name">
    /// The name of the election. Resolve the election with <c>[FromKeyedServices(name)]</c> <see cref="ILeaderElectionService"/>.
    /// The name is also the default <see cref="LeaderElectionOptions.ElectionGroup"/>.
    /// </param>
    /// <param name="connectionString">The Redis connection string.</param>
    /// <param name="configureLeaderElectionOptions">An action to configure the leader election options of this election.</param>
    /// <returns>The service collection for chaining.</returns>
    /// <exception cref="InvalidOperationException">Thrown when an election with the same name is already registered.</exception>
    public static IServiceCollection AddKeyedRedisLeaderElection(
        this IServiceCollection services,
        string name,
        string connectionString,
        Action<LeaderElectionOptions>? configureLeaderElectionOptions = null)
    {
        return services.AddKeyedRedisLeaderElection(
            name,
            options => options.ConnectionString = connectionString,
            configureLeaderElectionOptions);
    }

    /// <summary>
    /// Adds a named (keyed) Redis leader election to the dependency injection container with connection string and database.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="name">
    /// The name of the election. Resolve the election with <c>[FromKeyedServices(name)]</c> <see cref="ILeaderElectionService"/>.
    /// The name is also the default <see cref="LeaderElectionOptions.ElectionGroup"/>.
    /// </param>
    /// <param name="connectionString">The Redis connection string.</param>
    /// <param name="database">The Redis database number.</param>
    /// <param name="configureLeaderElectionOptions">An action to configure the leader election options of this election.</param>
    /// <returns>The service collection for chaining.</returns>
    /// <exception cref="InvalidOperationException">Thrown when an election with the same name is already registered.</exception>
    public static IServiceCollection AddKeyedRedisLeaderElection(
        this IServiceCollection services,
        string name,
        string connectionString,
        int database,
        Action<LeaderElectionOptions>? configureLeaderElectionOptions = null)
    {
        return services.AddKeyedRedisLeaderElection(
            name,
            options =>
            {
                options.ConnectionString = connectionString;
                options.Database = database;
            },
            configureLeaderElectionOptions);
    }

    private static RedisLeaderElectionProvider CreateKeyedLeaderElectionProvider(IServiceProvider serviceProvider, string name)
    {
        RedisLeaderElectionOptions options = serviceProvider.GetRequiredService<IOptionsMonitor<RedisLeaderElectionOptions>>().Get(name);
        return ActivatorUtilities.CreateInstance<RedisLeaderElectionProvider>(serviceProvider, Options.Create(options));
    }

    // Semaphore Methods

    /// <summary>
    /// Adds Redis semaphore services to the dependency injection container.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configureOptions">An action to configure the Redis options.</param>
    /// <param name="configureSemaphoreOptions">An action to configure the semaphore options.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddRedisSemaphore(
        this IServiceCollection services,
        Action<RedisSemaphoreOptions> configureOptions,
        Action<SemaphoreOptions>? configureSemaphoreOptions = null)
    {
        services.Configure(configureOptions);

        if (configureSemaphoreOptions != null)
            services.Configure(configureSemaphoreOptions);

        return services.AddSemaphore<RedisSemaphoreProvider>();
    }

    /// <summary>
    /// Adds Redis semaphore services to the dependency injection container with connection string.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="connectionString">The Redis connection string.</param>
    /// <param name="configureSemaphoreOptions">An action to configure the semaphore options.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddRedisSemaphore(
        this IServiceCollection services,
        string connectionString,
        Action<SemaphoreOptions>? configureSemaphoreOptions = null)
    {
        return services.AddRedisSemaphore(
            options => options.ConnectionString = connectionString,
            configureSemaphoreOptions);
    }

    /// <summary>
    /// Adds Redis semaphore services to the dependency injection container with connection string and database.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="connectionString">The Redis connection string.</param>
    /// <param name="database">The Redis database number.</param>
    /// <param name="configureSemaphoreOptions">An action to configure the semaphore options.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddRedisSemaphore(
        this IServiceCollection services,
        string connectionString,
        int database,
        Action<SemaphoreOptions>? configureSemaphoreOptions = null)
    {
        return services.AddRedisSemaphore(
            options =>
            {
                options.ConnectionString = connectionString;
                options.Database = database;
            },
            configureSemaphoreOptions);
    }

    // Keyed Semaphore Methods

    /// <summary>
    /// Adds a named (keyed) Redis semaphore to the dependency injection container.
    /// Use this to have more than one semaphore in the same application.
    /// Each named semaphore gets its own provider, its own provider options and its own semaphore options.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="name">
    /// The name of the semaphore. Resolve the semaphore with <c>[FromKeyedServices(name)]</c> <see cref="ISemaphoreService"/>.
    /// The name is also the default <see cref="SemaphoreOptions.SemaphoreName"/>.
    /// </param>
    /// <param name="configureOptions">An action to configure the Redis options of this semaphore.</param>
    /// <param name="configureSemaphoreOptions">An action to configure the semaphore options of this semaphore.</param>
    /// <returns>The service collection for chaining.</returns>
    /// <exception cref="InvalidOperationException">Thrown when a semaphore with the same name is already registered.</exception>
    public static IServiceCollection AddKeyedRedisSemaphore(
        this IServiceCollection services,
        string name,
        Action<RedisSemaphoreOptions> configureOptions,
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
    /// Adds a named (keyed) Redis semaphore to the dependency injection container with connection string.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="name">
    /// The name of the semaphore. Resolve the semaphore with <c>[FromKeyedServices(name)]</c> <see cref="ISemaphoreService"/>.
    /// The name is also the default <see cref="SemaphoreOptions.SemaphoreName"/>.
    /// </param>
    /// <param name="connectionString">The Redis connection string.</param>
    /// <param name="configureSemaphoreOptions">An action to configure the semaphore options of this semaphore.</param>
    /// <returns>The service collection for chaining.</returns>
    /// <exception cref="InvalidOperationException">Thrown when a semaphore with the same name is already registered.</exception>
    public static IServiceCollection AddKeyedRedisSemaphore(
        this IServiceCollection services,
        string name,
        string connectionString,
        Action<SemaphoreOptions>? configureSemaphoreOptions = null)
    {
        return services.AddKeyedRedisSemaphore(
            name,
            options => options.ConnectionString = connectionString,
            configureSemaphoreOptions);
    }

    /// <summary>
    /// Adds a named (keyed) Redis semaphore to the dependency injection container with connection string and database.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="name">
    /// The name of the semaphore. Resolve the semaphore with <c>[FromKeyedServices(name)]</c> <see cref="ISemaphoreService"/>.
    /// The name is also the default <see cref="SemaphoreOptions.SemaphoreName"/>.
    /// </param>
    /// <param name="connectionString">The Redis connection string.</param>
    /// <param name="database">The Redis database number.</param>
    /// <param name="configureSemaphoreOptions">An action to configure the semaphore options of this semaphore.</param>
    /// <returns>The service collection for chaining.</returns>
    /// <exception cref="InvalidOperationException">Thrown when a semaphore with the same name is already registered.</exception>
    public static IServiceCollection AddKeyedRedisSemaphore(
        this IServiceCollection services,
        string name,
        string connectionString,
        int database,
        Action<SemaphoreOptions>? configureSemaphoreOptions = null)
    {
        return services.AddKeyedRedisSemaphore(
            name,
            options =>
            {
                options.ConnectionString = connectionString;
                options.Database = database;
            },
            configureSemaphoreOptions);
    }

    // Semaphore Factory Methods

    /// <summary>
    /// Adds a Redis semaphore factory to the dependency injection container: semaphores on keys that are known
    /// only at run time, for example a lock on <c>order:123</c>. The factory gets its own provider and its own
    /// provider options.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="name">
    /// The name of the factory. Resolve the factory with <c>[FromKeyedServices(name)]</c> <see cref="ISemaphoreFactory"/>.
    /// The name is also the namespace of its keys in the store: the key <c>123</c> of the factory <c>orders</c> is the
    /// semaphore <c>orders.123</c>.
    /// </param>
    /// <param name="configureOptions">An action to configure the Redis options of this factory.</param>
    /// <param name="configureFactoryOptions">An action to configure the options of this factory.</param>
    /// <returns>The service collection for chaining.</returns>
    /// <exception cref="InvalidOperationException">Thrown when a factory with the same name is already registered.</exception>
    public static IServiceCollection AddRedisSemaphoreFactory(
        this IServiceCollection services,
        string name,
        Action<RedisSemaphoreOptions> configureOptions,
        Action<SemaphoreFactoryOptions>? configureFactoryOptions = null)
    {
        return services.AddSemaphoreFactory<RedisSemaphoreProvider, RedisSemaphoreOptions>(name, configureOptions, configureFactoryOptions);
    }

    /// <summary>
    /// Adds a Redis semaphore factory to the dependency injection container: semaphores on keys that are known
    /// only at run time, for example a lock on <c>order:123</c>.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="name">
    /// The name of the factory. Resolve the factory with <c>[FromKeyedServices(name)]</c> <see cref="ISemaphoreFactory"/>.
    /// The name is also the namespace of its keys in the store: the key <c>123</c> of the factory <c>orders</c> is the
    /// semaphore <c>orders.123</c>.
    /// </param>
    /// <param name="connectionString">The Redis connection string.</param>
    /// <param name="configureFactoryOptions">An action to configure the options of this factory.</param>
    /// <returns>The service collection for chaining.</returns>
    /// <exception cref="InvalidOperationException">Thrown when a factory with the same name is already registered.</exception>
    public static IServiceCollection AddRedisSemaphoreFactory(
        this IServiceCollection services,
        string name,
        string connectionString,
        Action<SemaphoreFactoryOptions>? configureFactoryOptions = null)
    {
        return services.AddRedisSemaphoreFactory(
            name,
            options => options.ConnectionString = connectionString,
            configureFactoryOptions);
    }

    private static RedisSemaphoreProvider CreateKeyedSemaphoreProvider(IServiceProvider serviceProvider, string name)
    {
        RedisSemaphoreOptions options = serviceProvider.GetRequiredService<IOptionsMonitor<RedisSemaphoreOptions>>().Get(name);
        return ActivatorUtilities.CreateInstance<RedisSemaphoreProvider>(serviceProvider, Options.Create(options));
    }
}
