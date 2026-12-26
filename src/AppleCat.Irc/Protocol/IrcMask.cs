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

namespace AppleCat.Irc.Protocol;

/// <summary>Masks such as <c>*!*@example.com</c>, where * is anything and ? is any one character.</summary>
public static class IrcMask
{
    /// <summary>True when the text fits the whole mask.</summary>
    public static bool IsMatch(string mask, string text, CaseMapping mapping)
    {
        ArgumentNullException.ThrowIfNull(mapping);
        mask = mapping.Fold(mask);
        text = mapping.Fold(text);
        int m = 0, t = 0, star = -1, resume = 0;

        // Going back only to the latest star keeps this quick for any mask.
        while (t < text.Length)
        {
            if (m < mask.Length && mask[m] == '*')
            {
                star = m++;
                resume = t;
            }
            else if (m < mask.Length && (mask[m] == '?' || mask[m] == text[t]))
            {
                m++;
                t++;
            }
            else if (star >= 0)
            {
                m = star + 1;
                t = ++resume;
            }
            else
            {
                return false;
            }
        }

        return mask.AsSpan(m).TrimStart('*').IsEmpty;
    }
}
