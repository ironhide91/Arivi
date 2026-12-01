using System;
using System.Buffers;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Arivi.Storage;

/// <summary>
/// Configuration for the bounded byte pool.
/// Buffers are rounded up to power-of-two size classes starting at 16 KiB.
/// </summary>
public sealed class BytePoolOptions
{
    public long InitialCapacityBytes { get; init; } = 16L * 1024 * 1024;
    public long MaximumCapacityBytes { get; init; } = 256L * 1024 * 1024;
    public int InitialBufferSize { get; init; } = 1024 * 1024;
    public int MaximumBufferSize { get; init; } = 16 * 1024 * 1024;
    public bool ClearOnReturn { get; init; }

    internal void Validate()
    {
        if (InitialCapacityBytes < 0)
            throw new ArgumentOutOfRangeException(nameof(InitialCapacityBytes));
        if (MaximumCapacityBytes <= 0 || InitialCapacityBytes > MaximumCapacityBytes)
            throw new ArgumentOutOfRangeException(nameof(MaximumCapacityBytes));
        if (InitialBufferSize <= 0)
            throw new ArgumentOutOfRangeException(nameof(InitialBufferSize));
        if (MaximumBufferSize < 16 * 1024)
            throw new ArgumentOutOfRangeException(nameof(MaximumBufferSize));
        if (InitialBufferSize > MaximumBufferSize)
            throw new ArgumentException("InitialBufferSize cannot exceed MaximumBufferSize.");
        if (InitialCapacityBytes % NormalizeSize(InitialBufferSize) != 0)
            throw new ArgumentException("InitialCapacityBytes must be a multiple of the normalized InitialBufferSize.");
    }

    internal static int NormalizeSize(int minimumSize)
    {
        const int minimumBufferSize = 16 * 1024;
        if (minimumSize <= 0)
            throw new ArgumentOutOfRangeException(nameof(minimumSize));

        var size = minimumBufferSize;
        while (size < minimumSize)
        {
            if (size > int.MaxValue / 2)
                throw new ArgumentOutOfRangeException(nameof(minimumSize));
            size <<= 1;
        }

        return size;
    }
}

/// <summary>A snapshot of byte-pool usage and lifetime counters.</summary>
public readonly record struct BytePoolStatistics(
    long AllocatedBytes,
    long AvailableBytes,
    long InUseBytes,
    long PeakInUseBytes,
    long RentCount,
    long ReuseCount,
    long AllocationCount,
    long WaitCount,
    long ReturnCount);

/// <summary>
/// A bounded, dynamically growing pool for torrent piece and block buffers.
/// The capacity limit includes both rented and cached buffers.
/// </summary>
public sealed class BytePool : IDisposable
{
    private readonly object _gate = new();
    private readonly Dictionary<int, Stack<byte[]>> _buckets = new();
    private readonly BytePoolOptions _options;
    private TaskCompletionSource _changed = NewSignal();

    private long _allocatedBytes;
    private long _availableBytes;
    private long _inUseBytes;
    private long _peakInUseBytes;
    private long _rentCount;
    private long _reuseCount;
    private long _allocationCount;
    private long _waitCount;
    private long _returnCount;
    private bool _disposed;

    public BytePool(BytePoolOptions? options = null)
    {
        _options = options ?? new BytePoolOptions();
        _options.Validate();

        var initialSize = BytePoolOptions.NormalizeSize(_options.InitialBufferSize);
        var count = _options.InitialCapacityBytes / initialSize;

        lock (_gate)
        {
            for (long i = 0; i < count; i++)
            {
                GetBucket(initialSize).Push(new byte[initialSize]);
                _allocatedBytes += initialSize;
                _availableBytes += initialSize;
                _allocationCount++;
            }
        }
    }

    /// <summary>
    /// Rents a buffer with at least <paramref name="minimumSize"/> bytes.
    /// Waits asynchronously when the global capacity limit is reached.
    /// </summary>
    public async ValueTask<IMemoryOwner<byte>> RentAsync(
        int minimumSize,
        CancellationToken cancellationToken = default)
    {
        if (minimumSize <= 0)
            throw new ArgumentOutOfRangeException(nameof(minimumSize));

        var size = BytePoolOptions.NormalizeSize(minimumSize);
        if (size > _options.MaximumBufferSize)
            throw new ArgumentOutOfRangeException(
                nameof(minimumSize),
                $"Requested buffer rounds up to {size} bytes, exceeding the {_options.MaximumBufferSize}-byte maximum.");

        while (true)
        {
            Task waitTask;

            lock (_gate)
            {
                ThrowIfDisposed();
                cancellationToken.ThrowIfCancellationRequested();
                _rentCount++;

                if (_buckets.TryGetValue(size, out var bucket) && bucket.Count != 0)
                {
                    var buffer = bucket.Pop();
                    _availableBytes -= buffer.Length;
                    _inUseBytes += buffer.Length;
                    _reuseCount++;
                    UpdatePeak();
                    return new PooledByteBuffer(this, buffer, minimumSize);
                }

                if (_allocatedBytes + size <= _options.MaximumCapacityBytes)
                {
                    var buffer = new byte[size];
                    _allocatedBytes += size;
                    _inUseBytes += size;
                    _allocationCount++;
                    UpdatePeak();
                    return new PooledByteBuffer(this, buffer, minimumSize);
                }

                _waitCount++;
                waitTask = _changed.Task;
            }

            await waitTask.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    public BytePoolStatistics Statistics
    {
        get
        {
            lock (_gate)
            {
                return new BytePoolStatistics(
                    _allocatedBytes,
                    _availableBytes,
                    _inUseBytes,
                    _peakInUseBytes,
                    _rentCount,
                    _reuseCount,
                    _allocationCount,
                    _waitCount,
                    _returnCount);
            }
        }
    }

    private void Return(byte[] buffer)
    {
        lock (_gate)
        {
            _inUseBytes -= buffer.Length;
            _returnCount++;

            if (_options.ClearOnReturn)
                Array.Clear(buffer, 0, buffer.Length);

            if (_disposed)
            {
                _allocatedBytes -= buffer.Length;
            }
            else
            {
                GetBucket(buffer.Length).Push(buffer);
                _availableBytes += buffer.Length;
            }

            PulseWaiters();
        }
    }

    private Stack<byte[]> GetBucket(int size)
    {
        if (!_buckets.TryGetValue(size, out var bucket))
        {
            bucket = new Stack<byte[]>();
            _buckets.Add(size, bucket);
        }

        return bucket;
    }

    private void UpdatePeak()
    {
        if (_inUseBytes > _peakInUseBytes)
            _peakInUseBytes = _inUseBytes;
    }

    private void PulseWaiters()
    {
        var previous = _changed;
        _changed = NewSignal();
        previous.TrySetResult();
    }

    private static TaskCompletionSource NewSignal() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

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
            foreach (var bucket in _buckets.Values)
                bucket.Clear();

            _allocatedBytes -= _availableBytes;
            _availableBytes = 0;
            PulseWaiters();
        }
    }

    private sealed class PooledByteBuffer : IMemoryOwner<byte>
    {
        private BytePool? _pool;
        private byte[]? _buffer;
        private readonly int _length;

        public PooledByteBuffer(BytePool pool, byte[] buffer, int length)
        {
            _pool = pool;
            _buffer = buffer;
            _length = length;
        }

        public Memory<byte> Memory
        {
            get
            {
                var buffer = _buffer ??
                    throw new ObjectDisposedException(nameof(PooledByteBuffer));
                return buffer.AsMemory(0, _length);
            }
        }

        public void Dispose()
        {
            var buffer = Interlocked.Exchange(ref _buffer, null);
            var pool = Interlocked.Exchange(ref _pool, null);

            if (buffer is not null && pool is not null)
                pool.Return(buffer);
        }
    }
}