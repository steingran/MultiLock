using Microsoft.Extensions.DependencyInjection;

namespace MultiLock.InMemory;

/// <summary>
/// Extension methods for configuring In-Memory leader election and semaphore services.
/// </summary>
public static class InMemoryServiceCollectionExtensions
{
    /// <summary>
    /// Adds In-Memory leader election services to the dependency injection container.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configureOptions">An action to configure the leader election options.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddInMemoryLeaderElection(
        this IServiceCollection services,
        Action<LeaderElectionOptions>? configureOptions = null)
    {
        return services.AddLeaderElection<InMemoryLeaderElectionProvider>(configureOptions);
    }

    /// <summary>
    /// Adds a named (keyed) In-Memory leader election to the dependency injection container.
    /// Use this to take part in more than one election from the same application.
    /// Each named election gets its own provider instance and its own leader election options.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="name">
    /// The name of the election. Resolve the election with <c>[FromKeyedServices(name)]</c> <see cref="ILeaderElectionService"/>.
    /// The name is also the default <see cref="LeaderElectionOptions.ElectionGroup"/>.
    /// </param>
    /// <param name="configureOptions">An action to configure the leader election options of this election.</param>
    /// <returns>The service collection for chaining.</returns>
    /// <exception cref="InvalidOperationException">Thrown when an election with the same name is already registered.</exception>
    public static IServiceCollection AddKeyedInMemoryLeaderElection(
        this IServiceCollection services,
        string name,
        Action<LeaderElectionOptions>? configureOptions = null)
    {
        return services.AddKeyedLeaderElection<InMemoryLeaderElectionProvider>(name, configureOptions);
    }

    /// <summary>
    /// Adds In-Memory semaphore services to the dependency injection container.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configureOptions">An action to configure the semaphore options.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddInMemorySemaphore(
        this IServiceCollection services,
        Action<SemaphoreOptions>? configureOptions = null)
    {
        return services.AddSemaphore<InMemorySemaphoreProvider>(configureOptions);
    }

    /// <summary>
    /// Adds a named (keyed) In-Memory semaphore to the dependency injection container.
    /// Use this to have more than one semaphore in the same application.
    /// Each named semaphore gets its own provider instance and its own semaphore options.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="name">
    /// The name of the semaphore. Resolve the semaphore with <c>[FromKeyedServices(name)]</c> <see cref="ISemaphoreService"/>.
    /// The name is also the default <see cref="SemaphoreOptions.SemaphoreName"/>.
    /// </param>
    /// <param name="configureOptions">An action to configure the semaphore options of this semaphore.</param>
    /// <returns>The service collection for chaining.</returns>
    /// <exception cref="InvalidOperationException">Thrown when a semaphore with the same name is already registered.</exception>
    public static IServiceCollection AddKeyedInMemorySemaphore(
        this IServiceCollection services,
        string name,
        Action<SemaphoreOptions>? configureOptions = null)
    {
        return services.AddKeyedSemaphore<InMemorySemaphoreProvider>(name, configureOptions);
    }

    /// <summary>
    /// Adds an In-Memory semaphore factory to the dependency injection container: semaphores on keys that are
    /// known only at run time, for example a lock on <c>order:123</c>. For tests and for one process only.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="name">
    /// The name of the factory. Resolve the factory with <c>[FromKeyedServices(name)]</c> <see cref="ISemaphoreFactory"/>.
    /// The name is also the namespace of its keys in the store: the key <c>123</c> of the factory <c>orders</c> is the
    /// semaphore <c>orders.123</c>.
    /// </param>
    /// <param name="configureOptions">An action to configure the options of this factory.</param>
    /// <returns>The service collection for chaining.</returns>
    /// <exception cref="InvalidOperationException">Thrown when a factory with the same name is already registered.</exception>
    public static IServiceCollection AddInMemorySemaphoreFactory(
        this IServiceCollection services,
        string name,
        Action<SemaphoreFactoryOptions>? configureOptions = null)
    {
        return services.AddSemaphoreFactory<InMemorySemaphoreProvider>(name, configureOptions);
    }
}
