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

using System.Globalization;
using System.Text.RegularExpressions;

namespace AppleCat.Irc.Text;

/// <summary>
/// What bridges to other chats say. Most are one bot that puts who said it in front:
/// <c>&lt;ann&gt; hello</c>, or <c>[discord] &lt;ann&gt; hello</c>.
/// </summary>
public static partial class RelayedText
{
    /// <summary>
    /// Who said it and what, or null when nobody is named. Anyone can type such a line, so use it
    /// only for those who the user says are bridges.
    /// </summary>
    public static (string Sender, string Text)? Read(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        for (var end = text.IndexOf('>', StringComparison.Ordinal); end >= 0; end = text.IndexOf('>', end + 1))
        {
            var match = Named().Match(FormattedText.Strip(text[..(end + 1)]));
            if (!match.Success)
            {
                return null;
            }

            // Bridges put characters that nobody sees into names, so that these don't mention anyone.
            var name = string.Concat(match.Groups["name"].Value.Where(c => !IsUnseen(c))).Trim();
            if (name.Length > 0)
            {
                return (name, text[(end + 1)..].TrimStart());
            }
        }

        return null;
    }

    private static bool IsUnseen(char c) => char.GetUnicodeCategory(c) is UnicodeCategory.Format or UnicodeCategory.Control;

    [GeneratedRegex(@"^\s*(?:\[[^\]<>]{1,32}\]\s*)?<(?<name>[^<>]{1,64})>$", RegexOptions.CultureInvariant)]
    private static partial Regex Named();
}
