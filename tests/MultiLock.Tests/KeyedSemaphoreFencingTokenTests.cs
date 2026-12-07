using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using MultiLock.InMemory;
using Shouldly;
using Xunit;

namespace MultiLock.Tests;

/// <summary>
/// Tests that a keyed semaphore gives fencing tokens in the same way as the unkeyed semaphore.
/// </summary>
public class KeyedSemaphoreFencingTokenTests
{
    [Fact]
    public async Task KeyedSemaphore_WhenAcquired_ShouldGiveTheTokenOnScopeServiceAndStatus()
    {
        // Arrange
        using IHost host = BuildHost(services =>
            services.AddKeyedInMemorySemaphore("nightly-report", OnDemand));

        ISemaphoreService semaphore = host.Services.GetRequiredKeyedService<ISemaphoreService>("nightly-report");
        await host.StartAsync();

        semaphore.FencingToken.ShouldBeNull();

        // Act
        await using (SemaphoreAcquisition? scope = await semaphore.AcquireScopeAsync())
        {
            // Assert: the scope, the service and the status give the same token.
            scope.ShouldNotBeNull();
            scope.FencingToken.ShouldNotBeNull();
            semaphore.FencingToken.ShouldBe(scope.FencingToken);
            semaphore.CurrentStatus.FencingToken.ShouldBe(scope.FencingToken);
        }

        // Assert: no token while the service holds no slot.
        semaphore.FencingToken.ShouldBeNull();
        semaphore.CurrentStatus.FencingToken.ShouldBeNull();

        await host.StopAsync();
    }

    [Fact]
    public async Task TwoKeyedSemaphores_ShouldHaveIndependentTokenSequences()
    {
        // Arrange: two keyed semaphores on the same in-memory backend, the way two locks would
        // share a database.
        var backend = new InMemorySemaphoreProvider(NullLogger<InMemorySemaphoreProvider>.Instance);

        using IHost host = BuildHost(services =>
        {
            services.AddKeyedSemaphore("a", _ => backend, OnDemand);
            services.AddKeyedSemaphore("b", _ => backend, OnDemand);
        });

        ISemaphoreService lockA = host.Services.GetRequiredKeyedService<ISemaphoreService>("a");
        ISemaphoreService lockB = host.Services.GetRequiredKeyedService<ISemaphoreService>("b");
        await host.StartAsync();

        // Act: acquire "a" three times, then "b" one time, then "a" again.
        long firstA = await AcquireAndReleaseAsync(lockA);
        long secondA = await AcquireAndReleaseAsync(lockA);
        long thirdA = await AcquireAndReleaseAsync(lockA);
        long firstB = await AcquireAndReleaseAsync(lockB);
        long fourthA = await AcquireAndReleaseAsync(lockA);
        long secondB = await AcquireAndReleaseAsync(lockB);

        // Assert: the tokens of each semaphore increase.
        secondA.ShouldBeGreaterThan(firstA);
        thirdA.ShouldBeGreaterThan(secondA);
        fourthA.ShouldBeGreaterThan(thirdA);
        secondB.ShouldBeGreaterThan(firstB);

        // Assert: "b" has its own sequence. It starts where "a" started, and it does not continue
        // after the tokens of "a".
        firstB.ShouldBe(firstA);
        secondB.ShouldBe(secondA);

        await host.StopAsync();
    }

    private static async Task<long> AcquireAndReleaseAsync(ISemaphoreService semaphore)
    {
        await using SemaphoreAcquisition? scope = await semaphore.AcquireScopeAsync();

        scope.ShouldNotBeNull();
        scope.FencingToken.ShouldNotBeNull();
        return scope.FencingToken.Value;
    }

    private static void OnDemand(SemaphoreOptions options)
    {
        options.AutoStart = false;
    }

    private static IHost BuildHost(Action<IServiceCollection> configureServices)
    {
        return new HostBuilder()
            .ConfigureLogging(logging => logging.SetMinimumLevel(LogLevel.Warning))
            .ConfigureServices(configureServices)
            .Build();
    }
}
