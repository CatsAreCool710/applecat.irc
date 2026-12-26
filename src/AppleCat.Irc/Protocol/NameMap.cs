using System.Collections;
using System.Diagnostics.CodeAnalysis;

namespace AppleCat.Irc.Protocol;

/// <summary>Things looked up by nick or channel name. It survives the server changing its case mapping.</summary>
internal sealed class NameMap<T>(CaseMapping mapping) : IEnumerable<KeyValuePair<string, T>>
{
    private Dictionary<string, T> _items = new(mapping);

    public int Count => _items.Count;

    public IReadOnlyCollection<T> Values => _items.Values;

    public T this[string name]
    {
        get => _items[name];
        set
        {
            // The dictionary would keep the old spelling of the name otherwise.
            _items.Remove(name);
            _items.Add(name, value);
        }
    }

    public bool TryGet(string name, [MaybeNullWhen(false)] out T value) => _items.TryGetValue(name, out value);

    public bool Contains(string name) => _items.ContainsKey(name);

    public bool Remove(string name) => _items.Remove(name);

    public bool Remove(string name, [MaybeNullWhen(false)] out T value) => _items.Remove(name, out value);

    public void Clear() => _items.Clear();

    public void Use(CaseMapping newMapping)
    {
        if (ReferenceEquals(_items.Comparer, newMapping))
        {
            return;
        }

        var items = new Dictionary<string, T>(newMapping);
        foreach (var (name, value) in _items)
        {
            items.TryAdd(name, value);
        }

        _items = items;
    }

    public IEnumerator<KeyValuePair<string, T>> GetEnumerator() => _items.GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
