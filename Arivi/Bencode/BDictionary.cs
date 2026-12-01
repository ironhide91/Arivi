using System;
using System.Buffers;
using System.Collections;
using System.Collections.Generic;
using System.Text;

namespace Arivi.Bencode;

public sealed class BDictionary : BValue, IReadOnlyCollection<KeyValuePair<BString, BValue>>
{
    private const int StackKeyBytes = 256;

    private readonly List<KeyValuePair<BString, BValue>> _entries;

    internal BDictionary(List<KeyValuePair<BString, BValue>> entries) => _entries = entries;

    public int Count => _entries.Count;

    /// <summary>Allocation-free lookup by raw key bytes (use a <c>"info"u8</c> literal).</summary>
    public bool TryGetValue(ReadOnlySpan<byte> key, out BValue value)
    {
        foreach (var (k, v) in _entries)
        {
            if (k.ValueEquals(key))
            {
                value = v;
                return true;
            }
        }

        value = null;
        return false;
    }

    /// <summary>
    /// Lookup by string key, encoded as UTF-8. Allocation-free for keys up to 256 bytes;
    /// longer keys use a pooled buffer. A null key is simply not found.
    /// </summary>
    public bool TryGetValue(string key, out BValue value)
    {
        if (key is null)
        {
            value = null;
            return false;
        }

        int length = Encoding.UTF8.GetByteCount(key);

        byte[]? rented = null;
        Span<byte> buffer = length <= StackKeyBytes
            ? stackalloc byte[StackKeyBytes]
            : (rented = ArrayPool<byte>.Shared.Rent(length));

        try
        {
            // A rented array can be larger than requested, so slice to the bytes actually written.
            int written = Encoding.UTF8.GetBytes(key, buffer);
            return TryGetValue(buffer[..written], out value);
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }
    }

    /// <summary>Typed lookup: false if the key is missing or the value is a different bencode type.</summary>
    public bool TryGetValue<T>(string key, out T value) where T : BValue
    {
        value = TryGetValue(key, out BValue raw) ? raw as T : null;
        return value is not null;
    }

    /// <summary>Typed lookup by raw key bytes.</summary>
    public bool TryGetValue<T>(ReadOnlySpan<byte> key, out T value) where T : BValue
    {
        value = TryGetValue(key, out BValue raw) ? raw as T : null;
        return value is not null;
    }

    public bool ContainsKey(string key) => TryGetValue(key, out BValue _);

    public List<KeyValuePair<BString, BValue>>.Enumerator GetEnumerator() =>
        _entries.GetEnumerator();

    IEnumerator<KeyValuePair<BString, BValue>> IEnumerable<KeyValuePair<BString, BValue>>.GetEnumerator() =>
        GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}