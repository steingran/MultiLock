using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using MultiLock.InMemory;

namespace MultiLock.Tests;

/// <summary>
/// Provides common helper methods for unit tests.
/// </summary>
public static class TestHelpers
{
    /// <summary>
    /// Waits for a condition to be met within a specified timeout period.
    /// </summary>
    /// <param name="condition">The condition to check.</param>
    /// <param name="timeout">The maximum time to wait for the condition.</param>
    /// <param name="cancellationToken">A token to cancel the wait operation.</param>
    /// <param name="lockObject">Optional lock object for thread-safe condition checking.</param>
    /// <exception cref="TimeoutException">Thrown when the condition is not met within the timeout period.</exception>
    public static async Task WaitForConditionAsync(Func<bool> condition, TimeSpan timeout, CancellationToken cancellationToken, object? lockObject = null)
    {
        using var timeoutCts = new CancellationTokenSource(timeout);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);

        try
        {
            while (true)
            {
                bool conditionMet;
                if (lockObject != null)
                {
                    lock (lockObject)
                    {
                        conditionMet = condition();
                    }
                }
                else
                {
                    conditionMet = condition();
                }

                if (conditionMet)
                {
                    return;
                }

                await Task.Delay(TimeSpan.FromMilliseconds(10), linkedCts.Token);
            }
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"Condition was not met within the timeout period of {timeout.TotalSeconds} seconds.");
        }
    }

    /// <summary>
    /// Waits for an async condition to be met within a specified timeout period.
    /// </summary>
    /// <param name="condition">The async condition to check.</param>
    /// <param name="timeout">The maximum time to wait for the condition.</param>
    /// <param name="cancellationToken">A token to cancel the wait operation.</param>
    /// <exception cref="TimeoutException">Thrown when the condition is not met within the timeout period.</exception>
    public static async Task WaitForConditionAsync(Func<Task<bool>> condition, TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var timeoutCts = new CancellationTokenSource(timeout);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);

        try
        {
            while (true)
            {
                bool conditionMet = await condition();

                if (conditionMet)
                    return;

                await Task.Delay(TimeSpan.FromMilliseconds(10), linkedCts.Token);
            }
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"Condition was not met within the timeout period of {timeout.TotalSeconds} seconds.");
        }
    }

    /// <summary>
    /// Creates a ServiceProvider configured with a leader election service for testing.
    /// </summary>
    /// <param name="participantId">The participant ID for the leader election service.</param>
    /// <returns>A configured ServiceProvider.</returns>
    public static ServiceProvider CreateLeaderElectionService(string participantId)
    {
        var serviceCollection = new ServiceCollection();
        serviceCollection.AddLogging(builder => builder.AddConsole().SetMinimumLevel(LogLevel.Warning));
        serviceCollection.AddSingleton<ILeaderElectionProvider>(sp =>
            new InMemoryLeaderElectionProvider(sp.GetRequiredService<ILogger<InMemoryLeaderElectionProvider>>()));
        serviceCollection.Configure<LeaderElectionOptions>(options =>
        {
            options.ParticipantId = participantId;
            options.ElectionGroup = "test-group";
            options.HeartbeatInterval = TimeSpan.FromMilliseconds(100);
            options.ElectionInterval = TimeSpan.FromMilliseconds(50);
            options.AutoStart = true;
        });
        serviceCollection.AddSingleton<ILeaderElectionService, LeaderElectionService>();

        return serviceCollection.BuildServiceProvider();
    }

    /// <summary>
    /// How long a test waits for work that a move of a <see cref="FakeTimeProvider"/> has started. This is real
    /// time, but a passing test never waits this long: the work is already due.
    /// </summary>
    public static readonly TimeSpan FakeClockWaitTimeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Moves the fake clock on and waits until the lease loop has completed the tick that the move started.
    /// </summary>
    /// <param name="clock">The fake clock that the loop uses.</param>
    /// <param name="loop">The lease loop of a service.</param>
    /// <param name="by">How far to move the clock. It must reach the next tick of the loop.</param>
    /// <remarks>
    /// Call this only when no tick is in progress, for example after the call that started or restarted the
    /// loop has returned, or after an earlier call to this method. Moving the clock by several periods at once
    /// runs one tick: the loop combines missed ticks.
    /// </remarks>
    internal static async Task AdvanceAndWaitForTickAsync(this FakeTimeProvider clock, LeaseLoop loop, TimeSpan by)
    {
        long before = loop.CompletedTicks;
        clock.Advance(by);
        await loop.WaitForTicksAsync(before + 1).WaitAsync(FakeClockWaitTimeout);
    }

    /// <summary>
    /// Moves the fake clock on in steps of <paramref name="step"/> and waits for the tick of each step.
    /// </summary>
    /// <param name="clock">The fake clock that the loop uses.</param>
    /// <param name="loop">The lease loop of a service.</param>
    /// <param name="step">The period of the loop.</param>
    /// <param name="ticks">The number of ticks to run.</param>
    internal static async Task RunTicksAsync(this FakeTimeProvider clock, LeaseLoop loop, TimeSpan step, int ticks)
    {
        for (int i = 0; i < ticks; i++)
            await clock.AdvanceAndWaitForTickAsync(loop, step);
    }

    /// <summary>
    /// Creates an in-memory leader election provider and a service on the same fake clock, so that the service
    /// and the provider agree on when a lease expires.
    /// </summary>
    public static (LeaderElectionService Service, InMemoryLeaderElectionProvider Provider) CreateInMemoryLeaderElection(
        FakeTimeProvider clock,
        LeaderElectionOptions options)
    {
        var provider = new InMemoryLeaderElectionProvider(NullLogger<InMemoryLeaderElectionProvider>.Instance, clock);
        return (CreateLeaderElectionService(provider, options, clock), provider);
    }

    /// <summary>
    /// Creates a leader election service on the given clock. Give the provider the same clock.
    /// </summary>
    public static LeaderElectionService CreateLeaderElectionService(
        ILeaderElectionProvider provider,
        LeaderElectionOptions options,
        TimeProvider clock) =>
        new(provider, Options.Create(options), NullLogger<LeaderElectionService>.Instance, clock);

    /// <summary>
    /// Creates an in-memory semaphore provider and a service on the same fake clock, so that the service and
    /// the provider agree on when a slot expires.
    /// </summary>
    public static (SemaphoreService Service, InMemorySemaphoreProvider Provider) CreateInMemorySemaphore(
        FakeTimeProvider clock,
        SemaphoreOptions options)
    {
        var provider = new InMemorySemaphoreProvider(NullLogger<InMemorySemaphoreProvider>.Instance, clock);
        return (CreateSemaphoreService(provider, options, clock), provider);
    }

    /// <summary>
    /// Creates a semaphore service on the given clock. Give the provider the same clock.
    /// </summary>
    public static SemaphoreService CreateSemaphoreService(
        ISemaphoreProvider provider,
        SemaphoreOptions options,
        TimeProvider clock) =>
        new(provider, Options.Create(options), NullLogger<SemaphoreService>.Instance, clock);
}
