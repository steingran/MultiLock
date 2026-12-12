using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MultiLock.Extensions;
using Microsoft.Extensions.Time.Testing;
using MultiLock.InMemory;
using Shouldly;
using System.Threading.Channels;
using Xunit;

namespace MultiLock.Tests;

/// <summary>
/// Tests for the AsyncEnumerable extension methods for leadership events.
/// </summary>
public class LeadershipExtensionMethodsTests
{
    [Fact]
    public async Task Where_ShouldFilterEvents()
    {
        // Arrange
        ServiceProvider services = TestHelpers.CreateLeaderElectionService("test-participant");
        var service = (LeaderElectionService)services.GetRequiredService<ILeaderElectionService>();
        var events = new List<LeadershipChangedEventArgs>();
        object eventsLock = new();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var subscriberRegistered = new TaskCompletionSource();

        // Act - Start listening BEFORE starting service
        CancellationToken cancellationToken = cts.Token;
        var eventTask = Task.Run(async () =>
        {
            await foreach (LeadershipChangedEventArgs e in service.GetLeadershipChangesAsyncCore(cancellationToken, subscriberRegistered)
                .Where(e => e.BecameLeader, cancellationToken))
            {
                lock (eventsLock)
                {
                    events.Add(e);
                }
                if (events.Count >= 1)
                    break;
            }
        }, cancellationToken);

        // Wait for the subscriber to be registered (no race condition)
        await subscriberRegistered.Task;

        await service.StartAsync(cts.Token);
        await service.WaitForLeadershipAsync(cts.Token);
        await TestHelpers.WaitForConditionAsync(() => events.Count >= 1, TimeSpan.FromSeconds(5), cts.Token, eventsLock);

        // Cleanup - Cancel and wait for event task to complete before asserting
        await cts.CancelAsync();
        try { await eventTask; } catch (OperationCanceledException) { /* Expected during test cleanup; safe to ignore. */ }

        // Assert - Take snapshot of events while holding lock to ensure thread-safety
        LeadershipChangedEventArgs[] eventSnapshot;
        lock (eventsLock)
        {
            eventSnapshot = events.ToArray();
        }
        eventSnapshot.ShouldHaveSingleItem();
        eventSnapshot.ShouldAllBe(e => e.BecameLeader);

        // ReSharper disable once MethodSupportsCancellation
        await service.StopAsync();
        await services.DisposeAsync();
    }

    [Fact]
    public async Task Select_ShouldTransformEvents()
    {
        // Arrange
        ServiceProvider services = TestHelpers.CreateLeaderElectionService("test-participant");
        var service = (LeaderElectionService)services.GetRequiredService<ILeaderElectionService>();
        var participantIds = new List<string>();
        object participantIdsLock = new();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var subscriberRegistered = new TaskCompletionSource();

        // Act - Start listening BEFORE starting service
        CancellationToken cancellationToken = cts.Token;
        var eventTask = Task.Run(async () =>
        {
            await foreach (string participantId in service.GetLeadershipChangesAsyncCore(cancellationToken, subscriberRegistered)
                .Select(e => e.CurrentStatus.CurrentLeader?.LeaderId ?? "none", cancellationToken))
            {
                lock (participantIdsLock)
                {
                    participantIds.Add(participantId);
                }
                if (participantIds.Count >= 2)
                    break;
            }
        }, cancellationToken);

        // Wait for the subscriber to be registered (no race condition)
        await subscriberRegistered.Task;

        await service.StartAsync(cts.Token);
        await service.WaitForLeadershipAsync(cts.Token);
        await service.StopAsync(cts.Token);
        await TestHelpers.WaitForConditionAsync(() => participantIds.Count >= 2, TimeSpan.FromSeconds(5), cts.Token, participantIdsLock);

        // Assert
        participantIds.ShouldContain("test-participant");

        // Cleanup
        await cts.CancelAsync();
        try { await eventTask; } catch (OperationCanceledException) { }
        await services.DisposeAsync();
    }

    [Fact]
    public async Task Take_ShouldLimitNumberOfEvents()
    {
        // Arrange
        ServiceProvider services = TestHelpers.CreateLeaderElectionService("test-participant");
        var service = (LeaderElectionService)services.GetRequiredService<ILeaderElectionService>();
        var events = new List<LeadershipChangedEventArgs>();
        object eventsLock = new();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var subscriberRegistered = new TaskCompletionSource();

        // Act - Start listening BEFORE starting service
        CancellationToken cancellationToken = cts.Token;
        var eventTask = Task.Run(async () =>
        {
            await foreach (LeadershipChangedEventArgs e in service.GetLeadershipChangesAsyncCore(cancellationToken, subscriberRegistered).Take(2, cancellationToken))
            {
                lock (eventsLock)
                {
                    events.Add(e);
                }
            }
        }, cancellationToken);

        // Wait for the subscriber to be registered (no race condition)
        await subscriberRegistered.Task;

        await service.StartAsync(cts.Token);
        await service.WaitForLeadershipAsync(cts.Token);
        await service.StopAsync(cts.Token);
        await TestHelpers.WaitForConditionAsync(() => events.Count >= 2, TimeSpan.FromSeconds(5), cts.Token, eventsLock);

        // Cleanup - Cancel and wait for event task to complete before asserting
        await cts.CancelAsync();
        try { await eventTask; } catch (OperationCanceledException) { /* Expected during test cleanup; safe to ignore. */ }

        // Assert - Take snapshot of events while holding lock to ensure thread-safety
        LeadershipChangedEventArgs[] eventSnapshot;
        lock (eventsLock)
        {
            eventSnapshot = events.ToArray();
        }
        eventSnapshot.Length.ShouldBe(2);

        await services.DisposeAsync();
    }

    [Fact]
    public async Task Skip_ShouldSkipEvents()
    {
        // Arrange
        ServiceProvider services = TestHelpers.CreateLeaderElectionService("test-participant");
        var service = (LeaderElectionService)services.GetRequiredService<ILeaderElectionService>();
        var events = new List<LeadershipChangedEventArgs>();
        object eventsLock = new();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var subscriberRegistered = new TaskCompletionSource();

        // Act - Start listening BEFORE starting service
        CancellationToken cancellationToken = cts.Token;
        var eventTask = Task.Run(async () =>
        {
            await foreach (LeadershipChangedEventArgs e in service.GetLeadershipChangesAsyncCore(cancellationToken, subscriberRegistered)
                               .Skip(1, cancellationToken).Take(1, cancellationToken))
            {
                lock (eventsLock)
                {
                    events.Add(e);
                }
            }
        }, cancellationToken);

        // Wait for the subscriber to be registered (no race condition)
        await subscriberRegistered.Task;

        await service.StartAsync(cts.Token);
        await service.WaitForLeadershipAsync(cts.Token);
        await service.StopAsync(cts.Token);
        await TestHelpers.WaitForConditionAsync(() => events.Count >= 1, TimeSpan.FromSeconds(5), cts.Token, eventsLock);

        // Cleanup - Cancel and wait for event task to complete before asserting
        await cts.CancelAsync();
        try { await eventTask; } catch (OperationCanceledException) { /* Expected during test cleanup; safe to ignore. */ }

        // Assert - Take snapshot of events while holding lock to ensure thread-safety
        LeadershipChangedEventArgs[] eventSnapshot;
        lock (eventsLock)
        {
            eventSnapshot = events.ToArray();
        }
        eventSnapshot.ShouldHaveSingleItem();
        eventSnapshot.First().LostLeadership.ShouldBeTrue();

        await services.DisposeAsync();
    }

    [Fact]
    public async Task DistinctUntilChanged_ShouldFilterConsecutiveDuplicates()
    {
        // Arrange
        ServiceProvider services = TestHelpers.CreateLeaderElectionService("test-participant");
        var service = (LeaderElectionService)services.GetRequiredService<ILeaderElectionService>();
        var events = new List<LeadershipChangedEventArgs>();
        object eventsLock = new();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var subscriberRegistered = new TaskCompletionSource();

        // Act - Start listening BEFORE starting service
        CancellationToken cancellationToken = cts.Token;
        var eventTask = Task.Run(async () =>
        {
            await foreach (LeadershipChangedEventArgs e in service.GetLeadershipChangesAsyncCore(cancellationToken, subscriberRegistered)
                .DistinctUntilChanged(cancellationToken))
            {
                lock (eventsLock)
                {
                    events.Add(e);
                }
            }
        }, cancellationToken);

        // Wait for the subscriber to be registered. The subscription is only registered when the
        // consumer first calls MoveNextAsync, and events broadcast before that are not delivered to it.
        // A fixed delay is not enough: on a busy machine the consumer task can start after StartAsync
        // has already broadcast the "became leader" event, and the test then times out waiting for it.
        await subscriberRegistered.Task.WaitAsync(cancellationToken);

        await service.StartAsync(cancellationToken);
        await service.WaitForLeadershipAsync(cancellationToken);

        // Wait for the first event (gained leadership)
        await TestHelpers.WaitForConditionAsync(() => events.Count >= 1, TimeSpan.FromSeconds(3), cancellationToken, eventsLock);

        await service.StopAsync(cancellationToken);

        // Wait for the second event (lost leadership)
        await TestHelpers.WaitForConditionAsync(() => events.Count >= 2, TimeSpan.FromSeconds(3), cancellationToken, eventsLock);

        // Cleanup - Cancel and wait for event task to complete before asserting
        await cts.CancelAsync();
        try { await eventTask; } catch (OperationCanceledException) { /* Expected during test cleanup; safe to ignore. */ }

        // Assert - Take snapshot of events while holding lock to ensure thread-safety
        LeadershipChangedEventArgs[] eventSnapshot;
        lock (eventsLock)
        {
            eventSnapshot = events.ToArray();
        }
        eventSnapshot.Length.ShouldBeGreaterThanOrEqualTo(2);
        eventSnapshot[0].BecameLeader.ShouldBeTrue();
        eventSnapshot[1].LostLeadership.ShouldBeTrue();

        await services.DisposeAsync();
    }

    [Fact]
    public async Task ForEachAsync_ShouldExecuteActionForEachEvent()
    {
        // Arrange
        ServiceProvider services = TestHelpers.CreateLeaderElectionService("test-participant");
        var service = (LeaderElectionService)services.GetRequiredService<ILeaderElectionService>();
        int eventCount = 0;
        object eventCountLock = new();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var subscriberRegistered = new TaskCompletionSource();

        // Act - Start listening BEFORE starting service
        CancellationToken cancellationToken = cts.Token;
        var eventTask = Task.Run(async () =>
        {
            await service.GetLeadershipChangesAsyncCore(cancellationToken, subscriberRegistered)
                .Take(2, cancellationToken)
                .ForEachAsync(_ =>
                {
                    lock (eventCountLock)
                    {
                        eventCount++;
                    }
                }, cancellationToken);
        }, cancellationToken);

        // Wait for the subscriber to be registered (no race condition)
        await subscriberRegistered.Task;

        await service.StartAsync(cts.Token);
        await service.WaitForLeadershipAsync(cts.Token);
        await service.StopAsync(cts.Token);
        await TestHelpers.WaitForConditionAsync(() => eventCount >= 2, TimeSpan.FromSeconds(5), cts.Token, eventCountLock);

        // Assert
        eventCount.ShouldBe(2);

        // Cleanup
        await cts.CancelAsync();
        try { await eventTask; } catch (OperationCanceledException) { }
        await services.DisposeAsync();
    }

    [Fact]
    public async Task ForEachAsync_WithAsyncAction_ShouldExecuteAsyncActionForEachEvent()
    {
        // Arrange
        ServiceProvider services = TestHelpers.CreateLeaderElectionService("test-participant");
        var service = (LeaderElectionService)services.GetRequiredService<ILeaderElectionService>();
        int eventCount = 0;
        object eventCountLock = new();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var subscriberRegistered = new TaskCompletionSource();

        // Act - Start listening BEFORE starting service
        CancellationToken cancellationToken = cts.Token;
        var eventTask = Task.Run(async () =>
        {
            await service.GetLeadershipChangesAsyncCore(cancellationToken, subscriberRegistered)
                .Take(2, cancellationToken)
                .ForEachAsync(async _ =>
                {
                    await Task.Delay(10, cancellationToken);
                    lock (eventCountLock)
                    {
                        eventCount++;
                    }
                }, cancellationToken);
        }, cancellationToken);

        // Wait for the subscriber to be registered (no race condition)
        await subscriberRegistered.Task;

        await service.StartAsync(cts.Token);
        await service.WaitForLeadershipAsync(cts.Token);
        await service.StopAsync(cts.Token);
        await TestHelpers.WaitForConditionAsync(() => eventCount >= 2, TimeSpan.FromSeconds(5), cts.Token, eventCountLock);

        // Assert
        eventCount.ShouldBe(2);

        // Cleanup
        await cts.CancelAsync();
        try { await eventTask; } catch (OperationCanceledException) { }
        await services.DisposeAsync();
    }

    [Fact]
    public async Task BufferByCount_ShouldGroupEventsByCount()
    {
        // Arrange
        ServiceProvider services = TestHelpers.CreateLeaderElectionService("test-participant");
        var service = (LeaderElectionService)services.GetRequiredService<ILeaderElectionService>();
        var buffers = new List<IReadOnlyList<LeadershipChangedEventArgs>>();
        object buffersLock = new();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var subscriberRegistered = new TaskCompletionSource();

        // Act - Start listening BEFORE starting service
        CancellationToken cancellationToken = cts.Token;
        var eventTask = Task.Run(async () =>
        {
            await foreach (IReadOnlyList<LeadershipChangedEventArgs> buffer in service
                               .GetLeadershipChangesAsyncCore(cancellationToken, subscriberRegistered).Buffer(2, cancellationToken))
            {
                lock (buffersLock)
                {
                    buffers.Add(buffer);
                }
                if (buffers.Count >= 1)
                    break;
            }
        }, cancellationToken);

        // Wait for the subscriber to be registered (no race condition)
        await subscriberRegistered.Task;

        await service.StartAsync(cts.Token);
        await service.WaitForLeadershipAsync(cts.Token);
        await service.StopAsync(cts.Token);
        await TestHelpers.WaitForConditionAsync(() => buffers.Count >= 1, TimeSpan.FromSeconds(5), cts.Token, buffersLock);

        // Assert
        buffers.ShouldHaveSingleItem();
        buffers.First().Count.ShouldBe(2);

        // Cleanup
        await cts.CancelAsync();
        try { await eventTask; } catch (OperationCanceledException) { }
        await services.DisposeAsync();
    }

    [Fact]
    public async Task TakeUntilLeader_ShouldStopWhenBecomingLeader()
    {
        // Arrange
        ServiceProvider services = TestHelpers.CreateLeaderElectionService("test-participant");
        var service = (LeaderElectionService)services.GetRequiredService<ILeaderElectionService>();
        var events = new List<LeadershipChangedEventArgs>();
        object eventsLock = new();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var subscriberRegistered = new TaskCompletionSource();

        // Act - Start listening BEFORE starting service
        CancellationToken cancellationToken = cts.Token;
        var eventTask = Task.Run(async () =>
        {
            await foreach (LeadershipChangedEventArgs e in service.GetLeadershipChangesAsyncCore(cancellationToken, subscriberRegistered).TakeUntilLeader(cancellationToken))
            {
                lock (eventsLock)
                {
                    events.Add(e);
                }
            }
        }, cancellationToken);

        // Wait for the subscriber to be registered (no race condition)
        await subscriberRegistered.Task;

        await service.StartAsync(cts.Token);
        await service.WaitForLeadershipAsync(cts.Token);
        await TestHelpers.WaitForConditionAsync(() => events.Any(e => e.BecameLeader), TimeSpan.FromSeconds(5), cts.Token, eventsLock);

        // Cleanup - Cancel and wait for event task to complete before asserting
        await cts.CancelAsync();
        try { await eventTask; } catch (OperationCanceledException) { /* Expected during test cleanup; safe to ignore. */ }

        // Assert - Take snapshot of events while holding lock to ensure thread-safety
        LeadershipChangedEventArgs[] eventSnapshot;
        lock (eventsLock)
        {
            eventSnapshot = events.ToArray();
        }
        eventSnapshot.ShouldContain(e => e.BecameLeader);
        eventSnapshot.Last().BecameLeader.ShouldBeTrue();

        // ReSharper disable once MethodSupportsCancellation
        await service.StopAsync();
        await services.DisposeAsync();
    }

    [Fact]
    public async Task WhileLeader_ShouldContinueWhileLeader()
    {
        // Arrange
        ServiceProvider services = TestHelpers.CreateLeaderElectionService("test-participant");
        var service = (LeaderElectionService)services.GetRequiredService<ILeaderElectionService>();
        var events = new List<LeadershipChangedEventArgs>();
        object eventsLock = new();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var subscriberRegistered = new TaskCompletionSource();

        // Act - Start listening BEFORE starting service
        CancellationToken cancellationToken = cts.Token;
        var eventTask = Task.Run(async () =>
        {
            await foreach (LeadershipChangedEventArgs e in service.GetLeadershipChangesAsyncCore(cancellationToken, subscriberRegistered).WhileLeader(cancellationToken))
            {
                lock (eventsLock)
                {
                    events.Add(e);
                }
            }
        }, cancellationToken);

        // Wait for the subscriber to be registered (no race condition)
        await subscriberRegistered.Task;

        await service.StartAsync(cts.Token);
        await service.WaitForLeadershipAsync(cts.Token);

        // Wait for at least one event to be captured
        await TestHelpers.WaitForConditionAsync(() => events.Any(e => e.BecameLeader), TimeSpan.FromSeconds(5), cts.Token, eventsLock);

        await service.StopAsync(cts.Token);
        await TestHelpers.WaitForConditionAsync(() => !service.IsLeader, TimeSpan.FromSeconds(5), cts.Token);

        // Cleanup - Cancel and wait for event task to complete before asserting
        await cts.CancelAsync();
        try { await eventTask; } catch (OperationCanceledException) { /* Expected during test cleanup; safe to ignore. */ }

        // Assert - Take snapshot of events while holding lock to ensure thread-safety
        LeadershipChangedEventArgs[] eventSnapshot;
        lock (eventsLock)
        {
            eventSnapshot = events.ToArray();
        }
        eventSnapshot.ShouldContain(e => e.BecameLeader);
        eventSnapshot.ShouldAllBe(e => e.CurrentStatus.IsLeader || e.LostLeadership);

        await services.DisposeAsync();
    }

    [Fact]
    public async Task OnLeadershipTransition_ShouldExecuteCallbacks()
    {
        // Arrange
        ServiceProvider services = TestHelpers.CreateLeaderElectionService("test-participant");
        var service = (LeaderElectionService)services.GetRequiredService<ILeaderElectionService>();
        bool acquiredCalled = false;
        bool lostCalled = false;
        object callbackLock = new();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var subscriberRegistered = new TaskCompletionSource();

        // Act - Start listening BEFORE starting service
        CancellationToken cancellationToken = cts.Token;
        var eventTask = Task.Run(async () =>
        {
            await service.GetLeadershipChangesAsyncCore(cancellationToken, subscriberRegistered)
                .Take(2, cancellationToken)
                .OnLeadershipTransition(
                    onAcquired: _ =>
                    {
                        lock (callbackLock)
                        {
                            acquiredCalled = true;
                        }
                    },
                    onLost: _ =>
                    {
                        lock (callbackLock)
                        {
                            lostCalled = true;
                        }
                    },
                    cancellationToken);
        }, cancellationToken);

        // Wait for the subscriber to be registered (no race condition)
        await subscriberRegistered.Task;

        await service.StartAsync(cts.Token);
        await service.WaitForLeadershipAsync(cts.Token);
        await service.StopAsync(cts.Token);
        await TestHelpers.WaitForConditionAsync(() => acquiredCalled && lostCalled, TimeSpan.FromSeconds(5), cts.Token, callbackLock);

        // Assert
        acquiredCalled.ShouldBeTrue();
        lostCalled.ShouldBeTrue();

        // Cleanup
        await cts.CancelAsync();
        try { await eventTask; } catch (OperationCanceledException) { }
        await services.DisposeAsync();
    }

    [Fact]
    public async Task OnLeadershipTransition_WithAsyncCallbacks_ShouldExecuteAsyncCallbacks()
    {
        // Arrange
        ServiceProvider services = TestHelpers.CreateLeaderElectionService("test-participant");
        var service = (LeaderElectionService)services.GetRequiredService<ILeaderElectionService>();
        bool acquiredCalled = false;
        bool lostCalled = false;
        object callbackLock = new();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var subscriberRegistered = new TaskCompletionSource();

        // Act - Start listening BEFORE starting service
        CancellationToken cancellationToken = cts.Token;
        var eventTask = Task.Run(async () =>
        {
            await service.GetLeadershipChangesAsyncCore(cancellationToken, subscriberRegistered)
                .Take(2, cancellationToken)
                .OnLeadershipTransition(
                    onAcquired: async _ =>
                    {
                        await Task.Delay(10, cancellationToken);
                        lock (callbackLock)
                        {
                            acquiredCalled = true;
                        }
                    },
                    onLost: async _ =>
                    {
                        await Task.Delay(10, cancellationToken);
                        lock (callbackLock)
                        {
                            lostCalled = true;
                        }
                    },
                    cancellationToken);
        }, cancellationToken);

        // Wait for the subscriber to be registered (no race condition)
        await subscriberRegistered.Task;

        await service.StartAsync(cts.Token);
        await service.WaitForLeadershipAsync(cts.Token);
        await service.StopAsync(cts.Token);
        await TestHelpers.WaitForConditionAsync(() => acquiredCalled && lostCalled, TimeSpan.FromSeconds(5), cts.Token, callbackLock);

        // Assert
        acquiredCalled.ShouldBeTrue();
        lostCalled.ShouldBeTrue();

        // Cleanup
        await cts.CancelAsync();
        try { await eventTask; } catch (OperationCanceledException) { }
        await services.DisposeAsync();
    }

    [Fact]
    public async Task CombinedExtensions_ShouldWorkTogether()
    {
        // Arrange
        ServiceProvider services = TestHelpers.CreateLeaderElectionService("test-participant");
        var service = (LeaderElectionService)services.GetRequiredService<ILeaderElectionService>();
        var events = new List<LeadershipChangedEventArgs>();
        object eventsLock = new();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var subscriberRegistered = new TaskCompletionSource();

        // Act - Start listening BEFORE starting service
        CancellationToken cancellationToken = cts.Token;
        var eventTask = Task.Run(async () =>
        {
            await foreach (LeadershipChangedEventArgs e in service.GetLeadershipChangesAsyncCore(cancellationToken, subscriberRegistered)
                .Where(e => e.BecameLeader || e.LostLeadership, cancellationToken)
                .Take(2, cancellationToken)
                .DistinctUntilChanged(cancellationToken))
            {
                lock (eventsLock)
                {
                    events.Add(e);
                }
            }
        }, cancellationToken);

        // Wait for the subscriber to be registered (no race condition)
        await subscriberRegistered.Task;

        await service.StartAsync(cts.Token);
        await service.WaitForLeadershipAsync(cts.Token);
        await service.StopAsync(cts.Token);
        await TestHelpers.WaitForConditionAsync(() => events.Count >= 2, TimeSpan.FromSeconds(5), cts.Token, eventsLock);

        // Cleanup - Cancel and wait for event task to complete before asserting
        await cts.CancelAsync();
        try { await eventTask; } catch (OperationCanceledException) { /* Expected during test cleanup; safe to ignore. */ }

        // Assert - Take snapshot of events while holding lock to ensure thread-safety
        LeadershipChangedEventArgs[] eventSnapshot;
        lock (eventsLock)
        {
            eventSnapshot = events.ToArray();
        }
        eventSnapshot.Length.ShouldBe(2);
        eventSnapshot.ShouldContain(e => e.BecameLeader);
        eventSnapshot.ShouldContain(e => e.LostLeadership);

        await services.DisposeAsync();
    }

    // Tests for WaitForLeadershipAsync method

    [Fact]
    public async Task WaitForLeadershipAsync_WhenAlreadyLeader_ShouldReturnImmediately()
    {
        // Arrange
        ServiceProvider services = TestHelpers.CreateLeaderElectionService("test-participant");
        var service = (LeaderElectionService)services.GetRequiredService<ILeaderElectionService>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        // Act - Start service and acquire leadership
        await service.StartAsync(cts.Token);
        await service.TryAcquireLeadershipAsync(cts.Token);

        // Verify we are leader
        service.IsLeader.ShouldBeTrue();

        // Act - Call WaitForLeadershipAsync when already leader
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        await service.WaitForLeadershipAsync(cts.Token);
        stopwatch.Stop();

        // Assert - Should return immediately (within 100ms)
        stopwatch.ElapsedMilliseconds.ShouldBeLessThan(100);

        // Cleanup
        await service.StopAsync(cts.Token);
        await services.DisposeAsync();
    }

    [Fact]
    public async Task WaitForLeadershipAsync_ShouldWaitUntilLeadershipAcquired()
    {
        // Arrange - Create two services with shared provider to simulate leadership competition
        var provider = new InMemoryLeaderElectionProvider(
            new LoggerFactory().CreateLogger<InMemoryLeaderElectionProvider>());

        var serviceCollection1 = new ServiceCollection();
        serviceCollection1.AddLogging(builder => builder.AddConsole().SetMinimumLevel(LogLevel.Warning));
        serviceCollection1.AddSingleton<ILeaderElectionProvider>(provider);
        serviceCollection1.Configure<LeaderElectionOptions>(options =>
        {
            options.ParticipantId = "participant-1";
            options.ElectionGroup = "test-group";
            options.HeartbeatInterval = TimeSpan.FromMilliseconds(100);
            options.ElectionInterval = TimeSpan.FromMilliseconds(50);
            options.AutoStart = true;
        });
        serviceCollection1.AddSingleton<ILeaderElectionService, LeaderElectionService>();
        ServiceProvider services1 = serviceCollection1.BuildServiceProvider();

        var serviceCollection2 = new ServiceCollection();
        serviceCollection2.AddLogging(builder => builder.AddConsole().SetMinimumLevel(LogLevel.Warning));
        serviceCollection2.AddSingleton<ILeaderElectionProvider>(provider);
        serviceCollection2.Configure<LeaderElectionOptions>(options =>
        {
            options.ParticipantId = "participant-2";
            options.ElectionGroup = "test-group";
            options.HeartbeatInterval = TimeSpan.FromMilliseconds(100);
            options.ElectionInterval = TimeSpan.FromMilliseconds(50);
            options.AutoStart = true;
        });
        serviceCollection2.AddSingleton<ILeaderElectionService, LeaderElectionService>();
        ServiceProvider services2 = serviceCollection2.BuildServiceProvider();

        var service1 = (LeaderElectionService)services1.GetRequiredService<ILeaderElectionService>();
        var service2 = (LeaderElectionService)services2.GetRequiredService<ILeaderElectionService>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        // Act - Start first service (it will acquire leadership)
        await service1.StartAsync(cts.Token);
        service1.IsLeader.ShouldBeTrue();

        // Start second service (it won't be leader initially)
        await service2.StartAsync(cts.Token);
        service2.IsLeader.ShouldBeFalse();

        // Start waiting for leadership in background on service2
        Task waitTask = service2.WaitForLeadershipAsync(cts.Token);
        bool waitCompleted = false;

        // Give the wait task time to start
        await Task.Delay(TimeSpan.FromMilliseconds(100), cts.Token);

        // Act - Stop service1 so service2 can acquire leadership
        await service1.StopAsync(cts.Token);

        // Wait for the WaitForLeadershipAsync to complete
        await TestHelpers.WaitForConditionAsync(
            async () =>
            {
                if (waitTask.IsCompleted)
                {
                    await waitTask;
                    waitCompleted = true;
                    return true;
                }
                return false;
            },
            TimeSpan.FromSeconds(5),
            cts.Token);

        // Assert
        service2.IsLeader.ShouldBeTrue();
        waitCompleted.ShouldBeTrue();

        // Cleanup
        await service2.StopAsync(cts.Token);
        await services1.DisposeAsync();
        await services2.DisposeAsync();
    }

    [Fact]
    public async Task WaitForLeadershipAsync_WithCancellation_ShouldThrow()
    {
        // Arrange - Create two services with shared provider
        var provider = new InMemoryLeaderElectionProvider(
            new LoggerFactory().CreateLogger<InMemoryLeaderElectionProvider>());

        var serviceCollection1 = new ServiceCollection();
        serviceCollection1.AddLogging(builder => builder.AddConsole().SetMinimumLevel(LogLevel.Warning));
        serviceCollection1.AddSingleton<ILeaderElectionProvider>(provider);
        serviceCollection1.Configure<LeaderElectionOptions>(options =>
        {
            options.ParticipantId = "participant-1";
            options.ElectionGroup = "test-group";
            options.HeartbeatInterval = TimeSpan.FromMilliseconds(100);
            options.ElectionInterval = TimeSpan.FromMilliseconds(50);
            options.AutoStart = true;
        });
        serviceCollection1.AddSingleton<ILeaderElectionService, LeaderElectionService>();
        ServiceProvider services1 = serviceCollection1.BuildServiceProvider();

        var serviceCollection2 = new ServiceCollection();
        serviceCollection2.AddLogging(builder => builder.AddConsole().SetMinimumLevel(LogLevel.Warning));
        serviceCollection2.AddSingleton<ILeaderElectionProvider>(provider);
        serviceCollection2.Configure<LeaderElectionOptions>(options =>
        {
            options.ParticipantId = "participant-2";
            options.ElectionGroup = "test-group";
            options.HeartbeatInterval = TimeSpan.FromMilliseconds(100);
            options.ElectionInterval = TimeSpan.FromMilliseconds(50);
            options.AutoStart = true;
        });
        serviceCollection2.AddSingleton<ILeaderElectionService, LeaderElectionService>();
        ServiceProvider services2 = serviceCollection2.BuildServiceProvider();

        var service1 = (LeaderElectionService)services1.GetRequiredService<ILeaderElectionService>();
        var service2 = (LeaderElectionService)services2.GetRequiredService<ILeaderElectionService>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        // Act - Start first service (it will acquire leadership)
        await service1.StartAsync(cts.Token);
        service1.IsLeader.ShouldBeTrue();

        // Start second service (it won't be leader)
        await service2.StartAsync(cts.Token);
        service2.IsLeader.ShouldBeFalse();

        // Create a separate cancellation token that we'll cancel
        using var waitCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        // Act & Assert - Should throw OperationCanceledException
        await Should.ThrowAsync<OperationCanceledException>(
            () => service2.WaitForLeadershipAsync(waitCts.Token));

        // Cleanup
        await service1.StopAsync(cts.Token);
        await service2.StopAsync(cts.Token);
        await services1.DisposeAsync();
        await services2.DisposeAsync();
    }

    // Tests for WaitForLeaderAsync method

    [Fact]
    public async Task WaitForLeaderAsync_WhenLeaderExists_ShouldReturnImmediately()
    {
        // Arrange
        ServiceProvider services = TestHelpers.CreateLeaderElectionService("test-participant");
        var service = (LeaderElectionService)services.GetRequiredService<ILeaderElectionService>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        // Act - Start service and acquire leadership
        await service.StartAsync(cts.Token);
        bool acquired = await service.TryAcquireLeadershipAsync(cts.Token);

        // Verify we are leader
        acquired.ShouldBeTrue();
        service.IsLeader.ShouldBeTrue();

        // Act - Call WaitForLeaderAsync when leader already exists
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        LeaderInfo leader = await service.WaitForLeaderAsync(cts.Token);
        stopwatch.Stop();

        // Assert - Should return immediately (within 100ms)
        stopwatch.ElapsedMilliseconds.ShouldBeLessThan(100);
        leader.ShouldNotBeNull();
        leader.LeaderId.ShouldBe("test-participant");

        // Cleanup
        await service.StopAsync(cts.Token);
        await services.DisposeAsync();
    }

    [Fact]
    public async Task WaitForLeaderAsync_ShouldWaitUntilLeaderElected()
    {
        // Arrange - Create a service with shared provider, but don't start any service yet
        var provider = new InMemoryLeaderElectionProvider(
            new LoggerFactory().CreateLogger<InMemoryLeaderElectionProvider>());

        var serviceCollection = new ServiceCollection();
        serviceCollection.AddLogging(builder => builder.AddConsole().SetMinimumLevel(LogLevel.Warning));
        serviceCollection.AddSingleton<ILeaderElectionProvider>(provider);
        serviceCollection.Configure<LeaderElectionOptions>(options =>
        {
            options.ParticipantId = "participant-1";
            options.ElectionGroup = "test-group";
            options.HeartbeatInterval = TimeSpan.FromMilliseconds(100);
            options.ElectionInterval = TimeSpan.FromMilliseconds(50);
            options.AutoStart = true;
        });
        serviceCollection.AddSingleton<ILeaderElectionService, LeaderElectionService>();
        ServiceProvider services = serviceCollection.BuildServiceProvider();

        var service = (LeaderElectionService)services.GetRequiredService<ILeaderElectionService>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        // Act - Start waiting for leader before any service is started
        Task<LeaderInfo> waitTask = service.WaitForLeaderAsync(cts.Token);
        bool waitCompleted = false;
        LeaderInfo? electedLeader = null;

        // Give the wait task time to start
        await Task.Delay(TimeSpan.FromMilliseconds(100), cts.Token);

        // Act - Start the service so it acquires leadership
        await service.StartAsync(cts.Token);

        // Wait for the WaitForLeaderAsync to complete
        await TestHelpers.WaitForConditionAsync(
            async () =>
            {
                if (waitTask.IsCompleted)
                {
                    electedLeader = await waitTask;
                    waitCompleted = true;
                    return true;
                }
                return false;
            },
            TimeSpan.FromSeconds(5),
            cts.Token);

        // Assert
        service.IsLeader.ShouldBeTrue();
        waitCompleted.ShouldBeTrue();
        electedLeader.ShouldNotBeNull();
        electedLeader.LeaderId.ShouldBe("participant-1");

        // Cleanup
        await service.StopAsync(cts.Token);
        await services.DisposeAsync();
    }

    [Fact]
    public async Task WaitForLeaderAsync_WithCancellation_ShouldThrow()
    {
        // Arrange - Create a service but don't start it, so WaitForLeaderAsync will wait
        var provider = new InMemoryLeaderElectionProvider(
            new LoggerFactory().CreateLogger<InMemoryLeaderElectionProvider>());

        var serviceCollection = new ServiceCollection();
        serviceCollection.AddLogging(builder => builder.AddConsole().SetMinimumLevel(LogLevel.Warning));
        serviceCollection.AddSingleton<ILeaderElectionProvider>(provider);
        serviceCollection.Configure<LeaderElectionOptions>(options =>
        {
            options.ParticipantId = "participant-1";
            options.ElectionGroup = "test-group";
            options.HeartbeatInterval = TimeSpan.FromMilliseconds(100);
            options.ElectionInterval = TimeSpan.FromMilliseconds(50);
            options.AutoStart = true;
        });
        serviceCollection.AddSingleton<ILeaderElectionService, LeaderElectionService>();
        ServiceProvider services = serviceCollection.BuildServiceProvider();

        var service = (LeaderElectionService)services.GetRequiredService<ILeaderElectionService>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        // Create a separate cancellation token that we'll cancel
        using var waitCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        // Act & Assert - Should throw OperationCanceledException
        await Should.ThrowAsync<OperationCanceledException>(
            () => service.WaitForLeaderAsync(waitCts.Token));

        // Cleanup
        await services.DisposeAsync();
    }

    [Fact]
    public async Task WaitForLeaderAsync_ShouldReturnCorrectLeaderInfo()
    {
        // Arrange
        ServiceProvider services = TestHelpers.CreateLeaderElectionService("test-participant");
        var service = (LeaderElectionService)services.GetRequiredService<ILeaderElectionService>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        // Act - Start service and acquire leadership
        await service.StartAsync(cts.Token);
        bool acquired = await service.TryAcquireLeadershipAsync(cts.Token);

        // Act - Get leader info
        LeaderInfo leader = await service.WaitForLeaderAsync(cts.Token);

        // Assert
        acquired.ShouldBeTrue();
        leader.ShouldNotBeNull();
        leader.LeaderId.ShouldBe("test-participant");
        leader.LeadershipAcquiredAt.ShouldNotBe(default);
        leader.LastHeartbeat.ShouldNotBe(default);

        // Cleanup
        await service.StopAsync(cts.Token);
        await services.DisposeAsync();
    }

    // The time-window operators below run on a fake clock. Their source is EventsAt, which moves the clock
    // to the time of each event before it yields the event, so the test decides when each event arrives.

    private static readonly TimeSpan Window = TimeSpan.FromMilliseconds(200);

    [Fact]
    public async Task BufferByTime_ShouldGroupEventsByTimeWindow()
    {
        // Arrange
        var clock = new FakeTimeProvider();
        LeadershipChangedEventArgs[] events = CreateEvents(4);

        // Act: the third event arrives when the window has passed, so the first buffer closes with it.
        // The fourth event is in the next window, which the end of the stream closes.
        var buffers = new List<IReadOnlyList<LeadershipChangedEventArgs>>();
        await foreach (IReadOnlyList<LeadershipChangedEventArgs> buffer in EventsAt(
                           clock,
                           (TimeSpan.Zero, events[0]),
                           (TimeSpan.FromMilliseconds(100), events[1]),
                           (Window, events[2]),
                           (Window + TimeSpan.FromMilliseconds(50), events[3]))
                       .Buffer(Window, clock))
        {
            buffers.Add(buffer.ToArray());
        }

        // Assert
        buffers.Count.ShouldBe(2);
        buffers[0].ShouldBe([events[0], events[1], events[2]]);
        buffers[1].ShouldBe([events[3]]);
    }

    [Fact]
    public async Task Throttle_ShouldLimitEventRate()
    {
        // Arrange
        var clock = new FakeTimeProvider();
        LeadershipChangedEventArgs[] events = CreateEvents(4);

        // Act: an event passes when the window since the last event that passed is over.
        var passed = new List<LeadershipChangedEventArgs>();
        await foreach (LeadershipChangedEventArgs e in EventsAt(
                           clock,
                           (TimeSpan.Zero, events[0]),
                           (Window - TimeSpan.FromTicks(1), events[1]),
                           (Window, events[2]),
                           (Window + TimeSpan.FromMilliseconds(50), events[3]))
                       .Throttle(Window, clock))
        {
            passed.Add(e);
        }

        // Assert
        passed.ShouldBe([events[0], events[2]]);
    }

    [Fact]
    public async Task Debounce_ShouldWaitAFullWindowOfInactivity()
    {
        // Arrange: a source that stays open, so only the window can release the event.
        // The event is written before the first read, so the operator starts the window synchronously.
        var clock = new FakeTimeProvider();
        LeadershipChangedEventArgs[] events = CreateEvents(1);
        Channel<LeadershipChangedEventArgs> channel = Channel.CreateUnbounded<LeadershipChangedEventArgs>();
        channel.Writer.TryWrite(events[0]).ShouldBeTrue();
        await using IAsyncEnumerator<LeadershipChangedEventArgs> debounced =
            channel.Reader.ReadAllAsync().Debounce(Window, clock).GetAsyncEnumerator();

        // Act
        Task<bool> next = debounced.MoveNextAsync().AsTask();
        clock.Advance(Window - TimeSpan.FromTicks(1));

        // Assert: the event comes out when the window is over, and not before.
        next.IsCompleted.ShouldBeFalse();
        clock.Advance(TimeSpan.FromTicks(1));
        (await next.WaitAsync(TestHelpers.FakeClockWaitTimeout)).ShouldBeTrue();
        debounced.Current.ShouldBeSameAs(events[0]);

        channel.Writer.Complete();
        (await debounced.MoveNextAsync().AsTask().WaitAsync(TestHelpers.FakeClockWaitTimeout)).ShouldBeFalse();
    }

    [Fact]
    public async Task Debounce_WithTwoEventsWithinWindow_EmitsOnlyTheSecond()
    {
        // Arrange
        var clock = new FakeTimeProvider();
        LeadershipChangedEventArgs[] events = CreateEvents(3);

        // Act: the second event arrives inside the first event's window, so it replaces the first.
        // The third event arrives a full window after the second, so the second is emitted.
        var emitted = new List<LeadershipChangedEventArgs>();
        await foreach (LeadershipChangedEventArgs e in EventsAt(
                           clock,
                           (TimeSpan.Zero, events[0]),
                           (Window - TimeSpan.FromTicks(1), events[1]),
                           (Window * 3, events[2]))
                       .Debounce(Window, clock))
        {
            emitted.Add(e);
        }

        // Assert
        emitted.ShouldBe([events[1], events[2]]);
    }

    [Fact]
    public async Task Debounce_WithEventsFurtherApartThanWindow_EmitsEachEvent()
    {
        // Arrange
        var clock = new FakeTimeProvider();
        LeadershipChangedEventArgs[] events = CreateEvents(3);

        // Act
        var emitted = new List<LeadershipChangedEventArgs>();
        await foreach (LeadershipChangedEventArgs e in EventsAt(
                           clock,
                           (TimeSpan.Zero, events[0]),
                           (Window + TimeSpan.FromMilliseconds(50), events[1]),
                           (Window * 3, events[2]))
                       .Debounce(Window, clock))
        {
            emitted.Add(e);
        }

        // Assert
        emitted.ShouldBe(events);
    }

    [Fact]
    public async Task Debounce_WhenSourceEnds_EmitsThePendingEvent()
    {
        // Arrange
        var clock = new FakeTimeProvider();
        DateTimeOffset start = clock.GetUtcNow();
        LeadershipChangedEventArgs[] events = CreateEvents(2);

        // Act: the source ends inside the window of its last event.
        var emitted = new List<LeadershipChangedEventArgs>();
        await foreach (LeadershipChangedEventArgs e in EventsAt(
                           clock,
                           (TimeSpan.Zero, events[0]),
                           (TimeSpan.FromMilliseconds(50), events[1]))
                       .Debounce(Window, clock))
        {
            emitted.Add(e);
        }

        // Assert: the last event comes out when the source ends, without waiting for the window.
        emitted.ShouldBe([events[1]]);
        clock.GetUtcNow().ShouldBe(start + TimeSpan.FromMilliseconds(50));
    }

    [Fact]
    public async Task Debounce_WhenCancelledWhileWaiting_Throws()
    {
        // Arrange
        var clock = new FakeTimeProvider();
        Channel<LeadershipChangedEventArgs> channel = Channel.CreateUnbounded<LeadershipChangedEventArgs>();
        channel.Writer.TryWrite(CreateEvents(1)[0]).ShouldBeTrue();
        using var cts = new CancellationTokenSource();
        await using IAsyncEnumerator<LeadershipChangedEventArgs> debounced =
            channel.Reader.ReadAllAsync().Debounce(Window, clock, cts.Token).GetAsyncEnumerator();
        Task<bool> next = debounced.MoveNextAsync().AsTask();

        // Act
        await cts.CancelAsync();

        // Assert
        await Should.ThrowAsync<OperationCanceledException>(next.WaitAsync(TestHelpers.FakeClockWaitTimeout));
    }

    [Fact]
    public async Task Debounce_WhenConsumerStopsWhileSourceReadIsPending_DisposesCleanly()
    {
        // Arrange: a source that stays open, so a read is still in flight after the event comes out.
        var clock = new FakeTimeProvider();
        LeadershipChangedEventArgs[] events = CreateEvents(1);
        Channel<LeadershipChangedEventArgs> channel = Channel.CreateUnbounded<LeadershipChangedEventArgs>();
        channel.Writer.TryWrite(events[0]).ShouldBeTrue();
        IAsyncEnumerator<LeadershipChangedEventArgs> debounced =
            channel.Reader.ReadAllAsync().Debounce(Window, clock).GetAsyncEnumerator();
        Task<bool> next = debounced.MoveNextAsync().AsTask();
        clock.Advance(Window);
        (await next.WaitAsync(TestHelpers.FakeClockWaitTimeout)).ShouldBeTrue();

        // Act and assert: disposing stops the pending read instead of hanging or throwing.
        await debounced.DisposeAsync().AsTask().WaitAsync(TestHelpers.FakeClockWaitTimeout);
    }

    /// <summary>
    /// Creates events that are different instances, so that a test can tell them apart.
    /// </summary>
    private static LeadershipChangedEventArgs[] CreateEvents(int count) =>
        Enumerable.Range(0, count)
            .Select(_ => new LeadershipChangedEventArgs(LeadershipStatus.NoLeader(), LeadershipStatus.Follower()))
            .ToArray();

    /// <summary>
    /// Yields each event when the clock has moved to its time, measured from the clock's time when the
    /// enumeration starts. Moving the clock is synchronous, so each event reaches the operator at that time.
    /// </summary>
    private static async IAsyncEnumerable<LeadershipChangedEventArgs> EventsAt(
        FakeTimeProvider clock,
        params (TimeSpan At, LeadershipChangedEventArgs Event)[] events)
    {
        await Task.CompletedTask;
        DateTimeOffset start = clock.GetUtcNow();
        foreach ((TimeSpan at, LeadershipChangedEventArgs e) in events)
        {
            if (start + at > clock.GetUtcNow())
                clock.SetUtcNow(start + at);
            yield return e;
        }
    }
}
