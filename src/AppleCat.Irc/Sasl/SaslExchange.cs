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

using System.Text;

namespace AppleCat.Irc.Sasl;

/// <summary>A login that can't go on, such as a server that failed to prove it knows the password.</summary>
internal sealed class SaslException(string message, bool isRefusal = false) : Exception(message)
{
    /// <summary>The server didn't like what we sent, rather than the other way round.</summary>
    public bool IsRefusal => isRefusal;
}

/// <summary>One attempt at logging in: answers each challenge from the server.</summary>
internal abstract class SaslExchange
{
    public abstract string Mechanism { get; }

    /// <summary>
    /// False while the server still has something to prove. A login the server calls a success
    /// before that is treated as a failure.
    /// </summary>
    public virtual bool IsComplete => true;

    /// <summary>The answer to a challenge. The first challenge is empty.</summary>
    public abstract byte[] Respond(byte[] challenge);
}

/// <summary>Sends the password itself, so only for encrypted connections.</summary>
internal sealed class PlainExchange(string account, string password) : SaslExchange
{
    public override string Mechanism => "PLAIN";

    public override byte[] Respond(byte[] challenge) => Encoding.UTF8.GetBytes($"{account}\0{account}\0{password}");
}

/// <summary>Proves that we have the key whose public half the account knows, without a password.</summary>
internal sealed class ChallengeExchange(string account, Func<byte[], byte[]> sign) : SaslExchange
{
    public const string Name = "ECDSA-NIST256P-CHALLENGE";

    public override string Mechanism => Name;

    public override byte[] Respond(byte[] challenge) => challenge.Length switch
    {
        0 => Encoding.UTF8.GetBytes(account),

        // Never sign something else, which could be meant for another place.
        32 => sign(challenge),
        _ => throw new SaslException("The server asked for something strange."),
    };
}

/// <summary>The client certificate on the connection says who we are.</summary>
internal sealed class ExternalExchange : SaslExchange
{
    public override string Mechanism => "EXTERNAL";

    public override byte[] Respond(byte[] challenge) => [];
}
