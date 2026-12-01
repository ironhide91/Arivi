using System;
using System.Buffers;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Arivi.Storage.Buffers;

/// <summary>
/// A process-wide, byte-bounded pool. Buffers are allocated lazily, rounded to
/// power-of-two size classes, and retained for reuse until the retention limit
/// is reached. RentAsync applies backpressure rather than exceeding the hard
/// allocation limit.
/// </summary>
public sealed class BoundedBytePool : IDisposable
{
    private const int DefaultMinimumBufferSize = 16 * 1024;

    private readonly object _gate = new();
    private readonly SortedDictionary<int, Stack<byte[]>> _available = new();
    private readonly long _maximumAllocatedBytes;
    private readonly long _maximumRetainedBytes;
    private readonly int _minimumBufferSize;
    private readonly int _maximumBufferSize;

    private TaskCompletionSource _changed = NewSignal();
    private long _allocatedBytes;
    private long _retainedBytes;
    private long _inUseBytes;
    private long _peakInUseBytes;
    private long _allocationCount;
    private long _reuseCount;
    private long _rentCount;
    private long _waitCount;
    private long _discardCount;
    private bool _disposed;

    public BoundedBytePool(
        long maximumAllocatedBytes,
        long maximumRetainedBytes,
        int minimumBufferSize = DefaultMinimumBufferSize,
        int maximumBufferSize = 16 * 1024 * 1024)
    {
        if (maximumAllocatedBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(maximumAllocatedBytes));
        if (maximumRetainedBytes < 0 || maximumRetainedBytes > maximumAllocatedBytes)
            throw new ArgumentOutOfRangeException(nameof(maximumRetainedBytes));
        if (minimumBufferSize <= 0 || !IsPowerOfTwo(minimumBufferSize))
            throw new ArgumentOutOfRangeException(nameof(minimumBufferSize), "Must be a positive power of two.");
        if (maximumBufferSize < minimumBufferSize || !IsPowerOfTwo(maximumBufferSize))
            throw new ArgumentOutOfRangeException(nameof(maximumBufferSize), "Must be a power of two at least as large as minimumBufferSize.");

        _maximumAllocatedBytes = maximumAllocatedBytes;
        _maximumRetainedBytes = maximumRetainedBytes;
        _minimumBufferSize = minimumBufferSize;
        _maximumBufferSize = maximumBufferSize;
    }

    /// <summary>
    /// Rents a buffer whose capacity is at least minimumLength. The pool never
    /// allocates beyond its configured maximum; callers wait when all capacity
    /// is currently in use.
    /// </summary>
    public async ValueTask<PooledByteBuffer> RentAsync(
        int minimumLength,
        CancellationToken cancellationToken = default)
    {
        int capacity = GetCapacity(minimumLength);

        while (true)
        {
            Task waitTask;
            lock (_gate)
            {
                ThrowIfDisposed();

                byte[]? buffer = TryRentUnderLock(capacity);
                if (buffer is not null)
                    return new PooledByteBuffer(this, buffer, minimumLength);

                _waitCount++;
                waitTask = _changed.Task;
            }

            await waitTask.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Attempts an immediate rent. Returns false instead of waiting when the
    /// pool cannot satisfy the request without exceeding its hard limit.
    /// </summary>
    public bool TryRent(int minimumLength, out PooledByteBuffer? owner)
    {
        int capacity = GetCapacity(minimumLength);

        lock (_gate)
        {
            ThrowIfDisposed();
            byte[]? buffer = TryRentUnderLock(capacity);
            if (buffer is null)
            {
                owner = null;
                return false;
            }

            owner = new PooledByteBuffer(this, buffer, minimumLength);
            return true;
        }
    }

    public BytePoolStatistics GetStatistics()
    {
        lock (_gate)
        {
            return new BytePoolStatistics(
                _maximumAllocatedBytes,
                _maximumRetainedBytes,
                _allocatedBytes,
                _retainedBytes,
                _inUseBytes,
                _peakInUseBytes,
                _allocationCount,
                _reuseCount,
                _rentCount,
                _waitCount,
                _discardCount);
        }
    }

    private byte[]? TryRentUnderLock(int capacity)
    {
        if (_available.TryGetValue(capacity, out Stack<byte[]>? bucket) && bucket.Count > 0)
        {
            byte[] reused = bucket.Pop();
            _retainedBytes -= reused.Length;
            _inUseBytes += reused.Length;
            _reuseCount++;
            _rentCount++;
            UpdatePeakUnderLock();
            return reused;
        }

        // Cached buffers are expendable. Evict them to make room for a larger
        // request before making the caller wait.
        while (_allocatedBytes + capacity > _maximumAllocatedBytes && EvictOneUnderLock())
        {
        }

        if (_allocatedBytes + capacity > _maximumAllocatedBytes)
            return null;

        byte[] created = GC.AllocateUninitializedArray<byte>(capacity);
        _allocatedBytes += capacity;
        _inUseBytes += capacity;
        _allocationCount++;
        _rentCount++;
        UpdatePeakUnderLock();
        return created;
    }

    private void Return(byte[] buffer)
    {
        lock (_gate)
        {
            _inUseBytes -= buffer.Length;

            if (!_disposed && buffer.Length <= _maximumRetainedBytes - _retainedBytes)
            {
                if (!_available.TryGetValue(buffer.Length, out Stack<byte[]>? bucket))
                {
                    bucket = new Stack<byte[]>();
                    _available.Add(buffer.Length, bucket);
                }

                bucket.Push(buffer);
                _retainedBytes += buffer.Length;
            }
            else
            {
                _allocatedBytes -= buffer.Length;
                _discardCount++;
            }

            PulseWaitersUnderLock();
        }
    }

    private bool EvictOneUnderLock()
    {
        foreach (KeyValuePair<int, Stack<byte[]>> pair in _available.Reverse().ToArray())
        {
            if (pair.Value.Count == 0)
                continue;

            byte[] evicted = pair.Value.Pop();
            _allocatedBytes -= evicted.Length;
            _retainedBytes -= evicted.Length;
            _discardCount++;

            if (pair.Value.Count == 0)
                _available.Remove(pair.Key);

            return true;
        }

        return false;
    }

    private int GetCapacity(int minimumLength)
    {
        if (minimumLength <= 0)
            throw new ArgumentOutOfRangeException(nameof(minimumLength));
        if (minimumLength > _maximumBufferSize)
            throw new ArgumentOutOfRangeException(nameof(minimumLength),
                $"Requested size exceeds the maximum buffer size of {_maximumBufferSize} bytes.");

        int capacity = _minimumBufferSize;
        while (capacity < minimumLength)
            capacity = checked(capacity * 2);

        return capacity;
    }

    private void UpdatePeakUnderLock()
    {
        if (_inUseBytes > _peakInUseBytes)
            _peakInUseBytes = _inUseBytes;
    }

    private void PulseWaitersUnderLock()
    {
        TaskCompletionSource previous = _changed;
        _changed = NewSignal();
        previous.TrySetResult();
    }

    private static TaskCompletionSource NewSignal() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static bool IsPowerOfTwo(int value) =>
        (value & (value - 1)) == 0;

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;

            _disposed = true;
            foreach (Stack<byte[]> bucket in _available.Values)
            {
                while (bucket.Count > 0)
                    bucket.Pop();
            }

            _available.Clear();
            _allocatedBytes -= _retainedBytes;
            _retainedBytes = 0;
            PulseWaitersUnderLock();
        }
    }

    public sealed class PooledByteBuffer : IMemoryOwner<byte>
    {
        private BoundedBytePool? _pool;
        private byte[]? _buffer;

        internal PooledByteBuffer(BoundedBytePool pool, byte[] buffer, int length)
        {
            _pool = pool;
            _buffer = buffer;
            Length = length;
        }

        /// <summary>The requested usable length, not the rounded capacity.</summary>
        public int Length { get; }

        public int Capacity => GetBuffer().Length;

        public Memory<byte> Memory => GetBuffer().AsMemory(0, Length);

        private byte[] GetBuffer() =>
            Volatile.Read(ref _buffer) ??
            throw new ObjectDisposedException(nameof(PooledByteBuffer));

        public void Dispose()
        {
            byte[]? buffer = Interlocked.Exchange(ref _buffer, null);
            BoundedBytePool? pool = Interlocked.Exchange(ref _pool, null);

            if (buffer is not null && pool is not null)
                pool.Return(buffer);
        }
    }
}

public readonly record struct BytePoolStatistics(
    long MaximumAllocatedBytes,
    long MaximumRetainedBytes,
    long AllocatedBytes,
    long RetainedBytes,
    long InUseBytes,
    long PeakInUseBytes,
    long AllocationCount,
    long ReuseCount,
    long RentCount,
    long WaitCount,
    long DiscardCount);
