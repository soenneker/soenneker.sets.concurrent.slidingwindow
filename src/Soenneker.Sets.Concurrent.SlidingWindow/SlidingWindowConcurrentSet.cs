using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Soenneker.Atomics.Longs;
using Soenneker.Atomics.ValueBools;
using Soenneker.Extensions.Task;
using Soenneker.Extensions.ValueTask;
using Soenneker.Sets.Concurrent.SlidingWindow.Abstract;

namespace Soenneker.Sets.Concurrent.SlidingWindow;

/// <inheritdoc cref="ISlidingWindowConcurrentSet{T}"/>
public sealed class SlidingWindowConcurrentSet<T> : ISlidingWindowConcurrentSet<T> where T : notnull
{
    private volatile ConcurrentDictionary<T, long>? _index;
    private readonly IEqualityComparer<T>? _comparer;
    private readonly int _capacity;
    private readonly Queue<T>?[] _buckets;
    private Queue<T>? _spareBucket;

    private readonly int _bucketCount;
    private readonly PeriodicTimer _timer;

    private AtomicLong _currentBucketId;
    private readonly Task _pump;

    private ValueAtomicBool _disposed;

    public SlidingWindowConcurrentSet(TimeSpan window, TimeSpan rotationInterval, int capacityHint = 0, IEqualityComparer<T>? comparer = null)
    {
        if (window <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(window));

        if (rotationInterval <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(rotationInterval));

        _bucketCount = checked((int)Math.Ceiling(window.TotalMilliseconds / rotationInterval.TotalMilliseconds));
        if (_bucketCount < 2)
            _bucketCount = 2;

        _buckets = new Queue<T>?[_bucketCount];

        _capacity = capacityHint > 0 ? capacityHint : 31;
        _comparer = comparer;

        _timer = new PeriodicTimer(rotationInterval);
        _pump = Pump();
    }

    public int Count => _index?.Count ?? 0;

    public IEnumerable<T> Values
    {
        get
        {
            ConcurrentDictionary<T, long>? index = _index;
            if (index is null)
                yield break;

            foreach (var entry in index)
                yield return entry.Key;
        }
    }

    public bool TryAdd(T value)
    {
        ThrowIfDisposed();

        // Repeated hits in the current slice need no queue mutation.
        ConcurrentDictionary<T, long>? index = _index;
        long observed = 0;
        bool found = index is not null && index.TryGetValue(value, out observed);
        if (found && observed == _currentBucketId.Read())
            return false;

        lock (_buckets)
        {
            // The private bucket array guards rotation and first publication.
            index ??= _index ??= new ConcurrentDictionary<T, long>(Math.Max(2, Environment.ProcessorCount), _capacity, _comparer);
            long currentId = _currentBucketId.Read();
            bool added;
            while (true)
            {
                if (!found && index.TryAdd(value, currentId))
                {
                    added = true;
                    break;
                }

                if (found && observed == currentId)
                    return false;

                if (found && index.TryUpdate(value, currentId, observed))
                {
                    added = false;
                    break;
                }

                // Another writer or the expiry pump changed the observed entry.
                found = index.TryGetValue(value, out observed);
            }

            int slot = (int)(currentId % _bucketCount);
            (_buckets[slot] ??= new Queue<T>()).Enqueue(value);
            return added;
        }
    }

    public bool Contains(T value)
    {
        ThrowIfDisposed();

        ConcurrentDictionary<T, long>? index = _index;
        if (index is null)
        {
            ArgumentNullException.ThrowIfNull(value, "key");
            return false;
        }

        if (!index.TryGetValue(value, out long lastId))
            return false;

        long currentId = _currentBucketId.Read();
        return (currentId - lastId) < _bucketCount;
    }

    public bool TryRemove(T value)
    {
        ThrowIfDisposed();
        ConcurrentDictionary<T, long>? index = _index;
        if (index is null)
        {
            ArgumentNullException.ThrowIfNull(value, "key");
            return false;
        }

        return index.ContainsKey(value) && index.TryRemove(value, out _);
    }

    public T[] ToArray() => _index?.Keys.ToArray() ?? Array.Empty<T>();

    private async Task Pump()
    {
        while (await _timer.WaitForNextTickAsync().NoSync())
            Rotate();
    }

    private void Rotate()
    {
        Queue<T>? queue;
        long expiring;
        lock (_buckets)
        {
            // Detach the old queue before a writer can publish into the reused slot.
            long current = _currentBucketId.Increment();
            expiring = current - _bucketCount;
            int slot = (int)(current % _bucketCount);
            queue = _buckets[slot];
            _buckets[slot] = _spareBucket;
            _spareBucket = null;
        }

        if (queue is null)
            return;

        ConcurrentDictionary<T, long> index = _index!;
        while (queue.TryDequeue(out T? value))
        {
            // Only remove if it still points to the expiring slice.
            index.TryRemove(new KeyValuePair<T, long>(value, expiring));
        }

        // Only the timer pump accesses the spare, after all old entries are drained.
        _spareBucket = queue;
    }

    private void ThrowIfDisposed()
    {
        if (_disposed.Value)
            throw new ObjectDisposedException(nameof(SlidingWindowConcurrentSet<T>));
    }

    /// <summary>
    /// Releases resources used by the current instance.
    /// </summary>
    public void Dispose()
    {
        if (!_disposed.TrySetTrue())
            return;

        _timer.Dispose();
    }

    /// <summary>
    /// Asynchronously releases resources used by the current instance.
    /// </summary>
    /// <returns>A task that represents the asynchronous operation.</returns>
    public async ValueTask DisposeAsync()
    {
        if (!_disposed.TrySetTrue())
            return;

        // Disposing the timer also completes any pending tick with false.
        _timer.Dispose();
        await _pump.NoSync();
    }
}
