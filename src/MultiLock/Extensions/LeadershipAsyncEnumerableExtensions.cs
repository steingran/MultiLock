using System.Runtime.CompilerServices;

namespace MultiLock.Extensions;

/// <summary>
/// Provides extension methods for working with async enumerable streams of leadership change events.
/// </summary>
public static class LeadershipAsyncEnumerableExtensions
{
    /// <summary>
    /// Filters leadership change events based on a predicate.
    /// </summary>
    /// <param name="source">The source async enumerable.</param>
    /// <param name="predicate">A function to test each element for a condition.</param>
    /// <param name="cancellationToken">A token to cancel the enumeration.</param>
    /// <returns>An async enumerable that contains elements from the input sequence that satisfy the condition.</returns>
    public static async IAsyncEnumerable<LeadershipChangedEventArgs> Where(
        this IAsyncEnumerable<LeadershipChangedEventArgs> source,
        Func<LeadershipChangedEventArgs, bool> predicate,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(predicate);

        await foreach (LeadershipChangedEventArgs item in source.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            if (predicate(item))
            {
                yield return item;
            }
        }
    }

    /// <summary>
    /// Projects each leadership change event into a new form.
    /// </summary>
    /// <typeparam name="TResult">The type of the value returned by the selector.</typeparam>
    /// <param name="source">The source async enumerable.</param>
    /// <param name="selector">A transform function to apply to each element.</param>
    /// <param name="cancellationToken">A token to cancel the enumeration.</param>
    /// <returns>An async enumerable whose elements are the result of invoking the transform function on each element of source.</returns>
    public static async IAsyncEnumerable<TResult> Select<TResult>(
        this IAsyncEnumerable<LeadershipChangedEventArgs> source,
        Func<LeadershipChangedEventArgs, TResult> selector,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(selector);

        await foreach (LeadershipChangedEventArgs item in source.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            yield return selector(item);
        }
    }

    /// <summary>
    /// Returns a specified number of contiguous elements from the start of the sequence.
    /// </summary>
    /// <param name="source">The source async enumerable.</param>
    /// <param name="count">The number of elements to return.</param>
    /// <param name="cancellationToken">A token to cancel the enumeration.</param>
    /// <returns>An async enumerable that contains the specified number of elements from the start of the input sequence.</returns>
    public static async IAsyncEnumerable<LeadershipChangedEventArgs> Take(
        this IAsyncEnumerable<LeadershipChangedEventArgs> source,
        int count,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentOutOfRangeException.ThrowIfNegative(count);

        if (count == 0)
        {
            yield break;
        }

        int taken = 0;
        await foreach (LeadershipChangedEventArgs item in source.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            yield return item;
            taken++;

            if (taken >= count)
            {
                yield break;
            }
        }
    }

    /// <summary>
    /// Bypasses a specified number of elements in the sequence and then returns the remaining elements.
    /// </summary>
    /// <param name="source">The source async enumerable.</param>
    /// <param name="count">The number of elements to skip before returning the remaining elements.</param>
    /// <param name="cancellationToken">A token to cancel the enumeration.</param>
    /// <returns>An async enumerable that contains the elements that occur after the specified index in the input sequence.</returns>
    public static async IAsyncEnumerable<LeadershipChangedEventArgs> Skip(
        this IAsyncEnumerable<LeadershipChangedEventArgs> source,
        int count,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentOutOfRangeException.ThrowIfNegative(count);

        int skipped = 0;
        await foreach (LeadershipChangedEventArgs item in source.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            if (skipped < count)
            {
                skipped++;
                continue;
            }

            yield return item;
        }
    }

    /// <summary>
    /// Drops events whose current status is the same as the current status of the last emitted event.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Two statuses are the same when they have the same <see cref="LeadershipStatus.IsLeader"/> value and the same
    /// <see cref="LeaderInfo.LeaderId"/> for <see cref="LeadershipStatus.CurrentLeader"/> (compared ordinally).
    /// A status with no known leader is the same as another status with no known leader.
    /// Timestamps, such as heartbeat and election attempt times, and leader metadata are not compared.
    /// </para>
    /// <para>
    /// The first event is always emitted. Each later event is compared with the last emitted event, so the
    /// filters before this operator decide which events are consecutive.
    /// </para>
    /// </remarks>
    /// <param name="source">The source async enumerable.</param>
    /// <param name="cancellationToken">A token to cancel the enumeration.</param>
    /// <returns>An async enumerable that contains the events whose status differs from the status of the previous emitted event.</returns>
    public static async IAsyncEnumerable<LeadershipChangedEventArgs> DistinctUntilChanged(
        this IAsyncEnumerable<LeadershipChangedEventArgs> source,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);

        LeadershipStatus? previous = null;

        await foreach (LeadershipChangedEventArgs item in source.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            if (previous is null || !IsSameStatus(item.CurrentStatus, previous))
            {
                yield return item;
                previous = item.CurrentStatus;
            }
        }
    }

    /// <summary>
    /// Compares the parts of two statuses that <see cref="DistinctUntilChanged"/> treats as significant:
    /// whether this instance is the leader, and which participant is the leader.
    /// </summary>
    private static bool IsSameStatus(LeadershipStatus x, LeadershipStatus y) =>
        x.IsLeader == y.IsLeader
        && string.Equals(x.CurrentLeader?.LeaderId, y.CurrentLeader?.LeaderId, StringComparison.Ordinal);

    /// <summary>
    /// Performs an action on each element of the async enumerable sequence.
    /// </summary>
    /// <param name="source">The source async enumerable.</param>
    /// <param name="action">The action to perform on each element.</param>
    /// <param name="cancellationToken">A token to cancel the enumeration.</param>
    /// <returns>A task that represents the asynchronous operation.</returns>
    public static async Task ForEachAsync(
        this IAsyncEnumerable<LeadershipChangedEventArgs> source,
        Action<LeadershipChangedEventArgs> action,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(action);

        await foreach (LeadershipChangedEventArgs item in source.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            action(item);
        }
    }

    /// <summary>
    /// Performs an asynchronous action on each element of the async enumerable sequence.
    /// </summary>
    /// <param name="source">The source async enumerable.</param>
    /// <param name="action">The asynchronous action to perform on each element.</param>
    /// <param name="cancellationToken">A token to cancel the enumeration.</param>
    /// <returns>A task that represents the asynchronous operation.</returns>
    public static async Task ForEachAsync(
        this IAsyncEnumerable<LeadershipChangedEventArgs> source,
        Func<LeadershipChangedEventArgs, Task> action,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(action);

        await foreach (LeadershipChangedEventArgs item in source.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            await action(item).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Buffers leadership change events by count.
    /// </summary>
    /// <param name="source">The source async enumerable.</param>
    /// <param name="count">The maximum number of elements to buffer.</param>
    /// <param name="cancellationToken">A token to cancel the enumeration.</param>
    /// <returns>An async enumerable that yields lists of buffered elements.</returns>
    public static async IAsyncEnumerable<IReadOnlyList<LeadershipChangedEventArgs>> Buffer(
        this IAsyncEnumerable<LeadershipChangedEventArgs> source,
        int count,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentOutOfRangeException.ThrowIfLessThan(count, 1);

        var buffer = new List<LeadershipChangedEventArgs>(count);

        await foreach (LeadershipChangedEventArgs item in source.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            buffer.Add(item);

            if (buffer.Count >= count)
            {
                yield return buffer.AsReadOnly();
                buffer.Clear();
            }
        }

        // Yield remaining items if any
        if (buffer.Count > 0)
        {
            yield return buffer.AsReadOnly();
        }
    }

    /// <summary>
    /// Buffers leadership change events by time window.
    /// </summary>
    /// <param name="source">The source async enumerable.</param>
    /// <param name="timeSpan">The time span for each buffer window.</param>
    /// <param name="cancellationToken">A token to cancel the enumeration.</param>
    /// <returns>An async enumerable that yields lists of buffered elements.</returns>
    /// <remarks>The time window is measured with the system clock (<see cref="TimeProvider.System"/>).</remarks>
    public static IAsyncEnumerable<IReadOnlyList<LeadershipChangedEventArgs>> Buffer(
        this IAsyncEnumerable<LeadershipChangedEventArgs> source,
        TimeSpan timeSpan,
        CancellationToken cancellationToken = default)
        => Buffer(source, timeSpan, TimeProvider.System, cancellationToken);

    /// <summary>
    /// Buffers leadership change events by time window.
    /// </summary>
    /// <param name="source">The source async enumerable.</param>
    /// <param name="timeSpan">The time span for each buffer window.</param>
    /// <param name="timeProvider">The clock that measures the time window.</param>
    /// <param name="cancellationToken">A token to cancel the enumeration.</param>
    /// <returns>An async enumerable that yields lists of buffered elements.</returns>
    public static async IAsyncEnumerable<IReadOnlyList<LeadershipChangedEventArgs>> Buffer(
        this IAsyncEnumerable<LeadershipChangedEventArgs> source,
        TimeSpan timeSpan,
        TimeProvider timeProvider,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(timeSpan, TimeSpan.Zero);
        ArgumentNullException.ThrowIfNull(timeProvider);

        var buffer = new List<LeadershipChangedEventArgs>();
        DateTimeOffset lastFlush = timeProvider.GetUtcNow();

        await foreach (LeadershipChangedEventArgs item in source.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            buffer.Add(item);
            DateTimeOffset now = timeProvider.GetUtcNow();

            if ((now - lastFlush) >= timeSpan)
            {
                yield return buffer.AsReadOnly();
                buffer.Clear();
                lastFlush = now;
            }
        }

        // Yield remaining items if any
        if (buffer.Count > 0)
        {
            yield return buffer.AsReadOnly();
        }
    }

    /// <summary>
    /// Throttles the stream to emit at most one event per time window.
    /// The first event in each window is emitted immediately, subsequent events are ignored until the next window.
    /// </summary>
    /// <param name="source">The source async enumerable.</param>
    /// <param name="timeSpan">The throttle time window.</param>
    /// <param name="cancellationToken">A token to cancel the enumeration.</param>
    /// <returns>An async enumerable that yields throttled events.</returns>
    /// <remarks>The time window is measured with the system clock (<see cref="TimeProvider.System"/>).</remarks>
    public static IAsyncEnumerable<LeadershipChangedEventArgs> Throttle(
        this IAsyncEnumerable<LeadershipChangedEventArgs> source,
        TimeSpan timeSpan,
        CancellationToken cancellationToken = default)
        => Throttle(source, timeSpan, TimeProvider.System, cancellationToken);

    /// <summary>
    /// Throttles the stream to emit at most one event per time window.
    /// The first event in each window is emitted immediately, subsequent events are ignored until the next window.
    /// </summary>
    /// <param name="source">The source async enumerable.</param>
    /// <param name="timeSpan">The throttle time window.</param>
    /// <param name="timeProvider">The clock that measures the time window.</param>
    /// <param name="cancellationToken">A token to cancel the enumeration.</param>
    /// <returns>An async enumerable that yields throttled events.</returns>
    public static async IAsyncEnumerable<LeadershipChangedEventArgs> Throttle(
        this IAsyncEnumerable<LeadershipChangedEventArgs> source,
        TimeSpan timeSpan,
        TimeProvider timeProvider,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(timeSpan, TimeSpan.Zero);
        ArgumentNullException.ThrowIfNull(timeProvider);

        DateTimeOffset? lastEmitTime = null;

        await foreach (LeadershipChangedEventArgs item in source.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            DateTimeOffset now = timeProvider.GetUtcNow();

            if (lastEmitTime == null || (now - lastEmitTime.Value) >= timeSpan)
            {
                yield return item;
                lastEmitTime = now;
            }
        }
    }

    /// <summary>
    /// Debounces the stream: emits an event only when the time window passes with no newer event.
    /// An event that a newer event follows within the window is dropped, and the window starts again
    /// from the newer event. When the source ends, the pending event (if any) is emitted at once.
    /// </summary>
    /// <param name="source">The source async enumerable.</param>
    /// <param name="timeSpan">The debounce time window.</param>
    /// <param name="cancellationToken">A token to cancel the enumeration.</param>
    /// <returns>An async enumerable that yields debounced events.</returns>
    /// <remarks>The time window is measured with the system clock (<see cref="TimeProvider.System"/>).</remarks>
    public static IAsyncEnumerable<LeadershipChangedEventArgs> Debounce(
        this IAsyncEnumerable<LeadershipChangedEventArgs> source,
        TimeSpan timeSpan,
        CancellationToken cancellationToken = default)
        => Debounce(source, timeSpan, TimeProvider.System, cancellationToken);

    /// <summary>
    /// Debounces the stream: emits an event only when the time window passes with no newer event.
    /// An event that a newer event follows within the window is dropped, and the window starts again
    /// from the newer event. When the source ends, the pending event (if any) is emitted at once.
    /// </summary>
    /// <param name="source">The source async enumerable.</param>
    /// <param name="timeSpan">The debounce time window.</param>
    /// <param name="timeProvider">The clock that measures the time window.</param>
    /// <param name="cancellationToken">A token to cancel the enumeration.</param>
    /// <returns>An async enumerable that yields debounced events.</returns>
    public static async IAsyncEnumerable<LeadershipChangedEventArgs> Debounce(
        this IAsyncEnumerable<LeadershipChangedEventArgs> source,
        TimeSpan timeSpan,
        TimeProvider timeProvider,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(timeSpan, TimeSpan.Zero);
        ArgumentNullException.ThrowIfNull(timeProvider);

        using var sourceCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        IAsyncEnumerator<LeadershipChangedEventArgs> enumerator = source.GetAsyncEnumerator(sourceCts.Token);
        Task<bool>? pendingRead = null;
        CancellationTokenSource? windowCts = null;

        try
        {
            if (!await enumerator.MoveNextAsync().ConfigureAwait(false))
                yield break;

            while (true)
            {
                LeadershipChangedEventArgs latest = enumerator.Current;

                // Start the window before the next read, so that a source that moves the clock while it
                // produces the next event cannot make that event look like it arrived inside the window.
                windowCts?.Dispose();
                windowCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                Task window = Task.Delay(timeSpan, timeProvider, windowCts.Token);
                pendingRead = enumerator.MoveNextAsync().AsTask();

                await Task.WhenAny(pendingRead, window).ConfigureAwait(false);

                // Check the window first: when both are complete, the window ended before the next event.
                if (window.IsCompleted)
                {
                    await window.ConfigureAwait(false); // Throws if the caller cancelled.
                    yield return latest;

                    bool hasNext = await pendingRead.ConfigureAwait(false);
                    pendingRead = null;
                    if (!hasNext)
                        yield break;

                    continue;
                }

                // A newer event, or the end of the source, came before the window ended.
                bool hasMore = await pendingRead.ConfigureAwait(false);
                pendingRead = null;
                await windowCts.CancelAsync().ConfigureAwait(false);

                if (!hasMore)
                {
                    yield return latest;
                    yield break;
                }
            }
        }
        finally
        {
            if (windowCts is not null)
            {
                await windowCts.CancelAsync().ConfigureAwait(false);
                windowCts.Dispose();
            }

            // An async iterator cannot be disposed while a read is in flight, so stop the read first.
            if (pendingRead is not null)
            {
                await sourceCts.CancelAsync().ConfigureAwait(false);
                try
                {
                    await pendingRead.ConfigureAwait(false);
                }
                catch
                {
                    // The read was abandoned; its outcome no longer matters.
                }
            }

            await enumerator.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Takes events until this instance becomes the leader.
    /// </summary>
    /// <param name="source">The source async enumerable.</param>
    /// <param name="cancellationToken">A token to cancel the enumeration.</param>
    /// <returns>An async enumerable that yields events until leadership is acquired.</returns>
    public static async IAsyncEnumerable<LeadershipChangedEventArgs> TakeUntilLeader(
        this IAsyncEnumerable<LeadershipChangedEventArgs> source,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);

        await foreach (LeadershipChangedEventArgs item in source.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            yield return item;

            if (item.BecameLeader)
                yield break;
        }
    }

    /// <summary>
    /// Yields events only while this instance is the leader.
    /// </summary>
    /// <param name="source">The source async enumerable.</param>
    /// <param name="cancellationToken">A token to cancel the enumeration.</param>
    /// <returns>An async enumerable that yields events only during leadership.</returns>
    public static async IAsyncEnumerable<LeadershipChangedEventArgs> WhileLeader(
        this IAsyncEnumerable<LeadershipChangedEventArgs> source,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);

        bool isLeader = false;

        await foreach (LeadershipChangedEventArgs item in source.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            if (item.BecameLeader)
            {
                isLeader = true;
                yield return item;
            }
            else if (item.LostLeadership)
            {
                yield return item;
                yield break;
            }
            else if (isLeader)
            {
                yield return item;
            }
        }
    }

    /// <summary>
    /// Executes callbacks when leadership transitions occur.
    /// </summary>
    /// <param name="source">The source async enumerable.</param>
    /// <param name="onAcquired">Action to execute when leadership is acquired.</param>
    /// <param name="onLost">Action to execute when leadership is lost.</param>
    /// <param name="cancellationToken">A token to cancel the enumeration.</param>
    /// <returns>A task that represents the asynchronous operation.</returns>
    public static async Task OnLeadershipTransition(
        this IAsyncEnumerable<LeadershipChangedEventArgs> source,
        Action<LeadershipChangedEventArgs>? onAcquired = null,
        Action<LeadershipChangedEventArgs>? onLost = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);

        await foreach (LeadershipChangedEventArgs item in source.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            if (item.BecameLeader)
            {
                onAcquired?.Invoke(item);
            }
            else if (item.LostLeadership)
            {
                onLost?.Invoke(item);
            }
        }
    }

    /// <summary>
    /// Executes asynchronous callbacks when leadership transitions occur.
    /// </summary>
    /// <param name="source">The source async enumerable.</param>
    /// <param name="onAcquired">Asynchronous action to execute when leadership is acquired.</param>
    /// <param name="onLost">Asynchronous action to execute when leadership is lost.</param>
    /// <param name="cancellationToken">A token to cancel the enumeration.</param>
    /// <returns>A task that represents the asynchronous operation.</returns>
    public static async Task OnLeadershipTransition(
        this IAsyncEnumerable<LeadershipChangedEventArgs> source,
        Func<LeadershipChangedEventArgs, Task>? onAcquired = null,
        Func<LeadershipChangedEventArgs, Task>? onLost = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);

        await foreach (LeadershipChangedEventArgs item in source.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            if (item.BecameLeader && onAcquired != null)
            {
                await onAcquired(item).ConfigureAwait(false);
            }
            else if (item.LostLeadership && onLost != null)
            {
                await onLost(item).ConfigureAwait(false);
            }
        }
    }
}

