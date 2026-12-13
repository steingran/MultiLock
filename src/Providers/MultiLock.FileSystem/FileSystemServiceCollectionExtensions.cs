using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace MultiLock.FileSystem;

/// <summary>
/// Extension methods for configuring File System leader election and semaphore services.
/// </summary>
public static class FileSystemServiceCollectionExtensions
{
    // Leader Election Methods

    /// <summary>
    /// Adds File System leader election services to the dependency injection container.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configureOptions">An action to configure the file system options.</param>
    /// <param name="configureLeaderElectionOptions">An action to configure the leader election options.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddFileSystemLeaderElection(
        this IServiceCollection services,
        Action<FileSystemLeaderElectionOptions> configureOptions,
        Action<LeaderElectionOptions>? configureLeaderElectionOptions = null)
    {
        services.Configure(configureOptions);

        if (configureLeaderElectionOptions != null)
            services.Configure(configureLeaderElectionOptions);

        return services.AddLeaderElection<FileSystemLeaderElectionProvider>();
    }

    /// <summary>
    /// Adds File System leader election services to the dependency injection container with directory path.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="directoryPath">The directory path for leader election files.</param>
    /// <param name="configureLeaderElectionOptions">An action to configure the leader election options.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddFileSystemLeaderElection(
        this IServiceCollection services,
        string directoryPath,
        Action<LeaderElectionOptions>? configureLeaderElectionOptions = null)
    {
        return services.AddFileSystemLeaderElection(
            options => options.DirectoryPath = directoryPath,
            configureLeaderElectionOptions);
    }

    // Keyed Leader Election Methods

    /// <summary>
    /// Adds a named (keyed) file system leader election to the dependency injection container.
    /// Use this to take part in more than one election from the same application.
    /// Each named election gets its own provider, its own provider options and its own leader election options.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="name">
    /// The name of the election. Resolve the election with <c>[FromKeyedServices(name)]</c> <see cref="ILeaderElectionService"/>.
    /// The name is also the default <see cref="LeaderElectionOptions.ElectionGroup"/>.
    /// </param>
    /// <param name="configureOptions">An action to configure the file system options of this election.</param>
    /// <param name="configureLeaderElectionOptions">An action to configure the leader election options of this election.</param>
    /// <returns>The service collection for chaining.</returns>
    /// <exception cref="InvalidOperationException">Thrown when an election with the same name is already registered.</exception>
    public static IServiceCollection AddKeyedFileSystemLeaderElection(
        this IServiceCollection services,
        string name,
        Action<FileSystemLeaderElectionOptions> configureOptions,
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
    /// Adds a named (keyed) file system leader election to the dependency injection container with directory path.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="name">
    /// The name of the election. Resolve the election with <c>[FromKeyedServices(name)]</c> <see cref="ILeaderElectionService"/>.
    /// The name is also the default <see cref="LeaderElectionOptions.ElectionGroup"/>.
    /// </param>
    /// <param name="directoryPath">The directory path for leader election files.</param>
    /// <param name="configureLeaderElectionOptions">An action to configure the leader election options of this election.</param>
    /// <returns>The service collection for chaining.</returns>
    /// <exception cref="InvalidOperationException">Thrown when an election with the same name is already registered.</exception>
    public static IServiceCollection AddKeyedFileSystemLeaderElection(
        this IServiceCollection services,
        string name,
        string directoryPath,
        Action<LeaderElectionOptions>? configureLeaderElectionOptions = null)
    {
        return services.AddKeyedFileSystemLeaderElection(
            name,
            options => options.DirectoryPath = directoryPath,
            configureLeaderElectionOptions);
    }

    private static FileSystemLeaderElectionProvider CreateKeyedLeaderElectionProvider(IServiceProvider serviceProvider, string name)
    {
        FileSystemLeaderElectionOptions options = serviceProvider.GetRequiredService<IOptionsMonitor<FileSystemLeaderElectionOptions>>().Get(name);
        return ActivatorUtilities.CreateInstance<FileSystemLeaderElectionProvider>(serviceProvider, Options.Create(options));
    }

    // Semaphore Methods

    /// <summary>
    /// Adds File System semaphore services to the dependency injection container.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configureOptions">An action to configure the file system options.</param>
    /// <param name="configureSemaphoreOptions">An action to configure the semaphore options.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddFileSystemSemaphore(
        this IServiceCollection services,
        Action<FileSystemSemaphoreOptions> configureOptions,
        Action<SemaphoreOptions>? configureSemaphoreOptions = null)
    {
        services.Configure(configureOptions);

        if (configureSemaphoreOptions != null)
            services.Configure(configureSemaphoreOptions);

        return services.AddSemaphore<FileSystemSemaphoreProvider>();
    }

    /// <summary>
    /// Adds File System semaphore services to the dependency injection container with directory path.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="directoryPath">The directory path for semaphore files.</param>
    /// <param name="configureSemaphoreOptions">An action to configure the semaphore options.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddFileSystemSemaphore(
        this IServiceCollection services,
        string directoryPath,
        Action<SemaphoreOptions>? configureSemaphoreOptions = null)
    {
        return services.AddFileSystemSemaphore(
            options => options.DirectoryPath = directoryPath,
            configureSemaphoreOptions);
    }

    // Keyed Semaphore Methods

    /// <summary>
    /// Adds a named (keyed) File System semaphore to the dependency injection container.
    /// Use this to have more than one semaphore in the same application.
    /// Each named semaphore gets its own provider, its own provider options and its own semaphore options.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="name">
    /// The name of the semaphore. Resolve the semaphore with <c>[FromKeyedServices(name)]</c> <see cref="ISemaphoreService"/>.
    /// The name is also the default <see cref="SemaphoreOptions.SemaphoreName"/>.
    /// </param>
    /// <param name="configureOptions">An action to configure the File System options of this semaphore.</param>
    /// <param name="configureSemaphoreOptions">An action to configure the semaphore options of this semaphore.</param>
    /// <returns>The service collection for chaining.</returns>
    /// <exception cref="InvalidOperationException">Thrown when a semaphore with the same name is already registered.</exception>
    public static IServiceCollection AddKeyedFileSystemSemaphore(
        this IServiceCollection services,
        string name,
        Action<FileSystemSemaphoreOptions> configureOptions,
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
    /// Adds a named (keyed) File System semaphore to the dependency injection container with directory path.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="name">
    /// The name of the semaphore. Resolve the semaphore with <c>[FromKeyedServices(name)]</c> <see cref="ISemaphoreService"/>.
    /// The name is also the default <see cref="SemaphoreOptions.SemaphoreName"/>.
    /// </param>
    /// <param name="directoryPath">The directory path where the semaphore files are stored.</param>
    /// <param name="configureSemaphoreOptions">An action to configure the semaphore options of this semaphore.</param>
    /// <returns>The service collection for chaining.</returns>
    /// <exception cref="InvalidOperationException">Thrown when a semaphore with the same name is already registered.</exception>
    public static IServiceCollection AddKeyedFileSystemSemaphore(
        this IServiceCollection services,
        string name,
        string directoryPath,
        Action<SemaphoreOptions>? configureSemaphoreOptions = null)
    {
        return services.AddKeyedFileSystemSemaphore(
            name,
            options => options.DirectoryPath = directoryPath,
            configureSemaphoreOptions);
    }

    // Semaphore Factory Methods

    /// <summary>
    /// Adds a File System semaphore factory to the dependency injection container: semaphores on keys that are known
    /// only at run time, for example a lock on <c>order:123</c>. The factory gets its own provider and its own
    /// provider options.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="name">
    /// The name of the factory. Resolve the factory with <c>[FromKeyedServices(name)]</c> <see cref="ISemaphoreFactory"/>.
    /// The name is also the namespace of its keys in the store: the key <c>123</c> of the factory <c>orders</c> is the
    /// semaphore <c>orders.123</c>.
    /// </param>
    /// <param name="configureOptions">An action to configure the File System options of this factory.</param>
    /// <param name="configureFactoryOptions">An action to configure the options of this factory.</param>
    /// <returns>The service collection for chaining.</returns>
    /// <exception cref="InvalidOperationException">Thrown when a factory with the same name is already registered.</exception>
    public static IServiceCollection AddFileSystemSemaphoreFactory(
        this IServiceCollection services,
        string name,
        Action<FileSystemSemaphoreOptions> configureOptions,
        Action<SemaphoreFactoryOptions>? configureFactoryOptions = null)
    {
        return services.AddSemaphoreFactory<FileSystemSemaphoreProvider, FileSystemSemaphoreOptions>(name, configureOptions, configureFactoryOptions);
    }

    /// <summary>
    /// Adds a File System semaphore factory to the dependency injection container: semaphores on keys that are known
    /// only at run time, for example a lock on <c>order:123</c>.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="name">
    /// The name of the factory. Resolve the factory with <c>[FromKeyedServices(name)]</c> <see cref="ISemaphoreFactory"/>.
    /// The name is also the namespace of its keys in the store: the key <c>123</c> of the factory <c>orders</c> is the
    /// semaphore <c>orders.123</c>.
    /// </param>
    /// <param name="directoryPath">The directory that holds the semaphore files.</param>
    /// <param name="configureFactoryOptions">An action to configure the options of this factory.</param>
    /// <returns>The service collection for chaining.</returns>
    /// <exception cref="InvalidOperationException">Thrown when a factory with the same name is already registered.</exception>
    public static IServiceCollection AddFileSystemSemaphoreFactory(
        this IServiceCollection services,
        string name,
        string directoryPath,
        Action<SemaphoreFactoryOptions>? configureFactoryOptions = null)
    {
        return services.AddFileSystemSemaphoreFactory(
            name,
            options => options.DirectoryPath = directoryPath,
            configureFactoryOptions);
    }

    private static FileSystemSemaphoreProvider CreateKeyedSemaphoreProvider(IServiceProvider serviceProvider, string name)
    {
        FileSystemSemaphoreOptions options = serviceProvider.GetRequiredService<IOptionsMonitor<FileSystemSemaphoreOptions>>().Get(name);
        return ActivatorUtilities.CreateInstance<FileSystemSemaphoreProvider>(serviceProvider, Options.Create(options));
    }
}
