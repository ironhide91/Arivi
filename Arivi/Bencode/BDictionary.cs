#nullable enable
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Text;

namespace Arivi.Bencode;

public sealed class BDictionary : BValue, IReadOnlyCollection<KeyValuePair<BString, BValue>>
{
    private const int StackKeyBytes = 256;

    private readonly List<KeyValuePair<BString, BValue>> _entries;

    internal BDictionary(List<KeyValuePair<BString, BValue>> entries) => _entries = entries;

    public int Count => _entries.Count;

    public BValue this[string key] =>
        TryGetValue(key, out BValue? value) ? value : throw new KeyNotFoundException(key);

    /// <summary>Allocation-free lookup by raw key bytes (use a <c>"info"u8</c> literal).</summary>
    public bool TryGetValue(ReadOnlySpan<byte> key, [NotNullWhen(true)] out BValue? value)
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

    public bool TryGetValue(string key, [NotNullWhen(true)] out BValue? value)
    {
        ArgumentNullException.ThrowIfNull(key);

        int max = Encoding.UTF8.GetMaxByteCount(key.Length);
        Span<byte> buffer = max <= StackKeyBytes ? stackalloc byte[StackKeyBytes] : new byte[max];
        int written = Encoding.UTF8.GetBytes(key, buffer);
        return TryGetValue(buffer[..written], out value);
    }

    /// <summary>Typed lookup: false if the key is missing or the value is a different bencode type.</summary>
    public bool TryGetValue<T>(string key, [NotNullWhen(true)] out T? value) where T : BValue
    {
        if (TryGetValue(key, out BValue? raw) && raw is T typed)
        {
            value = typed;
            return true;
        }

        value = null;
        return false;
    }

    public bool ContainsKey(string key) => TryGetValue(key, out BValue? _);

    public List<KeyValuePair<BString, BValue>>.Enumerator GetEnumerator() => _entries.GetEnumerator();
    IEnumerator<KeyValuePair<BString, BValue>> IEnumerable<KeyValuePair<BString, BValue>>.GetEnumerator() => GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
