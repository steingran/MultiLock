using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace MultiLock.ConformanceTests.Infrastructure;

/// <summary>
/// Gives the providers under test a logger. The providers log nothing unless the environment
/// variable <c>MULTILOCK_CONFORMANCE_LOG_LEVEL</c> names a level (for example <c>Debug</c>);
/// then they log to the console, which helps to find out why a rule fails.
/// </summary>
internal static class TestLogging
{
    private static readonly ILoggerFactory factory = CreateFactory();

    /// <summary>
    /// Creates a logger for a provider.
    /// </summary>
    /// <typeparam name="T">The type of the provider.</typeparam>
    /// <returns>The logger.</returns>
    public static ILogger<T> For<T>() => factory.CreateLogger<T>();

    private static ILoggerFactory CreateFactory()
    {
        string? level = Environment.GetEnvironmentVariable("MULTILOCK_CONFORMANCE_LOG_LEVEL");
        if (!Enum.TryParse(level, ignoreCase: true, out LogLevel minimumLevel))
            return NullLoggerFactory.Instance;

        return LoggerFactory.Create(builder => builder
            .AddSimpleConsole(console => console.TimestampFormat = "HH:mm:ss.fff ")
            .SetMinimumLevel(minimumLevel));
    }
}
