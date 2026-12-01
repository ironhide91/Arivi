using System;
using System.Buffers;
using System.Threading;
using System.Threading.Tasks;

namespace Arivi.Buffers;

public sealed class BudgetedArrayPool : IDisposable
{
    private readonly object _gate = new();
    private readonly CancellationTokenSource _shutdownCts = new();
    private readonly SemaphoreSlim _slots;
    private readonly BudgetedArrayPoolOptions _options;
    private bool _disposed;

    public BudgetedArrayPool(BudgetedArrayPoolOptions? options = null)
    {
        _options = (options ?? new BudgetedArrayPoolOptions()) with { };
        _options.Validate();
        _slots = new SemaphoreSlim(_options.MaxSlots, _options.MaxSlots);
    }

    public async ValueTask<IMemoryOwner<byte>> RentBlockAsync(
        int size,
        CancellationToken cancellationToken = default)
    {
        if (size <= 0 || size > _options.SlotByteSize)
            throw new ArgumentOutOfRangeException(nameof(size));

        ThrowIfDisposed();

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            _shutdownCts.Token);

        await _slots.WaitAsync(linkedCts.Token).ConfigureAwait(false);

        byte[]? array = null;
        try
        {
            ThrowIfDisposed();
            array = ArrayPool<byte>.Shared.Rent(size);
            return new Lease(this, array, size);
        }
        catch
        {
            if (array is not null)
                ArrayPool<byte>.Shared.Return(array, clearArray: _options.ClearOnReturn);

            ReleaseSlotIfActive();
            throw;
        }
    }

    private void ReturnLease(byte[] array)
    {
        try
        {
            ArrayPool<byte>.Shared.Return(array, clearArray: _options.ClearOnReturn);
        }
        finally
        {
            ReleaseSlotIfActive();
        }
    }

    private void ReleaseSlotIfActive()
    {
        lock (_gate)
        {
            if (_disposed)
                return;

            try
            {
                _slots.Release();
            }
            catch (ObjectDisposedException)
            {
                // Ignore if disposal raced with teardown.
            }
        }
    }

    private void ThrowIfDisposed()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;

            _disposed = true;
            _shutdownCts.Cancel();
        }

        _shutdownCts.Dispose();
    }

    private sealed class Lease : IMemoryOwner<byte>
    {
        private BudgetedArrayPool? _pool;
        private byte[]? _array;
        private readonly int _length;

        public Lease(BudgetedArrayPool pool, byte[] array, int length)
        {
            _pool = pool;
            _array = array;
            _length = length;
        }

        public Memory<byte> Memory
        {
            get
            {
                var arr = _array ?? throw new ObjectDisposedException(nameof(Lease));
                return arr.AsMemory(0, _length);
            }
        }

        public void Dispose()
        {
            var arr = Interlocked.Exchange(ref _array, null);
            var pool = Interlocked.Exchange(ref _pool, null);
            if (arr is not null && pool is not null)
                pool.ReturnLease(arr);
        }
    }
}