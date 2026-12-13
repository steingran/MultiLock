using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace MultiLock.SqlServer;

/// <summary>
/// Extension methods for configuring SQL Server leader election and semaphore services.
/// </summary>
public static class SqlServerServiceCollectionExtensions
{
    // Leader Election Methods
    /// <summary>
    /// Adds SQL Server leader election services to the dependency injection container.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configureOptions">An action to configure the SQL Server options.</param>
    /// <param name="configureLeaderElectionOptions">An action to configure the leader election options.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddSqlServerLeaderElection(
        this IServiceCollection services,
        Action<SqlServerLeaderElectionOptions> configureOptions,
        Action<LeaderElectionOptions>? configureLeaderElectionOptions = null)
    {
        services.Configure(configureOptions);

        if (configureLeaderElectionOptions != null)
        {
            services.Configure(configureLeaderElectionOptions);
        }

        return services.AddLeaderElection<SqlServerLeaderElectionProvider>();
    }

    /// <summary>
    /// Adds SQL Server leader election services to the dependency injection container with connection string.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="connectionString">The SQL Server connection string.</param>
    /// <param name="configureLeaderElectionOptions">An action to configure the leader election options.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddSqlServerLeaderElection(
        this IServiceCollection services,
        string connectionString,
        Action<LeaderElectionOptions>? configureLeaderElectionOptions = null)
    {
        return services.AddSqlServerLeaderElection(
            options => options.ConnectionString = connectionString,
            configureLeaderElectionOptions);
    }

    // Keyed Leader Election Methods

    /// <summary>
    /// Adds a named (keyed) SQL Server leader election to the dependency injection container.
    /// Use this to take part in more than one election from the same application.
    /// Each named election gets its own provider, its own provider options and its own leader election options.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="name">
    /// The name of the election. Resolve the election with <c>[FromKeyedServices(name)]</c> <see cref="ILeaderElectionService"/>.
    /// The name is also the default <see cref="LeaderElectionOptions.ElectionGroup"/>.
    /// </param>
    /// <param name="configureOptions">An action to configure the SQL Server options of this election.</param>
    /// <param name="configureLeaderElectionOptions">An action to configure the leader election options of this election.</param>
    /// <returns>The service collection for chaining.</returns>
    /// <exception cref="InvalidOperationException">Thrown when an election with the same name is already registered.</exception>
    public static IServiceCollection AddKeyedSqlServerLeaderElection(
        this IServiceCollection services,
        string name,
        Action<SqlServerLeaderElectionOptions> configureOptions,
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
    /// Adds a named (keyed) SQL Server leader election to the dependency injection container with connection string.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="name">
    /// The name of the election. Resolve the election with <c>[FromKeyedServices(name)]</c> <see cref="ILeaderElectionService"/>.
    /// The name is also the default <see cref="LeaderElectionOptions.ElectionGroup"/>.
    /// </param>
    /// <param name="connectionString">The SQL Server connection string.</param>
    /// <param name="configureLeaderElectionOptions">An action to configure the leader election options of this election.</param>
    /// <returns>The service collection for chaining.</returns>
    /// <exception cref="InvalidOperationException">Thrown when an election with the same name is already registered.</exception>
    public static IServiceCollection AddKeyedSqlServerLeaderElection(
        this IServiceCollection services,
        string name,
        string connectionString,
        Action<LeaderElectionOptions>? configureLeaderElectionOptions = null)
    {
        return services.AddKeyedSqlServerLeaderElection(
            name,
            options => options.ConnectionString = connectionString,
            configureLeaderElectionOptions);
    }

    private static SqlServerLeaderElectionProvider CreateKeyedLeaderElectionProvider(IServiceProvider serviceProvider, string name)
    {
        SqlServerLeaderElectionOptions options = serviceProvider.GetRequiredService<IOptionsMonitor<SqlServerLeaderElectionOptions>>().Get(name);
        return ActivatorUtilities.CreateInstance<SqlServerLeaderElectionProvider>(serviceProvider, Options.Create(options));
    }

    // Semaphore Methods

    /// <summary>
    /// Adds SQL Server semaphore services to the dependency injection container.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configureOptions">An action to configure the SQL Server options.</param>
    /// <param name="configureSemaphoreOptions">An action to configure the semaphore options.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddSqlServerSemaphore(
        this IServiceCollection services,
        Action<SqlServerSemaphoreOptions> configureOptions,
        Action<SemaphoreOptions>? configureSemaphoreOptions = null)
    {
        services.Configure(configureOptions);

        if (configureSemaphoreOptions != null)
            services.Configure(configureSemaphoreOptions);

        return services.AddSemaphore<SqlServerSemaphoreProvider>();
    }

    /// <summary>
    /// Adds SQL Server semaphore services to the dependency injection container with connection string.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="connectionString">The SQL Server connection string.</param>
    /// <param name="configureSemaphoreOptions">An action to configure the semaphore options.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddSqlServerSemaphore(
        this IServiceCollection services,
        string connectionString,
        Action<SemaphoreOptions>? configureSemaphoreOptions = null)
    {
        return services.AddSqlServerSemaphore(
            options => options.ConnectionString = connectionString,
            configureSemaphoreOptions);
    }

    // Keyed Semaphore Methods

    /// <summary>
    /// Adds a named (keyed) SQL Server semaphore to the dependency injection container.
    /// Use this to have more than one semaphore in the same application.
    /// Each named semaphore gets its own provider, its own provider options and its own semaphore options.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="name">
    /// The name of the semaphore. Resolve the semaphore with <c>[FromKeyedServices(name)]</c> <see cref="ISemaphoreService"/>.
    /// The name is also the default <see cref="SemaphoreOptions.SemaphoreName"/>.
    /// </param>
    /// <param name="configureOptions">An action to configure the SQL Server options of this semaphore.</param>
    /// <param name="configureSemaphoreOptions">An action to configure the semaphore options of this semaphore.</param>
    /// <returns>The service collection for chaining.</returns>
    /// <exception cref="InvalidOperationException">Thrown when a semaphore with the same name is already registered.</exception>
    public static IServiceCollection AddKeyedSqlServerSemaphore(
        this IServiceCollection services,
        string name,
        Action<SqlServerSemaphoreOptions> configureOptions,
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
    /// Adds a named (keyed) SQL Server semaphore to the dependency injection container with connection string.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="name">
    /// The name of the semaphore. Resolve the semaphore with <c>[FromKeyedServices(name)]</c> <see cref="ISemaphoreService"/>.
    /// The name is also the default <see cref="SemaphoreOptions.SemaphoreName"/>.
    /// </param>
    /// <param name="connectionString">The SQL Server connection string.</param>
    /// <param name="configureSemaphoreOptions">An action to configure the semaphore options of this semaphore.</param>
    /// <returns>The service collection for chaining.</returns>
    /// <exception cref="InvalidOperationException">Thrown when a semaphore with the same name is already registered.</exception>
    public static IServiceCollection AddKeyedSqlServerSemaphore(
        this IServiceCollection services,
        string name,
        string connectionString,
        Action<SemaphoreOptions>? configureSemaphoreOptions = null)
    {
        return services.AddKeyedSqlServerSemaphore(
            name,
            options => options.ConnectionString = connectionString,
            configureSemaphoreOptions);
    }

    // Semaphore Factory Methods

    /// <summary>
    /// Adds a SQL Server semaphore factory to the dependency injection container: semaphores on keys that are known
    /// only at run time, for example a lock on <c>order:123</c>. The factory gets its own provider and its own
    /// provider options.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="name">
    /// The name of the factory. Resolve the factory with <c>[FromKeyedServices(name)]</c> <see cref="ISemaphoreFactory"/>.
    /// The name is also the namespace of its keys in the store: the key <c>123</c> of the factory <c>orders</c> is the
    /// semaphore <c>orders.123</c>.
    /// </param>
    /// <param name="configureOptions">An action to configure the SQL Server options of this factory.</param>
    /// <param name="configureFactoryOptions">An action to configure the options of this factory.</param>
    /// <returns>The service collection for chaining.</returns>
    /// <exception cref="InvalidOperationException">Thrown when a factory with the same name is already registered.</exception>
    public static IServiceCollection AddSqlServerSemaphoreFactory(
        this IServiceCollection services,
        string name,
        Action<SqlServerSemaphoreOptions> configureOptions,
        Action<SemaphoreFactoryOptions>? configureFactoryOptions = null)
    {
        return services.AddSemaphoreFactory<SqlServerSemaphoreProvider, SqlServerSemaphoreOptions>(name, configureOptions, configureFactoryOptions);
    }

    /// <summary>
    /// Adds a SQL Server semaphore factory to the dependency injection container: semaphores on keys that are known
    /// only at run time, for example a lock on <c>order:123</c>.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="name">
    /// The name of the factory. Resolve the factory with <c>[FromKeyedServices(name)]</c> <see cref="ISemaphoreFactory"/>.
    /// The name is also the namespace of its keys in the store: the key <c>123</c> of the factory <c>orders</c> is the
    /// semaphore <c>orders.123</c>.
    /// </param>
    /// <param name="connectionString">The SQL Server connection string.</param>
    /// <param name="configureFactoryOptions">An action to configure the options of this factory.</param>
    /// <returns>The service collection for chaining.</returns>
    /// <exception cref="InvalidOperationException">Thrown when a factory with the same name is already registered.</exception>
    public static IServiceCollection AddSqlServerSemaphoreFactory(
        this IServiceCollection services,
        string name,
        string connectionString,
        Action<SemaphoreFactoryOptions>? configureFactoryOptions = null)
    {
        return services.AddSqlServerSemaphoreFactory(
            name,
            options => options.ConnectionString = connectionString,
            configureFactoryOptions);
    }

    private static SqlServerSemaphoreProvider CreateKeyedSemaphoreProvider(IServiceProvider serviceProvider, string name)
    {
        SqlServerSemaphoreOptions options = serviceProvider.GetRequiredService<IOptionsMonitor<SqlServerSemaphoreOptions>>().Get(name);
        return ActivatorUtilities.CreateInstance<SqlServerSemaphoreProvider>(serviceProvider, Options.Create(options));
    }
}
