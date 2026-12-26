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

using System.Diagnostics.CodeAnalysis;

namespace AppleCat.Irc.Protocol;

/// <summary>
/// How a server decides that two names are the same. On many servers <c>nick[a]</c> and
/// <c>NICK{A}</c> are one person, so names are never compared any other way.
/// </summary>
public sealed class CaseMapping : IEqualityComparer<string>
{
    private readonly Func<char, char> _fold;

    private CaseMapping(string name, Func<char, char> fold)
    {
        Name = name;
        _fold = fold;
    }

    /// <summary>Only A to Z have two cases.</summary>
    public static CaseMapping Ascii { get; } = new("ascii", c => c is >= 'A' and <= 'Z' ? (char)(c + 32) : c);

    /// <summary>The original: also <c>[]\~</c> are the capitals of <c>{}|^</c>. What servers use unless they say.</summary>
    public static CaseMapping Rfc1459 { get; } =
        new("rfc1459", c => c is >= 'A' and <= ']' ? (char)(c + 32) : c == '~' ? '^' : c);

    /// <summary>Like <see cref="Rfc1459"/> without the tilde.</summary>
    public static CaseMapping StrictRfc1459 { get; } =
        new("strict-rfc1459", c => c is >= 'A' and <= ']' ? (char)(c + 32) : c);

    /// <summary>For servers allowing names in any script.</summary>
    public static CaseMapping Unicode { get; } = new("unicode", char.ToLowerInvariant);

    /// <summary>The mapping's name.</summary>
    public string Name { get; }

    /// <summary>The mapping a server names in CASEMAPPING. Names not known here are all Unicode ones.</summary>
    public static CaseMapping FromName(string name) => name?.ToUpperInvariant() switch
    {
        "ASCII" => Ascii,
        "RFC1459" or "" or null => Rfc1459,
        "STRICT-RFC1459" or "RFC1459-STRICT" => StrictRfc1459,
        _ => Unicode,
    };

    /// <summary>The name in the one form that all its spellings share.</summary>
    public string Fold(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        return string.Create(name.Length, (name, _fold), static (span, state) =>
        {
            for (var i = 0; i < span.Length; i++)
            {
                span[i] = state._fold(state.name[i]);
            }
        });
    }

    /// <inheritdoc/>
    public bool Equals(string? x, string? y)
    {
        if (x is null || y is null || x.Length != y.Length)
        {
            return x is null && y is null;
        }

        for (var i = 0; i < x.Length; i++)
        {
            if (_fold(x[i]) != _fold(y[i]))
            {
                return false;
            }
        }

        return true;
    }

    /// <inheritdoc/>
    public int GetHashCode([DisallowNull] string obj)
    {
        ArgumentNullException.ThrowIfNull(obj);
        var hash = new HashCode();
        foreach (var c in obj)
        {
            hash.Add(_fold(c));
        }

        return hash.ToHashCode();
    }

    /// <inheritdoc/>
    public override string ToString() => Name;
}
