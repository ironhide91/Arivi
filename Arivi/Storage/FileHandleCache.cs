using System;
using System.Collections.Generic;
using Microsoft.Win32.SafeHandles;

namespace Arivi.Storage;

/// <summary>
/// Keeps at most a fixed number of files open, closing the least recently used ones, so a torrent with thousands of
/// files cannot exhaust the OS handle limit.
/// <list type="bullet">
/// <item>Callers borrow a handle as a <see cref="Lease"/>. A handle in use is never closed: evicting it only marks it,
/// and it closes when the last lease is returned. The cache can therefore exceed its capacity briefly, but never
/// closes a handle under a running read or write.</item>
/// <item>Closing a file with unflushed writes does not flush it. Instead the cache remembers it, so
/// <see cref="TakeUnflushed"/> can hand it back for flushing later (durability is explicit, via flush).</item>
/// </list>
/// Thread-safe. Opening a file happens under the lock, which is acceptable because it only happens on a cache miss.
/// </summary>
internal sealed class FileHandleCache(int capacity, Func<int, SafeFileHandle> open) : IDisposable
{
    internal sealed class Entry
    {
        public int Index;
        public SafeFileHandle Handle;
        public int Users;
        public bool Dirty;
        public bool Evicted;
        public LinkedListNode<Entry> Node;
    }

    /// <summary>A borrowed handle. Dispose it to give it back.</summary>
    public readonly struct Lease : IDisposable
    {
        private readonly FileHandleCache _cache;
        private readonly Entry _entry;

        internal Lease(FileHandleCache cache, Entry entry)
        {
            _cache = cache;
            _entry = entry;
        }

        public SafeFileHandle Handle => _entry.Handle;

        /// <summary>Records that the file was written to, so a later flush knows it has work to do.</summary>
        public void MarkDirty() => _cache.MarkDirty(_entry);

        public void Dispose() => _cache.Release(_entry);

        internal void MarkDirtyLocked() => FileHandleCache.MarkDirtyUnderLock(_entry);
    }

    private readonly object _gate = new();
    private readonly Dictionary<int, Entry> _entries = [];
    private readonly LinkedList<Entry> _recent = new();      // front = most recently used
    private readonly HashSet<int> _unflushed = [];           // closed while dirty
    private readonly int _capacity = Math.Max(1, capacity);
    private bool _disposed;

    /// <summary>Files currently held open by the cache.</summary>
    public int OpenCount
    {
        get
        {
            lock (_gate)
                return _entries.Count;
        }
    }

    /// <summary>Borrows the handle for file <paramref name="index"/>, opening it if needed. May throw what opening a file throws.</summary>
    public Lease Acquire(int index)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (_entries.TryGetValue(index, out Entry entry))
            {
                _recent.Remove(entry.Node);
                _recent.AddFirst(entry.Node);
            }
            else
            {
                entry = new Entry { Index = index, Handle = open(index) };
                entry.Node = _recent.AddFirst(entry);
                _entries[index] = entry;
            }

            entry.Users++;
            Trim();
            return new Lease(this, entry);
        }
    }

    /// <summary>
    /// Takes everything that needs flushing: leases on open files with unflushed writes, and the indices of files that were
    /// closed with unflushed writes. Dispose the leases when done; call <see cref="Requeue"/> for anything that failed to flush.
    /// </summary>
    public (List<Lease> Open, int[] Closed) TakeUnflushed()
    {
        lock (_gate)
        {
            var leases = new List<Lease>();
            foreach (Entry entry in _entries.Values)
            {
                if (!entry.Dirty)
                    continue;

                entry.Dirty = false;     // a write that lands while we flush sets it again
                entry.Users++;
                leases.Add(new Lease(this, entry));
            }

            int[] closed = [.. _unflushed];
            _unflushed.Clear();
            return (leases, closed);
        }
    }

    /// <summary>Puts back work that could not be flushed, so the next flush retries it.</summary>
    public void Requeue(IEnumerable<Lease> leases, IEnumerable<int> closed)
    {
        lock (_gate)
        {
            foreach (Lease lease in leases)
                lease.MarkDirtyLocked();

            foreach (int index in closed)
                _unflushed.Add(index);
        }
    }

    /// <summary>Closes every handle nobody is using.</summary>
    public void CloseIdle()
    {
        lock (_gate)
        {
            foreach (Entry entry in new List<Entry>(_entries.Values))
            {
                if (entry.Users == 0)
                    Evict(entry);
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;

            foreach (Entry entry in new List<Entry>(_entries.Values))
                Evict(entry);
        }
    }

    private void MarkDirty(Entry entry)
    {
        lock (_gate)
            entry.Dirty = true;
    }

    private static void MarkDirtyUnderLock(Entry entry) => entry.Dirty = true;

    private void Release(Entry entry)
    {
        lock (_gate)
        {
            entry.Users--;

            if (entry.Evicted && entry.Users == 0)
                Close(entry);
            else
                Trim();
        }
    }

    // Closes least recently used idle files until we are within capacity. Files in use stay open.
    private void Trim()
    {
        for (LinkedListNode<Entry> node = _recent.Last; node is not null && _entries.Count > _capacity;)
        {
            LinkedListNode<Entry> previous = node.Previous;
            if (node.Value.Users == 0)
                Evict(node.Value);

            node = previous;
        }
    }

    private void Evict(Entry entry)
    {
        _entries.Remove(entry.Index);
        _recent.Remove(entry.Node);

        if (entry.Users == 0)
            Close(entry);
        else
            entry.Evicted = true;    // closes when the last lease is returned
    }

    private void Close(Entry entry)
    {
        if (entry.Dirty)
            _unflushed.Add(entry.Index);

        entry.Handle.Dispose();
    }
}
