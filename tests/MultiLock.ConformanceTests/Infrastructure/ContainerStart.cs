using DotNet.Testcontainers.Containers;

namespace MultiLock.ConformanceTests.Infrastructure;

/// <summary>
/// Starts the backend containers of the conformance tests with a deadline. Without one, a
/// container that never starts (for example an image pull that never finishes) hangs the test run
/// until <c>--blame-hang-timeout</c> kills the test host, and no message says which container hung.
/// </summary>
internal static class ContainerStart
{
    /// <summary>
    /// The longest time a container can take to start, including a pull of the image.
    /// <list type="bullet">
    /// <item>In CI (the environment variable <c>CI</c> is set), the limit is
    /// <see cref="CiTimeout"/>.</item>
    /// <item>Elsewhere, the limit is <see cref="LocalTimeout"/>.</item>
    /// <item>The environment variable <c>MULTILOCK_CONFORMANCE_START_TIMEOUT_SECONDS</c>
    /// overrides both.</item>
    /// </list>
    /// </summary>
    public static readonly TimeSpan Timeout = ReadTimeout();

    /// <summary>
    /// The limit in CI. The conformance job in <c>.github/workflows/build-and-test.yml</c> runs with
    /// <c>--blame-hang-timeout 180s</c>, and a fixture start sends no test events, so this limit
    /// must stay below 180 seconds. The job pulls the images in an earlier step, so this limit
    /// normally covers only the start of the container; if an image is missing, it also covers the pull.
    /// </summary>
    private static TimeSpan CiTimeout => TimeSpan.FromSeconds(150);

    /// <summary>
    /// The limit on a developer machine. A local run has no hang timeout, and on a loaded machine
    /// SQL Server can take several minutes to start even when its image is already pulled.
    /// </summary>
    private static TimeSpan LocalTimeout => TimeSpan.FromMinutes(10);

    /// <summary>
    /// Starts the container, or throws a <see cref="TimeoutException"/> that names the image if
    /// the container does not start within <see cref="Timeout"/>.
    /// </summary>
    /// <param name="container">The container to start.</param>
    /// <returns>A task that completes when the container has started.</returns>
    /// <exception cref="TimeoutException">The container did not start in time.</exception>
    public static async Task StartWithTimeoutAsync(this IContainer container)
    {
        using CancellationTokenSource cancellation = new(Timeout);
        try
        {
            // WaitAsync also ends the wait if a step of the start does not observe the token.
            await container.StartAsync(cancellation.Token).WaitAsync(cancellation.Token);
        }
        catch (OperationCanceledException exception) when (cancellation.IsCancellationRequested)
        {
            throw new TimeoutException(
                $"The container for image '{container.Image.FullName}' did not start within " +
                $"{Timeout.TotalSeconds:0} seconds. The image pull or the container start did not finish.",
                exception);
        }
    }

    private static TimeSpan ReadTimeout()
    {
        string? value = Environment.GetEnvironmentVariable("MULTILOCK_CONFORMANCE_START_TIMEOUT_SECONDS");
        if (int.TryParse(value, out int seconds) && seconds > 0)
            return TimeSpan.FromSeconds(seconds);

        // GitHub Actions and most other CI systems set CI=true.
        bool isCi = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CI"));
        return isCi ? CiTimeout : LocalTimeout;
    }
}
