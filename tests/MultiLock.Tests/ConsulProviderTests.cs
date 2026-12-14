using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MultiLock.Consul;
using Shouldly;
using Xunit;

namespace MultiLock.Tests;

public class ConsulProviderTests
{
    private readonly ILogger<ConsulLeaderElectionProvider> logger = new LoggerFactory().CreateLogger<ConsulLeaderElectionProvider>();
    private readonly ConsulLeaderElectionOptions options = new()
    {
        Address = "http://localhost:8500",
        KeyPrefix = "test-leader-election",
        SessionTtl = TimeSpan.FromSeconds(60),
        SessionLockDelay = TimeSpan.FromSeconds(15)
    };

    [Fact]
    public void Constructor_WithValidOptions_ShouldSucceed()
    {
        // Arrange & Act
        var provider = new ConsulLeaderElectionProvider(
            Options.Create(options),
            logger);

        // Assert
        provider.ShouldNotBeNull();
    }

    [Fact]
    public void Options_WithEmptyAddress_ShouldThrow()
    {
        // Arrange
        var invalidOptions = new ConsulLeaderElectionOptions
        {
            Address = "",
            KeyPrefix = "test"
        };

        // Act & Assert
        Assert.Throws<ArgumentException>(() => invalidOptions.Validate());
    }

    [Fact]
    public void Options_WithEmptyKeyPrefix_ShouldThrow()
    {
        // Arrange
        var invalidOptions = new ConsulLeaderElectionOptions
        {
            Address = "http://localhost:8500",
            KeyPrefix = ""
        };

        // Act & Assert
        Assert.Throws<ArgumentException>(() => invalidOptions.Validate());
    }

    [Fact]
    public void Options_WithInvalidSessionTtl_ShouldThrow()
    {
        // Arrange
        var invalidOptions = new ConsulLeaderElectionOptions
        {
            Address = "http://localhost:8500",
            KeyPrefix = "test",
            SessionTtl = TimeSpan.FromSeconds(5) // Too short
        };

        // Act & Assert
        Assert.Throws<ArgumentException>(() => invalidOptions.Validate());
    }

    [Fact]
    public void Options_WithInvalidSessionLockDelay_ShouldThrow()
    {
        // Arrange
        var invalidOptions = new ConsulLeaderElectionOptions
        {
            Address = "http://localhost:8500",
            KeyPrefix = "test",
            SessionLockDelay = TimeSpan.FromMinutes(70) // Too long
        };

        // Act & Assert
        Assert.Throws<ArgumentException>(() => invalidOptions.Validate());
    }

    [Fact]
    public void Options_WithValidConfiguration_ShouldSucceed()
    {
        // Arrange
        var validOptions = new ConsulLeaderElectionOptions
        {
            Address = "http://localhost:8500",
            KeyPrefix = "test",
            SessionTtl = TimeSpan.FromMinutes(5),
            SessionLockDelay = TimeSpan.FromSeconds(30),
            Datacenter = "dc1",
            Token = "test-token"
        };

        // Act & Assert
        validOptions.Validate(); // Should not throw
    }

    [Fact]
    public void Dispose_ShouldNotThrow()
    {
        // Arrange
        var provider = new ConsulLeaderElectionProvider(
            Options.Create(options),
            logger);

        // Act & Assert
        provider.Dispose(); // Should not throw
    }

    [Fact]
    public void Dispose_MultipleTimes_ShouldNotThrow()
    {
        // Arrange
        var provider = new ConsulLeaderElectionProvider(
            Options.Create(options),
            logger);

        // Act & Assert
        provider.Dispose(); // First dispose
        provider.Dispose(); // Second dispose should not throw
    }

    [Fact]
    public async Task DisposeAsync_ShouldNotThrow()
    {
        // Arrange
        var provider = new ConsulLeaderElectionProvider(
            Options.Create(options),
            logger);

        // Act & Assert
        await provider.DisposeAsync(); // Should not throw
    }

    [Fact]
    public async Task DisposeAsync_MultipleTimes_ShouldNotThrow()
    {
        // Arrange
        var provider = new ConsulLeaderElectionProvider(
            Options.Create(options),
            logger);

        // Act & Assert
        await provider.DisposeAsync(); // First dispose
        await provider.DisposeAsync(); // Second dispose should not throw
    }

    [Fact]
    public async Task MethodsAfterDispose_ShouldThrow()
    {
        // Arrange
        var provider = new ConsulLeaderElectionProvider(
            Options.Create(options),
            logger);

        provider.Dispose();

        var metadata = new Dictionary<string, string>();

        // Act & Assert
        await Assert.ThrowsAsync<ObjectDisposedException>(
            () => provider.TryAcquireLeadershipAsync("test", "participant", metadata, TimeSpan.FromMinutes(1)));

        await Assert.ThrowsAsync<ObjectDisposedException>(
            () => provider.GetCurrentLeaderAsync("test"));

        await Assert.ThrowsAsync<ObjectDisposedException>(
            () => provider.UpdateHeartbeatAsync("test", "participant", metadata));

        await Assert.ThrowsAsync<ObjectDisposedException>(
            () => provider.ReleaseLeadershipAsync("test", "participant"));

        await Assert.ThrowsAsync<ObjectDisposedException>(
            () => provider.IsLeaderAsync("test", "participant"));
    }

    [Fact]
    public async Task Methods_WithACanceledToken_ThrowOperationCanceledException()
    {
        // Arrange
        await using var provider = new ConsulLeaderElectionProvider(
            Options.Create(options),
            logger);
        using var canceled = new CancellationTokenSource();
        await canceled.CancelAsync();
        var metadata = new Dictionary<string, string>();

        // Act & Assert: the cancellation must not be wrapped in LeaderElectionProviderException (issue #229).
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => provider.TryAcquireLeadershipAsync("test", "participant", metadata, TimeSpan.FromMinutes(1), canceled.Token));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => provider.GetCurrentLeaderAsync("test", canceled.Token));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => provider.IsLeaderAsync("test", "participant", canceled.Token));
    }

    [Fact]
    public async Task TryAcquireLeadership_CanceledWhileWaitingForConsul_ShouldThrowOperationCanceledExceptionAndReleaseTheGroup()
    {
        // Arrange: a server that accepts connections and never answers, so the call to Consul is in flight
        // when the token is canceled.
        using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        int port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        var connections = new System.Collections.Concurrent.ConcurrentBag<System.Net.Sockets.TcpClient>();
        _ = Task.Run(async () =>
        {
            try
            {
                while (true)
                    connections.Add(await listener.AcceptTcpClientAsync());
            }
            catch (Exception)
            {
                // The listener stopped.
            }
        });

        await using var provider = new ConsulLeaderElectionProvider(
            Options.Create(new ConsulLeaderElectionOptions
            {
                Address = $"http://127.0.0.1:{port}",
                KeyPrefix = "test-leader-election",
                SessionTtl = TimeSpan.FromSeconds(60),
                SessionLockDelay = TimeSpan.FromSeconds(15)
            }),
            logger);
        var metadata = new Dictionary<string, string>();

        try
        {
            // Act & Assert: the cancellation passes through unwrapped (issue #229).
            using (var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(200)))
            {
                await Assert.ThrowsAnyAsync<OperationCanceledException>(
                    () => provider.TryAcquireLeadershipAsync("test", "participant", metadata, TimeSpan.FromMinutes(1), timeout.Token));
            }

            // The canceled call released the group, so the next call reaches Consul again rather than waiting.
            using (var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(200)))
            {
                await Assert.ThrowsAnyAsync<OperationCanceledException>(
                    () => provider.TryAcquireLeadershipAsync("test", "participant", metadata, TimeSpan.FromMinutes(1), timeout.Token));
            }
        }
        finally
        {
            listener.Stop();
            foreach (System.Net.Sockets.TcpClient connection in connections.ToArray())
                connection.Dispose();
        }
    }
}
