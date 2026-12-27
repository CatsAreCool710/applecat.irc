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

namespace AppleCat.Irc.Session;

/// <summary>
/// Encrypts what is said in some conversations, between people's programs, so that servers can't
/// read it. The library knows only where text goes in and comes out, and holds no keys. Its methods
/// can be called on any thread.
/// </summary>
public interface IMessageCipher
{
    /// <summary>
    /// How many bytes of UTF-8 text can be said at once in a conversation when what is sent may take up
    /// <paramref name="room"/>. Null when nothing is encrypted there.
    /// </summary>
    int? RoomFor(string conversation, int room);

    /// <summary>Encrypts a text that fits.</summary>
    string Encrypt(string conversation, string text);

    /// <summary>What a text says, or null when it isn't encrypted or can't be read. It then shows as it came.</summary>
    string? Decrypt(string conversation, string text);
}
