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

using System.Collections.Immutable;
using AppleCat.Irc.Session;

namespace AppleCat.Irc.Net;

/// <summary>Where a network's connection stands.</summary>
public enum ConnectionState
{
    /// <summary>Not connected, and not trying.</summary>
    Disconnected,

    /// <summary>Opening a connection.</summary>
    Connecting,

    /// <summary>Connected, and logging in.</summary>
    LoggingIn,

    /// <summary>In.</summary>
    Connected,

    /// <summary>Waiting to try again.</summary>
    WaitingToReconnect,

    /// <summary>Saying goodbye.</summary>
    Disconnecting,
}

/// <summary>Why a connection ended or didn't open.</summary>
public enum DisconnectReason
{
    /// <summary>We asked to.</summary>
    Requested,

    /// <summary>The server couldn't be reached.</summary>
    Unreachable,

    /// <summary>The proxy failed. We never go round it.</summary>
    ProxyFailed,

    /// <summary>The server's certificate wasn't acceptable. Needs a decision, so there are no more tries there.</summary>
    CertificateRefused,

    /// <summary>Encryption couldn't be set up.</summary>
    EncryptionFailed,

    /// <summary>The server closed the connection, or it broke.</summary>
    Lost,

    /// <summary>The server stopped answering.</summary>
    TimedOut,

    /// <summary>The account couldn't be logged in to. No more tries there: repeating a wrong password gets people banned.</summary>
    LoginFailed,

    /// <summary>The server has no logins right now, as when its services are away. Worth trying again.</summary>
    LoginUnavailable,

    /// <summary>The server's own password was wrong or missing. No more tries there.</summary>
    ServerPasswordRefused,

    /// <summary>We aren't welcome. No more tries there.</summary>
    Banned,

    /// <summary>Every nick was refused. No more tries there.</summary>
    NoNickAccepted,

    /// <summary>A mistake in this library.</summary>
    InternalError,
}

/// <summary>The connection's state changed.</summary>
public sealed record ConnectionStateEvent(ConnectionState State) : IrcEvent;

/// <summary>Channels we were in before that the server no longer keeps us in.</summary>
public sealed record ChannelsNotRestoredEvent(ImmutableArray<string> Channels) : IrcEvent;

/// <summary>
/// A connection ended or couldn't be opened. <paramref name="RetryIn"/> is how long until the
/// next try, or null for none. A server that refused us isn't tried again, but others of the network
/// are, so only that says whether it is over. <paramref name="Certificate"/> is set when that was the trouble.
/// </summary>
public sealed record DisconnectedEvent(
    DisconnectReason Reason, string Detail, TimeSpan? RetryIn, CertificateRefusedException? Certificate) : IrcEvent
{
    /// <summary>It broke over IPv6 because of this end, so the network prefers IPv4 from now on.</summary>
    public bool LeavesIPv6 { get; init; }
}

/// <summary>How long the server took to answer.</summary>
public sealed record LagEvent(TimeSpan Lag) : IrcEvent;

/// <summary>A line as sent or received, with anything secret hidden.</summary>
public sealed record RawLineEvent(string Line, bool IsFromServer) : IrcEvent;

/// <summary>There is no connection to send on.</summary>
public sealed class NotConnectedException : InvalidOperationException
{
    internal NotConnectedException()
        : base("Not connected.")
    {
    }
}
