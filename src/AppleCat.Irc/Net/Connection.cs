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

using System.Threading.Channels;
using AppleCat.Irc.Session;

namespace AppleCat.Irc.Net;

/// <summary>
/// One connection, from trying to open it until it closes. Only the network's own loop uses it,
/// apart from the reader and writer, which hold nothing but the transport.
/// </summary>
internal sealed class Connection(IrcSession session, SendQueue queue, long startedAt) : IDisposable
{
    public IrcSession Session { get; } = session;

    public SendQueue Queue { get; } = queue;

    public CancellationTokenSource Cancellation { get; } = new();

    /// <summary>Lines allowed to go, for the writer to take.</summary>
    public Channel<OutgoingLine> Outbox { get; } =
        Channel.CreateUnbounded<OutgoingLine>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });

    public bool IsOpen { get; set; }

    /// <summary>An authority, not only an earlier decision of the user's, vouches for the server.</summary>
    public bool IsVouchedFor { get; set; }

    public long OpenedAt { get; set; } = startedAt;

    public long? RegisteredAt { get; set; }

    public long LastHeardAt { get; set; } = startedAt;

    public long LastTickAt { get; set; } = startedAt;

    public long? PingedAt { get; set; }

    /// <summary>What we expect back, or null when nothing is outstanding.</summary>
    public string? PingToken { get; set; }

    /// <summary>A bouncer has sent all we missed, or there was nothing to send.</summary>
    public bool IsCaughtUp { get; set; }

    /// <summary>The time of the newest message on this connection.</summary>
    public DateTimeOffset? SeenUpTo { get; set; }

    /// <summary>Who waits for an answer.</summary>
    public Dictionary<long, TaskCompletionSource<AnswerEffect>> Requests { get; } = [];

    public long? QuitAt { get; set; }

    /// <summary>What the server said as it closed the connection.</summary>
    public string Farewell { get; set; } = "";

    public void Dispose()
    {
        Outbox.Writer.TryComplete();
        Cancellation.Cancel();
        Cancellation.Dispose();
    }
}
