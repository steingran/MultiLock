using Microsoft.Extensions.Logging;

namespace MultiLock;

/// <summary>
/// Runs the recurring work that keeps a lease: heartbeats while the lease is held, and acquisition
/// attempts while it is not. <see cref="LeaderElectionService"/> and <see cref="SemaphoreService"/>
/// each own one loop.
/// </summary>
/// <remarks>
/// <para>
/// A run waits for its due time, then calls the tick function again and again. The tick decides what
/// comes next: it returns the delay until the next tick, or <see langword="null"/> to end the run. So a
/// heartbeat that loses the lease returns the acquisition interval, and the loop never has to stop itself.
/// </para>
/// <para>
/// All waits use a <see cref="PeriodicTimer"/> on the injected <see cref="TimeProvider"/>, so a test can
/// drive the loop with a fake clock. Ticks never overlap, and ticks that were missed while a tick ran are
/// combined into one.
/// </para>
/// <para>
/// <see cref="RestartAsync"/> and <see cref="StopAsync"/> wait for the current run to end. Do not call them
/// from inside the tick function: a run cannot wait for itself. A caller that holds a lock that the tick
/// also takes is safe, as long as the tick waits for that lock with the token that the tick receives.
/// </para>
/// </remarks>
internal sealed class LeaseLoop : IAsyncDisposable
{
    private readonly TimeProvider timeProvider;
    private readonly Func<CancellationToken, Task<TimeSpan?>> tick;
    private readonly ILogger logger;
    private readonly CancellationToken stoppingToken;
    private readonly AsyncLocal<bool> insideTick = new();
    private readonly object gate = new();

    // All fields below are read and written only while gate is held.
    private Run? current;
    private bool disposed;
    private long completedTicks;
    private TaskCompletionSource tickSignal = NewSignal();

    /// <summary>
    /// Initializes a new instance of the <see cref="LeaseLoop"/> class.
    /// </summary>
    /// <param name="timeProvider">The clock for all waits.</param>
    /// <param name="tick">
    /// The recurring work. It returns the delay until the next tick, or <see langword="null"/> to end the run.
    /// The token it receives is cancelled when the run is stopped.
    /// </param>
    /// <param name="logger">The logger for errors that the tick function does not handle.</param>
    /// <param name="stoppingToken">A token that ends every run when it is cancelled.</param>
    public LeaseLoop(
        TimeProvider timeProvider,
        Func<CancellationToken, Task<TimeSpan?>> tick,
        ILogger logger,
        CancellationToken stoppingToken = default)
    {
        this.timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        this.tick = tick ?? throw new ArgumentNullException(nameof(tick));
        this.logger = logger ?? throw new ArgumentNullException(nameof(logger));
        this.stoppingToken = stoppingToken;
    }

    /// <summary>
    /// Gets a value indicating whether a run is active.
    /// </summary>
    public bool IsRunning
    {
        get
        {
            lock (gate)
            {
                return current != null;
            }
        }
    }

    /// <summary>
    /// Gets the number of ticks that have completed, for tests. A tick counts as completed when the loop
    /// is ready for the next one: the timer for the next tick is set, or the run has ended by itself.
    /// A tick that is cancelled because the run is stopped does not count.
    /// </summary>
    internal long CompletedTicks
    {
        get
        {
            lock (gate)
            {
                return completedTicks;
            }
        }
    }

    /// <summary>
    /// Waits until <see cref="CompletedTicks"/> is at least <paramref name="count"/>. For tests.
    /// </summary>
    /// <param name="count">The number of completed ticks to wait for.</param>
    /// <param name="cancellationToken">A token to cancel the wait.</param>
    internal async Task WaitForTicksAsync(long count, CancellationToken cancellationToken = default)
    {
        while (true)
        {
            Task signal;
            lock (gate)
            {
                if (completedTicks >= count)
                    return;

                signal = tickSignal.Task;
            }

            await signal.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Ends the current run, if any, and starts a new run whose first tick comes after <paramref name="dueTime"/>.
    /// </summary>
    /// <param name="dueTime">The delay until the first tick. <see cref="TimeSpan.Zero"/> runs it at once.</param>
    /// <returns>A task that completes when the old run has ended and the new run has started.</returns>
    /// <remarks>After <see cref="DisposeAsync"/>, this method does nothing.</remarks>
    public async Task RestartAsync(TimeSpan dueTime)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(dueTime, TimeSpan.Zero);

        await StopAsync().ConfigureAwait(false);

        lock (gate)
        {
            if (disposed)
                return;

            var run = new Run(CancellationTokenSource.CreateLinkedTokenSource(stoppingToken));
            current = run;

            // Set the timer for the first tick here, so that the due time counts from this call. A test that
            // moves its fake clock on after this method returns then always reaches the first tick.
            PeriodicTimer? firstTimer = dueTime > TimeSpan.Zero ? new PeriodicTimer(dueTime, timeProvider) : null;

            // Task.Run, so that a tick that is due at once does not run on the caller's thread.
            run.Task = Task.Run(() => RunAsync(run, firstTimer));
        }
    }

    /// <summary>
    /// Ends the current run, if any, and waits until it has ended.
    /// </summary>
    /// <returns>A task that completes when no run is active.</returns>
    public async Task StopAsync()
    {
        if (insideTick.Value)
        {
            throw new InvalidOperationException(
                "The tick function must not stop or restart its own loop. Return the next delay, or null to end the run.");
        }

        Run? run;
        lock (gate)
        {
            run = current;
            current = null;
        }

        if (run is null)
            return;

        await run.Cancellation.CancelAsync().ConfigureAwait(false);
        await run.Task.ConfigureAwait(false);
        run.Cancellation.Dispose();
    }

    /// <summary>
    /// Ends the current run and prevents new runs.
    /// </summary>
    /// <returns>A task that completes when no run is active.</returns>
    public async ValueTask DisposeAsync()
    {
        lock (gate)
        {
            disposed = true;
        }

        await StopAsync().ConfigureAwait(false);
    }

    /// <param name="run">The run.</param>
    /// <param name="timer">The timer for the first tick, or <see langword="null"/> to run the first tick at once.</param>
    private async Task RunAsync(Run run, PeriodicTimer? timer)
    {
        CancellationToken cancellationToken = run.Cancellation.Token;
        // True when the run ends by itself (the tick returned null, or an error), not because it was stopped.
        bool endedByItself = false;
        try
        {
            if (timer != null)
                await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false);

            while (!cancellationToken.IsCancellationRequested)
            {
                TimeSpan? next = await RunTickAsync(cancellationToken, timer?.Period).ConfigureAwait(false);

                // Check for the end of the run before the stop. A tick that returned null has ended the run, even
                // when a stop came in after it returned: for example, a tick that marks a lease as lost starts a
                // callback that disposes the lease, and that stops this loop. The tick is complete and counts.
                if (next is null)
                {
                    endedByItself = true;
                    return;
                }

                if (cancellationToken.IsCancellationRequested)
                    return;

                // Set the period only when it changes: setting it starts the period again from now, and an
                // unchanged period keeps a fixed rate between ticks.
                if (timer is null)
                    timer = new PeriodicTimer(next.Value, timeProvider);
                else if (timer.Period != next.Value)
                    timer.Period = next.Value;

                // The timer for the next tick is set, so a test may move its fake clock on from here.
                SignalTickCompleted();

                await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The run was stopped.
        }
        catch (Exception ex)
        {
            endedByItself = true;
            logger.LogError(ex, "The lease loop stopped because of an unexpected error");
        }
        finally
        {
            timer?.Dispose();
            EndRun(run, endedByItself);
        }
    }

    /// <summary>
    /// Runs one tick. An unexpected error is logged, and the loop continues with the current period. When
    /// there is no current period yet (the first tick of a run that was due at once), the run ends. When the
    /// run is stopped during the tick, the <see cref="OperationCanceledException"/> propagates.
    /// </summary>
    private async Task<TimeSpan?> RunTickAsync(CancellationToken cancellationToken, TimeSpan? currentPeriod)
    {
        insideTick.Value = true;
        try
        {
            return await tick(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The run was stopped during the tick. Let RunAsync see the stop: a null result here would end
            // the run as if the tick had ended it.
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Unhandled exception in a lease loop tick");
            return currentPeriod;
        }
        finally
        {
            insideTick.Value = false;
        }
    }

    private void EndRun(Run run, bool endedByItself)
    {
        bool stillCurrent;
        lock (gate)
        {
            stillCurrent = ReferenceEquals(current, run);
            if (stillCurrent)
                current = null;
        }

        // StopAsync disposes the token source of a run that it stopped. A run that is still the current run
        // was not stopped, so it disposes its own token source, which removes the link to stoppingToken.
        if (stillCurrent)
            run.Cancellation.Dispose();

        // The last tick of a run that ended by itself is complete now: IsRunning is false. A stopped run
        // completes no tick.
        if (endedByItself)
            SignalTickCompleted();
    }

    private void SignalTickCompleted()
    {
        TaskCompletionSource signal;
        lock (gate)
        {
            completedTicks++;
            signal = tickSignal;
            tickSignal = NewSignal();
        }

        signal.TrySetResult();
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed class Run(CancellationTokenSource cancellation)
    {
        public CancellationTokenSource Cancellation { get; } = cancellation;

        public Task Task { get; set; } = Task.CompletedTask;
    }
}
