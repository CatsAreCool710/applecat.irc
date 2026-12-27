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

using System.Security.Cryptography;
using System.Text;
using AppleCat.Irc.Protocol;

namespace AppleCat.Irc.Sasl;

/// <summary>
/// How QuakeNet's Q lets people prove that they know their password without sending it: it is asked
/// for a CHALLENGE, and answered with CHALLENGEAUTH and what <see cref="Answer"/> makes of it.
/// </summary>
public static class ChallengeAuth
{
    /// <summary>The strongest way that Q knows.</summary>
    public const string Method = "HMAC-SHA-256";

    /// <summary>What to answer. Q only knows the first ten characters of a password.</summary>
    public static string Answer(string account, string password, string challenge)
    {
        ArgumentNullException.ThrowIfNull(account);
        ArgumentNullException.ThrowIfNull(password);
        ArgumentNullException.ThrowIfNull(challenge);
        var key = Hash($"{CaseMapping.Rfc1459.Fold(account)}:{Hash(password.Length > 10 ? password[..10] : password)}");
        return Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(key), Encoding.UTF8.GetBytes(challenge)));
    }

    private static string Hash(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
}
