using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace MultiLock;

/// <summary>
/// Extension methods for configuring leader election services.
/// </summary>
public static class LeaderElectionServiceExtensions
{
    /// <summary>
    /// Adds leader election services to the dependency injection container.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configureOptions">An action to configure the leader election options.</param>
    /// <returns>The service collection for chaining.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="services"/> is null.</exception>
    /// <exception cref="InvalidOperationException">
    /// Thrown when an unkeyed leader election is already registered in <paramref name="services"/>.
    /// To take part in more than one election, use
    /// <see cref="AddKeyedLeaderElection(IServiceCollection, string, Func{IServiceProvider, ILeaderElectionProvider}, Action{LeaderElectionOptions}?)"/>.
    /// </exception>
    public static IServiceCollection AddLeaderElection(
        this IServiceCollection services,
        Action<LeaderElectionOptions>? configureOptions = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ThrowIfAlreadyRegistered(services, name: null);

        services.AddSingleton(new LeaderElectionRegistration(null));
        // One clock for every service and provider in the container, so that they agree on lease times.
        services.TryAddSingleton(TimeProvider.System);

        if (configureOptions != null)
        {
            services.Configure(configureOptions);
        }

        services.TryAddSingleton<ILeaderElectionService, LeaderElectionService>();
        services.AddHostedService<LeaderElectionService>(provider =>
            (LeaderElectionService)provider.GetRequiredService<ILeaderElectionService>());

        return services;
    }

    /// <summary>
    /// Adds leader election services with a specific provider to the dependency injection container.
    /// </summary>
    /// <typeparam name="TProvider">The type of the leader election provider.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <param name="configureOptions">An action to configure the leader election options.</param>
    /// <returns>The service collection for chaining.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="services"/> is null.</exception>
    /// <exception cref="InvalidOperationException">
    /// Thrown when an unkeyed leader election is already registered in <paramref name="services"/>.
    /// To take part in more than one election, use <see cref="AddKeyedLeaderElection{TProvider}"/>.
    /// </exception>
    public static IServiceCollection AddLeaderElection<TProvider>(
        this IServiceCollection services,
        Action<LeaderElectionOptions>? configureOptions = null)
        where TProvider : class, ILeaderElectionProvider
    {
        ArgumentNullException.ThrowIfNull(services);
        ThrowIfAlreadyRegistered(services, name: null);

        services.TryAddSingleton<ILeaderElectionProvider, TProvider>();
        return services.AddLeaderElection(configureOptions);
    }

    /// <summary>
    /// Adds leader election services with a provider factory to the dependency injection container.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="providerFactory">A factory function to create the provider.</param>
    /// <param name="configureOptions">An action to configure the leader election options.</param>
    /// <returns>The service collection for chaining.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="services"/> or <paramref name="providerFactory"/> is null.</exception>
    /// <exception cref="InvalidOperationException">
    /// Thrown when an unkeyed leader election is already registered in <paramref name="services"/>.
    /// To take part in more than one election, use
    /// <see cref="AddKeyedLeaderElection(IServiceCollection, string, Func{IServiceProvider, ILeaderElectionProvider}, Action{LeaderElectionOptions}?)"/>.
    /// </exception>
    public static IServiceCollection AddLeaderElection(
        this IServiceCollection services,
        Func<IServiceProvider, ILeaderElectionProvider> providerFactory,
        Action<LeaderElectionOptions>? configureOptions = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(providerFactory);
        ThrowIfAlreadyRegistered(services, name: null);

        services.TryAddSingleton(providerFactory);
        return services.AddLeaderElection(configureOptions);
    }

    /// <summary>
    /// Adds a named (keyed) leader election with a specific provider to the dependency injection container.
    /// Use this to take part in more than one election from the same application.
    /// </summary>
    /// <typeparam name="TProvider">The type of the leader election provider.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <param name="name">
    /// The name of the election. It is the service key of the registered <see cref="ILeaderElectionService"/>
    /// (resolve it with <c>[FromKeyedServices(name)]</c>) and the name of its <see cref="LeaderElectionOptions"/>.
    /// It is also the default <see cref="LeaderElectionOptions.ElectionGroup"/>.
    /// </param>
    /// <param name="configureOptions">An action to configure the leader election options of this election.</param>
    /// <returns>The service collection for chaining.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="services"/> or <paramref name="name"/> is null.</exception>
    /// <exception cref="ArgumentException">Thrown when <paramref name="name"/> is empty or whitespace.</exception>
    /// <exception cref="InvalidOperationException">Thrown when an election with the same name is already registered.</exception>
    /// <remarks>
    /// The election gets its own provider instance, its own <see cref="LeaderElectionOptions"/> and its own hosted service.
    /// Options configured for the unkeyed election do not apply to it.
    /// </remarks>
    public static IServiceCollection AddKeyedLeaderElection<TProvider>(
        this IServiceCollection services,
        string name,
        Action<LeaderElectionOptions>? configureOptions = null)
        where TProvider : class, ILeaderElectionProvider
    {
        return services.AddKeyedLeaderElection(
            name,
            serviceProvider => ActivatorUtilities.CreateInstance<TProvider>(serviceProvider),
            configureOptions);
    }

    /// <summary>
    /// Adds a named (keyed) leader election with a provider factory to the dependency injection container.
    /// Use this to take part in more than one election from the same application.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="name">
    /// The name of the election. It is the service key of the registered <see cref="ILeaderElectionService"/>
    /// (resolve it with <c>[FromKeyedServices(name)]</c>) and the name of its <see cref="LeaderElectionOptions"/>.
    /// It is also the default <see cref="LeaderElectionOptions.ElectionGroup"/>.
    /// </param>
    /// <param name="providerFactory">
    /// A factory function to create the provider for this election. It is called once, and the provider is not shared
    /// with other elections.
    /// </param>
    /// <param name="configureOptions">An action to configure the leader election options of this election.</param>
    /// <returns>The service collection for chaining.</returns>
    /// <exception cref="ArgumentNullException">
    /// Thrown when <paramref name="services"/>, <paramref name="name"/> or <paramref name="providerFactory"/> is null.
    /// </exception>
    /// <exception cref="ArgumentException">Thrown when <paramref name="name"/> is empty or whitespace.</exception>
    /// <exception cref="InvalidOperationException">Thrown when an election with the same name is already registered.</exception>
    /// <remarks>
    /// The election gets its own provider instance, its own <see cref="LeaderElectionOptions"/> and its own hosted service.
    /// Options configured for the unkeyed election do not apply to it.
    /// </remarks>
    public static IServiceCollection AddKeyedLeaderElection(
        this IServiceCollection services,
        string name,
        Func<IServiceProvider, ILeaderElectionProvider> providerFactory,
        Action<LeaderElectionOptions>? configureOptions = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(providerFactory);
        ThrowIfAlreadyRegistered(services, name);

        services.AddKeyedSingleton(name, new LeaderElectionRegistration(name));
        // One clock for every service and provider in the container, so that they agree on lease times.
        services.TryAddSingleton(TimeProvider.System);

        // The election group defaults to the name. This runs before the caller's action, so the caller can override it.
        services.AddOptions<LeaderElectionOptions>(name).Configure(options => options.ElectionGroup = name);
        if (configureOptions != null)
        {
            services.Configure(name, configureOptions);
        }

        services.AddKeyedSingleton<ILeaderElectionProvider>(name, (serviceProvider, _) => providerFactory(serviceProvider));
        services.AddKeyedSingleton<ILeaderElectionService>(name, (serviceProvider, _) => CreateKeyedService(serviceProvider, name));

        // Add the hosted service with a plain Add, not AddHostedService: AddHostedService uses TryAddEnumerable,
        // which keeps only one hosted service per implementation type, so it would drop all but one election.
        services.AddSingleton<IHostedService>(serviceProvider =>
            (LeaderElectionService)serviceProvider.GetRequiredKeyedService<ILeaderElectionService>(name));

        return services;
    }

    private static LeaderElectionService CreateKeyedService(IServiceProvider serviceProvider, string name)
    {
        ILeaderElectionProvider provider = serviceProvider.GetRequiredKeyedService<ILeaderElectionProvider>(name);
        LeaderElectionOptions options = serviceProvider.GetRequiredService<IOptionsMonitor<LeaderElectionOptions>>().Get(name);

        return ActivatorUtilities.CreateInstance<LeaderElectionService>(serviceProvider, provider, Options.Create(options));
    }

    private static void ThrowIfAlreadyRegistered(IServiceCollection services, string? name)
    {
        foreach (ServiceDescriptor descriptor in services)
        {
            if (descriptor.ServiceType != typeof(LeaderElectionRegistration))
                continue;

            if (name == null && !descriptor.IsKeyedService)
            {
                throw new InvalidOperationException(
                    "A leader election is already registered. Only one unkeyed leader election can be registered per service collection. " +
                    "To take part in more than one election, register each one with a unique name, for example " +
                    "services.AddKeyedLeaderElection<TProvider>(\"name\", ...) or a provider's AddKeyed...LeaderElection(\"name\", ...) method, " +
                    "and resolve it with [FromKeyedServices(\"name\")] ILeaderElectionService.");
            }

            if (name != null && descriptor.IsKeyedService && Equals(descriptor.ServiceKey, name))
            {
                throw new InvalidOperationException(
                    $"A leader election with the name '{name}' is already registered. Each keyed leader election must have a unique name.");
            }
        }
    }

    /// <summary>
    /// Marks that a leader election was registered, so a second registration with the same key fails instead of being ignored.
    /// </summary>
    internal sealed class LeaderElectionRegistration(string? name)
    {
        public string? Name { get; } = name;
    }
}
