using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MultiLock.InMemory;
using Shouldly;
using Xunit;

namespace MultiLock.Tests;

public class LeaderElectionOptionsValidationTests
{
    [Fact]
    public void Defaults_ShouldUseTenSecondHeartbeatAndThirtySecondLockTimeout()
    {
        var options = new LeaderElectionOptions();

        options.HeartbeatInterval.ShouldBe(TimeSpan.FromSeconds(10));
        options.LockTimeout.ShouldBe(TimeSpan.FromSeconds(30));
        options.LockTimeout.ShouldBeGreaterThanOrEqualTo(options.HeartbeatInterval * 2);
    }

    [Fact]
    public void Validate_WithDefaults_ShouldNotThrow()
    {
        Should.NotThrow(() => new LeaderElectionOptions().Validate());
    }

    [Fact]
    public void Validate_WithLockTimeoutEqualToHeartbeatInterval_ShouldThrow()
    {
        var options = new LeaderElectionOptions
        {
            HeartbeatInterval = TimeSpan.FromSeconds(30),
            LockTimeout = TimeSpan.FromSeconds(30)
        };

        ArgumentException exception = Should.Throw<ArgumentException>(() => options.Validate());
        exception.ParamName.ShouldBe(nameof(LeaderElectionOptions.LockTimeout));
        exception.Message.ShouldContain("heartbeat interval");
    }

    [Fact]
    public void Validate_WithLockTimeoutLessThanHeartbeatInterval_ShouldThrow()
    {
        var options = new LeaderElectionOptions
        {
            HeartbeatInterval = TimeSpan.FromSeconds(30),
            LockTimeout = TimeSpan.FromSeconds(10)
        };

        Should.Throw<ArgumentException>(() => options.Validate())
            .ParamName.ShouldBe(nameof(LeaderElectionOptions.LockTimeout));
    }

    [Fact]
    public void Validate_WithLockTimeoutBetweenOneAndTwoHeartbeats_ShouldNotThrow()
    {
        var options = new LeaderElectionOptions
        {
            HeartbeatInterval = TimeSpan.FromSeconds(10),
            LockTimeout = TimeSpan.FromSeconds(15)
        };

        Should.NotThrow(() => options.Validate());
    }

    [Fact]
    public void Validate_WithObsoleteHeartbeatTimeoutLessThanHeartbeatInterval_ShouldNotThrow()
    {
        var options = new LeaderElectionOptions
        {
            HeartbeatInterval = TimeSpan.FromSeconds(10),
#pragma warning disable CS0618 // HeartbeatTimeout is obsolete; this test checks that it is no longer validated.
            HeartbeatTimeout = TimeSpan.FromSeconds(1)
#pragma warning restore CS0618
        };

        Should.NotThrow(() => options.Validate());
    }

    [Fact]
    public async Task Constructor_WithLockTimeoutLessThanTwoHeartbeats_ShouldLogWarning()
    {
        var logger = new CapturingLogger();
        LeaderElectionService service = CreateService(
            new LeaderElectionOptions
            {
                HeartbeatInterval = TimeSpan.FromSeconds(10),
                LockTimeout = TimeSpan.FromSeconds(15),
                AutoStart = false
            },
            logger);

        await service.DisposeAsync();

        logger.Entries.ShouldContain(e =>
            e.Level == LogLevel.Warning && e.Message.Contains("2 times HeartbeatInterval"));
    }

    [Fact]
    public async Task Constructor_WithLockTimeoutAtLeastTwoHeartbeats_ShouldNotLogWarning()
    {
        var logger = new CapturingLogger();
        LeaderElectionService service = CreateService(new LeaderElectionOptions { AutoStart = false }, logger);

        await service.DisposeAsync();

        logger.Entries.ShouldNotContain(e => e.Level == LogLevel.Warning);
    }

    [Fact]
    public void Constructor_WithLockTimeoutEqualToHeartbeatInterval_ShouldThrow()
    {
        var options = new LeaderElectionOptions
        {
            HeartbeatInterval = TimeSpan.FromSeconds(30),
            LockTimeout = TimeSpan.FromSeconds(30),
            AutoStart = false
        };

        Should.Throw<ArgumentException>(() => CreateService(options, new CapturingLogger()))
            .ParamName.ShouldBe(nameof(LeaderElectionOptions.LockTimeout));
    }

    private static LeaderElectionService CreateService(LeaderElectionOptions options, ILogger<LeaderElectionService> logger)
    {
        var provider = new InMemoryLeaderElectionProvider(NullLogger<InMemoryLeaderElectionProvider>.Instance);
        return new LeaderElectionService(provider, Options.Create(options), logger);
    }

    private sealed class CapturingLogger : ILogger<LeaderElectionService>
    {
        private readonly List<(LogLevel Level, string Message)> entries = new();

        public IReadOnlyList<(LogLevel Level, string Message)> Entries
        {
            get
            {
                lock (entries)
                {
                    return entries.ToList();
                }
            }
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            lock (entries)
            {
                entries.Add((logLevel, formatter(state, exception)));
            }
        }
    }
}
