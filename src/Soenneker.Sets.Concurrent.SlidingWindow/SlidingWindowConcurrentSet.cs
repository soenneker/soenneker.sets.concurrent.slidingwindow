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
    private readonly ConcurrentDictionary<T, long> _index;
    private readonly Queue<T>?[] _buckets;
    private readonly object _rotationGate = new();
    private Queue<T>? _spareBucket;

    private readonly int _bucketCount;
    private readonly PeriodicTimer _timer;
    private readonly CancellationTokenSource _cts = new();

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

        int concurrencyLevel = Math.Max(2, Environment.ProcessorCount);

        _index = capacityHint > 0
            ? new ConcurrentDictionary<T, long>(concurrencyLevel, capacityHint, comparer)
            : new ConcurrentDictionary<T, long>(concurrencyLevel, 31, comparer);

        _timer = new PeriodicTimer(rotationInterval);
        _pump = Pump();
    }

    public int Count => _index.Count;

    public IEnumerable<T> Values
    {
        get
        {
            foreach (var entry in _index)
                yield return entry.Key;
        }
    }

    public bool TryAdd(T value)
    {
        ThrowIfDisposed();

        // Repeated hits in the current slice need no queue mutation.
        if (_index.TryGetValue(value, out long observed) && observed == _currentBucketId.Read())
            return false;

        lock (_rotationGate)
        {
            long currentId = _currentBucketId.Read();
            bool added;
            while (true)
            {
                if (_index.TryGetValue(value, out long previousId))
                {
                    if (previousId == currentId)
                        return false;

                    if (!_index.TryUpdate(value, currentId, previousId))
                        continue;

                    added = false;
                    break;
                }

                if (_index.TryAdd(value, currentId))
                {
                    added = true;
                    break;
                }
            }

            int slot = (int)(currentId % _bucketCount);
            (_buckets[slot] ??= new Queue<T>()).Enqueue(value);
            return added;
        }
    }

    public bool Contains(T value)
    {
        ThrowIfDisposed();

        if (!_index.TryGetValue(value, out long lastId))
            return false;

        long currentId = _currentBucketId.Read();
        return (currentId - lastId) < _bucketCount;
    }

    public bool TryRemove(T value)
    {
        ThrowIfDisposed();
        return _index.TryRemove(value, out _);
    }

    public T[] ToArray() => _index.Keys.ToArray();

    private async Task Pump()
    {
        try
        {
            while (await _timer.WaitForNextTickAsync(_cts.Token).NoSync())
            {
                Rotate();
            }
        }
        catch (OperationCanceledException)
        {
            // expected on dispose
        }
    }

    private void Rotate()
    {
        Queue<T>? queue;
        long expiring;
        lock (_rotationGate)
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

        while (queue.TryDequeue(out T? value))
        {
            // Only remove if it still points to the expiring slice.
            _index.TryRemove(new KeyValuePair<T, long>(value, expiring));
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

        _cts.Cancel();
        _timer.Dispose();
        _cts.Dispose();
    }

    /// <summary>
    /// Asynchronously releases resources used by the current instance.
    /// </summary>
    /// <returns>A task that represents the asynchronous operation.</returns>
    public async ValueTask DisposeAsync()
    {
        if (!_disposed.TrySetTrue())
            return;

        await _cts.CancelAsync().NoSync();
        _timer.Dispose();

        try
        {
            await _pump.NoSync();
        }
        catch (OperationCanceledException)
        {
        }

        _cts.Dispose();
    }
}
