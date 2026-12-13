namespace MultiLock;

/// <summary>
/// One <see cref="SemaphoreSlim"/> for each key that is in use in this process. Callers in one process that
/// want the same key wait here, so that only as many of them as the semaphore has slots go to the store.
/// </summary>
/// <remarks>
/// An entry exists only while a caller uses it: <see cref="Rent"/> adds a reference and <see cref="Return"/>
/// removes it, and the entry is removed with its last reference. So the number of entries follows the number
/// of keys in use, not the number of keys ever used.
/// </remarks>
internal sealed class KeyedLocalGate
{
    private readonly int maxCount;
    private readonly Dictionary<string, Entry> entries = new(StringComparer.Ordinal);
    private readonly object gate = new();

    /// <summary>
    /// Initializes a new instance of the <see cref="KeyedLocalGate"/> class.
    /// </summary>
    /// <param name="maxCount">The number of callers for each key that may pass at the same time.</param>
    public KeyedLocalGate(int maxCount)
    {
        this.maxCount = maxCount;
    }

    /// <summary>
    /// Gets the number of keys that are in use. For tests.
    /// </summary>
    internal int Count
    {
        get
        {
            lock (gate)
            {
                return entries.Count;
            }
        }
    }

    /// <summary>
    /// Gets the semaphore of a key and adds a reference to it. Each call must be followed by one call to
    /// <see cref="Return"/> with the same key.
    /// </summary>
    /// <param name="key">The key.</param>
    /// <returns>The semaphore of the key.</returns>
    public SemaphoreSlim Rent(string key)
    {
        lock (gate)
        {
            if (!entries.TryGetValue(key, out Entry? entry))
            {
                entry = new Entry(new SemaphoreSlim(maxCount, maxCount));
                entries[key] = entry;
            }

            entry.References++;
            return entry.Semaphore;
        }
    }

    /// <summary>
    /// Removes a reference that <see cref="Rent"/> added, and removes the entry with its last reference.
    /// </summary>
    /// <param name="key">The key.</param>
    public void Return(string key)
    {
        lock (gate)
        {
            if (!entries.TryGetValue(key, out Entry? entry))
                return;

            entry.References--;
            if (entry.References > 0)
                return;

            // No caller waits on the semaphore or holds a slot of it, because each of them holds a reference.
            entries.Remove(key);
            entry.Semaphore.Dispose();
        }
    }

    private sealed class Entry(SemaphoreSlim semaphore)
    {
        public SemaphoreSlim Semaphore { get; } = semaphore;

        public int References { get; set; }
    }
}
