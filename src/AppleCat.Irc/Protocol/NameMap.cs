// AppleCat.Irc, an IRC library for .NET
// Copyright (C) 2026 Jeremiah Ticket
//
// This program is free software: you can redistribute it and/or modify it under
// the terms of the GNU General Public License as published by the Free Software
// Foundation, either version 3 of the License, or (at your option) any later
// version.
//
// This program is distributed in the hope that it will be useful, but WITHOUT ANY
// WARRANTY; without even the implied warranty of MERCHANTABILITY or FITNESS FOR A
// PARTICULAR PURPOSE. See the GNU General Public License for more details.
//
// You should have received a copy of the GNU General Public License along with
// this program. If not, see <https://www.gnu.org/licenses/>.
//
// SPDX-License-Identifier: GPL-3.0-or-later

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
