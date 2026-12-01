using System.Collections;
using System.Collections.Generic;

namespace Arivi.Bencode;

public sealed class BList : BValue, IReadOnlyList<BValue>
{
    private readonly List<BValue> _items;

    internal BList(List<BValue> items) => _items = items;

    public int Count => _items.Count;
    public BValue this[int index] => _items[index];

    public List<BValue>.Enumerator GetEnumerator() => _items.GetEnumerator();
    IEnumerator<BValue> IEnumerable<BValue>.GetEnumerator() => GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
