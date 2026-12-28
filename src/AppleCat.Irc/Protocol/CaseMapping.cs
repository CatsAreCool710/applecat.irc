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
using System.Text;

namespace AppleCat.Irc.Protocol;

/// <summary>
/// How a server decides that two names are the same. On many servers <c>nick[a]</c> and
/// <c>NICK{A}</c> are one person, so names are never compared any other way.
/// </summary>
public sealed class CaseMapping : IEqualityComparer<string>
{
    private readonly Func<char, char> _fold;
    private readonly bool _isUnicode;

    private CaseMapping(string name, Func<char, char> fold, bool isUnicode = false)
    {
        Name = name;
        _fold = fold;
        _isUnicode = isUnicode;
    }

    /// <summary>Only A to Z have two cases.</summary>
    public static CaseMapping Ascii { get; } = new("ascii", c => c is >= 'A' and <= 'Z' ? (char)(c + 32) : c);

    /// <summary>The original: also <c>[]\~</c> are the capitals of <c>{}|^</c>. What servers use unless they say.</summary>
    public static CaseMapping Rfc1459 { get; } =
        new("rfc1459", c => c is >= 'A' and <= ']' ? (char)(c + 32) : c == '~' ? '^' : c);

    /// <summary>Like <see cref="Rfc1459"/> without the tilde.</summary>
    public static CaseMapping StrictRfc1459 { get; } =
        new("strict-rfc1459", c => c is >= 'A' and <= ']' ? (char)(c + 32) : c);

    /// <summary>
    /// For servers allowing names in any script. As RFC 8265 has it: letters of every script have
    /// two cases, an accent can be part of its letter or follow it, and wide letters are the same
    /// as the usual ones.
    /// </summary>
    public static CaseMapping Unicode { get; } = new("unicode", char.ToLowerInvariant, isUnicode: true);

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
        if (_isUnicode && !System.Text.Ascii.IsValid(name))
        {
            return FoldUnicode(name);
        }

        return string.Create(name.Length, (name, _fold), static (span, state) =>
        {
            for (var i = 0; i < span.Length; i++)
            {
                span[i] = state._fold(state.name[i]);
            }
        });
    }

    private static string FoldUnicode(string name)
    {
        var usual = string.Concat(name.Select(c => c is >= '\uFF01' and <= '\uFFEE' ? c.ToString().Normalize(NormalizationForm.FormKC) : c.ToString()));
        try
        {
            // The capital I with a dot has no single small letter.
            return usual.Normalize(NormalizationForm.FormC).Replace("\u0130", "i\u0307", StringComparison.Ordinal)
                .ToLowerInvariant().Normalize(NormalizationForm.FormC);
        }
        catch (ArgumentException)
        {
            // Half a character, which no server lets into a name.
            return usual.ToLowerInvariant();
        }
    }

    /// <inheritdoc/>
    public bool Equals(string? x, string? y)
    {
        if (x is null || y is null)
        {
            return x is null && y is null;
        }

        if (_isUnicode && !(System.Text.Ascii.IsValid(x) && System.Text.Ascii.IsValid(y)))
        {
            return Fold(x).Equals(Fold(y), StringComparison.Ordinal);
        }

        if (x.Length != y.Length)
        {
            return false;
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
        foreach (var c in _isUnicode && !System.Text.Ascii.IsValid(obj) ? FoldUnicode(obj) : obj)
        {
            hash.Add(_fold(c));
        }

        return hash.ToHashCode();
    }

    /// <inheritdoc/>
    public override string ToString() => Name;
}
