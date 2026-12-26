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

/// <summary>Who a message came from: a person (<c>nick!user@host</c>) or a server.</summary>
public sealed record IrcSource(string Name, string? User = null, string? Host = null)
{
    /// <summary>
    /// True when this looks like a server's name. People's names can't contain a dot, and a
    /// person nearly always comes with a user or host.
    /// </summary>
    public bool IsServer => User is null && Host is null && Name.Contains('.', StringComparison.Ordinal);

    /// <summary>Reads a source, without its leading colon. Never fails: odd ones are all name.</summary>
    public static IrcSource Parse(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        string? host = null, user = null;
        var at = text.IndexOf('@', StringComparison.Ordinal);
        if (at >= 0)
        {
            host = text[(at + 1)..];
            text = text[..at];
        }

        var bang = text.IndexOf('!', StringComparison.Ordinal);
        if (bang >= 0)
        {
            user = text[(bang + 1)..];
            text = text[..bang];
        }

        return new IrcSource(text, user, host);
    }

    /// <inheritdoc/>
    public override string ToString() =>
        Name + (User is null ? "" : "!" + User) + (Host is null ? "" : "@" + Host);
}
