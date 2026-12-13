using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Xunit;

namespace MultiLock.Tests;

/// <summary>
/// Tests for <see cref="LeaseLoop"/>. They drive the loop with a <see cref="FakeTimeProvider"/>,
/// so no test waits for real time to pass.
/// </summary>
public class LeaseLoopTests
{
    private static readonly TimeSpan Period = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(10);

    private readonly FakeTimeProvider clock = new();
    private readonly CapturingLogger logger = new();
    private int ticks;

    [Fact]
    public async Task RestartAsync_WithZeroDueTime_RunsTheFirstTickAtOnce()
    {
        // Arrange
        await using LeaseLoop loop = CreateLoop(_ => Period);

        // Act: the clock does not move.
        await loop.RestartAsync(TimeSpan.Zero);
        await WaitForTicksAsync(loop, 1);

        // Assert
        ticks.ShouldBe(1);
        loop.IsRunning.ShouldBeTrue();
    }

    [Fact]
    public async Task RestartAsync_WithDueTime_RunsTheFirstTickWhenTheDueTimeHasPassed()
    {
        // Arrange
        await using LeaseLoop loop = CreateLoop(_ => Period);
        await loop.RestartAsync(Period);

        // Act & Assert: the timer is not due before the due time, so no tick can start.
        clock.Advance(Period - TimeSpan.FromSeconds(1));
        ticks.ShouldBe(0);

        clock.Advance(TimeSpan.FromSeconds(1));
        await WaitForTicksAsync(loop, 1);
        ticks.ShouldBe(1);
    }

    [Fact]
    public async Task Tick_ReturnValue_SetsTheDelayUntilTheNextTick()
    {
        // Arrange: the first tick asks for 10 s, every later tick for 30 s.
        TimeSpan longPeriod = TimeSpan.FromSeconds(30);
        await using LeaseLoop loop = CreateLoop(count => count == 1 ? Period : longPeriod);
        await loop.RestartAsync(TimeSpan.Zero);
        await WaitForTicksAsync(loop, 1);

        // Act & Assert
        await AdvanceAndWaitAsync(loop, Period);
        ticks.ShouldBe(2);

        clock.Advance(longPeriod - TimeSpan.FromSeconds(1));
        ticks.ShouldBe(2, "the second tick asked for 30 s");

        clock.Advance(TimeSpan.FromSeconds(1));
        await WaitForTicksAsync(loop, 3);
        ticks.ShouldBe(3);
    }

    [Fact]
    public async Task Tick_ReturningNull_EndsTheRun()
    {
        // Arrange
        await using LeaseLoop loop = CreateLoop(count => count < 2 ? Period : null);
        await loop.RestartAsync(TimeSpan.Zero);
        await WaitForTicksAsync(loop, 1);

        // Act
        await AdvanceAndWaitAsync(loop, Period);

        // Assert
        loop.IsRunning.ShouldBeFalse();
        clock.Advance(Period * 10);
        ticks.ShouldBe(2);
    }

    [Fact]
    public async Task RestartAsync_WhileRunning_ReplacesTheSchedule()
    {
        // Arrange
        await using LeaseLoop loop = CreateLoop(_ => Period);
        await loop.RestartAsync(Period);

        // Act
        await loop.RestartAsync(TimeSpan.Zero);
        await WaitForTicksAsync(loop, 1);

        // Assert: the tick came at once, and the old schedule is gone.
        ticks.ShouldBe(1);
        await AdvanceAndWaitAsync(loop, Period);
        ticks.ShouldBe(2);
    }

    [Fact]
    public async Task StopAsync_WhileTheTickWaitsForALock_Returns()
    {
        // Arrange: the caller holds the lock, as the services hold their state lock.
        using var stateLock = new SemaphoreSlim(1, 1);
        await stateLock.WaitAsync();
        var waitingForLock = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool tickGotTheLock = false;

        await using var loop = new LeaseLoop(clock, async ct =>
        {
            waitingForLock.TrySetResult();
            await stateLock.WaitAsync(ct);
            tickGotTheLock = true;
            stateLock.Release();
            return Period;
        }, logger);

        await loop.RestartAsync(TimeSpan.Zero);
        await waitingForLock.Task.WaitAsync(WaitTimeout);

        // Act
        await loop.StopAsync().WaitAsync(WaitTimeout);

        // Assert
        loop.IsRunning.ShouldBeFalse();
        tickGotTheLock.ShouldBeFalse();
        logger.Errors.ShouldBeEmpty();
    }

    [Fact]
    public async Task Tick_ThatThrows_IsLoggedAndTheLoopContinues()
    {
        // Arrange: the first tick throws.
        await using var loop = new LeaseLoop(clock, _ =>
        {
            int count = Interlocked.Increment(ref ticks);
            return count == 1
                ? throw new InvalidOperationException("tick failed")
                : Task.FromResult<TimeSpan?>(Period);
        }, logger);
        await loop.RestartAsync(Period);

        // Act
        await AdvanceAndWaitAsync(loop, Period);
        await AdvanceAndWaitAsync(loop, Period);

        // Assert
        ticks.ShouldBe(2);
        loop.IsRunning.ShouldBeTrue();
        logger.Errors.ShouldHaveSingleItem().ShouldBeOfType<InvalidOperationException>();
    }

    [Fact]
    public async Task Tick_ThatStopsItsOwnLoop_GetsAnErrorInsteadOfADeadlock()
    {
        // Arrange
        LeaseLoop? loop = null;
        Exception? error = null;
        loop = new LeaseLoop(clock, async _ =>
        {
            try
            {
                await loop!.StopAsync();
            }
            catch (InvalidOperationException ex)
            {
                error = ex;
            }

            return null;
        }, logger);

        // Act
        await loop.RestartAsync(TimeSpan.Zero);
        await WaitForTicksAsync(loop, 1);
        await loop.DisposeAsync();

        // Assert
        error.ShouldNotBeNull();
    }

    [Fact]
    public async Task Tick_ReturningNullAfterAStopFromAnotherThread_CountsAsCompleted()
    {
        // Arrange: the tick starts a stop on another thread and returns null only after the stop has cancelled
        // the run. This is what a lease does when a callback of its lost token disposes it.
        LeaseLoop? loop = null;
        Task? stopTask = null;
        loop = new LeaseLoop(clock, async ct =>
        {
            var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using CancellationTokenRegistration registration = ct.Register(() => stopped.TrySetResult());
            using (ExecutionContext.SuppressFlow())
                stopTask = Task.Run(() => loop!.StopAsync());
            await stopped.Task.WaitAsync(WaitTimeout);
            return null;
        }, logger);

        // Act
        await loop.RestartAsync(TimeSpan.Zero);

        // Assert: the tick ended the run, so it counts, although the stop came in before the loop saw the null.
        await WaitForTicksAsync(loop, 1);
        await stopTask!.WaitAsync(WaitTimeout);
        loop.IsRunning.ShouldBeFalse();
        logger.Errors.ShouldBeEmpty();
        await loop.DisposeAsync();
    }

    [Fact]
    public async Task Tick_ReturningAPeriodAfterAStopFromAnotherThread_DoesNotCount()
    {
        // Arrange: the tick starts a stop on another thread and returns a period only after the stop has
        // cancelled the run. The run was stopped, not ended by the tick, so the tick does not count.
        LeaseLoop? loop = null;
        var stopTask = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
        loop = new LeaseLoop(clock, async ct =>
        {
            var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using CancellationTokenRegistration registration = ct.Register(() => stopped.TrySetResult());
            using (ExecutionContext.SuppressFlow())
                stopTask.TrySetResult(Task.Run(() => loop!.StopAsync()));
            await stopped.Task.WaitAsync(WaitTimeout);
            return Period;
        }, logger);

        // Act
        await loop.RestartAsync(TimeSpan.Zero);
        Task stop = await stopTask.Task.WaitAsync(WaitTimeout);
        await stop.WaitAsync(WaitTimeout);

        // Assert
        loop.IsRunning.ShouldBeFalse();
        loop.CompletedTicks.ShouldBe(0);
        logger.Errors.ShouldBeEmpty();
        await loop.DisposeAsync();
    }

    [Fact]
    public async Task DisposeAsync_WithAClockThatIsNeverAdvanced_Completes()
    {
        // Arrange
        LeaseLoop loop = CreateLoop(_ => Period);
        await loop.RestartAsync(Period);

        // Act
        await loop.DisposeAsync().AsTask().WaitAsync(WaitTimeout);

        // Assert
        loop.IsRunning.ShouldBeFalse();
    }

    [Fact]
    public async Task RestartAsync_AfterDispose_DoesNotStartARun()
    {
        // Arrange
        LeaseLoop loop = CreateLoop(_ => Period);
        await loop.DisposeAsync();

        // Act
        await loop.RestartAsync(TimeSpan.Zero);

        // Assert
        loop.IsRunning.ShouldBeFalse();
        clock.Advance(Period);
        ticks.ShouldBe(0);
    }

    [Fact]
    public async Task StoppingToken_WhenCancelled_EndsTheRun()
    {
        // Arrange
        using var stopping = new CancellationTokenSource();
        await using var loop = new LeaseLoop(clock, _ =>
        {
            Interlocked.Increment(ref ticks);
            return Task.FromResult<TimeSpan?>(Period);
        }, logger, stopping.Token);
        await loop.RestartAsync(Period);

        // Act
        await stopping.CancelAsync();
        clock.Advance(Period);

        // Assert
        ticks.ShouldBe(0);
    }

    private LeaseLoop CreateLoop(Func<int, TimeSpan?> nextDelay) =>
        new(clock, _ => Task.FromResult(nextDelay(Interlocked.Increment(ref ticks))), logger);

    private static Task WaitForTicksAsync(LeaseLoop loop, long count) =>
        loop.WaitForTicksAsync(count).WaitAsync(WaitTimeout);

    private async Task AdvanceAndWaitAsync(LeaseLoop loop, TimeSpan by)
    {
        long before = loop.CompletedTicks;
        clock.Advance(by);
        await WaitForTicksAsync(loop, before + 1);
    }

    private sealed class CapturingLogger : ILogger
    {
        private readonly List<Exception> errors = [];

        public IReadOnlyList<Exception> Errors
        {
            get
            {
                lock (errors)
                    return errors.ToList();
            }
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel >= LogLevel.Error && exception != null)
            {
                lock (errors)
                    errors.Add(exception);
            }
        }
    }
}
