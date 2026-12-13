namespace MultiLock;

/// <summary>
/// Counts the operations that are in progress, so that disposal can wait for them before it disposes the
/// resources they use. Disposal gets a task that completes when the last operation exits, so it waits
/// without polling.
/// </summary>
/// <remarks>
/// <see cref="TryEnter"/> increments the counter before it checks whether the tracker is closed, and
/// <see cref="CloseAndWaitAsync"/> closes the tracker before it reads the counter. Interlocked operations
/// are full fences, so either an operation sees that the tracker is closed and backs out, or the close
/// sees the operation and waits for it.
/// </remarks>
internal sealed class OperationTracker
{
    private readonly TaskCompletionSource drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int active;
    private int closed;

    /// <summary>
    /// Gets the number of operations in progress.
    /// </summary>
    public int Active => Volatile.Read(ref active);

    /// <summary>
    /// Registers an operation. Every call that returns <see langword="true"/> must be paired with <see cref="Exit"/>.
    /// </summary>
    /// <returns><see langword="true"/> if the operation may continue; <see langword="false"/> if the tracker is closed.</returns>
    public bool TryEnter()
    {
        Interlocked.Increment(ref active);
        if (Volatile.Read(ref closed) != 0)
        {
            Exit();
            return false;
        }

        return true;
    }

    /// <summary>
    /// Ends an operation that <see cref="TryEnter"/> registered.
    /// </summary>
    public void Exit()
    {
        if (Interlocked.Decrement(ref active) == 0 && Volatile.Read(ref closed) != 0)
            drained.TrySetResult();
    }

    /// <summary>
    /// Stops new operations from entering.
    /// </summary>
    /// <returns>A task that completes when no operation is in progress.</returns>
    public Task CloseAndWaitAsync()
    {
        Interlocked.Exchange(ref closed, 1);
        if (Volatile.Read(ref active) == 0)
            drained.TrySetResult();

        return drained.Task;
    }
}
